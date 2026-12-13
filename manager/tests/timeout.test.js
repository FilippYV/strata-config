/* Forward timeout test: a model request must fail with 504/gateway_timeout when
 * the engine does not answer within `forward_timeout_s`; the manager must not
 * silently use the old fixed 300 s timeout.
 *
 * Run: node --test manager/tests/timeout.test.js
 */
'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const net = require('node:net');
const { spawn } = require('node:child_process');

const ROOT = path.resolve(__dirname, '..');
const MANAGER_EXE = process.env.STRATA_MANAGER_EXE || path.join(ROOT, 'manager.exe');
const delay = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

function freePort() {
  return new Promise((resolve, reject) => {
    const srv = net.createServer();
    srv.on('error', reject);
    srv.listen(0, '127.0.0.1', () => {
      const port = srv.address().port;
      srv.close(() => resolve(port));
    });
  });
}

async function fetchJson(url, init) {
  const res = await fetch(url, init);
  if (!res.ok) throw new Error(url + ' -> HTTP ' + res.status);
  return res.json();
}

async function waitState(base, predicate, timeoutMs, label) {
  const end = Date.now() + timeoutMs;
  let last = null;
  while (Date.now() < end) {
    try {
      last = await fetchJson(base + '/manager/state');
      if (predicate(last)) return last;
    } catch (e) { /* the manager is still binding its port */ }
    await delay(100);
  }
  throw new Error('timeout waiting for ' + label + '; last state: ' + JSON.stringify(last));
}

function killTree(pid) {
  return new Promise((resolve) => {
    if (!pid) { resolve(); return; }
    const p = spawn('taskkill', ['/PID', String(pid), '/T', '/F'], { stdio: 'ignore', windowsHide: true });
    p.on('exit', resolve);
    p.on('error', resolve);
  });
}

test('forwarded request returns 504 when the engine exceeds forward_timeout_s', { timeout: 90000 }, async () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'strata-manager-timeout-'));
  let mgr = null;
  try {
    fs.copyFileSync(MANAGER_EXE, path.join(dir, 'manager.exe'));
    fs.copyFileSync(path.join(__dirname, 'fake_strata.py'), path.join(dir, 'fake_strata.py'));
    fs.copyFileSync(path.join(__dirname, 'fake_engine.py'), path.join(dir, 'fake_engine.py'));
    fs.writeFileSync(path.join(dir, 'fake_strata.cmd'),
      '@echo off\r\npython "%~dp0fake_strata.py" %*\r\n', 'utf8');

    const publicPort = await freePort();
    const enginePort = await freePort();
    const router = {
      public_port: publicPort,
      engine_port: enginePort,
      engine_access: 'local',
      strata_cmd: path.join(dir, 'fake_strata.cmd'),
      api_key_file: '',
      work_dir: dir,
      swap_timeout_s: 30,
      forward_timeout_s: 1,
      status_poll_ms: 500,
      metrics_poll_ms: 500,
      gpu_poll_ms: 5000,
      idle_enabled: false,
      warmup_on_load: false,
      groups_file: path.join(dir, 'groups.json'),
      log: path.join(dir, 'swaps.log'),
      models: [{
        id: 'fake', preset: 'fake', canonical: 'fake-model', name: 'fake',
        context: 1024, image: false, launch: ['--preset', 'fake']
      }]
    };
    fs.writeFileSync(path.join(dir, 'router.json'), JSON.stringify(router), 'utf8');
    fs.writeFileSync(path.join(dir, 'groups.json'),
      JSON.stringify({ groups: [{ name: 'All', default: 'fake', items: ['fake'] }] }), 'utf8');

    mgr = spawn(path.join(dir, 'manager.exe'),
      ['--no-ui', '--instance', 'timeout-' + path.basename(dir),
       '--port', String(publicPort), '--engine-port', String(enginePort)],
      {
        cwd: dir,
        stdio: 'ignore',
        windowsHide: true,
        env: Object.assign({}, process.env, { FAKE_ENGINE_DELAY_MS: '3000' })
      });

    const base = 'http://127.0.0.1:' + publicPort;
    await waitState(base, (s) => s.ok === true, 15000, 'manager start');

    const body = JSON.stringify({
      model: 'fake',
      messages: [{ role: 'user', content: 'slow' }],
      max_tokens: 1,
      stream: false
    });
    const res = await fetch(base + '/v1/chat/completions', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body,
      signal: AbortSignal.timeout(15000)
    });
    const json = await res.json();
    assert.equal(res.status, 504, 'expected 504, got ' + res.status + ' ' + JSON.stringify(json));
    assert.equal(json.error && json.error.code, 'gateway_timeout');
    assert.match(json.error.message, /1 s/);
  } finally {
    await killTree(mgr && mgr.pid);
    try {
      const pidFile = path.join(dir, 'fake_engine.pid');
      if (fs.existsSync(pidFile)) await killTree(fs.readFileSync(pidFile, 'utf8').trim());
    } catch (e) { /* already gone */ }
    try { fs.rmSync(dir, { recursive: true, force: true }); } catch (e) { /* best effort */ }
  }
});
