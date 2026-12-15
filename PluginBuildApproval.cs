using System.Diagnostics;
using System.Text.RegularExpressions;

namespace K_launcher;

internal static class PluginBuildApproval
{
    private const string Name = @"(?:@[a-z0-9][a-z0-9._-]*/)?[a-z0-9][a-z0-9._-]*";
    private const string Version = @"(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?";
    private static readonly Regex ExactKey = new(@"\A" + Name + "@(?:" + Version + @"|git\+https://[a-zA-Z0-9.-]+/[a-zA-Z0-9._/-]+#[a-fA-F0-9]{40}|https://codeload\.github\.com/[a-zA-Z0-9._-]+/[a-zA-Z0-9._-]+/tar\.gz/[a-fA-F0-9]{40})\z");

    internal static async Task<(int Code, bool CanFallback)> InstallAsync(string spec,
        Func<string, Task<(int Code, string Text)>> run, Func<string[], Task<bool>> approve, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var first = await run(spec);
        if (first.Code == 0) return (0, false);
        ct.ThrowIfCancellationRequested();
        string text = Regex.Replace(first.Text, @"\x1b\[[0-9;]*m", "");
        bool git = text.Contains("ERR_PNPM_GIT_DEP_PREPARE_NOT_ALLOWED", StringComparison.Ordinal);
        if (!git && !text.Contains("ERR_PNPM_IGNORED_BUILDS", StringComparison.Ordinal) && !text.Contains("Ignored build scripts:", StringComparison.Ordinal))
            return (first.Code, true);

        var keys = new List<string>();
        foreach (Match match in Regex.Matches(text, @"(?m)\bIgnored build scripts:[ \t]*([^\r\n]*)"))
            keys.AddRange(match.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries));
        if (git)
        {
            var entry = Regex.Match(text, @"(?m)^\s*allowBuilds:[ \t]*\r?\n[ \t]+([^\r\n]+?): true[ \t]*\r?$");
            keys.Add(entry.Groups[1].Value.Trim('"', '\''));
        }
        if (keys.Count == 0 || keys.Any(k => !ExactKey.IsMatch(k))) return (first.Code, false);
        if (!await approve(keys.Distinct(StringComparer.Ordinal).ToArray())) return (first.Code, false);
        ct.ThrowIfCancellationRequested();
        return ((await run(spec)).Code, false);
    }

    // Use the same YAML parser, atomic rename and manifest lock as DSH's plugin manager.
    private const string MergePolicy = """
        const {join} = require('node:path');
        const {readFile} = require('node:fs/promises');
        const {createRequire} = require('node:module');
        const manager = createRequire(require.resolve('@deepseek-ai/dsh-plugin-manager/package.json'));
        const {parseDocument, isMap, isNode, isAlias, isScalar, visit} = manager('yaml');
        const {withFileLock, writeFileAtomic} = manager('@deepseek-ai/dsh-atomic-write');
        const [dir, ...keys] = process.argv.slice(1);
        withFileLock(join(dir, 'package.json'), async () => {
          const path = join(dir, 'pnpm-workspace.yaml');
          const doc = parseDocument(await readFile(path, 'utf8'));
          if (doc.errors.length || !isMap(doc.contents)) throw Error('Invalid workspace YAML');
          const builds = doc.get('allowBuilds', true);
          if (builds !== undefined && !isMap(builds)) throw Error('Invalid allowBuilds mapping');
          visit(builds ?? null, (_, n) => { if (isAlias(n) || (isNode(n) && n.anchor)) throw Error('Unsupported YAML alias/anchor'); });
          // Reviewed npm tarballs: their sole install hook reads package metadata and prints a version warning.
          const reviewed = new Map([
            ['protobufjs@7.6.6', 'sha512-dYDWdjSl5RNb7SgPxGQcRU+GtvP7s2fpkrY0r432PcOIaZ0/rBcxEZnQN67iJhFuQiVw754JDoPruPCNdGsbjg=='],
            ['protobufjs@7.6.5', 'sha512-/FPD0nUc9jH6rfFjji9IBqOz4pcSE3CsT1m7Ep6Mdb0LxSUMj8hgl6GomOvZzpNpAqqGaXA0P3VSrZLFzIhQrw=='],
            ['protobufjs@7.5.4', 'sha512-CvexbZtbov6jW2eXAvLukXjXUW1TzFaivC46BpWc/3BpcCysb5Vffu+B3XHMm8lVEuy2Mm4XGex8hBSg1yapPg==']
          ]);
          const lock = parseDocument(await readFile(join(dir, 'pnpm-lock.yaml'), 'utf8'));
          if (lock.errors.length) throw Error('Invalid pnpm lockfile');
          for (const key of keys) {
            const expected = reviewed.get(key);
            if (!expected || lock.getIn(['packages', key, 'resolution', 'integrity']) !== expected)
              throw Error('未匹配已审核构建脚本的包指纹：' + key);
            const pkg = key.slice(0, key.indexOf('@', 1));
            for (const id of [pkg, key]) {
              const value = doc.getIn(['allowBuilds', id], true);
              if (value !== undefined && !(isScalar(value) && [true, 'set this to true or false'].includes(value.value)))
                throw Error('Existing policy prevents approval: ' + id);
            }
            doc.setIn(['allowBuilds', key], true);
          }
          await writeFileAtomic(path, String(doc), {mode: 0o600});
        }, {waitMs: 120000}).catch(error => { console.error(error.message); process.exitCode = 1; });
        """;

    internal static async Task<bool> ApproveReviewedAsync(string node, string root, string profile, string[] keys, Action<string> log, CancellationToken ct)
    {
        try
        {
            await PersistAsync(node, root, profile, keys, ct);
            log("已核验并自动放行构建脚本：" + string.Join(", ", keys));
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log("未自动授权构建脚本：" + ex.Message);
            return false;
        }
    }

    internal static async Task PersistAsync(string node, string root, string profile, string[] keys, CancellationToken ct)
    {
        if (keys.Length == 0 || keys.Any(k => !ExactKey.IsMatch(k))) throw new ArgumentException("需要精确的构建脚本标识");
        var start = new ProcessStartInfo(node) { WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (string arg in new[] { "-e", MergePolicy, "--", profile }.Concat(keys)) start.ArgumentList.Add(arg);
        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动 Node");
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new InvalidOperationException((await error).Trim());
    }
}
