/* Manager functional tests against the fake strata CLI + stub engine.
 *
 * Covers the user-visible manager contract:
 *  - catalog/harness/state endpoints and loaded-model status;
 *  - /v1 request forwarding with the canonical engine model id;
 *  - direct dispatch once loaded (no extra launch), switching models;
 *  - /manager/restart waits for an active stream and reloads the model;
 *  - /manager/cancel cancels queued requests without touching the active one.
 *
 * Run: node --test manager/tests/functional.test.js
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
    await delay(50);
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

function readEvents(file) {
  if (!fs.existsSync(file)) return [];
  return fs.readFileSync(file, 'utf8').split(/\r?\n/).filter(Boolean).map((line) => JSON.parse(line));
}

async function waitEvents(file, predicate, timeoutMs, label) {
  const end = Date.now() + timeoutMs;
  while (Date.now() < end) {
    const events = readEvents(file);
    if (predicate(events)) return events;
    await delay(50);
  }
  throw new Error('timeout waiting for ' + label + '; events: ' + JSON.stringify(readEvents(file)));
}

function launchCalls(file) {
  if (!fs.existsSync(file)) return [];
  return fs.readFileSync(file, 'utf8').split(/\r?\n/).filter(Boolean)
    .map((line) => JSON.parse(line).argv)
    .filter((argv) => argv.includes('launch') && argv.includes('--save-preset'))
    .map((argv) => argv[argv.indexOf('--save-preset') + 1]);
}

function chat(base, model, delayMs) {
  return fetch(base + '/v1/chat/completions', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({
      model,
      messages: [{ role: 'user', content: 'hi' }],
      max_tokens: 1,
      stream: false,
      delay_ms: delayMs || 0,
    }),
    signal: AbortSignal.timeout(30000),
  });
}

async function startManager(routerExtra = {}) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'strata-manager-func-'));
  fs.copyFileSync(MANAGER_EXE, path.join(dir, 'manager.exe'));
  fs.copyFileSync(path.join(__dirname, 'fake_strata.py'), path.join(dir, 'fake_strata.py'));
  fs.copyFileSync(path.join(__dirname, 'fake_engine.py'), path.join(dir, 'fake_engine.py'));
  fs.writeFileSync(path.join(dir, 'fake_strata.cmd'),
    '@echo off\r\npython "%~dp0fake_strata.py" %*\r\n', 'utf8');

  const publicPort = await freePort();
  const enginePort = await freePort();
  const requestsLog = path.join(dir, 'requests.jsonl');
  const router = Object.assign({
    public_port: publicPort,
    engine_port: enginePort,
    engine_access: 'local',
    strata_cmd: path.join(dir, 'fake_strata.cmd'),
    api_key_file: '',
    work_dir: dir,
    swap_timeout_s: 20,
    queue_timeout_s: 30,
    status_poll_ms: 300,
    metrics_poll_ms: 500,
    gpu_poll_ms: 5000,
    idle_enabled: false,
    warmup_on_load: false,
    groups_file: path.join(dir, 'groups.json'),
    log: path.join(dir, 'swaps.log'),
    models: [
      { id: 'fake-a', preset: 'fake-a', canonical: 'fake-model-a', name: 'fake-a',
        context: 1024, image: false, launch: ['--save-preset', 'fake-a', '--model', 'fake-a'] },
      { id: 'fake-b', preset: 'fake-b', canonical: 'fake-model-b', name: 'fake-b',
        context: 1024, image: false, launch: ['--save-preset', 'fake-b', '--model', 'fake-b'] },
    ],
  }, routerExtra);
  fs.writeFileSync(path.join(dir, 'router.json'), JSON.stringify(router), 'utf8');
  fs.writeFileSync(path.join(dir, 'groups.json'),
    JSON.stringify({ groups: [{ name: 'All', default: 'fake-a', items: ['fake-a', 'fake-b'] }] }), 'utf8');

  const env = Object.assign({}, process.env, {
    FAKE_STRATA_CALLS: path.join(dir, 'calls.jsonl'),
    FAKE_ENGINE_REQUESTS: requestsLog,
    FAKE_STRATA_LAUNCH_DELAY_MS: '150',
    FAKE_ENGINE_DELAY_MS: '0',
  });

  const mgr = spawn(path.join(dir, 'manager.exe'),
    ['--no-ui', '--instance', 'func-' + path.basename(dir),
     '--port', String(publicPort), '--engine-port', String(enginePort)],
    { cwd: dir, stdio: 'ignore', windowsHide: true, env });

  const base = 'http://127.0.0.1:' + publicPort;
  await waitState(base, (s) => s.ok === true, 15000, 'manager start');
  return { dir, mgr, base, requestsLog, callsLog: path.join(dir, 'calls.jsonl') };
}

async function stopManager(ctx) {
  await killTree(ctx.mgr && ctx.mgr.pid);
  try {
    const pidFile = path.join(ctx.dir, 'fake_engine.pid');
    if (fs.existsSync(pidFile)) await killTree(fs.readFileSync(pidFile, 'utf8').trim());
  } catch (e) { /* already gone */ }
  try { fs.rmSync(ctx.dir, { recursive: true, force: true }); } catch (e) { /* best effort */ }
}

