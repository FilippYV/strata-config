/* End-to-end state test: starts a copy of manager.exe against a fake `strata`
 * CLI and a stub engine. No GPU, no real model.
 *
 * It reproduces the startup failure behind "Свап не идёт · switch did not finish":
 * the fake status CLI always reports "nothing running", exactly like the real CLI
 * lagging behind a launch, while the request must keep loading.
 *
 * Run: node --test manager/tests/integration.test.js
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

test('manager loads and unloads a fake model without the status tick aborting it', { timeout: 90000 }, async () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'strata-manager-it-'));
  let mgr = null;
  try {
    fs.copyFileSync(MANAGER_EXE, path.join(dir, 'manager.exe'));
    fs.copyFileSync(path.join(__dirname, 'fake_strata.py'), path.join(dir, 'fake_strata.py'));
    fs.copyFileSync(path.join(__dirname, 'fake_engine.py'), path.join(dir, 'fake_engine.py'));
    fs.copyFileSync(path.join(ROOT, 'harness.html'), path.join(dir, 'harness.html'));
    fs.copyFileSync(path.join(ROOT, 'harness-view.js'), path.join(dir, 'harness-view.js'));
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
      status_poll_ms: 500,
      metrics_poll_ms: 500,
      gpu_poll_ms: 5000,
      idle_enabled: false,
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
      ['--no-ui', '--instance', 'it-' + path.basename(dir),
       '--port', String(publicPort), '--engine-port', String(enginePort)],
      {
        cwd: dir,
        stdio: 'ignore',
        windowsHide: true,
        env: Object.assign({}, process.env, { FAKE_STRATA_CALLS: path.join(dir, 'calls.jsonl') })
      });

    const base = 'http://127.0.0.1:' + publicPort;
    const idle = await waitState(base, (s) => s.ok === true, 15000, 'manager start');
    assert.equal(idle.phase, '');
    assert.equal(idle.swap_running, false);

    // /harness shell and script load without a key; the data endpoint returns the
    // live group with the model and needs no key on loopback
    const harnessPage = await fetch(base + '/harness');
    assert.equal(harnessPage.status, 200);
    assert.match(await harnessPage.text(), /HarnessView\.buildProviderJson/);
    const harnessJs = await fetch(base + '/harness-view.js');
    assert.equal(harnessJs.status, 200);
    const harness = await fetchJson(base + '/manager/harness');
    assert.equal(harness.ok, true);
    assert.equal(harness.public_port, publicPort);
    assert.equal(harness.base_url, 'http://localhost:' + publicPort + '/v1');
    assert.equal(typeof harness.api_key, 'string');
    assert.equal(harness.groups.length, 1);
    assert.equal(harness.groups[0].name, 'All');
    assert.deepEqual(harness.groups[0].items, ['fake']);
    assert.equal(harness.models.length, 1);
    assert.equal(harness.models[0].id, 'fake');
    assert.equal(harness.models[0].context, 1024);
    assert.equal(harness.models[0].image, false);

    await fetchJson(base + '/manager/start?model=fake');

    const loading = await waitState(base, (s) => s.phase === 'loading', 5000, 'loading phase');
    assert.equal(loading.phase_preset, 'fake');
    assert.equal(loading.active, 'fake');
    assert.equal(loading.swap_running, true);

    const aged = await waitState(base,
      (s) => s.phase === 'loading' && s.phase_seconds >= 1, 10000, 'loading elapsed time');
    assert.ok(aged.phase_seconds >= 1, 'phase_seconds must grow while the model loads');

    const loaded = await waitState(base,
      (s) => s.loaded_preset === 'fake' && s.phase === '', 30000, 'loaded model');
    assert.equal(loaded.loaded_model, 'fake-model');
    assert.equal(loaded.swap_running, false);
    const log = loaded.log.join('\n');
    assert.match(log, /loaded fake/, 'request must finish with "loaded", not a fake timeout');
    assert.doesNotMatch(log, /switch did not finish/,
      'status tick must not abort a load that is still in progress');

    await fetchJson(base + '/manager/stop');
    await fetchJson(base + '/manager/stop');

    const unloading = await waitState(base, (s) => s.phase === 'unloading', 5000, 'unloading phase');
    assert.equal(unloading.phase_preset, 'fake');
    assert.equal(unloading.stop_pending, true);

    const unloadAged = await waitState(base,
      (s) => s.phase === 'unloading' && s.phase_seconds >= 1, 10000, 'unload elapsed time');
    assert.ok(unloadAged.phase_seconds >= 1, 'phase_seconds must grow while the model unloads');

    const stopped = await waitState(base,
      (s) => s.loaded_preset === '' && s.phase === '' && !s.stop_pending, 20000, 'stopped model');
    assert.equal(stopped.swap_running, false);

    const calls = fs.readFileSync(path.join(dir, 'calls.jsonl'), 'utf8')
      .trim().split(/\r?\n/).filter(Boolean).map((line) => JSON.parse(line));
    const stopCalls = calls.filter((c) => c.argv.includes('--stop'));
    assert.equal(stopCalls.length, 1,
      'two /manager/stop calls must coalesce into one launch --stop, got ' + stopCalls.length);
  } finally {
    await killTree(mgr && mgr.pid);
    try {
      const pidFile = path.join(dir, 'fake_engine.pid');
      if (fs.existsSync(pidFile)) await killTree(fs.readFileSync(pidFile, 'utf8').trim());
    } catch (e) { /* already gone */ }
    try { fs.rmSync(dir, { recursive: true, force: true }); } catch (e) { /* best effort */ }
  }
});

