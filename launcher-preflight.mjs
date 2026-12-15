// Runs against the selected installation, never against dependencies of the launcher project.
import fs from 'node:fs';
import path from 'node:path';
import os from 'node:os';
import { randomUUID } from 'node:crypto';
import { createRequire } from 'node:module';
import { pathToFileURL } from 'node:url';

const root = path.resolve(process.argv[2]);
const requireRuntime = createRequire(path.join(root, 'package.json'));
const profile = path.join(process.env.DSH_HOME || path.join(os.homedir(), '.dsh'), 'profiles', 'web');
const manifest = requireRuntime('@deepseek-ai/dsh/package.json');
const mode = process.argv[3];

function replaceFile(file, before, after, backup) {
  if (before === after) return;
  const temporary = `${file}.${randomUUID()}.tmp`;
  try {
    if (!fs.existsSync(backup)) fs.copyFileSync(file, backup, fs.constants.COPYFILE_EXCL);
    fs.writeFileSync(temporary, after, { flag: 'wx', mode: fs.statSync(file).mode });
    if (fs.readFileSync(file, 'utf8') !== before) throw new Error(`文件已变化，请重试: ${file}`);
    fs.renameSync(temporary, file);
  } finally { fs.rmSync(temporary, { force: true }); }
}

async function migrateAgentConfig() {
  if (!requireRuntime('semver').gte(manifest.version, '0.3.0-rc.1')) return;
  const { AgentLoop } = await import(pathToFileURL(requireRuntime.resolve('@deepseek-ai/dsh-agent-loop')));
  const schema = AgentLoop.Config['~standard'];
  if (!(await schema.validate({ agents: [] })).issues) return;
  const yaml = requireRuntime('yaml');
  for (const filename of ['cordis.yml', 'cordis.patch.yml']) {
    const file = path.join(profile, filename);
    if (!fs.existsSync(file)) continue;
    const before = fs.readFileSync(file, 'utf8');
    if (!before.includes('agents')) continue;
    const doc = yaml.parseDocument(before);
    if (doc.errors.length) throw new Error(`无法解析 ${file}，请检查 YAML`);
    let after = before;
    const spans = [];
    yaml.visit(doc, { Map(_, row) {
      const name = row.get('name');
      if (name !== '@deepseek-ai/dsh-agent-loop' && !(name == null && row.get('id') === 'agent-loop')) return;
      const config = row.get('config', true);
      if (!yaml.isMap(config) || !config.has('agents')) return;
      const pair = config.items.find(p => p.key?.value === 'agents');
      if (!yaml.isSeq(pair.value) || pair.value.items.length) throw new Error(`${file}: 请先按 DSH declarative-agent-config 指南迁移非空 agents 声明；已保留原配置。`);
      const start = before.lastIndexOf('\n', pair.key.range[0] - 1) + 1;
      const end = pair.value.range[2];
      if (!config.flow && /^ *$/.test(before.slice(start, pair.key.range[0])) && config.items.length > 1) spans.push([start, end]);
      else spans.push(null);
      config.delete('agents');
    }});
    if (!spans.length) continue;
    if (spans.includes(null)) after = doc.toString();
    else for (const [start, end] of spans.sort((a,b) => b[0]-a[0])) after = after.slice(0,start) + after.slice(end);
    if (JSON.stringify(yaml.parse(after)) !== JSON.stringify(doc.toJS())) throw new Error(`迁移校验失败: ${file}`);
    replaceFile(file,before,after,file+'.before-agent-loop-migration');
    console.log(`已迁移 ${filename} 的空 agent-loop.agents 声明`);
  }
}

// Keep the profile mirror off junction targets: DSH itself links many packages back to root.
function syncMirror() {
  const source = path.join(root, 'node_modules/@deepseek-ai');
  const dest = path.join(path.dirname(profile), 'node_modules/@deepseek-ai');
  fs.mkdirSync(dest, { recursive: true });
  let linked = 0, copied = 0;
  for (const item of fs.readdirSync(source, {withFileTypes:true})) {
    const from = path.join(source,item.name), to = path.join(dest,item.name);
    if (!fs.statSync(from).isDirectory()) continue;
    if (fs.existsSync(to) && fs.realpathSync.native(from) === fs.realpathSync.native(to)) { linked++; continue; }
    if (fs.lstatSync(to,{throwIfNoEntry:false})?.isSymbolicLink()) throw new Error(`Profile mirror points to a different installation: ${to}`);
    // Replace only this package. Never recursively clean the profile scope or write through nested links.
    const stage = path.join(dest, `.launcher-${randomUUID()}`), previous = stage+'-previous';
    try {
      fs.cpSync(from,stage,{recursive:true,dereference:true});
      const existed = fs.existsSync(to);
      if (existed) fs.renameSync(to,previous);
      try { fs.renameSync(stage,to); } catch(e) { if(existed) fs.renameSync(previous,to); throw e; }
      if (existed) fs.rmSync(previous,{recursive:true,force:true});
      copied++;
    } finally { fs.rmSync(stage,{recursive:true,force:true}); }
  }
  console.log(`Profile mirror: ${linked} shared packages, ${copied} physical copies`);
}

