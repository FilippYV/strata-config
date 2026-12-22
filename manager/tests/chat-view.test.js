'use strict';

// Tests for manager/chat-view.js and the /chat page assets.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const view = require('../chat-view.js');

test('author and status labels cover outbound, inbound and failures', () => {
  assert.equal(view.authorLabel({ out: true, from: 'PC1' }), 'Вы');
  assert.equal(view.authorLabel({ out: false, from: 'PC2' }), 'PC2');
  assert.equal(view.authorLabel({ out: false, from: '' }), '?');
  assert.equal(view.statusLabel({ out: false, status: 'sent' }), '');
  assert.equal(view.statusLabel({ out: true, status: '' }), '');
  assert.equal(view.statusLabel({ out: true, status: 'sending' }), 'отправка…');
  assert.equal(view.statusLabel({ out: true, status: 'sent' }), 'доставлено');
  assert.equal(view.statusLabel({ out: true, status: 'failed: HTTP 401' }), 'ошибка HTTP 401');
  assert.equal(view.statusLabel({ out: true, status: 'failed: timed out' }), 'ошибка timed out');
});

test('tab labels show name and peer', () => {
  assert.equal(view.tabTitle({ name: 'Дом' }), 'Дом');
  assert.equal(view.tabTitle({}), 'Чат');
  assert.equal(view.peerLabel({ peer: '' }), 'локально');
  assert.equal(view.peerLabel({ peer: '100.112.148.4:8080' }), '→ 100.112.148.4:8080');
  assert.equal(view.formatTime(0), '--:--');
  assert.match(view.formatTime(1700000000), /^\d\d:\d\d$/);
});

test('normalizeState keeps a stable shape and coerces fields', () => {
  const st = view.normalizeState({
    ok: true, me: 'PC1', rev: 5,
    tabs: [{ id: 't1', name: 'A', peer: '1.2.3.4:8080', messages: [
      { id: 'm1', from: 'PC2', text: 'hi', ts: 10, out: 0, status: null }
    ] }]
  });
  assert.equal(st.me, 'PC1');
  assert.equal(st.rev, 5);
  assert.equal(st.tabs.length, 1);
  assert.equal(st.tabs[0].messages[0].out, false);
  assert.equal(st.tabs[0].messages[0].status, '');
  assert.equal(st.tabs[0].messages[0].text, 'hi');
  assert.equal(st.tabs[0].messages[0].kind, 'text');
  assert.equal(st.tabs[0].messages[0].size, 0);
  const img = view.normalizeState({
    ok: true, rev: 6,
    tabs: [{ id: 't1', messages: [
      { id: 'm2', kind: 'image', mime: 'image/png', name: 'shot.png', size: '2048', has_file: true, out: 1 }
    ] }]
  });
  const im = img.tabs[0].messages[0];
  assert.equal(im.kind, 'image');
  assert.equal(im.mime, 'image/png');
  assert.equal(im.name, 'shot.png');
  assert.equal(im.size, 2048);
  assert.equal(im.hasFile, true);
  assert.equal(view.formatSize(0), '');
  assert.equal(view.formatSize(512), '512 B');
  assert.equal(view.formatSize(2048), '2 KB');
  assert.equal(view.formatSize(2.5 * 1024 * 1024), '2.5 MB');
  const empty = view.normalizeState(null);
  assert.deepEqual(empty, { ok: false, me: '', rev: 0, tabs: [] });
});

test('chat.html wires up tabs, composer, key and API endpoints', () => {
  const html = fs.readFileSync(path.join(__dirname, '..', 'chat.html'), 'utf8');
  assert.match(html, /<script src="\/chat-view\.js"><\/script>/);
  assert.match(html, /id="tabs"/);
  assert.match(html, /id="tabName"/);
  assert.match(html, /id="tabPeer"/);
  assert.match(html, /id="msgs"/);
  assert.match(html, /id="input"/);
  assert.match(html, /id="btnSend"/);
  assert.match(html, /\/manager\/chat\/send/);
  assert.match(html, /\/manager\/chat\/tab/);
  assert.match(html, /\/manager\/chat\/delete/);
  assert.match(html, /\/manager\/chat\/file/);
  assert.match(html, /id="btnPaste"/);
  assert.match(html, /kind:"image"/);
  assert.match(html, /function copyMsg\(/);
  assert.match(html, /function deleteMsg\(/);
  assert.match(html, /Удалить сообщение/);
  assert.match(html, /localStorage\.getItem\("strata_key"\)/);
  assert.match(html, /localStorage\.setItem\("strata_key"/);
  assert.match(html, /chat-view\.js/);
  assert.ok(html.includes('href="/dash"'));
  const src = fs.readFileSync(path.join(__dirname, '..', 'chat-view.js'), 'utf8');
  assert.doesNotMatch(src, /\bdocument\b/);
  assert.doesNotMatch(src, /\bwindow\b/);
  assert.doesNotMatch(src, /\blocalStorage\b/);
});
