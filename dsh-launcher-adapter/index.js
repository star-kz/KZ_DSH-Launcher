// dsh-launcher-adapter — dsh启动器适配器（Host 半侧）。
// 职责：把权威的会话状态信号写给 K_launcher 启动器，替代其旧的"轮询 node 扫描会话日志末帧"推断。
//
// 信号文件：<DSH_HOME>/launcher-adapter/state.json（tmp + rename 原子写，全量快照）
//   { version, alive, ts, pid, sessions: { <id>: { state, title, sub, msg, at } } }
//   state ∈ working | done | error；sub = 是否子 agent 会话；msg = error 时的失败信息。
//
// 事件映射（与启动器状态机语义一一对应）：
//   turn/start                       → working（回合开始 = 工作中）
//   turn/end reason.kind === 'error' → error（真正的报错中断，如 TRANSPORT/Connection error）
//   turn/end 其余 kind               → done（completed/blocked/aborted/max-tokens/interrupted/forked
//                                       均为"正常结束"，与启动器旧逻辑一致：失败与成功都写 turn/end，靠 kind 区分）
//   session/title                    → 刷新在跟踪会话的标题
//   session/disposed                 → 移除该会话
// 心跳：每 heartbeatMs 重写快照（同时刷新工作中会话标题、剔除归档与过期终态项）；
// 插件卸载（含 DSH 优雅退出）时写 alive:false 墓志铭，启动器据此立即清空"工作中"。
// 启动器侧契约：ts 超过 90s 未更新 → 视为适配器失联（DSH 崩溃/未启用），回退旧扫描逻辑。
import { existsSync, mkdirSync, readFileSync, renameSync, writeFileSync } from 'node:fs';
import { basename, join } from 'node:path';
import { homedir } from 'node:os';

const ST_DONE = 'done';
const ST_ERROR = 'error';
const ST_WORKING = 'working';

