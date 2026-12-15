// session-states.mjs — 内容驱动的会话工作状态分析
// 原理: 帧扫描每个会话文件的"最后一个事件"类型:
//   turn/end / session/end-seed        → 已完成, 不算工作
//   compaction/session/feedback/... 等 → 背景写入, 不算工作(修复误判)
//   tool/step/assistant/turn-start 等  → 进行中(含工具调用中的暂停)
// 标题取自 projcache 的 record.rows.title.val(精确到会话), 兜底 cwd 目录名。
import { readFileSync, readdirSync, statSync, existsSync } from 'node:fs';
import { join } from 'node:path';
import { zstdDecompressSync } from 'node:zlib';

const sessionsRoot = process.argv[2];
const projcacheDir = process.argv[3];
const mustCheck = (process.argv[4] || '').split(',').filter(Boolean);
const now = Date.now();
const RECENT_MS = 45 * 1000;

// 归档名单(权威): ~/.dsh/storages/workspace.json 的 global.archivedSessionIds。
// 已归档的会话不算"进行中的工作"——直接丢掉, 并显式上报让监控端即时移除跟踪。
const archivedSet = new Set();
try {
  const wsStore = join(projcacheDir, '..', '..', 'workspace.json');   // storages/session_projcache/sessions → storages/workspace.json
  if (existsSync(wsStore)) {
    const wj = JSON.parse(readFileSync(wsStore, 'utf8'));
    for (const id of wj?.global?.archivedSessionIds ?? []) archivedSet.add(String(id));
  }
} catch {}

// 工作 = 回合内活动事件(白名单)。归档(workspace/*)、切模型/强度(model/*)、压缩(compaction/*)、
// 标题(session/*)、计划(plan/*)、反馈(feedback/*)、日程(schedule/*)、沙箱(sandbox/*)、权限(permission/*)
// 等管理/设置事件都不在其中 → 不会误判"工作中"。
const WORK_TYPES = new Set([
  'turn/start',
  'step/start', 'step/end',
  'tool/call', 'tool/result', 'tool/ptc-dispatch', 'tool/ptc-dispatch-start',
  'assistant/message', 'assistant/attempt',
  'llm/retry', 'llm/retry-started',
  'approval/asked', 'approval/decided',
  'tool-workflow/agent-start', 'tool-workflow/agent-end', 'tool-workflow/run-start', 'tool-workflow/run-end',
  'todo/write',
  'request/context', 'request/header',
]);
const WORK_PREFIX = ['subagent/', 'team/'];
// 白名单例外: 这些类型也会在"回合外"出现, 命中它们不代表回合开着(空会话误判 working 的根因):
//   subagent/model-selection-policy —— 新建会话的引导配置(创建即写, 无 turn/start)
//   subagent/descriptor             —— 子代理会话建档(写入时回合尚未开始)
//   command/run, command/done       —— 斜杠命令可在回合外执行(如空会话里 /permission)
const NON_WORK_TYPES = new Set([
  'subagent/model-selection-policy', 'subagent/descriptor',
  'command/run', 'command/done',
]);

// 从尾往前扫帧：跳过管理/背景事件（它们不改变回合开闭），找最近的 turn/start | turn/end | 工作事件。
// 这样切模型/归档/切强度等管理事件写在末尾也不会被误判为"完成"。
// 返回 { st: 'working'|'done'|'error'|'idle', msg }。
// 关键: turn/end 事件的 data.reason.kind —— 'error' = 报错中断(网络超时等), 其余(completed/blocked/aborted) = 正常结束。
function turnState(file) {
  const buf = readFileSync(file);
  let scanned = 0;
  for (let i = buf.length - 4; i >= 0 && scanned < 400; i--) {
    if (buf[i] === 0x28 && buf[i+1] === 0xB5 && buf[i+2] === 0x2F && buf[i+3] === 0xFD) {
      try {
        const line = zstdDecompressSync(buf.subarray(i)).toString('utf8').split('\n').filter(l => l.trim()).pop();
        if (!line || !line.startsWith('{')) continue;
        scanned++;
        const o = JSON.parse(line);
        const t = o.type ?? '';
        if (t === 'turn/start') return { st: 'working', msg: '' };        // 有开无合 → 回合进行中
        if (t === 'turn/end') {
          const rk = o?.data?.reason?.kind ?? o?.reason?.kind ?? '';
          if (rk === 'error') {
            const msg = o?.data?.reason?.error?.message ?? o?.reason?.error?.message ?? '';
            return { st: 'error', msg };   // 报错中断（如 Request timed out.）
          }
          return { st: 'done', msg: '' };  // completed / blocked / aborted → 正常结束
        }
        if (t === 'session/end-seed') return { st: 'done', msg: '' };
        if (!NON_WORK_TYPES.has(t) && (WORK_TYPES.has(t) || WORK_PREFIX.some(p => t.startsWith(p)))) return { st: 'working', msg: '' };  // 工作事件 → 回合开着
        // 管理/背景事件 → 不改变回合状态，继续往前扫
      } catch {}
    }
  }
  return { st: 'idle', msg: '' };
}
function newestFile(sd) {
  let best = null, bt = 0;
  let names; try { names = readdirSync(sd); } catch { return null; }
  for (const n of names) {
    if (!n.endsWith('.zstd')) continue;
    try { const t = statSync(join(sd, n)).mtimeMs; if (t > bt) { bt = t; best = join(sd, n); } } catch {}
  }
  return best ? { file: best, mtime: bt } : null;
}
function titleOf(dirName) {
  try {
    const pj = join(projcacheDir, dirName + '.json');
    if (existsSync(pj)) {
      const j = JSON.parse(readFileSync(pj, 'utf8'));
      const t = j?.record?.rows?.title?.val;
      if (typeof t === 'string' && t.trim()) return t.trim();
      const cwd = j?.record?.identity?.cwd;
      if (typeof cwd === 'string' && cwd) {
        const parts = cwd.replace(/[\\/]+$/, '').split(/[\\/]/);
        return parts[parts.length - 1] || cwd;
      }
    }
  } catch {}
  return '';
}

const working = [];
const done = [];
const errors = [];
const archived = [];   // 归档的会话(仅上报在关注窗口内的)——监控端据此即时丢弃
for (const g of readdirSync(sessionsRoot)) {
  const gd = join(sessionsRoot, g);
  let subs; try { subs = readdirSync(gd); } catch { continue; }
  for (const s of subs) {
    const sd = join(gd, s);
    const info = newestFile(sd);
    if (!info) continue;
    const recent = (now - info.mtime) <= RECENT_MS;
    const must = mustCheck.includes(s);
    if (!recent && !must) continue;
    if (archivedSet.has(s)) { archived.push(s); continue; }   // 已归档 → 丢掉此项(不进工作/完成/错误任何名单)
    const r = turnState(info.file);
    const title = titleOf(s) || s;
    if (r.st === 'working') working.push({ id: s, title, mtime: Math.round(info.mtime) });
    else if (r.st === 'done') done.push({ id: s, title, mtime: Math.round(info.mtime) });   // 明确完成(turn/end)才算完成
    else if (r.st === 'error') errors.push({ id: s, title, mtime: Math.round(info.mtime), message: r.msg });   // 报错中断
  }
}
console.log(JSON.stringify({ working, done, errors, archived }));
