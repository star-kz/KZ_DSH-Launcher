// dsh-compat-patch.mjs — DSH 会话格式「旧版 plugin source」宽容补丁
//
// 背景: 某些第三方插件(agent-teams / billion-context-dsh 等)仍以 V3 信封写法
//   { kind: 'plugin', plugin: '<名>' } 构造消息 source。V4 准入校验对此直接
//   throw SessionFormatError, 导致「本轮运行失败」。
// 本补丁把 DSH 核心里的 3 处抛错改为: 自动提升为 { kind: 'plugin:<名>' } 并
//   console.warn 警告一次(每个插件名只警告一次), 不报错、不退出。
//   这样旧版插件继续可用(仅警告), 新版写法(plugin:<名>)原生通过,
//   未来 v4->v5 等新包内若出现同款校验, 特征串同样命中、同样被宽容化。
//
// 用法: node dsh-compat-patch.mjs [dshRoot]
//   dshRoot 默认为脚本所在目录(随启动器部署到 DSH 根目录后直接运行即可)。
// 幂等: 特征串被替换后不再存在, 重复运行无副作用; 更新 DSH 后重新运行一次即可。

import { readdirSync, readFileSync, writeFileSync, copyFileSync, statSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { execFileSync } from 'node:child_process';

const root = process.argv[2]
  || fileURLToPath(new URL('.', import.meta.url));
const scopeDir = join(root, 'node_modules', '@deepseek-ai');

// 版本戳快路径: dsh 版本未变时跳过全目录扫描(启动链热路径, 全扫要逐个读数百个 js 文件)
const stampPath = join(root, '.dsh-compat-stamp');
let dshVersion = null;
try {
  const pkg = JSON.parse(readFileSync(join(scopeDir, 'dsh', 'package.json'), 'utf8'));
  dshVersion = typeof pkg.version === 'string' && pkg.version ? pkg.version : null;
} catch { dshVersion = null; }   // dsh package.json 读不到 → 保守起见不做快路径, 直接全扫

if (dshVersion) {
  let stamp = null;
  try { stamp = readFileSync(stampPath, 'utf8').trim(); } catch { }
  if (stamp === dshVersion) {
    console.log('[dsh-compat-patch] 版本戳匹配 (' + dshVersion + '), 跳过扫描');
    process.exit(0);
  }
}

// 警告去重与提升逻辑(注入到每个命中点的共用代码片段, 变量名加 __ 前缀避免冲突)
// 已打补丁识别标记(注入进每个命中点；旧版补丁文件里含 __dshCompatWarned 也视为已打)
const PATCH_MARK = 'dsh-compat-patched';

const LIFT_VALUE =
  '/*' + 'dsh-compat-patched*/ ' +
  'if (value["kind"] === "plugin") { const __p = value["plugin"]; const __k = typeof __p === "string" && __p.length > 0 ? __p : "unknown"; value["kind"] = "plugin:" + __k; delete value["plugin"]; (globalThis.__dshCompatWarned ??= new Set()).has(__k) || (globalThis.__dshCompatWarned.add(__k), console.warn("[dsh-compat] deprecated v3 source {kind:\'plugin\',plugin:\'" + __k + "\'} auto-lifted to \'plugin:" + __k + "\' (compat warning only)")); }';

const LIFT_SOURCE =
  '/*' + 'dsh-compat-patched*/ ' +
  'if (isSessionFormatJsonObject(source) && source["kind"] === "plugin") { const __p = source["plugin"]; const __k = typeof __p === "string" && __p.length > 0 ? __p : "unknown"; source["kind"] = "plugin:" + __k; delete source["plugin"]; (globalThis.__dshCompatWarned ??= new Set()).has(__k) || (globalThis.__dshCompatWarned.add(__k), console.warn("[dsh-compat] deprecated v3 developer source {kind:\'plugin\',plugin:\'" + __k + "\'} auto-lifted to \'plugin:" + __k + "\' (compat warning only)")); }';

const RULES = [
  {
    name: 'R1 message source admission',
    find: 'if (!isSessionFormatJsonObject(value) || typeof value["kind"] !== "string" || value["kind"].length === 0 || value["kind"] === "plugin") throw new SessionFormatError("format v4 message requires a producer-owned source kind");',
    replace: 'if (!isSessionFormatJsonObject(value) || typeof value["kind"] !== "string" || value["kind"].length === 0) throw new SessionFormatError("format v4 message requires a producer-owned source kind"); ' + LIFT_VALUE,
  },
  {
    name: 'R2 developer message admission',
    find: 'if (typeof message["id"] !== "string" || message["id"].length === 0 || !Array.isArray(message["content"]) || !isSessionFormatJsonObject(source) || typeof source["kind"] !== "string" || source["kind"].length === 0 || source["kind"] === "plugin") throw new SessionFormatError("format v4 developer message requires id, role, content, and a producer-owned source");',
    replace: LIFT_SOURCE + ' if (typeof message["id"] !== "string" || message["id"].length === 0 || !Array.isArray(message["content"]) || !isSessionFormatJsonObject(source) || typeof source["kind"] !== "string" || source["kind"].length === 0) throw new SessionFormatError("format v4 developer message requires id, role, content, and a producer-owned source");',
  },
  {
    name: 'R3 v3->v4 migration rewritePluginSource',
    find: 'if (typeof plugin !== "string") throw new SessionFormatError(`plugin source at seq ${seq} is not canonical: plugin requires a string`);',
    replace: '/*' + 'dsh-compat-patched*/ ' +
      'if (typeof plugin !== "string" || plugin.length === 0) { console.warn("[dsh-compat] malformed v3 plugin source at seq " + seq + " lifted to \'plugin:unknown\' (compat warning only)"); const __lifted = Object.fromEntries(Object.entries(source).filter(([key]) => key !== "plugin")); __lifted["kind"] = "plugin:unknown"; return __lifted; }',
  },
];

function* walk(dir) {
  let entries;
  try { entries = readdirSync(dir, { withFileTypes: true }); } catch { return; }
  for (const e of entries) {
    const full = join(dir, e.name);
    if (e.isDirectory()) {
      yield* walk(full);
    } else if (/\.(js|cjs|mjs)$/.test(e.name)) {
      yield full;
    }
  }
}

let scanned = 0;
let alreadyCount = 0;
const suspectFiles = [];   // 含校验代码但特征串未命中: 新版 DSH 可能改了实现
const patchedFiles = [];
const ruleHits = new Map(RULES.map(r => [r.name, 0]));
const NEEDLES = ['producer-owned source kind', 'is not canonical'];

if (!statSync(scopeDir, { throwIfNoEntry: false })?.isDirectory()) {
  console.error('[dsh-compat-patch] 未找到 ' + scopeDir);
  process.exit(1);
}

for (const file of walk(scopeDir)) {
  let size;
  try { size = statSync(file).size; } catch { continue; }
  if (size > 50 * 1024 * 1024) continue;
  let text;
  try { text = readFileSync(file, 'utf8'); } catch { continue; }
  scanned++;

  let changed = text;
  const hits = [];
  for (const rule of RULES) {
    let count = 0;
    while (changed.includes(rule.find)) {
      changed = changed.replace(rule.find, rule.replace);
      count++;
    }
    if (count > 0) { hits.push(rule.name + ' x' + count); ruleHits.set(rule.name, ruleHits.get(rule.name) + count); }
  }
  if (changed === text) {
    // 无需修改的文件里: 含校验代码且带补丁标记 => 已打过; 含校验代码但无标记 => 特征串失配(警告)
    if (NEEDLES.some(n => text.includes(n))) {
      if (text.includes(PATCH_MARK) || text.includes('__dshCompatWarned')) alreadyCount++;
      else suspectFiles.push(file);
    }
    continue;
  }

  // 先备份, 写入后做语法校验, 失败则回滚。
  // 备份每次修补前刷新：保证回滚恢复到「本次修补前」的状态——
  // 若只在 .bak 不存在时备份，DSH 升级后重打补丁一旦失败会把升级前的旧版文件回写回来（版本错配）。
  const bak = file + '.dsh-compat.bak';
  try {
    copyFileSync(file, bak);
    writeFileSync(file, changed, 'utf8');
    execFileSync(process.execPath, ['--check', file], { stdio: 'pipe' });
    patchedFiles.push({ file, hits });
  } catch (e) {
    try { copyFileSync(bak, file); } catch { }
    console.error('[dsh-compat-patch] !! 修补失败已回滚: ' + file + ' :: ' + String(e.message || e).slice(0, 200));
    process.exitCode = 1;
  }
}

console.log('[dsh-compat-patch] 根目录: ' + root);
console.log('[dsh-compat-patch] 扫描 js/cjs/mjs 文件 ' + scanned + ' 个, 本次修补 ' + patchedFiles.length + ' 个');
for (const { file, hits } of patchedFiles)
  console.log('  [已修补] ' + file.slice(root.length) + '  (' + hits.join(', ') + ')');
for (const [name, n] of ruleHits)
  console.log('  规则 ' + name + ': 累计 ' + n + ' 处');
if (alreadyCount > 0)
  console.log('[dsh-compat-patch] 已打过补丁(跳过): ' + alreadyCount + ' 个文件。');
if (suspectFiles.length > 0) {
  console.log('[dsh-compat-patch] !! 警告: 以下文件含 V4 source 校验代码但补丁特征串未命中——');
  console.log('  新版 DSH 可能改动了实现, 补丁未生效, 请人工确认或更新补丁规则:');
  for (const f of suspectFiles) console.log('    ' + f.slice(root.length));
}
if (patchedFiles.length === 0 && suspectFiles.length === 0)
  console.log('[dsh-compat-patch] 无待修补目标(全部已打补丁或新版无此校验)。');

// 扫描结束后写入版本戳: 下次同版本启动走快路径。有修补失败(已回滚)时不写, 下次必须重扫。
if (dshVersion && process.exitCode !== 1) {
  try { writeFileSync(stampPath, dshVersion + '\n', 'utf8'); } catch { }
}
