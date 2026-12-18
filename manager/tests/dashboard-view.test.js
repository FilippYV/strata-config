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

test('model cards are grouped by model, smallest context first inside each group', () => {
  const models = [
    { id: 'qwen4-ud-q8-512k', meta: { n_ctx: 524288, name: 'Qwen4-35B-A3B UD-Q8_K_XL 512k MTP vision-cpu (GTX 1080 Ti)' } },
    { id: '1080ti-gyro-m-uncensored-k8v4-1m', meta: { n_ctx: 1048576, name: 'Gyro-M uncensored 1m k8v4 vision-cpu (GTX 1080 Ti only)' } },
    { id: 'qwen4-ud-q8-128k', meta: { n_ctx: 131072, name: 'Qwen4-35B-A3B UD-Q8_K_XL 128k MTP vision-cpu (GTX 1080 Ti)' } },
    { id: 'qwen4-fable5-q8-256k', meta: { n_ctx: 262144, name: 'Qwen4-35B-A3B Fable-5 Q8_0 256k vision-cpu (GTX 1080 Ti)' } },
    { id: 'qwen4-ud-q8-256k', meta: { n_ctx: 262144, name: 'Qwen4-35B-A3B UD-Q8_K_XL 256k MTP vision-cpu (GTX 1080 Ti)' } },
    { id: 'qwen4-ud-q8-1m', meta: { n_ctx: 1048576, name: 'Qwen4-35B-A3B UD-Q8_K_XL 1m MTP vision-cpu (GTX 1080 Ti)' } },
    { id: 'qwen4-fable5-q8-128k', meta: { n_ctx: 131072, name: 'Qwen4-35B-A3B Fable-5 Q8_0 128k vision-cpu (GTX 1080 Ti)' } },
    { id: '1080ti-gyro-m-uncensored-k8v4-256k', meta: { n_ctx: 262144, name: 'Gyro-M uncensored 256k k8v4 vision-cpu (GTX 1080 Ti only)' } },
    { id: 'qwen4-fable5-q8-512k', meta: { n_ctx: 524288, name: 'Qwen4-35B-A3B Fable-5 Q8_0 512k vision-cpu (GTX 1080 Ti)' } },
    { id: 'qwen4-fable5-q8-1m', meta: { n_ctx: 1048576, name: 'Qwen4-35B-A3B Fable-5 Q8_0 1m vision-cpu (GTX 1080 Ti)' } },
    { id: '1080ti-gyro-m-uncensored-k8v4-128k', meta: { n_ctx: 131072, name: 'Gyro-M uncensored 128k k8v4 vision-cpu (GTX 1080 Ti only)' } },
    { id: '1080ti-gyro-m-uncensored-k8v4-512k', meta: { n_ctx: 524288, name: 'Gyro-M uncensored 512k k8v4 vision-cpu (GTX 1080 Ti only)' } }
  ];
  const groups = view.groupModels(models);
  assert.deepEqual(groups.map((g) => g.key),
    ['qwen4-ud-q8', '1080ti-gyro-m-uncensored-k8v4', 'qwen4-fable5-q8']);
  assert.deepEqual(groups[0].items.map((m) => m.id),
    ['qwen4-ud-q8-128k', 'qwen4-ud-q8-256k', 'qwen4-ud-q8-512k', 'qwen4-ud-q8-1m']);
  assert.deepEqual(groups[1].items.map((m) => m.id),
    ['1080ti-gyro-m-uncensored-k8v4-128k', '1080ti-gyro-m-uncensored-k8v4-256k',
     '1080ti-gyro-m-uncensored-k8v4-512k', '1080ti-gyro-m-uncensored-k8v4-1m']);
  assert.deepEqual(groups[2].items.map((m) => m.id),
    ['qwen4-fable5-q8-128k', 'qwen4-fable5-q8-256k', 'qwen4-fable5-q8-512k', 'qwen4-fable5-q8-1m']);
  assert.equal(groups[0].title, 'Qwen4-35B-A3B UD-Q8_K_XL MTP vision-cpu (GTX 1080 Ti)');
  assert.equal(groups[1].title, 'Gyro-M uncensored k8v4 vision-cpu (GTX 1080 Ti only)');
  assert.equal(groups[2].title, 'Qwen4-35B-A3B Fable-5 Q8_0 vision-cpu (GTX 1080 Ti)');
});

test('model grouping handles missing names, unknown context and duplicates', () => {
  const groups = view.groupModels([
    null,
    { id: 'gyro-s-256k', meta: { n_ctx: 262144 } },
    { id: 'gyro-s-unknown' },                                   // no n_ctx
    { id: 'gyro-s-128k', meta: { n_ctx: 131072 } },
    { id: 'custom-model', meta: { name: 'No context here' } },
    { id: 'gyro-s-256k', meta: { n_ctx: 262144 } }              // duplicate id stays in the list
  ]);
  assert.deepEqual(groups.map((g) => g.key), ['gyro-s', 'gyro-s-unknown', 'custom-model']);
  assert.deepEqual(groups[0].items.map((m) => m.id), ['gyro-s-128k', 'gyro-s-256k', 'gyro-s-256k']);
  assert.equal(groups[0].title, 'gyro-s', 'without meta.name the model key is the title');
  assert.equal(groups[2].items[0].id, 'custom-model');
  assert.deepEqual(view.groupModels([]), []);
  assert.deepEqual(view.groupModels(null), []);
});

test('modelBaseId strips only a trailing context token; ctxLabel formats contexts', () => {
  assert.equal(view.modelBaseId('qwen4-ud-q8-256k'), 'qwen4-ud-q8');
  assert.equal(view.modelBaseId('qwen4-fable5-q8-1m'), 'qwen4-fable5-q8');
  assert.equal(view.modelBaseId('1080ti-gyro-m-uncensored-k8v4-128k'), '1080ti-gyro-m-uncensored-k8v4');
  assert.equal(view.modelBaseId('qwen4-fable5-Q8-512K'), 'qwen4-fable5-Q8');
  assert.equal(view.modelBaseId('k8v4-model'), 'k8v4-model');
  assert.equal(view.modelBaseId('qwen4-ud-q8_0'), 'qwen4-ud-q8_0');
  assert.equal(view.ctxLabel(131072), '128K');
  assert.equal(view.ctxLabel(262144), '256K');
  assert.equal(view.ctxLabel(524288), '512K');
  assert.equal(view.ctxLabel(1048576), '1M');
  assert.equal(view.ctxLabel(0), '—');
  assert.equal(view.ctxLabel(2048), '2K');
});

test('dashboard renders model groups from the shared view-model', () => {
  const html = fs.readFileSync(path.join(__dirname, '..', 'dashboard.html'), 'utf8');
  assert.match(html, /DashboardView\.groupModels\(models\)/);
  assert.match(html, /DashboardView\.ctxLabel\(ctx\)/);
  assert.doesNotMatch(html, /const order = \["256K","512K","1M"\]/);
  const router = fs.readFileSync(path.join(__dirname, '..', 'router.cs'), 'utf8');
  assert.match(router, /\\"meta\\":\{\\"n_ctx\\":/);
  assert.match(router, /\\"name\\":\\"" \+ Escape\(s\.Name\)/);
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
