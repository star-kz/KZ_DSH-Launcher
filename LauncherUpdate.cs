using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace K_launcher;

internal sealed record ReleaseOffer(string Version, string Notes, Uri Assets);
internal sealed record UpdateManifest(string Version, string Sha256, long Bytes);

internal sealed class LauncherUpdate(HttpClient client, Uri feed, Func<string, Uri> assets)
{
    internal const string Archive = "launcher-win-x64.zip";
    internal const string Manifest = "launcher-update.json";
    internal const string Signature = "launcher-update.sig";
    internal const int MaxBytes = 32 * 1024 * 1024;
    internal static readonly string[] Files = ["DSH-Launcher.exe", "DSH-Launcher.dll", "DSH-Launcher.deps.json", "DSH-Launcher.runtimeconfig.json", "launcher-node.ps1", "launcher-prepare.ps1", "launcher-preflight.mjs", "start-dsh-webui.ps1", "update-dsh.ps1", "migrate-sessions.mjs", "repair-dsh-install.ps1", "dsh-compat-patch.mjs", "session-states.mjs"];

    internal static LauncherUpdate Github(HttpClient http) => new(http,
        new("https://api.github.com/repos/star-kz/KZ_DSH-Launcher/releases/latest"),
        tag => new Uri($"https://github.com/star-kz/KZ_DSH-Launcher/releases/download/{tag}/"));

    internal static Version Stable(string tag) => Regex.IsMatch(tag, @"\Av(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)\z")
        ? Version.Parse(tag[1..]) : throw new InvalidDataException("发布版本号格式无效");

    internal async Task<ReleaseOffer?> CheckAsync(string current, CancellationToken ct)
    {
        using var response = await client.GetAsync(feed, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        using var json = JsonDocument.Parse(await ReadAsync(response, 256 * 1024, null, ct));
        var release = json.RootElement;
        if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean()) return null;
        string tag = release.GetProperty("tag_name").GetString() ?? "";
        if (Stable(tag) <= Stable(current)) return null;
        string notes = release.TryGetProperty("body", out var body) ? body.GetString() ?? "" : "";
        return new(tag, notes[..Math.Min(notes.Length, 800)], assets(tag));
    }

    static async Task<byte[]> ReadAsync(HttpResponseMessage response, int limit, IProgress<int>? progress, CancellationToken ct)
    {
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("下载超过允许的大小");
        using var input = await response.Content.ReadAsStreamAsync(ct);
        using var output = new MemoryStream();
        var buffer = new byte[65536]; int count, last = -1;
        while ((count = await input.ReadAsync(buffer, ct)) != 0)
        {
            if (output.Length + count > limit) throw new InvalidDataException("下载超过允许的大小");
            output.Write(buffer, 0, count);
            int percent = (int)(output.Length * 100 / limit);
            if (last != percent) progress?.Report(last = percent);
        }
        return output.ToArray();
    }

    async Task<byte[]> Download(Uri uri, int limit, IProgress<int>? progress, CancellationToken ct)
    {
        using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
        return await ReadAsync(response, limit, progress, ct);
    }

    internal static UpdateManifest Authenticate(byte[] bytes, byte[] signature, string tag)
    {
        using var key = RSA.Create();
        using var resource = typeof(LauncherUpdate).Assembly.GetManifestResourceStream("Launcher.ReleaseKey") ?? throw new InvalidOperationException("缺少更新公钥");
        using var reader = new StreamReader(resource);
        key.FromXmlString(reader.ReadToEnd());
        if (!key.VerifyData(bytes, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)) throw new InvalidDataException("发布清单签名无效");
        var manifest = JsonSerializer.Deserialize<UpdateManifest>(bytes) ?? throw new InvalidDataException("缺少发布清单");
        if (manifest.Version != tag || manifest.Bytes is <= 0 or > MaxBytes || !Regex.IsMatch(manifest.Sha256, @"\A[0-9a-fA-F]{64}\z")) throw new InvalidDataException("发布清单内容无效");
        return manifest;
    }

    internal async Task<string> StageAsync(ReleaseOffer offer, string root, IProgress<int>? progress, CancellationToken ct)
    {
        var bytes = await Download(new(offer.Assets, Manifest), 8192, null, ct);
        var signature = await Download(new(offer.Assets, Signature), 1024, null, ct);
        var manifest = Authenticate(bytes, signature, offer.Version);
        var zip = await Download(new(offer.Assets, Archive), (int)manifest.Bytes, progress, ct);
        CheckHash(manifest, zip);
        var dir = Directory.CreateDirectory(Path.Combine(root, ".launcher-update-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(dir, Manifest), bytes, ct);
            await File.WriteAllBytesAsync(Path.Combine(dir, Signature), signature, ct);
            await File.WriteAllBytesAsync(Path.Combine(dir, Archive), zip, ct);
            // Worker runs a private copy of the currently trusted launcher.
            foreach (var name in Files.Take(4)) File.Copy(Path.Combine(root, name), Path.Combine(dir, name));
            return dir;
        }
        catch { Directory.Delete(dir,true); throw; }
    }

    internal static void CheckHash(UpdateManifest manifest, byte[] bytes)
    {
        if (bytes.LongLength != manifest.Bytes || !Convert.ToHexString(SHA256.HashData(bytes)).Equals(manifest.Sha256,StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("更新包 SHA-256 或长度校验失败");
    }

    internal static void Extract(byte[] zipBytes, string directory)
    {
        using var zip = new ZipArchive(new MemoryStream(zipBytes));
        var expected = new HashSet<string>(Files,StringComparer.Ordinal);
        long total = 0;
        foreach (var entry in zip.Entries)
        {
            if (!expected.Remove(entry.FullName) || entry.Length <= 0 || (total += entry.Length) > MaxBytes) throw new InvalidDataException("更新包文件清单或大小无效");
            entry.ExtractToFile(Path.Combine(directory, entry.FullName));
        }
        if (expected.Count != 0) throw new InvalidDataException("更新包缺少文件");
    }
}
