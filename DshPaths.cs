using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace K_launcher;

public sealed class DshPaths
{
    public string Root { get; }
    public string Home { get; }
    private readonly string _systemNode;
    private readonly string _systemNpm;
    private string PrivateNode => Path.Combine(Root, "launcher-runtime", "node-v24.22.3-win-x64", "node.exe");
    public string Node => File.Exists(PrivateNode) ? PrivateNode : _systemNode;
    public string NpmCli => File.Exists(PrivateNode) ? Path.Combine(Path.GetDirectoryName(PrivateNode)!, "node_modules", "npm", "bin", "npm-cli.js") : _systemNpm;
    public string DshBin { get; }
    public string DshPackageJson { get; }
    public string ProfileAi { get; }
    public string ProfileWeb { get; }
    public string SkillsDir { get; }

    private DshPaths(string root, string home, string node, string npmCli)
    {
        Root = root;
        Home = home;
        _systemNode = node;
        _systemNpm = npmCli;
        DshBin = Path.Combine(root, "node_modules", "@deepseek-ai", "dsh", "lib", "bin.js");
        DshPackageJson = Path.Combine(root, "node_modules", "@deepseek-ai", "dsh", "package.json");
        ProfileAi = Path.Combine(home, "profiles", "node_modules", "@deepseek-ai");
        ProfileWeb = Path.Combine(home, "profiles", "web");
        SkillsDir = Path.Combine(home, "skills");
    }

    /// <summary>
    /// 定位 DSH 安装根目录：优先从程序所在目录向上查找 dsh.cmd，
    /// 开发模式下再从同级的 "DeepSeek Harness GUI" 文件夹查找。
    /// </summary>
    public static DshPaths? Locate()
    {
        string root = FindDshRoot(AppContext.BaseDirectory) ?? "";
        if (string.IsNullOrEmpty(root))
            return null;

        string home = Environment.GetEnvironmentVariable("DSH_HOME") ?? "";
        if (string.IsNullOrWhiteSpace(home))
            home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dsh");

        string? node = FindOnPath("node.exe");
        if (node is null)
            return null;

        string npmCli = Path.Combine(Path.GetDirectoryName(node) ?? "", "node_modules", "npm", "bin", "npm-cli.js");
        return new DshPaths(root, home, node, npmCli);
    }

    private static string? FindDshRoot(string start)
    {
        var dir = new DirectoryInfo(start);
        while (dir is not null)
        {
            if (LooksLikeDsh(dir.FullName))
                return dir.FullName;

            string sibling = Path.Combine(dir.FullName, "DeepSeek Harness GUI");
            if (Directory.Exists(sibling) && LooksLikeDsh(sibling))
                return sibling;

            dir = dir.Parent;
        }
        return null;
    }

    private static bool LooksLikeDsh(string dir) =>
        File.Exists(Path.Combine(dir, "dsh.cmd")) &&
        File.Exists(Path.Combine(dir, "node_modules", "@deepseek-ai", "dsh", "lib", "bin.js"));

    private static string? FindOnPath(string fileName)
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv))
            return null;

        foreach (string p in pathEnv.Split(';'))
        {
            if (string.IsNullOrWhiteSpace(p))
                continue;
            string full = Path.Combine(p.Trim(), fileName);
            if (File.Exists(full))
                return full;
        }
        return null;
    }

    /// <summary>
    /// 读取已安装的 dsh 版本（E 盘主程序 node_modules 中的实际版本）。
    /// </summary>
    public string? GetInstalledVersion()
    {
        try
        {
            return ReadVersion(DshPackageJson);
        }
        catch
        {
            return null;
        }
    }

    public static string? ReadVersion(string packageJsonPath)
    {
        if (!File.Exists(packageJsonPath))
            return null;
        string text = File.ReadAllText(packageJsonPath);
        var m = Regex.Match(text, "\"version\"\\s*:\\s*\"([^\"]+)\"");
        return m.Success ? m.Groups[1].Value : null;
    }
}