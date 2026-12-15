/**
 * dsh-subagent-model-switcher — Host 半侧。
 *
 * DSH 0.2.2+ 在 agent/pre-step 之前固定本次模型选择，并禁止 agent/request
 * 再改 provider/model/reasoningEffort。因此本插件只在两个早于步骤准备的
 * 边界提交选择：settings 覆盖变化时处理 live agent，agent/created 时处理
 * 新建或恢复的 agent。AgentModel.select() 同时持久化 model/selection；
 * 后续 system prompt、请求头和官方 model-changed 通知都读取同一份选择。
 */
let z;
try {
  z = (await import('@deepseek-ai/schemastery')).default;
} catch {
  z = undefined;
}

const OverrideRoute = z
  ? z.object({
      provider: z.string().min(1).required(),
      model: z.string().min(1).required(),
      reasoningEffort: z.string().min(1),
    })
  : undefined;

/** @type {import('@deepseek-ai/schemastery') | undefined} */
export const Config =
  z && OverrideRoute
    ? z.object({
        overrides: z.dict(OverrideRoute).default({}).volatile(),
      })
    : undefined;

export const name = 'dsh-subagent-model-switcher';

export function apply(ctx, config) {
  const readOverrides = () => {
    try {
      const cell = config?.overrides;
      const value = cell && typeof cell.get === 'function' ? cell.get() : cell;
      return value && typeof value === 'object' ? value : {};
    } catch {
      return {};
    }
  };

  const overrideFor = (agent) => {
    try {
      const header = agent?.session?.header;
      if (!header || header.origin !== 'subagent') return undefined;
      const raw = readOverrides()[header.id];
      if (
        !raw ||
        typeof raw.provider !== 'string' ||
        typeof raw.model !== 'string' ||
        raw.provider.length === 0 ||
        raw.model.length === 0
      ) {
        return undefined;
      }
      const selection = { provider: raw.provider, model: raw.model };
      if (typeof raw.reasoningEffort === 'string' && raw.reasoningEffort.length > 0) {
        selection.reasoningEffort = raw.reasoningEffort;
      }
      return selection;
    } catch {
      return undefined;
    }
  };

  const registry = () => {
    try {
      return ctx.get('agents') ?? ctx.agents;
    } catch {
      return undefined;
    }
  };

  const creationSelection = (agent) => {
    const { provider, model, reasoningEffort } = agent?.options ?? {};
    if (typeof provider === 'string' && provider && typeof model === 'string' && model) {
      return {
        provider,
        model,
        ...(typeof reasoningEffort === 'string' && reasoningEffort ? { reasoningEffort } : {}),
      };
    }
    return agent?.model?.current?.();
  };

  // agent -> 第一次覆盖前的创建路由。用于“默认（跟随继承）”恢复；
  // 不能用当前选择充当回退值，因为冷恢复时它可能已是上次覆盖。
  const applied = new Map();

  const syncAgent = (agent) => {
    try {
      if (agent?.session?.header?.origin !== 'subagent' || !agent?.model?.select) return;
      const selected = overrideFor(agent);
      if (selected) {
        if (!applied.has(agent)) applied.set(agent, creationSelection(agent));
        agent.model.select(selected);
        return;
      }
      if (!applied.has(agent)) return;
      const fallback = applied.get(agent);
      if (fallback) agent.model.select(fallback);
      applied.delete(agent);
    } catch (error) {
      ctx.logger?.warn?.(
        `dsh-subagent-model-switcher: failed to apply model for agent "${agent?.id}": ${String(error)}`,
      );
    }
  };

  const syncAll = () => {
    const agents = registry();
    const candidates = new Set();
    for (const agent of agents?.list?.() ?? []) candidates.add(agent);
    for (const id of Object.keys(readOverrides())) {
      const agent = agents?.get?.(id);
      if (agent) candidates.add(agent);
    }
    for (const agent of applied.keys()) candidates.add(agent);
    for (const agent of candidates) syncAgent(agent);
  };

  // create/resume 的 serial agent/created 在驱动启动前完成，故这里的选择
  // 一定早于第一次 preStep 的 model.current() 快照。
  ctx.on('agent/created', ({ agent }) => syncAgent(agent));
  ctx.on('agent/disposed', ({ agent }) => applied.delete(agent));

  // settings.write() 更新 live config 后由 describe() 发出该事件；select()
  // 是同步提交，下一次 preStep 即可看到，运行中的当前请求不被改写。
  ctx.on('settings/document-updated', (ns) => {
    if (ns === name) syncAll();
  });

  // 覆盖热加载时，已经存在的 live agent 也需要收敛到持久化覆盖。
  syncAll();
}
