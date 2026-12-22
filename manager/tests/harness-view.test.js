/* Tests for manager/harness-view.js and the /harness page assets.
 *
 * Run: node --test manager/tests/harness-view.test.js
 */
'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const view = require('../harness-view.js');

function sample() {
  return {
    ok: true,
    public_port: 8080,
    base_url: 'http://localhost:8080/v1',
    api_key: 'sk-strata-test',
    groups: [
      { name: '1080 Ti', default: 'qwen4-ud-q8-256k', items: ['qwen4-ud-q8-256k', 'gyro-m-256k', 'missing-model', 'qwen4-ud-q8-256k'] },
      { name: 'Other', default: 'other-model', items: ['other-model'] }
    ],
    models: [
      { id: 'qwen4-ud-q8-256k', preset: 'qwen4-ud-q8-256k', canonical: 'qwen4-35b-a3b-ud-q8_k_xl', name: 'Qwen4 256k', context: 262144, image: true },
      { id: 'gyro-m-256k', preset: 'gyro-m-256k', canonical: 'qwen3.8-flash-next-gyro-gyro-m', name: 'Gyro-M 256k', context: 262144, image: false },
      { id: 'other-model', preset: 'other-model', canonical: 'other', name: 'Other 1M', context: 1048576, image: true }
    ]
  };
}

test('provider keys are exactly the selected group models in group order', () => {
  const data = sample();
  const provider = view.buildProvider(data, '1080 Ti');
  assert.deepEqual(Object.keys(provider.models), ['qwen4-ud-q8-256k', 'gyro-m-256k']);
  assert.equal(provider.settings.apiKey, 'sk-strata-test');
  assert.equal(provider.settings.baseURL, 'http://localhost:8080/v1');
  assert.equal(provider.package, 'aisdk:@ai-sdk/openai-compatible');
  assert.equal(provider.compatibility.reasoningField, 'reasoning_content');
  assert.equal(provider.compatibility.maxTokensField, 'max_tokens');
});

test('model entry maps context, image and reasoning variants', () => {
  const data = sample();
  const provider = view.buildProvider(data, '1080 Ti');
  const q = provider.models['qwen4-ud-q8-256k'];
  assert.equal(q.name, 'Qwen4 256k');
  assert.deepEqual(q.capabilities.input, ['text', 'image']);
  assert.equal(q.capabilities.tools, true);
  assert.deepEqual(q.capabilities.output, ['text']);
  assert.deepEqual(q.capabilities.reasoning, { supported: true });
  assert.equal(q.limit.context, 262144);
  assert.equal(q.limit.output, 8192);
  assert.deepEqual(q.variants.map((v) => v.id), ['none', 'low', 'high', 'xhigh'],
    'Qwen4 has no medium variant: the chat template treats medium as high');
  assert.deepEqual(q.variants[0].body, { reasoning_effort: 'none' });

  const g = provider.models['gyro-m-256k'];
  assert.deepEqual(g.capabilities.input, ['text'], 'text-only model must not advertise image input');
  assert.deepEqual(g.variants.map((v) => v.id), ['none', 'low', 'medium', 'high', 'xhigh']);
  assert.deepEqual(g.variants[2].body, { reasoning_effort: 'medium' });
});

test('provider JSON is a valid strata_engine fragment', () => {
  const data = sample();
  const text = view.buildProviderJson(data, 'Other');
  assert.ok(text.endsWith('\n'));
  const parsed = JSON.parse(text);
  assert.deepEqual(Object.keys(parsed), ['strata_engine']);
  assert.deepEqual(Object.keys(parsed.strata_engine.models), ['other-model']);
  assert.equal(parsed.strata_engine.models['other-model'].limit.context, 1048576);
  assert.deepEqual(parsed.strata_engine, view.buildProvider(data, 'Other'));
});

test('base URL and port fall back when the manager payload omits them', () => {
  const data = { groups: [{ name: 'G', default: 'a', items: ['a'] }], models: [{ id: 'a', name: 'A', context: 1024, image: false }] };
  const provider = view.buildProvider(data, 'G');
  assert.equal(provider.settings.baseURL, 'http://localhost:8080/v1');
  assert.equal(provider.settings.apiKey, '');
  assert.equal(provider.name, 'Strata manager (8080) - Qwen4 / Gyro-M');
});

