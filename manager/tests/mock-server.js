/* Visual harness for manager/dashboard.html.
 *
 * Serves the real dashboard and dashboard-view.js with mocked manager/engine
 * endpoints, so every transition can be inspected without starting an engine:
 *
 *   node manager/tests/mock-server.js
 *   http://127.0.0.1:18091/dash?state=running|loading|unloading|stopped|stop-pending
 */
'use strict';

const http = require('node:http');
const fs = require('node:fs');
const path = require('node:path');

const ROOT = path.resolve(__dirname, '..');
const PORT = Number(process.env.STRATA_MOCK_PORT || 18091);
const PRESET = 'qwen4-ud-q8-512k';
const CANON = 'qwen4-35b-a3b-ud-q8_k_xl';
let current = 'running';

function stateFor(kind) {
  const now = Math.floor(Date.now() / 1000);
  const base = {
    ok: true, public_port: 8080, engine_port: 8081, router: true,
    loaded_preset: '', custom: false, wanted: '', active: '',
    phase: '', phase_preset: '', phase_seconds: 0, stop_pending: false, swap_running: false,
    engine_state: 'idle', loaded_model: '', context: 0, image: false,
    selected: PRESET, idle_enabled: true, idle_minutes: 30, inflight: 0,
    warm: true, warmup_s: 9, error: '', manager_mib: 23.7,
    decode_last: 0, prefill_last: 0, decode_now: 0,
    host_pid: 6408, server_pid: 7752, profile: 'launch-' + PRESET, config_profile: '',
    gpus: [{ name: 'NVIDIA GeForce GTX 1080 Ti', mem_used: 10500 * 1048576, mem_total: 11264 * 1048576, util: 78, temp: 62 }],
    ram_used: 39 * 1073741824, ram_total: 64 * 1073741824, cpu: 12.4,
    log: ['02:47:49  switch did not finish for ' + PRESET, '02:47:41  router on :8080 -> engine :8081']
  };
  if (kind === 'running') {
    base.loaded_preset = PRESET;
    base.loaded_model = CANON;
    base.context = 524288;
    base.image = true;
  } else if (kind === 'loading') {
    base.phase = 'loading';
    base.phase_preset = PRESET;
    base.phase_seconds = 42;
    base.swap_running = true;
    base.active = PRESET;
    base.wanted = PRESET;
    base.engine_state = 'starting';
  } else if (kind === 'unloading') {
    base.loaded_preset = PRESET;
    base.loaded_model = CANON;
    base.context = 524288;
    base.image = true;
    base.phase = 'unloading';
    base.phase_preset = PRESET;
    base.phase_seconds = 7;
    base.stop_pending = true;
    base.swap_running = true;
    base.engine_state = 'stopping';
  } else if (kind === 'stop-pending') {
    base.phase = 'loading';
    base.phase_preset = PRESET;
    base.phase_seconds = 12;
    base.stop_pending = true;
    base.swap_running = true;
    base.active = PRESET;
    base.wanted = PRESET;
    base.engine_state = 'starting';
  }
  base.time = now;
  return base;
}

function models() {
  return {
    object: 'list',
    data: [
      { id: '1080ti-gyro-s-k8v4-256k', object: 'model', meta: { n_ctx: 262144, preset: '1080ti-gyro-s-k8v4-256k', name: 'Gyro-S uncensored 256k k8v4 vision-cpu (GTX 1080 Ti only)' }, architecture: { input_modalities: ['text', 'image'] } },
      { id: PRESET, object: 'model', meta: { n_ctx: 524288, preset: PRESET, name: 'Qwen4-35B-A3B UD-Q8_K_XL 512k MTP vision-cpu (GTX 1080 Ti)' }, architecture: { input_modalities: ['text', 'image'] } },
      { id: '1080ti-gyro-m-uncensored-k8v4-1m', object: 'model', meta: { n_ctx: 1048576, preset: '1080ti-gyro-m-uncensored-k8v4-1m', name: 'Gyro-M uncensored 1m k8v4 vision-cpu (GTX 1080 Ti only)' }, architecture: { input_modalities: ['text', 'image'] } },
      { id: 'qwen4-ud-q8-256k', object: 'model', meta: { n_ctx: 262144, preset: 'qwen4-ud-q8-256k', name: 'Qwen4-35B-A3B UD-Q8_K_XL 256k MTP vision-cpu (GTX 1080 Ti)' }, architecture: { input_modalities: ['text', 'image'] } }
    ]
  };
}