test('stop during loading aborts the load immediately', { timeout: 45000 }, async () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'strata-manager-abort-'));
  let mgr = null;
  try {
    fs.copyFileSync(MANAGER_EXE, path.join(dir, 'manager.exe'));
    fs.copyFileSync(path.join(__dirname, 'fake_strata.py'), path.join(dir, 'fake_strata.py'));
    fs.copyFileSync(path.join(__dirname, 'fake_engine.py'), path.join(dir, 'fake_engine.py'));
    fs.copyFileSync(path.join(ROOT, 'harness.html'), path.join(dir, 'harness.html'));
    fs.copyFileSync(path.join(ROOT, 'harness-view.js'), path.join(dir, 'harness-view.js'));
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
      swap_timeout_s: 25,
      status_poll_ms: 500,
      metrics_poll_ms: 500,
      gpu_poll_ms: 5000,
      idle_enabled: false,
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
      ['--no-ui', '--instance', 'abort-' + path.basename(dir),
       '--port', String(publicPort), '--engine-port', String(enginePort)],
      {
        cwd: dir,
        stdio: 'ignore',
        windowsHide: true,
        env: Object.assign({}, process.env, {
          FAKE_STRATA_CALLS: path.join(dir, 'calls.jsonl'),
          FAKE_STRATA_LAUNCH_DELAY_MS: '8000'
        })
      });

    const base = 'http://127.0.0.1:' + publicPort;
    await waitState(base, (s) => s.ok === true, 15000, 'manager start');

    await fetchJson(base + '/manager/start?model=fake');
    const loading = await waitState(base, (s) => s.phase === 'loading', 5000, 'loading phase');
    assert.equal(loading.phase_preset, 'fake');

    const t0 = Date.now();
    await fetchJson(base + '/manager/stop');
    const soon = await waitState(base,
      (s) => s.phase === 'unloading' || (s.phase === '' && s.loaded_preset === '' && !s.stop_pending),
      2500, 'load aborted into unload');
    const elapsed = Date.now() - t0;
    assert.ok(elapsed < 2500, 'stop must abort an 8s load immediately, took ' + elapsed + 'ms; state ' + JSON.stringify(soon));
    if (soon.phase === 'unloading') assert.equal(soon.phase_preset, 'fake', 'unloading must keep the aborted model name');

    const stopped = await waitState(base,
      (s) => s.phase === '' && s.loaded_preset === '' && !s.stop_pending && !s.swap_running,
      15000, 'stopped after abort');
    assert.equal(stopped.loaded_preset, '');
    const log = stopped.log.join('\n');
    assert.match(log, /cancelled (after|before) start/);
    assert.doesNotMatch(log, /loaded fake/, 'an aborted load must never report loaded');
  } finally {
    await killTree(mgr && mgr.pid);
    try {
      const pidFile = path.join(dir, 'fake_engine.pid');
      if (fs.existsSync(pidFile)) await killTree(fs.readFileSync(pidFile, 'utf8').trim());
    } catch (e) { /* already gone */ }
    try { fs.rmSync(dir, { recursive: true, force: true }); } catch (e) { /* best effort */ }
  }
});