test('catalog, direct dispatch, switch and restart wait for an active stream', { timeout: 60000 }, async () => {
  const ctx = await startManager();
  try {
    const state0 = await fetchJson(ctx.base + '/manager/state');
    assert.equal(state0.ok, true);
    assert.equal(state0.router, true);
    assert.equal(state0.loaded_preset, '');
    assert.equal(state0.queued, 0);
    assert.deepEqual(state0.queue, []);
    assert.equal(state0.phase, '');

    const catalog = await fetchJson(ctx.base + '/v1/models');
    assert.deepEqual(catalog.data.map((m) => m.id), ['fake-a', 'fake-b']);
    assert.equal(catalog.data[0].status.value, 'not-loaded');
    assert.equal(catalog.data[0].meta.n_ctx, 1024);

    const harness = await fetchJson(ctx.base + '/manager/harness');
    assert.equal(harness.ok, true);
    assert.equal(harness.groups[0].name, 'All');
    assert.deepEqual(harness.groups[0].items, ['fake-a', 'fake-b']);

    // first request loads A and is forwarded with the canonical engine model id
    let r = await chat(ctx.base, 'fake-a', 0);
    assert.equal(r.status, 200);
    let body = await r.json();
    assert.equal(body.engine_model, 'fake-model-a');
    assert.equal(body.req_model, 'fake-model-a');
    let state = await waitState(ctx.base, (s) => s.loaded_preset === 'fake-a' && s.phase === '', 15000, 'A loaded');
    assert.equal(state.loaded_model, 'fake-model-a');
    assert.equal(state.selected, 'fake-a');
    let catalog2 = await fetchJson(ctx.base + '/v1/models');
    assert.equal(catalog2.data.find((m) => m.id === 'fake-a').status.value, 'loaded');
    assert.equal(catalog2.data.find((m) => m.id === 'fake-b').status.value, 'not-loaded');

    // second request on A uses the direct path: no extra launch
    r = await chat(ctx.base, 'fake-a', 0);
    assert.equal(r.status, 200);
    assert.deepEqual(launchCalls(ctx.callsLog), ['fake-a']);

    // switch to B
    r = await chat(ctx.base, 'fake-b', 0);
    assert.equal(r.status, 200);
    body = await r.json();
    assert.equal(body.engine_model, 'fake-model-b');
    await waitState(ctx.base, (s) => s.loaded_preset === 'fake-b' && s.phase === '', 15000, 'B loaded');
    assert.deepEqual(launchCalls(ctx.callsLog), ['fake-a', 'fake-b']);

    // switch back to A and restart while A is actively streaming: the stream must finish intact
    const slow = chat(ctx.base, 'fake-a', 1200);
    await waitState(ctx.base, (s) => s.loaded_preset === 'fake-a' && s.phase === '', 15000, 'A reloaded');
    await waitEvents(ctx.requestsLog,
      (ev) => ev.filter((e) => e.event === 'start' && e.engine_model === 'fake-model-a').length >= 2,
      10000, 'slow A request forwarded');
    const restart = await fetchJson(ctx.base + '/manager/restart', { method: 'POST' });
    assert.equal(restart.ok, true);
    const slowRes = await slow;
    assert.equal(slowRes.status, 200, 'restart must not tear down an active stream');
    await waitState(ctx.base, (s) => s.loaded_preset === 'fake-a' && s.phase === '' && !s.swap_running, 20000, 'A restarted');
    assert.deepEqual(launchCalls(ctx.callsLog), ['fake-a', 'fake-b', 'fake-a', 'fake-a'],
      'restart must reload A only after the active stream ended');
  } finally {
    await stopManager(ctx);
  }
});

test('cancel drops queued requests without disturbing the active request', { timeout: 45000 }, async () => {
  const ctx = await startManager();
  try {
    const active = chat(ctx.base, 'fake-a', 1800);
    await waitEvents(ctx.requestsLog,
      (ev) => ev.some((e) => e.event === 'start' && e.engine_model === 'fake-model-a'),
      15000, 'A active');
    const queued = chat(ctx.base, 'fake-b', 50);
    await waitState(ctx.base, (s) => s.queued >= 1 && s.queue.includes('fake-b'), 5000, 'B queued');

    const cancel = await fetchJson(ctx.base + '/manager/cancel', { method: 'POST' });
    assert.equal(cancel.ok, true);
    assert.equal(cancel.cancelled, true);

    const qRes = await queued;
    const qBody = await qRes.json();
    assert.equal(qRes.status, 503, 'cancelled queued request must fail with 503');
    assert.equal(qBody.error.code, 'swap_timeout');
    assert.match(qBody.error.message, /cancelled/i);

    const aRes = await active;
    assert.equal(aRes.status, 200, 'active request must survive /manager/cancel');
    const state = await waitState(ctx.base,
      (s) => s.queued === 0 && s.queue.length === 0 && s.loaded_preset === 'fake-a' && s.phase === '',
      10000, 'queue cleared');
    assert.equal(state.error, '');
    await delay(300);
    assert.deepEqual(launchCalls(ctx.callsLog), ['fake-a'], 'cancelled B must never be launched');
    assert.equal(readEvents(ctx.requestsLog).some((e) => e.engine_model === 'fake-model-b'), false);
  } finally {
    await stopManager(ctx);
  }
});
