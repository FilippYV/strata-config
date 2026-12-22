/* End-to-end chat test: two headless manager instances on loopback, no GPU/engine.
 * Covers local messages, peer delivery both ways, message deletion sync and
 * tab deletion sync between two managers, plus the /chat static assets.
 *
 * Run: node --test manager/tests/chat.test.js (needs tests/manager-under-test.exe from test.bat)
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
const MANAGER_EXE = process.env.STRATA_MANAGER_EXE || path.join(ROOT, 'tests', 'manager-under-test.exe');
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

function killTree(pid) {
  return new Promise((resolve) => {
    if (!pid) { resolve(); return; }
    const p = spawn('taskkill', ['/PID', String(pid), '/T', '/F'], { stdio: 'ignore', windowsHide: true });
    p.on('exit', resolve);
    p.on('error', resolve);
  });
}

async function getJson(url, init) {
  const res = await fetch(url, init);
  const text = await res.text();
  let data = null;
  try { data = JSON.parse(text); } catch (e) { data = null; }
  return { status: res.status, data, text };
}

async function post(base, pathname, payload) {
  return getJson(base + pathname, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(payload)
  });
}

async function chat(base) {
  const r = await getJson(base + '/manager/chat');
  if (r.status !== 200 || !r.data || !r.data.ok) throw new Error('GET /manager/chat -> ' + r.status);
  return r.data;
}

async function waitFor(fn, timeoutMs, label) {
  const end = Date.now() + timeoutMs;
  let last;
  while (Date.now() < end) {
    try {
      last = await fn();
      if (last) return last;
    } catch (e) { /* manager still binding */ }
    await delay(100);
  }
  throw new Error('timeout waiting for ' + label);
}

function findTab(state, id) { return state.tabs.find((t) => t.id === id) || null; }
function hasMsg(tab, text) { return !!(tab && tab.messages.find((m) => m.text === text)); }