function metrics() {
  const now = Math.floor(Date.now() / 1000);
  const live = current === 'running' || current === 'unloading'
    ? { state: 'idle', generated: 12, prompt_total: 1801, prompt_read: 1801, prompt_tokens: 1801, reused: 0, max_tokens: 160, tok_s: 22.4, prefill_tok_s_mean: 190.2 }
    : { state: 'unloaded' };
  return {
    time: now,
    engine: { model: CANON, max_context: 524288, version: '0.1.77', expert_slots: 72, expert_cache_mib: 9300 },
    live: live,
    hardware: { gpu_util: 78, gpu_mem_used: 10500 * 1048576, gpu_mem_total: 11264 * 1048576, gpu_temp: 62, gpu_power: 249, gpu_power_limit: 250, gpu_pcie_gen: 3, gpu_pcie_width: 16, gpu_pcie_rx_mb: 210, cpu: 12.4, disk_read_mb: 3.2, disk_write_mb: 1.1, ram_used: 39 * 1073741824, ram_total: 64 * 1073741824, gpu_name: 'NVIDIA GeForce GTX 1080 Ti' },
    hardware_static: { gpu_name: 'NVIDIA GeForce GTX 1080 Ti', cores: 8, threads: 16 },
    totals: { since: now - 3600, requests: 3, prompt_tokens: 5400, reused: 1800, output_tokens: 420, prompt_ms: 19000, decode_ms: 18000, drafts_offered: 40, drafts_accepted: 31 },
    history: { tok_s: [18.2, 20.1, 22.4], prefill_tok_s_mean: [150.2, 180.5, 190.2] },
    requests: [{ time: now - 30, finish: 'stop', prompt_tokens: 1801, prompt_read: 1801, reused: 0, output_tokens: 140, prompt_ms: 9000, decode_ms: 6000, drafts_offered: 20, drafts_accepted: 16, duration_s: 15.1, hit_rate: 0.91 }],
    conversation_cache: { requests: 3, requests_reused: 2, parked: 1, slots: 4, budget_mib: 2048, bytes: 512 * 1048576, last_prompt: 1801, last_reused: 1500, prompt_tokens: 5400, reused_tokens: 1800, parks: 1, restores: 1 }
  };
}

function send(res, code, type, body) {
  res.writeHead(code, { 'Content-Type': type + '; charset=utf-8', 'Cache-Control': 'no-store' });
  res.end(body);
}

function json(res, value) {
  send(res, 200, 'application/json', JSON.stringify(value));
}

const server = http.createServer((req, res) => {
  const url = new URL(req.url, 'http://127.0.0.1');
  if (url.pathname === '/dash' || url.pathname === '/') {
    const wanted = url.searchParams.get('state');
    if (wanted) current = wanted;
    send(res, 200, 'text/html', fs.readFileSync(path.join(ROOT, 'dashboard.html')));
    return;
  }
  if (url.pathname === '/dashboard-view.js') {
    send(res, 200, 'text/javascript', fs.readFileSync(path.join(ROOT, 'dashboard-view.js')));
    return;
  }
  if (url.pathname === '/harness' || url.pathname === '/harness/') {
    send(res, 200, 'text/html', fs.readFileSync(path.join(ROOT, 'harness.html')));
    return;
  }
  if (url.pathname === '/harness-view.js') {
    send(res, 200, 'text/javascript', fs.readFileSync(path.join(ROOT, 'harness-view.js')));
    return;
  }
  if (url.pathname === '/manager/harness') {
    json(res, {
      ok: true, public_port: 8080, base_url: 'http://localhost:8080/v1', api_key: 'sk-strata-mock',
      groups: [{ name: '1080 Ti', default: PRESET, items: [PRESET, '1080ti-gyro-m-uncensored-k8v4-1m'] }],
      models: [
        { id: PRESET, preset: PRESET, canonical: CANON, name: 'Qwen4 512k', context: 524288, image: true },
        { id: '1080ti-gyro-m-uncensored-k8v4-1m', preset: '1080ti-gyro-m-uncensored-k8v4-1m', canonical: 'qwen3.8-flash-next-gyro-gyro-m', name: 'Gyro-M 1M', context: 1048576, image: true }
      ]
    });
    return;
  }
  if (url.pathname === '/manager/state') { json(res, stateFor(current)); return; }
  if (url.pathname === '/v1/models') { json(res, models()); return; }
  if (url.pathname === '/metrics') { json(res, metrics()); return; }
  if (url.pathname === '/manager/sampling') { json(res, {}); return; }
  if (url.pathname === '/settings') { json(res, { defaults: {}, shared: false }); return; }
  send(res, 404, 'application/json', JSON.stringify({ error: 'not found' }));
});

server.listen(PORT, '127.0.0.1', () => {
  console.log('mock dashboard: http://127.0.0.1:' + PORT + '/dash?state=running');
});
