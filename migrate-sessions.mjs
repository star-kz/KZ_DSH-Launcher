// migrate-sessions.mjs — 离线把全部历史会话迁移到当前格式（由 DSH 官方持久化层驱动，不解析/不输出任何对话内容）
// 用法: node migrate-sessions.mjs [sessionsRoot]   （默认 %DSH_HOME%\\sessions 或 ~/.dsh/sessions）
import { Context } from "@deepseek-ai/cordis";
import * as persistence from "@deepseek-ai/dsh-session-persistence-jsonl";
import os from "node:os";
import path from "node:path";

const root = process.argv[2]
  || (process.env.DSH_HOME ? path.join(process.env.DSH_HOME, "sessions") : path.join(os.homedir(), ".dsh", "sessions"));

let ctx;
try {
  ctx = new Context();
  ctx.plugin(persistence.default ?? persistence, { root });
  // 插件启动是异步的——轮询等服务就绪，而不是固定等 800ms
  // （慢机器 800ms 不够 → ctx.sessionPersistence 为 undefined 直接 TypeError；快机器白等）
  const deadline = Date.now() + 15000;
  while (!ctx.sessionPersistence) {
    if (Date.now() > deadline) {
      console.error("[初始化失败] sessionPersistence 服务 15s 未就绪");
      process.exit(2);
    }
    await new Promise(r => setTimeout(r, 100));
  }
} catch (e) {
  console.error("[初始化失败] " + ((e && e.message) || e));
  process.exit(2);
}

let list;
try {
  list = await ctx.sessionPersistence.list();
} catch (e) {
  console.error("[列举失败] " + ((e && e.message) || e));
  process.exit(2);
}
console.log("发现会话 " + list.length + " 个，开始检查/迁移（打开即触发官方迁移流水线）...");
let done = 0, locked = 0, fail = 0;
for (const s of list) {
  const id = s.header && s.header.id;
  if (!id) { fail++; console.log("[失败] 未知会话（无 id）"); continue; }
  try {
    const h = await ctx.sessionPersistence.open(id, "write");
    try { await h.close?.(); } catch {}
    done++;
  } catch (e) {
    const msg = String((e && e.message) || e);
    if (/lease|lock|EBUSY|EPERM|in use|owned/i.test(msg)) { locked++; console.log("[跳过-占用] " + id); }
    else { fail++; console.log("[失败] " + id + ": " + msg.slice(0, 260)); }
  }
}
console.log("==== 迁移检查完成: 共 " + list.length + "，成功/已是最新 " + done + "，占用跳过 " + locked + "，失败 " + fail + " ====");
process.exit(fail === 0 ? 0 : 1);
