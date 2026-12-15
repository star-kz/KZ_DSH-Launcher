# dsh启动器适配器（dsh-launcher-adapter）

DSH Host 插件：把**权威的会话状态信号**实时写给 K_launcher 启动器（悬浮球），替代旧的
"每 2 秒跑 node 扫描会话日志末帧"的推断逻辑。

## 信号协议

文件：`<DSH_HOME>/launcher-adapter/state.json`（tmp+rename 原子写，全量快照）

```json
{ "version": 1, "alive": true, "ts": 1791876793056, "pid": 20892,
  "sessions": { "<sessionId>": { "state": "working|done|error", "title": "...", "sub": false, "msg": "", "at": 1791876763045 } } }
```

- `working`：`turn/start`（回合开始）
- `error`：`turn/end` 且 `reason.kind === 'error'`（真正的报错中断，`msg` 带失败信息）
- `done`：`turn/end` 其余 kind（completed/blocked/aborted/max-tokens/interrupted/forked，与启动器旧语义一致）
- `sub`：子 agent 会话标记（`session.header.origin === 'subagent'` 或有 `parentSession`）
- 心跳 30s 重写；`ts` 超 90s 未更新 → 启动器视为适配器失联，回退旧扫描
- 插件卸载/DSH 优雅退出 → 写 `alive: false`，启动器立即清空"工作中"
- 归档会话（workspace.json `archivedSessionIds`）不上报；终态保留 10 分钟后修剪

## 配置（cordis.patch.yml）

- `heartbeatMs`（默认 30000）、`pruneMs`（默认 600000）、`signalDir`（默认 `<DSH_HOME>/launcher-adapter`）

## 兼容性

- 仅用公开 Host API：`ctx.on('session/event' | 'session/disposed')`、`ctx.get('sessions')`、
  `ctx.get('sessionTitle')`（标题服务缺失时回退 projcache/cwd，全部防御性读取）
- 纯 Host、零依赖、无 client 部分；标题/事件均来自会话日志这一事实源
- 启动器侧未升级或插件未启用时，两端各自回退旧行为，互不影响