export function apply(ctx, config = {}) {
  const home = process.env.DSH_HOME || join(homedir(), '.dsh');
  const dir =
    typeof config.signalDir === 'string' && config.signalDir.length > 0
      ? config.signalDir
      : join(home, 'launcher-adapter');
  const file = join(dir, 'state.json');
  const heartbeatMs = Math.max(5000, Number(config.heartbeatMs) || 30000);
  const pruneMs = Math.max(60000, Number(config.pruneMs) || 600000);

  /** @type {Map<string, { state: string, title: string, sub: boolean, msg: string, at: number }>} */
  const entries = new Map();
  let disposed = false;

  // 母/子 agent 区分：子 agent（subagent/委托会话）打 sub 标记，启动器可据此分别展示。
  const isSub = (session) => {
    const h = session?.header;
    return !!(h && (h.origin === 'subagent' || h.parentSession));
  };

  // 标题解析：官方 sessionTitle 服务（日志折叠，权威）→ projcache 记录 → cwd 目录名 → 会话 id。
  const titleOf = (session) => {
    try {
      const t = ctx.get?.('sessionTitle')?.get?.(session);
      if (typeof t === 'string' && t.trim()) return t.trim();
    } catch {}
    try {
      const pj = join(home, 'storages', 'session_projcache', 'sessions', session.id + '.json');
      if (existsSync(pj)) {
        const j = JSON.parse(readFileSync(pj, 'utf8'));
        const t = j?.record?.rows?.title?.val;
        if (typeof t === 'string' && t.trim()) return t.trim();
      }
    } catch {}
    const cwd = session?.header?.cwd;
    if (typeof cwd === 'string' && cwd) return basename(cwd.replace(/[\\/]+$/, '')) || cwd;
    return String(session?.id ?? '');
  };

  // 归档名单（权威）：与启动器旧逻辑同一来源 ~/.dsh/storages/workspace.json。
  const archivedSet = () => {
    try {
      const ws = join(home, 'storages', 'workspace.json');
      if (!existsSync(ws)) return new Set();
      const j = JSON.parse(readFileSync(ws, 'utf8'));
      return new Set((j?.global?.archivedSessionIds ?? []).map(String));
    } catch {
      return new Set();
    }
  };

  const write = (alive = true) => {
    if (disposed && alive) return;
    try {
      mkdirSync(dir, { recursive: true });
      const arch = archivedSet();
      const now = Date.now();
      const sessions = {};
      for (const [id, e] of entries) {
        if (arch.has(id)) {
          entries.delete(id); // 已归档 → 不算进行中的工作，直接丢弃
          continue;
        }
        if (e.state !== ST_WORKING && now - e.at > pruneMs) {
          entries.delete(id); // 终态保留 pruneMs 供启动器消费后清理，防止文件无限增长
          continue;
        }
        sessions[id] = { state: e.state, title: e.title, sub: e.sub, msg: e.msg, at: e.at };
      }
      const tmp = file + '.tmp';
      writeFileSync(tmp, JSON.stringify({ version: 1, alive, ts: now, pid: process.pid, sessions }));
      renameSync(tmp, file);
    } catch {}
  };

  // 插件 (重)加载时重建存量会话状态，避免"启用插件时正好有回合在跑"被漏报。
  const reconstruct = () => {
    try {
      const store = ctx.get?.('sessions') ?? ctx.sessions;
      const list = store?.list?.() ?? [];
      for (const session of list) {
        try {
          const events = session.snapshotEvents?.() ?? [];
          for (let i = events.length - 1; i >= 0; i--) {
            const t = events[i]?.type;
            if (t === 'turn/start') {
              entries.set(session.id, { state: ST_WORKING, title: titleOf(session), sub: isSub(session), msg: '', at: Date.now() });
              break;
            }
            if (t === 'turn/end') {
              const rk = events[i]?.data?.reason?.kind ?? '';
              entries.set(session.id, {
                state: rk === 'error' ? ST_ERROR : ST_DONE,
                title: titleOf(session),
                sub: isSub(session),
                msg: rk === 'error' ? String(events[i]?.data?.reason?.error?.message ?? '') : '',
                at: Date.now(),
              });
              break;
            }
          }
        } catch {}
      }
    } catch {}
  };

  const offEvent = ctx.on('session/event', (session, event) => {
    try {
      if (event?.type === 'turn/start') {
        entries.set(session.id, { state: ST_WORKING, title: titleOf(session), sub: isSub(session), msg: '', at: Date.now() });
        write();
      } else if (event?.type === 'turn/end') {
        const reason = event?.data?.reason ?? {};
        const kind = reason.kind ?? '';
        const error = kind === 'error';
        entries.set(session.id, {
          state: error ? ST_ERROR : ST_DONE,
          title: titleOf(session),
          sub: isSub(session),
          msg: error ? String(reason?.error?.message ?? '') : '',
          at: Date.now(),
        });
        write();
      } else if (event?.type === 'session/title') {
        const e = entries.get(session.id);
        if (e) {
          e.title = titleOf(session);
          write();
        }
      }
    } catch {}
  });

  // 会话被删除/销毁 → 立即从快照移除（不等过期）。
  const offDisposed = ctx.on?.('session/disposed', (session) => {
    try {
      if (session?.id && entries.delete(session.id)) write();
    } catch {}
  });

  reconstruct();
  write();

  // 心跳：保活 ts（启动器据此判断适配器在线）+ 刷新工作中标题 + 清理过期项。
  const timer = setInterval(() => {
    try {
      const store = ctx.get?.('sessions') ?? ctx.sessions;
      for (const [id, e] of entries) {
        if (e.state !== ST_WORKING) continue;
        const s = store?.get?.(id);
        if (s) e.title = titleOf(s);
      }
    } catch {}
    write();
  }, heartbeatMs);
  timer.unref?.();

  ctx.effect(
    () => () => {
      disposed = true;
      try { clearInterval(timer); } catch {}
      try { offEvent?.(); } catch {}
      try { offDisposed?.(); } catch {}
      // 墓志铭：DSH 优雅退出/插件禁用 → 启动器立即清空"工作中"，不等 90s 失联超时。
      try { write(false); } catch {}
    },
    'dsh-launcher-adapter lifecycle',
  );
}