function writeRouter(dir, publicPort, enginePort) {
  fs.copyFileSync(MANAGER_EXE, path.join(dir, 'manager.exe'));
  fs.copyFileSync(path.join(__dirname, 'fake_strata.py'), path.join(dir, 'fake_strata.py'));
  fs.writeFileSync(path.join(dir, 'fake_strata.cmd'),
    '@echo off\r\npython "%~dp0fake_strata.py" %*\r\n', 'utf8');
  fs.copyFileSync(path.join(ROOT, 'chat.html'), path.join(dir, 'chat.html'));
  fs.copyFileSync(path.join(ROOT, 'chat-view.js'), path.join(dir, 'chat-view.js'));
  const router = {
    public_port: publicPort,
    engine_port: enginePort,
    engine_access: 'local',
    strata_cmd: path.join(dir, 'fake_strata.cmd'),
    api_key_file: '',
    work_dir: dir,
    swap_timeout_s: 10,
    status_poll_ms: 2000,
    metrics_poll_ms: 2000,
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
}

test('chat: peer messages, delete message and delete tab sync between two managers', { timeout: 120000 }, async () => {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'strata-chat-it-'));
  const dirA = path.join(root, 'A');
  const dirB = path.join(root, 'B');
  fs.mkdirSync(dirA);
  fs.mkdirSync(dirB);
  let procA = null;
  let procB = null;
  try {
    const portA = await freePort();
    const portB = await freePort();
    const engA = await freePort();
    const engB = await freePort();
    writeRouter(dirA, portA, engA);
    writeRouter(dirB, portB, engB);

    procA = spawn(path.join(dirA, 'manager.exe'),
      ['--no-ui', '--instance', 'chat-it-A', '--port', String(portA), '--engine-port', String(engA)],
      { cwd: dirA, stdio: 'ignore', windowsHide: true });
    procB = spawn(path.join(dirB, 'manager.exe'),
      ['--no-ui', '--instance', 'chat-it-B', '--port', String(portB), '--engine-port', String(engB)],
      { cwd: dirB, stdio: 'ignore', windowsHide: true });

    const baseA = 'http://127.0.0.1:' + portA;
    const baseB = 'http://127.0.0.1:' + portB;
    const stateA = await waitFor(async () => { const s = await chat(baseA); return s.tabs.length ? s : null; }, 20000, 'A start');
    await waitFor(async () => { const s = await chat(baseB); return s.tabs.length ? s : null; }, 20000, 'B start');
    assert.equal(stateA.tabs[0].name, 'Общий');

    // static /chat assets are served without a key once running
    const page = await fetch(baseA + '/chat');
    assert.equal(page.status, 200);
    assert.match(await page.text(), /chat-view\.js/);
    const js = await fetch(baseA + '/chat-view.js');
    assert.equal(js.status, 200);

    // local message: stored in the tab, no delivery status
    const tabA = stateA.tabs[0].id;
    let r = await post(baseA, '/manager/chat/send', { tab: tabA, text: 'local hello' });
    assert.equal(r.status, 200);
    assert.equal(r.data.ok, true);
    let sA = await chat(baseA);
    assert.ok(hasMsg(findTab(sA, tabA), 'local hello'));
    assert.equal(findTab(sA, tabA).messages.find((m) => m.text === 'local hello').status, '');

    // bad input is rejected cleanly
    r = await post(baseA, '/manager/chat/send', { tab: tabA, text: '   ' });
    assert.equal(r.status, 400);
    r = await post(baseA, '/manager/chat/send', { tab: 'nope', text: 'x' });
    assert.equal(r.status, 400);
    r = await post(baseA, '/manager/chat/delete', { tab: tabA, id: 'nope' });
    assert.equal(r.status, 400);

    // point A's tab at B and send: delivered, B gets an auto tab pointing back at A
    r = await post(baseA, '/manager/chat/tab', { action: 'update', id: tabA, name: 'ToB', peer: '127.0.0.1:' + portB });
    assert.equal(r.status, 200);
    r = await post(baseA, '/manager/chat/send', { tab: tabA, text: 'ping to B' });
    assert.equal(r.status, 200);
    const pingId = r.data.id;
    sA = await waitFor(async () => {
      const s = await chat(baseA);
      const m = findTab(s, tabA).messages.find((x) => x.id === pingId);
      return m && m.status === 'sent' ? s : null;
    }, 10000, 'ping delivered to B');
    const ping = findTab(sA, tabA).messages.find((x) => x.id === pingId);
    assert.equal(ping.out, true);

    const bIncoming = await waitFor(async () => {
      const s = await chat(baseB);
      const t = s.tabs.find((x) => x.peer === '127.0.0.1:' + portA);
      return t && hasMsg(t, 'ping to B') ? { s, t } : null;
    }, 10000, 'B inbox tab');
    const tabB = bIncoming.t.id;
    assert.equal(bIncoming.t.messages.find((m) => m.text === 'ping to B').out, false);
    assert.equal(bIncoming.t.messages.find((m) => m.text === 'ping to B').id, pingId);

    // reply B -> A lands in A's original tab (matched by peer address)
    r = await post(baseB, '/manager/chat/send', { tab: tabB, text: 'pong from B' });
    assert.equal(r.status, 200);
    const pongId = r.data.id;
    sA = await waitFor(async () => {
      const s = await chat(baseA);
      return hasMsg(findTab(s, tabA), 'pong from B') ? s : null;
    }, 10000, 'pong in A');
    assert.equal(findTab(sA, tabA).messages.find((m) => m.text === 'pong from B').out, false);
    assert.equal(findTab(sA, tabA).messages.find((m) => m.id === pongId).status, '');

    // image message A -> B: bytes live in chat-files, fetched via /manager/chat/file
    const png = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=', 'base64');
    r = await post(baseA, '/manager/chat/send', { tab: tabA, kind: 'image', name: 'clip.png', data: png.toString('base64') });
    assert.equal(r.status, 200);
    const imgId = r.data.id;
    sA = await waitFor(async () => {
      const s = await chat(baseA);
      const m = findTab(s, tabA).messages.find((x) => x.id === imgId);
      return m && m.status === 'sent' ? s : null;
    }, 10000, 'image delivered to B');
    const imgA = findTab(sA, tabA).messages.find((x) => x.id === imgId);
    assert.equal(imgA.kind, 'image');
    assert.equal(imgA.mime, 'image/png');
    assert.equal(imgA.size, png.length);
    assert.equal(imgA.name, 'clip.png');
    assert.equal(imgA.has_file, true);
    let fr = await fetch(baseA + '/manager/chat/file?id=' + imgId);
    assert.equal(fr.status, 200);
    assert.equal(fr.headers.get('content-type'), 'image/png');
    assert.deepEqual(Buffer.from(await fr.arrayBuffer()), png);
    const bImg = await waitFor(async () => {
      const s = await chat(baseB);
      const t = findTab(s, tabB);
      const m = t && t.messages.find((x) => x.id === imgId);
      return m ? { s, t, m } : null;
    }, 10000, 'image in B');
    assert.equal(bImg.m.out, false);
    assert.equal(bImg.m.kind, 'image');
    assert.equal(bImg.m.size, png.length);
    fr = await fetch(baseB + '/manager/chat/file?id=' + imgId);
    assert.equal(fr.status, 200);
    assert.deepEqual(Buffer.from(await fr.arrayBuffer()), png);
    assert.ok(fs.readdirSync(path.join(dirA, 'chat-files')).length >= 1);
    assert.ok(fs.readdirSync(path.join(dirB, 'chat-files')).length >= 1);
    // bad image input is rejected cleanly
    r = await post(baseA, '/manager/chat/send', { tab: tabA, kind: 'image', data: Buffer.from('not an image').toString('base64') });
    assert.equal(r.status, 400);
    r = await post(baseA, '/manager/chat/send', { tab: tabA, kind: 'image', data: '!!!' });
    assert.equal(r.status, 400);
    fr = await fetch(baseA + '/manager/chat/file?id=missing');
    assert.equal(fr.status, 404);
    // deleting the image removes the message and the file on both sides
    r = await post(baseA, '/manager/chat/delete', { tab: tabA, id: imgId });
    assert.equal(r.status, 200);
    await waitFor(async () => {
      const s = await chat(baseB);
      const t = findTab(s, tabB);
      return t && !t.messages.some((m) => m.id === imgId) ? s : null;
    }, 10000, 'image removed on B');
    fr = await fetch(baseA + '/manager/chat/file?id=' + imgId);
    assert.equal(fr.status, 404);
    fr = await fetch(baseB + '/manager/chat/file?id=' + imgId);
    assert.equal(fr.status, 404);
    await waitFor(async () => {
      const a = fs.readdirSync(path.join(dirA, 'chat-files'));
      const b = fs.readdirSync(path.join(dirB, 'chat-files'));
      return a.length === 0 && b.length === 0;
    }, 5000, 'image files removed on both sides');

    // delete one outgoing message on A -> removed from B too
    r = await post(baseA, '/manager/chat/delete', { tab: tabA, id: pingId });
    assert.equal(r.status, 200);
    assert.equal(r.data.ok, true);
    sA = await chat(baseA);
    assert.equal(findTab(sA, tabA).messages.find((m) => m.id === pingId), undefined);
    assert.ok(hasMsg(findTab(sA, tabA), 'local hello'), 'other messages must stay');
    assert.ok(hasMsg(findTab(sA, tabA), 'pong from B'), 'reply must stay');
    await waitFor(async () => {
      const s = await chat(baseB);
      const t = findTab(s, tabB);
      return t && !t.messages.some((m) => m.id === pingId) ? s : null;
    }, 10000, 'ping removed on B');

    // delete the reply on B -> removed from A too
    r = await post(baseB, '/manager/chat/delete', { tab: tabB, id: pongId });
    assert.equal(r.status, 200);
    await waitFor(async () => {
      const s = await chat(baseA);
      const t = findTab(s, tabA);
      return t && !t.messages.some((m) => m.id === pongId) ? s : null;
    }, 10000, 'pong removed on A');
    let sB = await chat(baseB);
    assert.equal(findTab(sB, tabB).messages.length, 0);

    // delete the tab on A -> B's tab for A disappears too, and nothing bounces back
    r = await post(baseA, '/manager/chat/tab', { action: 'delete', id: tabA });
    assert.equal(r.status, 200);
    sA = await chat(baseA);
    assert.equal(sA.tabs.length, 0);
    await waitFor(async () => {
      const s = await chat(baseB);
      return !findTab(s, tabB) ? s : null;
    }, 10000, 'B tab removed by A');
    await delay(500);
    sA = await chat(baseA);
    sB = await chat(baseB);
    assert.equal(sA.tabs.length, 0, 'A must not get a tab back from a delete loop');
    assert.equal(sB.tabs.find((t) => t.peer === '127.0.0.1:' + portA), undefined);

    // reverse direction: B creates a tab to A, sends, then deletes the tab -> A's tab goes away
    r = await post(baseB, '/manager/chat/tab', { action: 'create', name: 'ToA', peer: '127.0.0.1:' + portA });
    assert.equal(r.status, 200);
    const tabB2 = r.data.id;
    r = await post(baseB, '/manager/chat/send', { tab: tabB2, text: 'hello from B' });
    assert.equal(r.status, 200);
    const fromBId = r.data.id;
    const aIncoming = await waitFor(async () => {
      const s = await chat(baseA);
      const t = s.tabs.find((x) => x.peer === '127.0.0.1:' + portB && hasMsg(x, 'hello from B'));
      return t ? { s, t } : null;
    }, 10000, 'A inbox tab from B');
    r = await post(baseB, '/manager/chat/tab', { action: 'delete', id: tabB2 });
    assert.equal(r.status, 200);
    await waitFor(async () => {
      const s = await chat(baseA);
      return !findTab(s, aIncoming.t.id) ? s : null;
    }, 10000, 'A tab removed by B delete');

    // deleting a message that only exists on one side is harmless
    r = await post(baseA, '/manager/chat/tab', { action: 'create', name: 'Local', peer: '' });
    const localTab = r.data.id;
    r = await post(baseA, '/manager/chat/send', { tab: localTab, text: 'solo' });
    const soloId = r.data.id;
    r = await post(baseA, '/manager/chat/delete', { tab: localTab, id: soloId });
    assert.equal(r.status, 200);
    // chat.json is persisted after mutations
    const saved = JSON.parse(fs.readFileSync(path.join(dirA, 'chat.json'), 'utf8'));
    assert.equal(saved.tabs.length, 1);
    assert.equal(saved.tabs[0].name, 'Local');
    assert.equal(saved.tabs[0].messages.length, 0);

    // deleting a tab whose peer is offline still works locally
    r = await post(baseA, '/manager/chat/tab', { action: 'create', name: 'Offline', peer: '127.0.0.1:' + (await freePort()) });
    const offTab = r.data.id;
    r = await post(baseA, '/manager/chat/tab', { action: 'delete', id: offTab });
    assert.equal(r.status, 200);
    sA = await chat(baseA);
    assert.equal(findTab(sA, offTab), null);
    assert.ok(findTab(sA, localTab), 'unrelated local tab must survive');
    assert.ok(fromBId, 'message id from B was returned');
  } finally {
    await killTree(procA && procA.pid);
    await killTree(procB && procB.pid);
    try { fs.rmSync(root, { recursive: true, force: true }); } catch (e) { /* best effort */ }
  }
});
