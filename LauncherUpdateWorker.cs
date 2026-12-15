using System.Diagnostics;
using System.IO;

namespace K_launcher;

internal static class LauncherUpdateWorker
{
    internal static string EventName(string nonce) => "Local\\KZLauncherReady-" + nonce;
    internal static Process Start(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { WorkingDirectory = Path.GetDirectoryName(exe)!, UseShellExecute = false };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        return Process.Start(psi) ?? throw new IOException("无法启动 " + exe);
    }

    // Invoked by the copy inside the private staging directory, before the WPF singleton starts.
    internal static int Apply(string stage, string tag, int oldPid)
    {
        stage = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stage));
        if (!Path.GetFileName(stage).StartsWith(".launcher-update-", StringComparison.Ordinal) || !Guid.TryParseExact(Path.GetFileName(stage)[17..], "N", out _)) return 2;
        string root = Directory.GetParent(stage)!.FullName;
        string exe = Path.Combine(root, "DSH-Launcher.exe");
        string incoming = Path.Combine(stage,"incoming"), backup = Path.Combine(stage,"backup");
        var replaced = new List<string>();
        bool exited = false;
        Process? candidate = null;
        try
        {
            if (LauncherUpdate.Stable(tag) <= LauncherUpdate.Stable(AppVersion.Version)) throw new InvalidDataException("更新版本必须高于已安装版本");
            var manifest = LauncherUpdate.Authenticate(File.ReadAllBytes(Path.Combine(stage, LauncherUpdate.Manifest)), File.ReadAllBytes(Path.Combine(stage, LauncherUpdate.Signature)), tag);
            var zip = File.ReadAllBytes(Path.Combine(stage, LauncherUpdate.Archive));
            LauncherUpdate.CheckHash(manifest,zip);
            Directory.CreateDirectory(incoming);
            Directory.CreateDirectory(backup);
            LauncherUpdate.Extract(zip,incoming);
            try { using var parent = Process.GetProcessById(oldPid); if (!parent.WaitForExit(60000)) throw new IOException("旧启动器仍在运行"); } catch (ArgumentException) { /* already exited */ }
            exited = true;
            foreach (var name in LauncherUpdate.Files)
            {
                var dest = Path.Combine(root,name);
                var src = Path.Combine(incoming,name);
                if (File.Exists(dest)) File.Replace(src,dest,Path.Combine(backup,name));
                else File.Move(src,dest);
                replaced.Add(name);
            }
            string nonce = Guid.NewGuid().ToString("N");
            using var ready = new EventWaitHandle(false,EventResetMode.ManualReset,EventName(nonce));
            candidate = Start(exe,"--launcher-updated",tag,nonce);
            var clock = Stopwatch.StartNew();
            while (!ready.WaitOne(100))
                if (candidate.HasExited || clock.Elapsed > TimeSpan.FromSeconds(45)) throw new IOException("新版主窗口启动失败");
            File.WriteAllText(Path.Combine(stage,"result.txt"),"updated " + tag);
            return 0;
        }
        catch (Exception error)
        {
            try
            {
                if (candidate is {HasExited:false}) { candidate.Kill(entireProcessTree:true); candidate.WaitForExit(); }
                foreach (var name in replaced.AsEnumerable().Reverse())
                {
                    var dest = Path.Combine(root,name); var saved = Path.Combine(backup,name);
                    if (File.Exists(saved)) File.Move(saved,dest,true); else File.Delete(dest);
                }
                File.WriteAllText(Path.Combine(stage,"result.txt"),"rollback: " + error.Message);
                if (exited) Start(exe,"--launcher-rollback").Dispose();
            }
            catch (Exception rollback) { File.WriteAllText(Path.Combine(stage,"result.txt"),"recovery required: " + rollback.Message); }
            return 1;
        }
        finally { candidate?.Dispose(); }
    }
}
