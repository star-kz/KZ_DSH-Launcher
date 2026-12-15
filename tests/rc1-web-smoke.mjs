import { spawn, spawnSync } from 'node:child_process';
import { mkdtempSync, mkdirSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import assert from 'node:assert/strict';

const root = resolve(process.argv[2]);
const cli = join(root, 'node_modules/@deepseek-ai/dsh/lib/bin.js');
const home = mkdtempSync(join(tmpdir(), 'dsh-launcher-boot-'));
const env = Object.fromEntries(Object.entries(process.env).filter(([k]) => !k.startsWith('DSH_')));
env.DSH_HOME = home;
const profile = join(home, 'profiles/web');
mkdirSync(profile, { recursive: true });
writeFileSync(join(profile, 'cordis.patch.yml'), '- id: agent-loop\n  config:\n    agents: []\n    maxParallelToolCalls: 60\n');
const prepare = spawnSync(process.execPath, [resolve('launcher-preflight.mjs'), root, 'prepare'], {env, encoding:'utf8'});
assert.equal(prepare.status, 0, prepare.stderr);
const child = spawn(process.execPath, [cli, 'web', '--host', '127.0.0.1', '--port', '0', '--no-open'], {env,cwd:root,stdio:['ignore','pipe','pipe']});
let output = '';
let timeout;
try {
  const url = await new Promise((ok, fail) => {
    timeout = setTimeout(() => fail(new Error('Timed out waiting for RC1 Web readiness')), 60000);
    const collect = data => {
      output += data;
      const match = output.match(/dsh web: (http:\/\/127\.0\.0\.1:\d+[^\s]*)/);
      if (match) ok(match[1]);
    };
    child.stdout.on('data', collect);
    child.stderr.on('data', collect);
    child.once('error', fail);
    child.once('exit', code => fail(new Error(`Web exited ${code}: ${output.replace(/token=[^\s]+/g,'token=[redacted]').slice(-1800)}`)));
  });
  const login = await fetch(url, {redirect:'manual'});
  const cookie = login.headers.getSetCookie().map(line => line.split(';')[0]).join('; ');
  const response = login.status >= 300 && login.status < 400
    ? await fetch(new URL(login.headers.get('location'),url), {headers:{cookie}}) : login;
  assert.equal(response.status,200);
  assert.match(await response.text(), /<html/i);
  assert.doesNotMatch(output,/required plugin did not activate/);
  console.log('PASS RC1 Web ready, HTTP 200 HTML, using isolated DSH_HOME and OS-assigned port');
} finally { clearTimeout(timeout); child.kill(); }
