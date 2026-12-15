using K_launcher;

var tests = new (string Name, Func<Task> Body)[]
{
    ("pnpm ignored builds retry only the same spec once", async () =>
    {
        const string output = "[ERR_PNPM_IGNORED_BUILDS] Ignored build scripts: protobufjs@7.6.6\r\nRun \"pnpm approve-builds\" to pick which dependencies should be allowed to run scripts.";
        const string spec = "@huanlin/dsh-plugin-better-sidebar-plugin-office@0.1.2";
        var attempts = new List<string>();
        var approvals = new List<string>();
        var r = await PluginBuildApproval.InstallAsync(spec,
            s => { attempts.Add(s); return Task.FromResult((1, output)); },
            keys => { approvals.AddRange(keys); return Task.FromResult(true); }, CancellationToken.None);
        SequenceEqual(new[] { spec, spec }, attempts);
        SequenceEqual(new[] { "protobufjs@7.6.6" }, approvals);
        Equal(false, r.CanFallback);
        Equal(1, r.Code);
    }),
    ("pnpm rejected approval ends the install", async () =>
    {
        int attempts = 0;
        var r = await PluginBuildApproval.InstallAsync("pkg", s => { attempts++; return Task.FromResult((1, "[ERR_PNPM_IGNORED_BUILDS] Ignored build scripts: @scope/pkg@1.2.3-rc.1, protobufjs@7.6.6")); },
            keys => { SequenceEqual(new[] { "@scope/pkg@1.2.3-rc.1", "protobufjs@7.6.6" }, keys); return Task.FromResult(false); }, CancellationToken.None);
        Equal(1, attempts);
        Equal(false, r.CanFallback);
    }),
    ("unversioned or wildcard entries stop the entire approval", async () =>
    {
        var r = await PluginBuildApproval.InstallAsync("pkg", s => Task.FromResult((1, "[ERR_PNPM_IGNORED_BUILDS] Ignored build scripts: safe@1.2.3, bad@*")),
            keys => throw new Exception("unexpected approval"), CancellationToken.None);
        Equal(false, r.CanFallback);
    }),
    ("mixed toggle disables all", () => Sync(() => Equal(false, BatchOperationPlanner.SelectToggleTarget(new[] { true, false, true })))),
    ("all enabled toggle disables all", () => Sync(() => Equal(false, BatchOperationPlanner.SelectToggleTarget(new[] { true, true })))),
    ("all disabled toggle enables all", () => Sync(() => Equal(true, BatchOperationPlanner.SelectToggleTarget(new[] { false, false })))),
    ("empty toggle has no target", () => Sync(() => Equal<bool?>(null, BatchOperationPlanner.SelectToggleTarget(Array.Empty<bool>())))),
    ("local plugin update is skipped", () => Sync(() =>
    {
        var d = BatchOperationPlanner.DecideUpdate("pkg", "pkg", true, false, true, "2.0.0");
        Equal(BatchUpdateKind.SkipLocal, d.Kind);
        Equal<string?>(null, d.Target);
    })),
    ("failed version query never falls back to latest", () => Sync(() =>
    {
        var d = BatchOperationPlanner.DecideUpdate("pkg", "pkg", false, false, true, null);
        Equal(BatchUpdateKind.CheckFailed, d.Kind);
        Equal<string?>(null, d.Target);
    })),
    ("blank version query is a failed check", () => Sync(() =>
    {
        var d = BatchOperationPlanner.DecideUpdate("pkg", "pkg", false, false, false, "");
        Equal(BatchUpdateKind.CheckFailed, d.Kind);
        Equal<string?>(null, d.Target);
    })),
    ("current plugin is not reinstalled", () => Sync(() =>
    {
        var d = BatchOperationPlanner.DecideUpdate("pkg", "pkg", false, false, false, "1.0.0");
        Equal(BatchUpdateKind.NoUpdate, d.Kind);
        Equal<string?>(null, d.Target);
    })),
    ("npm update targets the resolved version", () => Sync(() =>
    {
        var d = BatchOperationPlanner.DecideUpdate("pkg", "pkg@old", false, false, true, "2.0.0");
        Equal(BatchUpdateKind.Update, d.Kind);
        Equal("pkg@2.0.0", d.Target);
        Equal(false, d.PreserveGithubSpec);
    })),
    ("github update retains the repository spec", () => Sync(() =>
    {
        var d = BatchOperationPlanner.DecideUpdate("pkg", "github:owner/repo", false, true, true, "2.0.0");
        Equal(BatchUpdateKind.Update, d.Kind);
        Equal("github:owner/repo", d.Target);
        Equal(true, d.PreserveGithubSpec);
    })),
    ("undo entry preserves a local Windows spec", () => Sync(() =>
    {
        const string spec = @"link:D:\AI Workplace\shared plugin";
        var entry = BatchOperationPlanner.CreateUndoEntry("pkg", spec, "1.0.0", true, false);
        Equal(BatchUndoKind.Local, entry!.Kind);
        Equal(spec, entry.Spec);
        Equal(true, BatchOperationPlanner.IsSafeLocalSpec(@"file:C:\Users\Me\My Plugins\pkg"));
        Equal(true, BatchOperationPlanner.IsSafeLocalSpec("workspace:../shared plugin"));
    })),
    ("local undo quoting preserves a trailing Windows separator", () => Sync(() =>
    {
        const string spec = @"link:C:\My Plugins\";
        Equal("\"link:C:\\My Plugins\\\\\"", BatchOperationPlanner.QuoteLocalSpec(spec));
        Equal<string?>(null, BatchOperationPlanner.QuoteLocalSpec("link:C:\\unsafe\" --force"));
    })),
    ("undo entry rejects unsafe or non-local specs", () => Sync(() =>
    {
        Equal<BatchUndoEntry?>(null, BatchOperationPlanner.CreateUndoEntry("pkg", "link:C:\\safe\\\" --force", "1.0.0", true, false));
        Equal<BatchUndoEntry?>(null, BatchOperationPlanner.CreateUndoEntry("pkg", "link:C:\\safe\r\nnext", "1.0.0", true, false));
        Equal<BatchUndoEntry?>(null, BatchOperationPlanner.CreateUndoEntry("pkg", "link:C:\\it's", "1.0.0", true, false));
        Equal<BatchUndoEntry?>(null, BatchOperationPlanner.CreateUndoEntry("pkg", "npm:pkg", "1.0.0", true, false));
    })),
    ("undo registry entry pins a valid installed version", () => Sync(() =>
    {
        var entry = BatchOperationPlanner.CreateUndoEntry("@scope/pkg", "^1.0.0", "1.2.3-beta.1", false, false);
        Equal(BatchUndoKind.Registry, entry!.Kind);
        Equal("@scope/pkg@1.2.3-beta.1", entry.Spec);
    })),
    ("undo registry entry rejects unreliable versions", () => Sync(() =>
    {
        Equal<BatchUndoEntry?>(null, BatchOperationPlanner.CreateUndoEntry("pkg", "pkg", null, false, false));
        Equal<BatchUndoEntry?>(null, BatchOperationPlanner.CreateUndoEntry("pkg", "pkg", "未知", false, false));
        Equal<BatchUndoEntry?>(null, BatchOperationPlanner.CreateUndoEntry("pkg", "pkg", "latest", false, false));
        Equal<BatchUndoEntry?>(null, BatchOperationPlanner.CreateUndoEntry("pkg", "pkg", "1.2.3\" --force", false, false));
    })),
    ("undo GitHub entry preserves its original spec", () => Sync(() =>
    {
        const string spec = "github:owner/repo#v1.2.3";
        var entry = BatchOperationPlanner.CreateUndoEntry("pkg", spec, "1.2.3", false, true);
        Equal(BatchUndoKind.GitHub, entry!.Kind);
        Equal(spec, entry.Spec);
    })),
    ("GitHub registry install requires an explicit safe version", () => Sync(() =>
    {
        Equal("pkg@1.2.3", BatchOperationPlanner.BuildGithubRegistrySpec("pkg", "1.2.3"));
        Equal<string?>(null, BatchOperationPlanner.BuildGithubRegistrySpec("pkg", null));
        Equal<string?>(null, BatchOperationPlanner.BuildGithubRegistrySpec("pkg", "latest"));
        Equal<string?>(null, BatchOperationPlanner.BuildGithubRegistrySpec("pkg", "1.2.3\" --force"));
    })),
    ("selection restoration keeps every survivor", () => Sync(() =>
    {
        var restored = BatchOperationPlanner.RestoreSelection(
            new[] { "alpha", "beta", "gamma", "delta" },
            value => value,
            new[] { "GAMMA", "alpha", "missing" });
        SequenceEqual(new[] { "alpha", "gamma" }, restored);
    })),
    ("selection restoration handles empty selection", () => Sync(() =>
    {
        var restored = BatchOperationPlanner.RestoreSelection(
            new[] { "alpha" }, value => value, Array.Empty<string>());
        Equal(0, restored.Count);
    })),
    ("serial runner continues after an item failure", async () =>
    {
        var order = new List<string>();
        var results = await BatchOperationPlanner.RunSerialAsync(
            new[] { "a", "b", "c" },
            async (item, ct) =>
            {
                order.Add("start:" + item);
                await Task.Yield();
                if (item == "b") throw new InvalidOperationException("expected failure");
                order.Add("end:" + item);
            },
            CancellationToken.None);
        SequenceEqual(new[] { "start:a", "end:a", "start:b", "start:c", "end:c" }, order);
        Equal(3, results.Count);
        Equal(1, results.Count(result => result.Error is not null));
        Equal("b", results.Single(result => result.Error is not null).Item);
        Equal("expected failure", results.Single(result => result.Error is not null).Error!.Message);
    }),
    ("serial runner never overlaps operations", async () =>
    {
        int active = 0;
        int maximum = 0;
        var results = await BatchOperationPlanner.RunSerialAsync(
            Enumerable.Range(1, 4),
            async (item, ct) =>
            {
                int now = Interlocked.Increment(ref active);
                maximum = Math.Max(maximum, now);
                await Task.Delay(15, ct);
                Interlocked.Decrement(ref active);
            },
            CancellationToken.None);
        Equal(4, results.Count);
        Equal(1, maximum);
    }),
    ("cancellation stops before the next item", async () =>
    {
        using var cts = new CancellationTokenSource();
        var calls = new List<string>();
        var results = await BatchOperationPlanner.RunSerialAsync(
            new[] { "a", "b", "c" },
            (item, ct) =>
            {
                calls.Add(item);
                if (item == "b") cts.Cancel();
                return Task.CompletedTask;
            },
            cts.Token);
        SequenceEqual(new[] { "a", "b" }, calls);
        Equal(2, results.Count);
    }),
    ("serial runner yields for posted cancellation", () => Sync(() =>
    {
        var previous = SynchronizationContext.Current;
        var context = new QueuedSynchronizationContext();
        using var cts = new CancellationTokenSource();
        try
        {
            SynchronizationContext.SetSynchronizationContext(context);
            var calls = new List<string>();
            var pending = BatchOperationPlanner.RunSerialAsync(
                new[] { "a", "b", "c" },
                (item, ct) =>
                {
                    calls.Add(item);
                    if (item == "a") context.Post(_ => cts.Cancel(), null);
                    return Task.CompletedTask;
                },
                cts.Token);
            for (int i = 0; i < 20 && !pending.IsCompleted && context.Count > 0; i++)
                context.RunOne();
            Equal(true, pending.IsCompleted);
            SequenceEqual(new[] { "a" }, calls);
            Equal(1, pending.Result.Count);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    })),
    ("operation cancellation is not treated as item failure", async () =>
    {
        using var cts = new CancellationTokenSource();
        var results = await BatchOperationPlanner.RunSerialAsync(
            new[] { "a", "b" },
            (item, ct) =>
            {
                cts.Cancel();
                ct.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            },
            cts.Token);
        Equal(0, results.Count);
    }),
    ("embedded plugin auto-install is opt-out only", () => Sync(() =>
    {
        Equal(true, BatchOperationPlanner.ShouldAutoInstallEmbeddedPlugins(null));
        Equal(true, BatchOperationPlanner.ShouldAutoInstallEmbeddedPlugins(true));
        Equal(false, BatchOperationPlanner.ShouldAutoInstallEmbeddedPlugins(false));
    }))
};

int failures = 0;
foreach (var test in tests)
{
    try
    {
        await test.Body();
        Console.WriteLine("PASS " + test.Name);
    }
    catch (Exception ex)
    {
        failures++;
        Console.WriteLine("FAIL " + test.Name + ": " + ex.Message);
    }
}

Console.WriteLine($"RESULT: {tests.Length - failures}/{tests.Length} passed");
return failures == 0 ? 0 : 1;

static Task Sync(Action assertion)
{
    assertion();
    return Task.CompletedTask;
}

static void Equal<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"expected <{expected}> but got <{actual}>");
}

static void SequenceEqual<T>(IEnumerable<T> expected, IEnumerable<T> actual)
{
    string left = string.Join(",", expected);
    string right = string.Join(",", actual);
    if (left != right)
        throw new InvalidOperationException($"expected sequence <{left}> but got <{right}>");
}

sealed class QueuedSynchronizationContext : SynchronizationContext
{
    private readonly Queue<(SendOrPostCallback Callback, object? State)> _callbacks = new();
    public int Count => _callbacks.Count;
    public override void Post(SendOrPostCallback d, object? state) => _callbacks.Enqueue((d, state));
    public void RunOne()
    {
        var next = _callbacks.Dequeue();
        next.Callback(next.State);
    }
}
