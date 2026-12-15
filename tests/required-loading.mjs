import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import os from 'node:os';
import { execFileSync } from 'node:child_process';
const runtime = process.env.DSH_INSTALL_DIR;
if (!runtime) throw Error('Set DSH_INSTALL_DIR to a DSH installation');
const temp = fs.mkdtempSync(path.join(os.tmpdir(), 'launcher-required-'));
const root = path.join(temp,'install'), home = path.join(temp,'home');
const modules = path.join(root,'node_modules');
const web = path.join(home,'profiles/web'), manifest = path.join(web,'package.json');
const name = '@k-launcher/dsh-kz-better-loading';
const run = () => execFileSync(process.execPath,['launcher-preflight.mjs',root,'required'],{env:{...process.env,DSH_HOME:home}});
try {
  fs.mkdirSync(root); fs.symlinkSync(path.join(runtime,'node_modules'),modules,'junction');
  fs.writeFileSync(path.join(root,'dsh-install-manifest.json'),JSON.stringify({options:{installPlugins:false}}));
  run(); const pkg=JSON.parse(fs.readFileSync(manifest)); assert.match(pkg.dependencies[name],/^link:/);
  const plugin = path.join(web,'node_modules',name); assert.ok(fs.existsSync(path.join(plugin,'host.js')));
  const patch = path.join(web,'cordis.patch.yml'); fs.writeFileSync(patch,'- id: unrelated\n  disabled: true\n- id: dsh-kz-better-loading\n  disabled: true\n');
  fs.unlinkSync(plugin); pkg.extra = true; fs.writeFileSync(manifest,JSON.stringify(pkg));
  run(); assert.ok(fs.existsSync(path.join(plugin,'host.js'))); assert.match(fs.readFileSync(patch,'utf8'),/unrelated\n  disabled: true\n- id: dsh-kz-better-loading\n  disabled: false/);
  const stamp = fs.statSync(manifest).mtimeMs; run(); assert.equal(fs.statSync(manifest).mtimeMs,stamp);
  const saved=JSON.parse(fs.readFileSync(manifest)); assert.equal(saved.extra,true);assert.equal(saved.dsh.profile.bundles.filter(x=>x===name).length,1);
  console.log('PASS core-only fresh install, missing link repair, disable repair, repeat, preserved user settings');
} finally { if(fs.existsSync(modules)) fs.unlinkSync(modules); fs.rmSync(temp,{recursive:true,force:true}); }