test('custom host/IP from the page replaces baseURL in JSON and instructions', () => {
  const data = sample();
  assert.equal(view.baseUrl(data, '100.112.148.4'), 'http://100.112.148.4:8080/v1');
  assert.equal(view.baseUrl(data, ' 100.112.148.4 '), 'http://100.112.148.4:8080/v1');
  assert.equal(view.baseUrl(data, '100.112.148.4:9000'), 'http://100.112.148.4:9000/v1');
  assert.equal(view.baseUrl(data, 'http://my-host:8080/v1/'), 'http://my-host:8080/v1');
  assert.equal(view.baseUrl(data, ''), 'http://localhost:8080/v1', 'empty falls back to the manager default');

  const provider = view.buildProvider(data, '1080 Ti', null, '100.112.148.4');
  assert.equal(provider.settings.baseURL, 'http://100.112.148.4:8080/v1');
  const parsed = JSON.parse(view.buildProviderJson(data, '1080 Ti', null, '100.112.148.4'));
  assert.equal(parsed.strata_engine.settings.baseURL, 'http://100.112.148.4:8080/v1');
  assert.doesNotMatch(view.buildProviderJson(data, '1080 Ti', null, '100.112.148.4'), /localhost/);

  const text = view.buildInstructions(data, '1080 Ti', null, '100.112.148.4');
  assert.match(text, /baseURL — http:\/\/100\.112\.148\.4:8080\/v1/);
  assert.doesNotMatch(text, /localhost/);
  const marker = 'Блок для providers.strata_engine:\n\n';
  const block = JSON.parse(text.slice(text.indexOf(marker) + marker.length));
  assert.equal(block.strata_engine.settings.baseURL, 'http://100.112.148.4:8080/v1');
});

test('unknown group falls back to the first group; empty data does not throw', () => {
  const data = sample();
  assert.equal(view.findGroup(data, 'Nope').name, '1080 Ti');
  assert.deepEqual(view.modelsInGroup(data, 'Nope').map((m) => m.id), ['qwen4-ud-q8-256k', 'gyro-m-256k']);
  assert.deepEqual(Object.keys(view.buildProvider(data, 'Nope').models), ['qwen4-ud-q8-256k', 'gyro-m-256k']);

  const empty = view.buildProvider({}, '');
  assert.deepEqual(empty.models, {});
  const text = view.buildInstructions({}, '');
  assert.match(text, /ничего не выбрано/);
  assert.match(text, /"strata_engine"/);
});

test('selected ids keep only ticked models, in group order', () => {
  const data = sample();
  assert.deepEqual(view.selectedModels(data, '1080 Ti', ['gyro-m-256k']).map((m) => m.id), ['gyro-m-256k']);
  assert.deepEqual(view.selectedModels(data, '1080 Ti', ['gyro-m-256k', 'qwen4-ud-q8-256k']).map((m) => m.id),
    ['qwen4-ud-q8-256k', 'gyro-m-256k'], 'always in group order');
  assert.deepEqual(view.selectedModels(data, '1080 Ti', []).map((m) => m.id), []);
  assert.deepEqual(view.selectedModels(data, '1080 Ti', ['other-model', 'missing-model']).map((m) => m.id), [],
    'ids outside the selected group are ignored');
  assert.deepEqual(view.selectedModels(data, '1080 Ti', null).map((m) => m.id),
    ['qwen4-ud-q8-256k', 'gyro-m-256k'], 'null/omitted selection means the whole group');

  const provider = view.buildProvider(data, '1080 Ti', ['gyro-m-256k']);
  assert.deepEqual(Object.keys(provider.models), ['gyro-m-256k']);
  const parsed = JSON.parse(view.buildProviderJson(data, '1080 Ti', ['qwen4-ud-q8-256k']));
  assert.deepEqual(Object.keys(parsed.strata_engine.models), ['qwen4-ud-q8-256k']);
});