// The inspector normally wraps a writable data property. billion-context instead owns a
// configurable accessor. Preserve its setter and read the downstream chain for each request.
function adaptInspector() {
  if (!['0.2.2-rc.5','0.3.0-rc.1'].includes(manifest.version)) return;
  const file = requireRuntime.resolve('@deepseek-ai/dsh-experimental-inspector');
  const before = fs.readFileSync(file,'utf8');
  const guard = 'if (descriptor !== void 0 && !("value" in descriptor)) throw';
  if (!before.includes(guard)) return;
  const changes = [
    [guard, 'const accessor = descriptor && !("value" in descriptor);\n\tif (accessor && (!descriptor.configurable || !descriptor.get)) throw'],
    ['const observedFetch = async (input, init) => {','const makeObserved = downstream => async (input, init) => {\n\t\tif (controller.signal.aborted) return Reflect.apply(downstream, globalThis, [input, init]);'],
    ['Reflect.apply(original, globalThis, [request])','Reflect.apply(downstream, globalThis, [request])'],
    ['Object.defineProperty(observedFetch, "name", {','const observedFetch = makeObserved(original);\n\tObject.defineProperty(observedFetch, "name", {'],
    ['Object.defineProperty(globalThis, "fetch", descriptor === void 0 ? {','const wrappers = new WeakMap([[original, observedFetch]]); const readObserved = () => { const current = descriptor.get.call(globalThis); if (typeof current !== "function") return current; if (!wrappers.has(current)) wrappers.set(current, makeObserved(current)); return wrappers.get(current); };\n\tObject.defineProperty(globalThis, "fetch", accessor ? { ...descriptor, get: readObserved } : descriptor === void 0 ? {'],
    ['if (current !== void 0 && "value" in current && current.value === observedFetch)', 'if (current && accessor && current.get === readObserved) Object.defineProperty(globalThis, "fetch", descriptor);\n\t\t\telse if (current !== void 0 && "value" in current && current.value === observedFetch)']
  ];
  let after=before;
  for(const [match,replacement] of changes) {
    if(after.split(match).length!==2) throw new Error(`Unexpected inspector build at ${file}`);
    after=after.replace(match,replacement);
  }
  replaceFile(file,before,after,file+'.dsh-compat.bak');
  console.log('Applied inspector fetch accessor compatibility');
}

function adaptVisionControl() {
  if (manifest.version !== '0.3.0-rc.1') return;
  const file = path.join(profile,'node_modules/@k-launcher/dsh-vision-control/internal/instance-registry.mjs');
  if(!fs.existsSync(file)) return;
  const before=fs.readFileSync(file,'utf8');
  const match='(ctx.root ?? ctx)';
  if(!before.includes(match)) return;
  replaceFile(file,before,before.replace(match,"(ctx[Symbol.for('cordis.root')] ?? ('root' in ctx ? ctx.root : ctx))"),file+'.dsh-compat.bak');
}

function verifyEngine(range = manifest.engines?.node) {
  if (range && !requireRuntime('semver').satisfies(process.versions.node, range)) throw new Error(`DSH 需要 Node ${range}；当前 ${process.version} (${process.execPath})。`);
}

try {
  if (mode === 'engine') verifyEngine(process.argv[4]);
  else if (mode === 'profile') await migrateAgentConfig();
  else if (mode === 'prepare') { verifyEngine(); await migrateAgentConfig(); adaptInspector(); adaptVisionControl(); }
  else if (mode === 'mirror') syncMirror();
  else if (mode === 'alignment') {
    const pkg = path.join(profile, 'package.json');
    const deps = fs.existsSync(pkg) ? JSON.parse(fs.readFileSync(pkg,'utf8').replace(/^\uFEFF/, '')).dependencies ?? {} : {};
    const semver = requireRuntime('semver');
    for (const name of ['@deepseek-ai/dsh-subagent-codex', '@deepseek-ai/dsh-subagent-claude-code']) {
      if (semver.valid(deps[name]) && deps[name] !== manifest.version) console.log(`${name}@${manifest.version}`);
    }
    if (manifest.version === '0.3.0-rc.1' && deps['dsh-better-sidebar'] === '0.33.0') console.log('dsh-better-sidebar@0.35.1');
    if (manifest.version === '0.2.2-rc.5' && deps['dsh-better-sidebar'] === '0.35.1') console.log('dsh-better-sidebar@0.33.0');
  }
  else throw new Error('Expected engine or profile');
} catch (e) { console.error('[launcher-preflight]',e.message); process.exitCode=1; }
