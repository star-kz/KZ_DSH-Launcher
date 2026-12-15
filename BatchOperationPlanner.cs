namespace K_launcher;

/// <summary>批量管理按钮的更新决策。</summary>
public enum BatchUpdateKind
{
    Update,
    SkipLocal,
    CheckFailed,
    NoUpdate
}

public sealed record BatchUpdateDecision(
    BatchUpdateKind Kind,
    string? Target,
    bool PreserveGithubSpec = false);

public enum BatchUndoKind
{
    Registry,
    GitHub,
    Local
}

/// <summary>只有规格和恢复路径均已验证的删除项才进入撤销批次。</summary>
public sealed record BatchUndoEntry(string Name, string Spec, BatchUndoKind Kind);

/// <summary>已开始的单项执行结果；取消时尚未开始的项不会出现在结果中。</summary>
public sealed record BatchItemResult<T>(T Item, Exception? Error)
{
    public bool Succeeded => Error is null;
}

/// <summary>
/// 不依赖 WPF、文件系统或网络的批操作核心逻辑。
/// UI 只负责取得快照、提供服务调用和呈现结果。
/// </summary>
public static class BatchOperationPlanner
{
    private static readonly System.Text.RegularExpressions.Regex CommandTokenRe =
        new(@"^[A-Za-z0-9@/_.:+~#-]+$", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex RegistryVersionRe =
        new(@"^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$",
            System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>空选择没有目标；有任一启用项则统一禁用，全部禁用时统一启用。</summary>
    public static bool? SelectToggleTarget(IEnumerable<bool> enabledStates)
    {
        ArgumentNullException.ThrowIfNull(enabledStates);
        bool any = false;
        bool anyEnabled = false;
        foreach (bool enabled in enabledStates)
        {
            any = true;
            anyEnabled |= enabled;
        }
        return !any ? null : !anyEnabled;
    }

    /// <summary>
    /// 只有已成功解析 latestVersion 且调用方确认 HasUpdate 时才产生安装目标。
    /// 查询失败绝不回退到未经验证的 name@latest。
    /// </summary>
    public static BatchUpdateDecision DecideUpdate(
        string name,
        string spec,
        bool isLocal,
        bool isGithub,
        bool hasUpdate,
        string? latestVersion)
    {
        if (isLocal) return new(BatchUpdateKind.SkipLocal, null);
        if (string.IsNullOrWhiteSpace(latestVersion))
            return new(BatchUpdateKind.CheckFailed, null);
        if (!hasUpdate) return new(BatchUpdateKind.NoUpdate, null);
        return new(BatchUpdateKind.Update, isGithub ? spec : name + "@" + latestVersion, isGithub);
    }

    /// <summary>本地规格保留原类别；registry 只接受明确、已安装的 SemVer。</summary>
    public static BatchUndoEntry? CreateUndoEntry(
        string name,
        string spec,
        string? installedVersion,
        bool isLocal,
        bool isGithub)
    {
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(spec)) return null;
        if (isLocal)
            return IsSafeLocalSpec(spec) ? new(name, spec, BatchUndoKind.Local) : null;
        if (isGithub)
            return CommandTokenRe.IsMatch(spec) ? new(name, spec, BatchUndoKind.GitHub) : null;
        if (!CommandTokenRe.IsMatch(name) || !RegistryVersionRe.IsMatch(installedVersion ?? "")) return null;
        return new(name, name + "@" + installedVersion, BatchUndoKind.Registry);
    }

    /// <summary>
    /// 只给已验证的本地撤销路径使用：允许 Windows 反斜杠和空格，但不放宽全局 token 白名单。
    /// 双/单引号和控制字符均拒绝，调用方仍把完整 spec 作为一个双引号参数传递。
    /// </summary>
    public static bool IsSafeLocalSpec(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec) || !string.Equals(spec, spec.Trim(), StringComparison.Ordinal)) return false;
        if (spec.Any(c => char.IsControl(c) || c is '\"' or '\'')) return false;
        int colon = spec.IndexOf(':');
        if (colon <= 0 || colon == spec.Length - 1) return false;
        string prefix = spec[..colon];
        return prefix.Equals("link", StringComparison.OrdinalIgnoreCase) ||
               prefix.Equals("file", StringComparison.OrdinalIgnoreCase) ||
               prefix.Equals("workspace", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 把已验证的本地 spec 组成一个 Windows quoted 参数；结尾反斜杠必须翻倍，否则会把结束引号转义。
    /// 非本地或危险输入返回 null，不开放给普通 registry/GitHub token。
    /// </summary>
    public static string? QuoteLocalSpec(string? spec)
    {
        if (spec is null || !IsSafeLocalSpec(spec)) return null;
        int trailingSlashes = spec.Length - spec.TrimEnd('\\').Length;
        return "\"" + spec + new string('\\', trailingSlashes) + "\"";
    }

    /// <summary>GitHub 转 registry 必须有明确安全版本；否则返回 null，由调用方保留原 GitHub spec。</summary>
    public static string? BuildGithubRegistrySpec(string? npmName, string? npmVersion)
    {
        if (string.IsNullOrWhiteSpace(npmName) || !CommandTokenRe.IsMatch(npmName)) return null;
        if (string.IsNullOrWhiteSpace(npmVersion) || !RegistryVersionRe.IsMatch(npmVersion)) return null;
        return npmName + "@" + npmVersion;
    }

    /// <summary>按当前列表顺序恢复所有幸存选择，已删除或已消失的 key 自然被排除。</summary>
    public static IReadOnlyList<T> RestoreSelection<T>(
        IEnumerable<T> availableItems,
        Func<T, string?> keySelector,
        IEnumerable<string> selectedKeys)
    {
        ArgumentNullException.ThrowIfNull(availableItems);
        ArgumentNullException.ThrowIfNull(keySelector);
        ArgumentNullException.ThrowIfNull(selectedKeys);
        var wanted = new HashSet<string>(selectedKeys, StringComparer.OrdinalIgnoreCase);
        if (wanted.Count == 0) return Array.Empty<T>();

        var restored = new List<T>();
        foreach (T item in availableItems)
        {
            string? key = keySelector(item);
            if (key is not null && wanted.Contains(key)) restored.Add(item);
        }
        return restored;
    }

    /// <summary>
    /// 严格逐项 await。普通异常记到该项后继续；调用方取消时停止，不再开始下一项。
    /// 不强制 ConfigureAwait(false)，使 UI 调用方在整个批次中保留其同步上下文。
    /// </summary>
    public static async Task<IReadOnlyList<BatchItemResult<T>>> RunSerialAsync<T>(
        IEnumerable<T> items,
        Func<T, CancellationToken, Task> operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(operation);
        var snapshot = items.ToList();
        var results = new List<BatchItemResult<T>>();
        bool first = true;
        foreach (T item in snapshot)
        {
            if (!first)
            {
                // CompletedTask 的同步操作也必须让出一次 UI 消息循环，使取消 click 能插入。
                await Task.Yield();
                if (cancellationToken.IsCancellationRequested) break;
            }
            first = false;
            if (cancellationToken.IsCancellationRequested) break;
            try
            {
                await operation(item, cancellationToken);
                results.Add(new(item, null));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                results.Add(new(item, ex));
            }
        }
        return results;
    }

    /// <summary>缺失或 true 保持旧行为；只有显式布尔 false 禁止自动安装。</summary>
    public static bool ShouldAutoInstallEmbeddedPlugins(bool? installPlugins) => installPlugins != false;
}
