/* FIFO queue integration tests against the fake strata CLI + stub engine.
 *
 * A request already streaming on model A must not be torn down when another
 * client asks for model B: B waits in FIFO order and is served after A finishes.
 * Requests arriving while a model is loading are queued/coalesced and never
 * superseded with a bogus swap_timeout.
 *
 * Run: node --test manager/tests/queue.test.js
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

async function startManager(routerExtra = {}, envExtra = {}) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'strata-manager-queue-'));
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
    FAKE_STRATA_LAUNCH_DELAY_MS: '200',
    FAKE_ENGINE_DELAY_MS: '0',
  }, envExtra);

  const mgr = spawn(path.join(dir, 'manager.exe'),
    ['--no-ui', '--instance', 'queue-' + path.basename(dir),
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

function chat(base, model, delayMs) {
  return fetch(base + '/v1/chat/completions', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({
      model,
      messages: [{ role: 'user', content: 'hi' }],
      max_tokens: 1,
      stream: false,
      delay_ms: delayMs,
    }),
    signal: AbortSignal.timeout(30000),
  });
}

test('active stream A finishes before B switches the model', { timeout: 60000 }, async () => {
  const ctx = await startManager();
  try {
    const aPromise = chat(ctx.base, 'fake-a', 1500);
    await waitEvents(ctx.requestsLog,
      (ev) => ev.some((e) => e.event === 'start' && e.engine_model === 'fake-model-a'),
      15000, 'request A started on engine');
    // A is now being forwarded by the manager (active stream)
    const bPromise = chat(ctx.base, 'fake-b', 50);
    await waitState(ctx.base, (s) => s.queued >= 1 && s.queue.includes('fake-b'), 5000, 'B queued');
    await delay(400);
    const during = readEvents(ctx.requestsLog);
    assert.equal(during.some((e) => e.engine_model === 'fake-model-b'), false,
      'B must not start on the engine while A is still streaming: ' + JSON.stringify(during));

    const aRes = await aPromise;
    assert.equal(aRes.status, 200, 'active request A must not be interrupted');
    const bRes = await bPromise;
    assert.equal(bRes.status, 200, 'queued request B must succeed after A');

    const events = readEvents(ctx.requestsLog);
    const aEnd = events.find((e) => e.event === 'end' && e.engine_model === 'fake-model-a');
    const bStart = events.find((e) => e.event === 'start' && e.engine_model === 'fake-model-b');
    assert.ok(aEnd && bStart, 'A end and B start events expected');
    assert.ok(bStart.ts >= aEnd.ts - 0.05,
      'B started before A finished: A end=' + aEnd.ts + ' B start=' + bStart.ts);

    const state = await waitState(ctx.base, (s) => s.loaded_preset === 'fake-b', 15000, 'B loaded');
    assert.equal(state.phase, '');
    const log = state.log.join('\n');
    assert.doesNotMatch(log, /superseded/);
  } finally {
    await stopManager(ctx);
  }
});

test('requests during a load keep FIFO order and are coalesced at the tail', { timeout: 90000 }, async () => {
  const ctx = await startManager({}, {
    FAKE_STRATA_LAUNCH_DELAY_MS_FAKE_A: '500',
    FAKE_STRATA_LAUNCH_DELAY_MS_FAKE_B: '300',
  });
  try {
    const a1 = chat(ctx.base, 'fake-a', 50);
    await waitState(ctx.base, (s) => s.active === 'fake-a' && s.phase === 'loading', 5000, 'A loading');
    const b = chat(ctx.base, 'fake-b', 50);
    await waitState(ctx.base, (s) => s.queued >= 1 && s.queue.includes('fake-b'), 5000, 'B queued');
    const a2 = chat(ctx.base, 'fake-a', 50);
    await waitState(ctx.base, (s) => s.queued >= 2 && s.queue.includes('fake-a'), 5000, 'A2 queued after B');

    const [r1, r2, r3] = await Promise.all([a1, b, a2]);
    assert.equal(r1.status, 200, 'A1 must not be superseded');
    assert.equal(r2.status, 200, 'B must succeed');
    assert.equal(r3.status, 200, 'A2 must succeed after B');

    assert.deepEqual(launchCalls(ctx.callsLog), ['fake-a', 'fake-b', 'fake-a'],
      'FIFO load order must be A, B, A');
    const events = readEvents(ctx.requestsLog).filter((e) => e.event === 'start').map((e) => e.engine_model);
    assert.deepEqual(events, ['fake-model-a', 'fake-model-b', 'fake-model-a'],
      'served order must be A, B, A');
    const log = fs.readFileSync(path.join(ctx.dir, 'swaps.log'), 'utf8');
    assert.doesNotMatch(log, /superseded/);
  } finally {
    await stopManager(ctx);
  }
});

test('same-model requests during load coalesce into one launch', { timeout: 45000 }, async () => {
  const ctx = await startManager({}, { FAKE_STRATA_LAUNCH_DELAY_MS_FAKE_A: '600' });
  try {
    const [r1, r2] = await Promise.all([chat(ctx.base, 'fake-a', 30), chat(ctx.base, 'fake-a', 30)]);
    assert.equal(r1.status, 200);
    assert.equal(r2.status, 200);
    assert.deepEqual(launchCalls(ctx.callsLog), ['fake-a'], 'two same-model requests must share one load');
    const starts = readEvents(ctx.requestsLog).filter((e) => e.event === 'start' && e.engine_model === 'fake-model-a');
    assert.equal(starts.length, 2, 'both requests must reach the engine');
  } finally {
    await stopManager(ctx);
  }
});

test('queue timeout returns 503 busy without disturbing the active request', { timeout: 45000 }, async () => {
  const ctx = await startManager({ queue_timeout_s: 1 });
  try {
    const aPromise = chat(ctx.base, 'fake-a', 1800);
    await waitEvents(ctx.requestsLog,
      (ev) => ev.some((e) => e.event === 'start' && e.engine_model === 'fake-model-a'),
      15000, 'A started');
    const t0 = Date.now();
    const bRes = await chat(ctx.base, 'fake-b', 50);
    const elapsed = Date.now() - t0;
    const bJson = await bRes.json();
    assert.equal(bRes.status, 503, 'queued B must time out with 503: ' + JSON.stringify(bJson));
    assert.equal(bJson.error && bJson.error.code, 'busy');
    assert.equal(bRes.headers.get('retry-after'), '5');
    assert.ok(elapsed >= 800 && elapsed < 1700, 'queue timeout should fire around 1s, took ' + elapsed + 'ms');

    const aRes = await aPromise;
    assert.equal(aRes.status, 200, 'active A must still finish intact');
    await delay(300);
    assert.equal(readEvents(ctx.requestsLog).some((e) => e.engine_model === 'fake-model-b'), false,
      'B must not have been loaded after its waiter timed out');
  } finally {
    await stopManager(ctx);
  }
});