test('instructions follow the ticked selection and fall back when the default is unticked', () => {
  const data = sample();
  const text = view.buildInstructions(data, '1080 Ti', ['gyro-m-256k']);
  assert.match(text, /Модели для импорта \(1 из группы «1080 Ti»\)/);
  assert.match(text, /- gyro-m-256k —/);
  assert.doesNotMatch(text, /- qwen4-ud-q8-256k —/, 'unticked model must not be listed as imported');
  assert.match(text, /Ожидаемые ключи моделей:\n   - gyro-m-256k\n/);
  assert.match(text, /По умолчанию: gyro-m-256k/);
  assert.match(text, /strata_engine\/gyro-m-256k#high/);
  const marker = 'Блок для providers.strata_engine:\n\n';
  const parsed = JSON.parse(text.slice(text.indexOf(marker) + marker.length));
  assert.deepEqual(Object.keys(parsed.strata_engine.models), ['gyro-m-256k']);

  const none = view.buildInstructions(data, '1080 Ti', []);
  assert.match(none, /Модели для импорта \(0 из группы «1080 Ti»\)/);
  assert.match(none, /- \(ничего не выбрано\)/);
  assert.match(none, /По умолчанию: —/);
  const noneJson = JSON.parse(none.slice(none.indexOf(marker) + marker.length));
  assert.deepEqual(noneJson.strata_engine.models, {});
});

test('instructions are self-contained: group, models, default, JSON block and hints', () => {
  const data = sample();
  const text = view.buildInstructions(data, '1080 Ti');
  assert.match(text, /группы «1080 Ti»/);
  assert.match(text, /opencode\.json/);
  assert.match(text, /http:\/\/localhost:8080\/v1/);
  assert.match(text, /qwen4-ud-q8-256k/);
  assert.match(text, /gyro-m-256k/);
  assert.doesNotMatch(text, /other-model/, 'models of another group must not leak into the instruction');
  assert.doesNotMatch(text, /missing-model/);
  assert.match(text, /Модели для импорта \(2 из группы «1080 Ti»\)/);
  assert.match(text, /По умолчанию: qwen4-ud-q8-256k/);
  assert.match(text, /reasoning_effort: Qwen4/);
  assert.match(text, /strata_engine\/qwen4-ud-q8-256k#high/);

  const marker = 'Блок для providers.strata_engine:\n\n';
  const at = text.indexOf(marker);
  assert.ok(at >= 0, 'instruction must carry the paste-ready JSON block');
  const block = text.slice(at + marker.length);
  const parsed = JSON.parse(block);
  assert.deepEqual(Object.keys(parsed.strata_engine.models), ['qwen4-ud-q8-256k', 'gyro-m-256k']);
});

test('instruction default falls back to first model when group default is absent', () => {
  const data = sample();
  data.groups[0].default = 'not-in-group';
  assert.equal(view.defaultModelId(data, '1080 Ti'), 'qwen4-ud-q8-256k');
  assert.match(view.buildInstructions(data, '1080 Ti'), /По умолчанию: qwen4-ud-q8-256k/);
});

test('harness.html and the dashboard wire up the page, the checklist and copy buttons', () => {
  const html = fs.readFileSync(path.join(__dirname, '..', 'harness.html'), 'utf8');
  assert.match(html, /<script src="\/harness-view\.js"><\/script>/);
  assert.match(html, /id="groupSel"/);
  assert.match(html, /id="hostInput"/);
  assert.match(html, /strata_harness_host/);
  assert.match(html, /HarnessView\.buildProviderJson\(DATA, name, ids, HOST\)/);
  assert.match(html, /HarnessView\.buildInstructions\(DATA, name, ids, HOST\)/);
  assert.match(html, /id="modelPick"/);
  assert.match(html, /id="pickAll"/);
  assert.match(html, /id="pickNone"/);
  assert.match(html, /id="pickCount"/);
  assert.match(html, /cb\.type = "checkbox"/);
  assert.match(html, /data-id/);
  assert.match(html, /function selectedIds\(\)/);
  assert.match(html, /id="jsonOut"/);
  assert.match(html, /id="instrOut"/);
  assert.match(html, /id="copyJson"/);
  assert.match(html, /id="copyInstr"/);
  assert.match(html, /localStorage\.getItem\("strata_key"\)/);
  assert.match(html, /localStorage\.setItem\("strata_key"/);
  assert.match(html, /\/manager\/harness/);
  assert.match(html, /href="\/dash"/);
  assert.match(html, /navigator\.clipboard/);
  assert.match(html, /execCommand\("copy"\)/);
  for (const id of ['copyJson', 'copyInstr']) {
    const onclick = html.match(new RegExp('onclick="copyBlock\\(\'(jsonOut|instrOut)\',\'' + id + '\'\\)"'));
    assert.ok(onclick, 'copy button ' + id + ' must call copyBlock');
  }
  const dash = fs.readFileSync(path.join(__dirname, '..', 'dashboard.html'), 'utf8');
  const heroAt = dash.indexOf('<div class="card hero"');
  const chatAt = dash.indexOf('href="/chat"');
  const linkAt = dash.indexOf('href="/harness"');
  assert.ok(heroAt > 0 && chatAt > 0 && chatAt < heroAt,
    'the Chat button must sit in the top bar');
  assert.ok(linkAt > 0 && linkAt < heroAt,
    'the Harness button must sit in the top bar next to Chat and the clock');
  assert.match(dash, /Импортировать в Harness/);
});

test('harness-view.js has no DOM access (Node-safe pure module)', () => {
  const src = fs.readFileSync(path.join(__dirname, '..', 'harness-view.js'), 'utf8');
  assert.doesNotMatch(src, /\bdocument\b/);
  assert.doesNotMatch(src, /\bwindow\b/);
  assert.doesNotMatch(src, /\blocalStorage\b/);
});
