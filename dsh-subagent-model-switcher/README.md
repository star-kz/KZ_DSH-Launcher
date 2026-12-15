# 子会话模型切换（dsh-subagent-model-switcher）

Host + Client 插件：给**子 agent 会话**的输入框补上「模型 + 思考强度」切换，与主会话同款能力。

## 行为

- 主会话：**完全不渲染**，也不改写主会话模型；
- 子 agent 会话：输入框提交按钮左侧（`conversation.input.right`）出现紧凑触发器
  「模型名 · 强度名 ⌄」，点开是模型分组列表 + 强度档位按钮；
- 新选择从**下一步**起生效，不改写已经准备好的请求；官方 system prompt、请求头和
  model-changed 通知都读取同一份选择；
- 官方选择器（`conversation.input.model` 槽）对子会话显式渲染 null，本插件只使用
  additive 的 list 槽补位，不修改其他现有 UI。

## 数据通路（DSH 0.2.2+）

1. Client 通过 `remote.settings.mutate` 写入 `overrides[sessionId]`；
2. Host 在 `settings/document-updated` 后，对 live 子代理调用
   `agent.model.select(selection)`；新建或恢复的子代理则在 `agent/created` 时应用覆盖；
3. `AgentModel.select()` 同步持久化 `model/selection`，下一次 `preStep` 固定该选择。

插件**不再监听 `agent/request` 改模型**，也不在 `agent/pre-step` 里晚提交选择。
切回「默认（跟随继承）」时恢复该子代理的创建路由。单个子代理应用失败只记录警告，
不影响主会话或其他子代理。

## 验证

```sh
npm test
```

回归测试覆盖：固定请求不被 `agent/request` 改写、live 子代理切换、冷子代理创建、
恢复创建路由、主会话不受影响。
