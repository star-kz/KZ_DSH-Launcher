import assert from 'node:assert/strict';
import { test } from 'node:test';
import { apply, name } from './index.js';

function createHarness(overrides, agents = []) {
  const listeners = new Map();
  const registry = {
    get(id) { return agents.find((agent) => agent.id === id); },
    list() { return [...agents]; },
  };
  const ctx = {
    logger: { warn() {} },
    get(service) { return service === 'agents' ? registry : undefined; },
    on(event, listener) {
      const rows = listeners.get(event) ?? [];
      rows.push(listener);
      listeners.set(event, rows);
      return () => {};
    },
  };
  apply(ctx, { overrides: { get: () => overrides } });
  return {
    listeners,
    emit(event, payload) {
      for (const listener of listeners.get(event) ?? []) listener(payload);
    },
    async waterfall(event, payload, fixed) {
      let index = -1;
      const next = async () => {
        index += 1;
        const rows = listeners.get(event) ?? [];
        if (index < rows.length) return rows[index](payload, next);
        return fixed;
      };
      return next();
    },
  };
}

function createAgent(id = 'child-1', origin = 'subagent') {
  const options = { provider: 'loliccb', model: 'kimi-k3.1-pro', reasoningEffort: 'max' };
  let current = { ...options };
  const selections = [];
  return {
    id,
    options,
    selections,
    session: {
      header: { id, origin },
      requestHeader: () => ({ config: { ...options } }),
    },
    model: {
      current: () => ({ ...current }),
      select(selection) {
        // Match AgentModel.select(): an identical recorded selection is a no-op.
        if (JSON.stringify(current) === JSON.stringify(selection)) return;
        selections.push({ ...selection });
        current = { ...selection };
      },
    },
  };
}

const glm = { provider: 'loliccb', model: 'glm-5.3-prime', reasoningEffort: 'max' };

test('agent/request never changes the selection fixed by step preparation', async () => {
  const agent = createAgent();
  const harness = createHarness({ [agent.id]: glm }, [agent]);
  const fixed = agent.model.current();
  const proposed = await harness.waterfall('agent/request', { agent }, fixed);
  assert.deepEqual(proposed, fixed);
});

test('a settings update selects the override on a live subagent before its next step', () => {
  const agent = createAgent();
  const overrides = { [agent.id]: glm };
  const harness = createHarness(overrides, [agent]);
  harness.emit('settings/document-updated', name, 1);
  assert.deepEqual(agent.selections, [glm]);
  assert.deepEqual(agent.model.current(), glm);
});

test('an override is selected when a cold subagent is created', () => {
  const agent = createAgent();
  const harness = createHarness({ [agent.id]: glm });
  harness.emit('agent/created', { agent });
  assert.deepEqual(agent.selections, [glm]);
});

test('clearing an override restores the subagent creation route', () => {
  const agent = createAgent();
  const overrides = { [agent.id]: glm };
  const harness = createHarness(overrides, [agent]);
  harness.emit('settings/document-updated', name, 1);
  delete overrides[agent.id];
  harness.emit('settings/document-updated', name, 2);
  assert.deepEqual(agent.selections.at(-1), agent.options);
  assert.deepEqual(agent.model.current(), agent.options);
});

test('main-session agents are never rewritten', () => {
  const agent = createAgent('main-1', 'main');
  const harness = createHarness({ [agent.id]: glm }, [agent]);
  harness.emit('agent/created', { agent });
  harness.emit('settings/document-updated', name, 1);
  assert.deepEqual(agent.selections, []);
});
