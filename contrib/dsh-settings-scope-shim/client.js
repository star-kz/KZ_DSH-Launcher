// dsh-settings-scope-shim — DSH 0.1.7 兼容层(由 DSH-Launcher 提供)
//
// 背景: 0.1.7 把客户端设置服务从 settingsScope(bind({namespace}) → scope.getSnapshot()/subscribe()/set(k,v))
// 重构为 settingsSchema + configForms + settings describe/mutate/update 远程调用。
// 旧插件(如 dsh-image-gen) inject 里等不到 settingsScope 会永久 pending("waiting for service: settingsScope")。
// 本插件在客户端重新提供 settingsScope, 底层走 0.1.7 的 settings 远程:
//   读: remote.settings.describe() → namespaces 里按 ns 取 value/revision
//   写: remote.settings.update(ns, { [key]: value }, revision) (乐观并发: 带上次读到的 revision)
//   订阅: remote.$on("settings/document-updated") 失效重读 + 自身写入后立即刷新通知
window.__ModuleLoader__.load({
	id: "dsh-settings-scope-shim",
	factory: () => {
		const inject = ["remote", "remote.settings"];

		/** ns -> { value, revision, listeners, inflight } */
		const stores = new Map();

		function entry(ns) {
			let e = stores.get(ns);
			if (!e) {
				e = { value: undefined, revision: undefined, listeners: new Set(), inflight: null };
				stores.set(ns, e);
			}
			return e;
		}

		function notify(e) {
			for (const fn of [...e.listeners]) {
				try { fn(); } catch { }
			}
		}

		async function refresh(ctx, ns) {
			const e = entry(ns);
			if (e.inflight) return e.inflight;
			e.inflight = (async () => {
				try {
					const res = await ctx.remote.settings.describe();
					if (res && res.ok && res.value) {
						const view = (res.value.namespaces || []).find((v) => v && v.ns === ns);
						e.value = view ? view.value : undefined;
						e.revision = view ? view.revision : undefined;
						notify(e);
					}
				} catch { /* 读取失败保持旧值 */ }
				finally { e.inflight = null; }
			})();
			return e.inflight;
		}

		function bind(ctx, ns) {
			const e = entry(ns);
			refresh(ctx, ns);   // 首次绑定即拉取
			return {
				getSnapshot() { return { value: e.value }; },
				subscribe(fn) {
					e.listeners.add(fn);
					return () => e.listeners.delete(fn);
				},
				async set(key, value) {
					const patch = typeof key === "string" ? { [key]: value } : key;
					try {
						const res = await ctx.remote.settings.update(ns, patch, e.revision);
						if (res && res.ok && res.value && typeof res.value === "object" && "value" in res.value) {
							e.value = res.value.value;
							e.revision = res.value.revision;
						} else {
							await refresh(ctx, ns);   // 写入被拒(如 revision 冲突) → 重读对齐
						}
					} catch (err) {
						await refresh(ctx, ns);
						throw err;
					}
					notify(e);
				}
			};
		}

		function apply(ctx) {
			ctx.provide("settingsScope");
			ctx.settingsScope = { bind: (opts) => bind(ctx, opts && opts.namespace) };
			// 宿主设置文档变更 → 已绑定命名空间重读
			try {
				ctx.remote.$on("settings/document-updated", (ns) => {
					const key = typeof ns === "string" ? ns : String((ns && ns.ns) ?? ns);
					if (stores.has(key)) refresh(ctx, key);
				});
			} catch { }
		}

		return { apply, inject };
	}
});
