// Runs against the selected installation, never against dependencies of the launcher project.
import fs from 'node:fs';
import path from 'node:path';
import os from 'node:os';
import { randomUUID, createHash } from 'node:crypto';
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

const loadingFiles = {"package.json":"{\n  \"name\": \"@k-launcher/dsh-kz-better-loading\",\n  \"version\": \"1.1.0\",\n  \"private\": true,\n  \"type\": \"module\",\n  \"description\": \"Speeds up repeated DSH plugin inventory reads by reusing package display metadata.\",\n  \"engines\": { \"dsh\": \"0.3.0-rc.2\" },\n  \"exports\": {\n    \".\": \"./host.js\",\n    \"./package.json\": \"./package.json\",\n    \"./locale/*.json\": \"./locale/*.json\",\n    \"./icon\": \"./icon.svg\"\n  },\n  \"files\": [\"index.js\", \"host.js\", \"inventory-cache.mjs\", \"cordis.patch.yml\", \"locale\", \"icon.svg\"],\n  \"scripts\": { \"test\": \"node --test\" },\n  \"icon\": \"./icon.svg\",\n  \"dsh\": { \"bundle\": { \"patch\": \"./cordis.patch.yml\" } }\n}\n","index.js":"// Keep the initial entry point resolvable by Host processes that loaded 1.0.0.\nexport { name, inject, apply } from './host.js'\n","host.js":"import { installMetadataCache } from './inventory-cache.mjs'\n\nexport const name = 'dsh-kz-better-loading'\nexport const inject = ['pluginPackages']\n\nexport function apply(ctx) {\n  // Cordis returns a different traceable proxy at each use site. Only decorate\n  // this service instance, retaining each caller's original method receiver.\n  const proxy = ctx.get('pluginPackages')\n  const service = proxy[Symbol.for('cordis.original')] ?? proxy\n  let cache\n  ctx.effect(() => {\n    cache = installMetadataCache(service)\n    return cache\n  }, 'cache plugin display metadata')\n  ctx.on('plugin-manager/changed', () => cache.invalidate())\n  ctx.inject(['loader'], (scope) => {\n    scope.effect(() => warmLoader(scope.loader, proxy), 'warm configured plugin metadata')\n  })\n}\n\n// The Loader tree is the source used by pluginInventory.list. Warm only its\n// configured rows. No synchronous boot scan and no agent/preset construction.\nexport function warmLoader(loader, packages, delayMs = 4000, stepMs = 40) {\n  let rows\n  const timer = (fn, ms) => setTimeout(fn, ms).unref()\n  let handle = timer(next, delayMs)\n  function next() {\n    rows ??= loader.entries()[Symbol.iterator]()\n    const { value: row, done } = rows.next()\n    if (done) return\n    if (!row.options.group && row.parent.tree.ctx.baseUrl !== undefined) {\n      try { packages.metaOf(row.options.name, row.parent.tree.ctx.baseUrl) } catch { /* retry on demand */ }\n    }\n    handle = timer(next, stepMs)\n  }\n  return () => { clearTimeout(handle); rows = undefined }\n}\n","inventory-cache.mjs":"// rc.2's PluginLocalizedMeta consists of plain translation maps and an icon data URL.\n// Strings are immutable, so a hit can share even a large icon without copying its bytes.\nfunction copyMetadata(value) {\n  const copy = { ...value }\n  for (const field of ['title', 'description']) {\n    if (typeof copy[field] === 'object') copy[field] = { ...copy[field] }\n  }\n  return copy\n}\n\nexport function installMetadataCache(service, {\n  ttlMs = 30 * 60_000, refreshMs = 5 * 60_000, stepMs = 40,\n  maxEntries = 2048, maxBytes = 32 * 1024 * 1024,\n  now = () => performance.now(),\n} = {}) {\n  const descriptor = Object.getOwnPropertyDescriptor(service, 'metaOf')\n  const original = service.metaOf\n  const entries = new Map()\n  const pending = new Map()\n  let timer\n  let generation = service.resolution\n  let bytes = 0\n  let active = true\n\n  function remove(key) {\n    bytes -= entries.get(key).bytes\n    entries.delete(key)\n    pending.delete(key)\n  }\n\n  function invalidate() {\n    clearTimeout(timer)\n    timer = undefined\n    entries.clear()\n    pending.clear()\n    bytes = 0\n    generation = service.resolution\n  }\n\n  function scheduleRefresh() {\n    if (timer || !pending.size) return\n    timer = setTimeout(() => {\n      timer = undefined\n      if (generation !== service.resolution) return invalidate()\n      if (!pending.size) return\n      const [key, args] = pending.entries().next().value\n      remove(key)\n      // A failed background read stays evicted. A foreground caller gets a fresh attempt.\n      try { metaOf.call(service, ...args) } catch { /* retry on demand */ }\n      scheduleRefresh()\n    }, stepMs)\n    timer.unref()\n  }\n\n  function metaOf(specifier, parentURL) {\n    if (!active || typeof specifier !== 'string' || typeof parentURL !== 'string') {\n      return original.apply(this, arguments)\n    }\n    if (generation !== service.resolution) invalidate()\n    const key = JSON.stringify([specifier, parentURL])\n    const hit = entries.get(key)\n    if (hit && now() < hit.expires) {\n      if (now() >= hit.refresh && !pending.has(key)) {\n        pending.set(key, [specifier, parentURL])\n        scheduleRefresh()\n      }\n      return copyMetadata(hit.value)\n    }\n    if (hit) remove(key)\n\n    const value = original.apply(this, arguments)\n    if (!value || Object.keys(value).some(k => !['title', 'description', 'icon'].includes(k))) return value\n    const size = 2 * (key.length + JSON.stringify(value).length)\n    if (size > maxBytes || maxEntries < 1) return value\n    while (entries.size >= maxEntries || bytes + size > maxBytes) remove(entries.keys().next().value)\n    const created = now()\n    entries.set(key, { value: copyMetadata(value), bytes: size, expires: created + ttlMs, refresh: created + refreshMs })\n    bytes += size\n    return value\n  }\n\n  Object.defineProperty(service, 'metaOf', { configurable: true, writable: true, enumerable: descriptor?.enumerable ?? false, value: metaOf })\n  function dispose() {\n    active = false\n    invalidate()\n    generation = undefined\n    if (Object.getOwnPropertyDescriptor(service, 'metaOf')?.value !== metaOf) return\n    if (descriptor) Object.defineProperty(service, 'metaOf', descriptor)\n    else delete service.metaOf\n  }\n  return Object.assign(dispose, { invalidate })\n}\n","cordis.patch.yml":"- insert:\n    - id: dsh-kz-better-loading\n      name: '@k-launcher/dsh-kz-better-loading'\n      config: {}\n","locale/en.json":"{\n  \"meta\": {\n    \"title\": \"DSH-KZ-better-loading\",\n    \"description\": \"Loads configured plugin metadata gradually after startup and reuses it across inventory reads. Status stays live. Package manager changes clear the cache. Manual edits refresh in the background on access after 5 minutes, with a 30-minute limit.\"\n  }\n}\n","locale/zh.json":"{\n  \"meta\": {\n    \"title\": \"DSH-KZ-better-loading\",\n    \"description\": \"启动后分批预读已配置插件的名称、说明和图标，加快重复打开插件清单。运行状态实时读取，包管理器变更会清空缓存。手工修改资源后，缓存满 5 分钟再访问会在后台刷新，最长复用 30 分钟。\"\n  }\n}\n","icon.svg":"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"36\" height=\"36\" viewBox=\"0 0 36 36\" fill=\"none\">\n  <g stroke=\"#5782d3\" stroke-width=\"2.5\" stroke-linecap=\"round\" stroke-linejoin=\"round\">\n    <path d=\"m6 13 12-6 12 6-12 6zM6 19l12 6 4-2M6 25l12 6\"/>\n  </g>\n  <path d=\"m29 17-8 10h5l-2 7 9-12h-6z\" fill=\"#18aa93\"/>\n</svg>\n"}; // generated by embed-loading-plugin.mjs

