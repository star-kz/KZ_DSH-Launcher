# dsh-auto-continue（报错自动继续）

DeepSeek Harness Web 插件：当一轮对话因**真正的错误**（如 `TRANSPORT` / `Connection error.`）终止时——

1. 在报错横幅**右侧**渲染一个「重试」按钮，点击即发送 `CONTINUE`；
2. 在输入框（composer）下方渲染一个复选框「报错断开后自动继续」，勾选后同类报错会自动发送 `CONTINUE`（延迟 1.2s，连续最多 3 次，防死循环）。

## 判定逻辑（严格区分）

| 场景 | Host 事件 | 插件行为 |
|---|---|---|
| 正常工作结束 | `turn/end` `reason.kind === 'completed'` | 不做任何事，并重置自动继续计数 |
| 真正的报错停止 | `turn/end` `reason.kind === 'error'`（携带 `LlmFailure{message, code}`） | 渲染重试按钮；勾选时自动继续 |
| 用户主动取消 | `reason.kind === 'aborted'`（`reason.reason.kind === 'user'`） | 不触发 |
| max-tokens / interrupted / forked | 对应 kind | 不触发（不是错误） |
| 账号类错误（`ACCOUNT_*` / `AUTH` / `QUOTA`） | `kind === 'error'` 但 code 匹配 | 显示按钮，但**不**自动继续（需要用户处理） |
| 母 agent（主会话） | `SessionSnapshot.subagent == null` | 自动继续生效 |
| 子 agent（subagent 会话） | `subagent != null` | 不自动继续、不显示开关（错误由父 agent 处理） |

## 实现原理与所用接口

纯 Client 端插件（Host 半侧为空 `apply`），零侵入 Host：

- **重试按钮**：`conversation.chat.node`（keyed slot）注册 `key: 'turn-error'` + `priority: -10`。
  槽位选举规则是「同 cell 取 priority 最小者」（官方 entry 为默认 0），这是官方支持的
  shadow 机制；官方 entry 不被修改、只是落选，插件禁用后自动恢复。组件是官方
  `TurnErrorItem` 的忠实复刻（同款 `StateDot`、同款 `t('message.turnError')` /
  `failureMessage` 文案映射，复用 `locale: 'chat'` 命名空间），右侧追加重试按钮。
  若 key 已被其他插件占用则逐级降 priority（-10/-20/-40），仍失败则退化为
  `conversation.chat.turnTail` 的增量行（list slot，只在 `turn.end.data.reason.kind === 'error'` 时渲染按钮）。
- **复选框**：`conversation.composer.dock`（list slot）注册新 id，`order: 10`；
  状态存 `localStorage`，全局生效。
- **自动继续引擎**：dock 组件内通过 `ctx.sessions.binding(sessionId).eventSource`
  （`ObservableSnapshot<SessionEventWindow>`）订阅会话事件，**只响应 `change.kind === 'append'`**
  的增量——打开/重连的基线是 `replace`，因此刷新页面遇到历史报错不会误触发。
- **发送**：`binding.session.prompt([{ type: 'text', text: 'CONTINUE' }], 'queue')`
  （Client `sessions` 服务的 `SessionFace.prompt`，与输入框发送同一条链路，
  子 agent 地址会被自动路由到 `subagents.prompt`）。
- **防死循环**：每会话计数，自动继续连续成功 ≥ `maxAutoContinues`（默认 3）后停止；
  `completed` 或真实用户输入重置计数（自动发送的 CONTINUE 本身也是 user/message，
  按文本精确排除，避免自我重置）。

## 配置（cordis.patch.yml 的 config）

- `defaultEnabled`（默认 `true`）：复选框初始状态
- `maxAutoContinues`（默认 `3`）：连续自动继续上限
- `autoDelayMs`（默认 `1200`）：报错后延迟发送毫秒数

## 兼容性

- 只读公开契约：slot 注册（`ctx.slots.inject/register`）、Client `sessions` 服务
  （`binding/eventSource/prompt`）、`locale`、`timer`；全部带 `ctx.get` 可选降级。
- 遮蔽 `turn-error` 是该 slot 文档化的能力（`replaceRisk: shadows-shipped-ui`）；
  若未来 DSH 版本的官方 banner 改动，本插件的复刻版可能样式滞后，但不会崩溃
  （所有字段均防御性读取）。
- 样式仅使用 `--dsw-alias-*` 主题 token，自动适配明暗主题与其他换肤插件。
- 与其他插件：dock 用自有 id（增量共存）；turn-error 用 priority 选举（可再被
  更低 priority 遮蔽，互不抛错）；turnTail 仅在未赢得遮蔽时兜底。

## 文件

- `package.json` — `dsh.bundle.patch` + `dsh.client`（web / immediately / inject ui-conversation）
- `cordis.patch.yml` — 插入插件行及默认 config
- `index.js` — Host 半侧（空实现）
- `client.js` — 全部功能
- `locale/*.json`、`icon.svg` — 插件管理器展示
