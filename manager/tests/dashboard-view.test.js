/* Tests for manager/dashboard-view.js.
 *
 * Run: node --test manager/tests/dashboard-view.test.js
 */
'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const view = require('../dashboard-view.js');

function state(extra) {
  return Object.assign({
    ok: true,
    loaded_preset: '',
    loaded_model: '',
    context: 0,
    image: false,
    active: '',
    wanted: '',
    swap_running: false,
    phase: '',
    phase_preset: '',
    phase_seconds: 0,
    stop_pending: false,
    engine_state: '',
    log: []
  }, extra || {});
}

test('stopped engine: neutral state, no raw log line in the strip', () => {
  const s = state({ log: ['02:47:49  switch did not finish for qwen4-ud-q8-512k'] });
  assert.equal(view.mode(s), 'STOPPED');
  const strip = view.swapView(s);
  assert.equal(strip.kind, 'stopped');
  assert.equal(strip.text, 'Движок остановлен');
  assert.ok(!strip.text.includes('switch did not finish'), 'strip must not reuse log text');
  assert.equal(view.hero(s).model, 'engine stopped');
});

test('loaded engine: RUNNING and no swap animation', () => {
  const s = state({ loaded_preset: 'qwen4-ud-q8-512k', loaded_model: 'qwen4-35b-a3b-ud-q8_k_xl', context: 524288 });
  assert.equal(view.mode(s), 'RUNNING');
  const strip = view.swapView(s);
  assert.equal(strip.kind, 'running');
  assert.equal(strip.anim, false);
  assert.match(strip.text, /qwen4-ud-q8-512k/);
  assert.equal(view.hero(s).label, 'Сейчас запущено');
  assert.equal(view.hero(s).ctx, '512K');
});

test('loading model: LOADING with elapsed seconds', () => {
  const s = state({ phase: 'loading', phase_preset: 'qwen4-ud-q8-512k', phase_seconds: 42, swap_running: true, active: 'qwen4-ud-q8-512k' });
  assert.equal(view.mode(s), 'LOADING');
  const strip = view.swapView(s);
  assert.equal(strip.kind, 'loading');
  assert.equal(strip.anim, true);
  assert.equal(strip.text, 'Загрузка qwen4-ud-q8-512k · 42 с');
  assert.equal(view.hero(s).model, 'загрузка qwen4-ud-q8-512k · 42 с');
  assert.equal(view.modelState('qwen4-ud-q8-512k', s), 'load');
  assert.equal(view.modelState('1080ti-gyro-s-k8v4-256k', s), 'idle');
});

test('unloading model: UNLOADING with its own preset and elapsed seconds', () => {
  const s = state({
    loaded_preset: 'qwen4-ud-q8-512k', loaded_model: 'qwen4-35b-a3b-ud-q8_k_xl', context: 524288,
    phase: 'unloading', phase_preset: 'qwen4-ud-q8-512k', phase_seconds: 7, swap_running: true, stop_pending: true
  });
  assert.equal(view.mode(s), 'UNLOADING');
  assert.equal(view.isRunning(s), false, 'the model is no longer "running" while it unloads');
  const strip = view.swapView(s);
  assert.equal(strip.kind, 'unloading');
  assert.equal(strip.anim, true);
  assert.equal(strip.text, 'Выгрузка qwen4-ud-q8-512k · 7 с');
  const hero = view.hero(s);
  assert.equal(hero.label, 'Сейчас выгружается');
  assert.match(hero.model, /^выгрузка qwen4-ud-q8-512k/);
  assert.equal(hero.canon, 'qwen4-35b-a3b-ud-q8_k_xl');
  assert.equal(view.modelState('qwen4-ud-q8-512k', s), 'unload');
});