async function ensureLoadingDependency() {
  const name = '@k-launcher/dsh-kz-better-loading';
  const { withFileLock, writeFileAtomic } = requireRuntime('@deepseek-ai/dsh-atomic-write');
  const file = path.join(profile, 'package.json');
  fs.mkdirSync(profile, { recursive: true });
  await withFileLock(file, async () => {
    const digest = createHash('sha256').update(JSON.stringify(loadingFiles)).digest('hex').slice(0, 16);
    const source = path.join(root, 'launcher-dependencies', digest, 'dsh-kz-better-loading');
    const dest = path.join(profile, 'node_modules', name);
    const pkg = fs.existsSync(file) ? JSON.parse(fs.readFileSync(file, 'utf8').replace(/^\uFEFF/, '')) : { name: 'dsh-profile-web', private: true };
    const before = JSON.stringify(pkg);
    pkg.dependencies ??= {};
    pkg.dsh ??= {}; pkg.dsh.profile ??= { patchReload: 'live' };
    const bundles = pkg.dsh.profile.bundles ??= ['@deepseek-ai/dsh-base', '@deepseek-ai/dsh-web-app'];
    if (!Array.isArray(bundles)) throw Error('Invalid web profile bundles');
    if (!bundles.includes(name)) bundles.push(name);
    pkg.dependencies[name] = 'link:' + source.replaceAll('\\', '/');
    for (const [rel, text] of Object.entries(loadingFiles)) {
      const target = path.join(source, rel);
      fs.mkdirSync(path.dirname(target), { recursive: true });
      if (!fs.existsSync(target) || fs.readFileSync(target, 'utf8') !== text) await writeFileAtomic(target, text, {mode:0o644});
    }
    fs.mkdirSync(path.dirname(dest), {recursive:true});
    const existing = fs.lstatSync(dest, {throwIfNoEntry:false});
    if (!existing || !existing.isSymbolicLink() || path.resolve(path.dirname(dest),fs.readlinkSync(dest)) !== source) {
      const tmp = dest + '.' + randomUUID();
      const backup = tmp + '.previous';
      fs.symlinkSync(source,tmp,'junction');
      try {
        if (existing) fs.renameSync(dest,backup);
        try { fs.renameSync(tmp,dest); } catch(error) { if(existing) fs.renameSync(backup,dest); throw error; }
        if (existing?.isSymbolicLink()) fs.unlinkSync(backup);
        else if (existing) console.log('Previous plugin directory preserved at ' + backup);
      } finally { if(fs.lstatSync(tmp,{throwIfNoEntry:false})) fs.unlinkSync(tmp); }
    }
    if (JSON.stringify(pkg) !== before) await writeFileAtomic(file, JSON.stringify(pkg,null,2)+'\n', {mode:0o600});
    const patch = path.join(profile,'cordis.patch.yml');
    if (fs.existsSync(patch)) {
      const yaml = requireRuntime('yaml');
      const doc = yaml.parseDocument(fs.readFileSync(patch,'utf8'));
      if(doc.errors.length) throw Error('Invalid profile patch: '+doc.errors[0].message);
      let changed = false;
      if (yaml.isSeq(doc.contents)) for (const row of doc.contents.items) {
        if (yaml.isMap(row) && row.get('id') === 'dsh-kz-better-loading' && row.get('disabled') === true) {
          row.set('disabled',false); changed = true;
        }
      }
      if(changed) await writeFileAtomic(patch, String(doc), {mode:0o600});
    }
  }, {waitMs:30000});
}

function verifyEngine(range = manifest.engines?.node) {
  if (range && !requireRuntime('semver').satisfies(process.versions.node, range)) throw new Error(`DSH 需要 Node ${range}；当前 ${process.version} (${process.execPath})。`);
}

try {
  if (mode === 'engine') verifyEngine(process.argv[4]);
  else if (mode === 'required') await ensureLoadingDependency();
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