test('stop requested during a load: loading text says what happens next', () => {
  const s = state({
    phase: 'loading', phase_preset: 'qwen4-ud-q8-512k', phase_seconds: 12,
    swap_running: true, active: 'qwen4-ud-q8-512k', stop_pending: true
  });
  const strip = view.swapView(s);
  assert.equal(view.mode(s), 'LOADING');
  assert.equal(strip.text, 'Загрузка qwen4-ud-q8-512k · 12 с · затем выгрузка');
});

test('stop accepted before the worker starts: STOPPING', () => {
  const s = state({ stop_pending: true });
  assert.equal(view.mode(s), 'STOPPING');
  assert.equal(view.swapView(s).text, 'Остановка запрошена · ожидание');
  assert.equal(view.hero(s).model, 'остановка запрошена');
});

test('old manager state without phase still renders as a load', () => {
  const s = state({ swap_running: true, active: '1080ti-gyro-s-k8v4-256k' });
  assert.equal(view.mode(s), 'LOADING');
  assert.equal(view.swapView(s).text, 'Загрузка 1080ti-gyro-s-k8v4-256k');
});

test('queued request is counted, the claimed transition is not', () => {
  assert.equal(view.queueCount(state({ wanted: 'qwen4-ud-q8-512k', loaded_preset: 'qwen4-ud-q8-512k' })), 0);
  assert.equal(view.queueCount(state({ phase: 'loading', phase_preset: 'a', wanted: 'a' })), 0);
  assert.equal(view.queueCount(state({ phase: 'loading', phase_preset: 'a', wanted: 'b' })), 1);
  assert.equal(view.queueCount(state({ wanted: 'b', loaded_preset: 'a' })), 1);
});

test('seconds are never negative and missing seconds stay hidden', () => {
  assert.equal(view.swapView(state({ phase: 'loading', phase_preset: 'a', phase_seconds: -3 })).text, 'Загрузка a');
  assert.equal(view.swapView(state({ phase: 'loading', phase_preset: 'a', phase_seconds: 0 })).text, 'Загрузка a');
  assert.equal(view.swapView(state({ phase: 'unloading', phase_preset: 'a', phase_seconds: 1.9 })).text, 'Выгрузка a · 1 с');
});

test('a model switch does not paint the old preset as RUNNING', () => {
  const loading = state({
    loaded_preset: 'A', loaded_model: 'canon-a', context: 1024,
    phase: 'loading', phase_preset: 'B', swap_running: true, active: 'B'
  });
  assert.equal(view.mode(loading), 'LOADING');
  assert.equal(view.isRunning(loading), false, 'old A must not be RUNNING while B loads');
  assert.equal(view.modelState('A', loading), 'idle');
  assert.equal(view.modelState('B', loading), 'load');

  const unloading = state({
    loaded_preset: 'A', loaded_model: 'canon-a', context: 1024,
    phase: 'unloading', phase_preset: 'A', swap_running: true, stop_pending: true
  });
  assert.equal(view.isRunning(unloading), false);
  assert.equal(view.modelState('A', unloading), 'unload');
});

test('dashboard remembers the remote key per browser origin and saves on Enter', () => {
  const html = fs.readFileSync(path.join(__dirname, '..', 'dashboard.html'), 'utf8');
  assert.match(html, /localStorage\.getItem\("strata_key"\)/);
  assert.match(html, /localStorage\.setItem\("strata_key"/);
  assert.match(html, /onkeydown="if\(event\.key==='Enter'\)/);
  assert.match(html, /Ключ не подошёл/);
  assert.match(html, /id="keyLabel"/);
  assert.doesNotMatch(html, /bar\.querySelector\("span"\)/);
});

test('dashboard.html uses the shared view-model instead of pasting the log line', () => {
  const html = fs.readFileSync(path.join(__dirname, '..', 'dashboard.html'), 'utf8');
  assert.match(html, /<script src="\/dashboard-view\.js"><\/script>/);
  assert.match(html, /DashboardView\.swapView\(s\)/);
  assert.doesNotMatch(html, /Свап не идёт/);
  assert.doesNotMatch(html, /swap\.textContent = "Загрузка "/, 'strip must come from the view-model');
});
