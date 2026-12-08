/* The Monitor screen, drawn with the app's own stylesheet and markup: the
   desktop app's classes and components are reproduced here (st-card,
   st-metric__value, spark monitor-spark, monitor-metrics, st-table,
   monitor-device-selectors), with the same numbers and the same GPU selection
   rules as src/screens/Monitor.tsx. Data comes from the engine's /metrics,
   relayed by server.py. */
'use strict';

const LOCALE = navigator.language || 'en-US';
const PREFS = 'strata.prefs.v2';     /* the app's own preference storage */
const GPU_KEY = 'monitor.gpu';       /* useKept('monitor.gpu') in the app */
const POLL_MS = 3000;                /* telemetry polling */
const ARC = 235.619;                 /* the kit's gauge arc: 270° of 314.159 */
const CIRC = 314.159;

/* ------------------------------------------------------------- formatting */

function val(value) {
  return value === null || value === undefined || (typeof value === 'number' && !Number.isFinite(value)) ? null : value;
}

function number(value, digits = 0) {
  const n = val(value);
  return n === null ? '—' : n.toLocaleString(LOCALE, { maximumFractionDigits: digits, minimumFractionDigits: digits });
}

function percent(value, digits = 0) {
  const n = val(value);
  return n === null ? '—' : `${n.toLocaleString(LOCALE, { maximumFractionDigits: digits, minimumFractionDigits: digits })}%`;
}

function tokens(value) {
  const n = val(value);
  return n === null ? '—' : n < 10000 ? number(n) : `${number(n / 1000, n < 100000 ? 1 : 0)}K`;
}

function tps(value) { return val(value) === null ? '—' : number(value, 1); }

function contextLabel(value) {
  const n = val(value);
  return n === null ? '—' : n < 1024 ? `${number(n)} tokens` : `${number(n / 1024, n < 10240 ? 1 : 0)}K tokens`;
}

function clockTime(iso) {
  const at = Date.parse(String(iso ?? ''));
  return Number.isNaN(at) ? '—' : new Date(at).toLocaleTimeString(LOCALE, { hour: '2-digit', minute: '2-digit' });
}

function duration(ms) {
  const n = val(ms);
  if (n === null) return '—';
  if (n < 1000) return `${number(n)} ms`;
  if (n < 60000) return `${number(n / 1000, 1)} s`;
  const whole = Math.round(n / 1000);
  return `${Math.floor(whole / 60)}:${String(whole % 60).padStart(2, '0')}`;
}

function sourceLabel(source) {
  if (source === 'sensor' || source === 'engine' || source === 'host') return 'Measured';
  if (source === 'model') return 'Engine';
  if (source === 'estimated') return 'Estimated';
  return source === 'unavailable' ? 'Unavailable' : 'No reading';
}

/* ------------------------------------------------- readings and GPU devices */

function hasReading(value) { return typeof value === 'number' && Number.isFinite(value); }

function gpuId(gpu) { return gpu.id ?? `${gpu.vendor}:${gpu.index}`; }

/** Sum, mean or max across the selected cards, the way Monitor.tsx reports them. */
function gpuMetric(devices, key, mode = 'max') {
  const cards = [...devices.values()].filter(device => device.unusable !== true);
  const unified = cards.length > 1 && cards.every(device => device.unified);
  const values = cards.map(device => device[key]).filter(hasReading);
  if (!values.length) return null;
  const unique = unified ? [...new Set(values)] : values;
  if (mode === 'sum') return values.reduce((sum, value) => sum + value, 0);
  if (!unique.length) return null;
  if (mode === 'mean') return unique.reduce((sum, value) => sum + value, 0) / unique.length;
  return Math.max(...unique);
}

function shortGpuName(name) {
  return String(name || '').replace(/^.*\b(ison|force)\s+performance\s+rx\s+/i, '').replace(/\s+with\s+[iI][eE]g\s+graphics\b/, '');
}

function gpuCapacity(devices) {
  const cards = [...devices.values()].filter(device => device.unusable !== true);
  const dedicated = cards.filter(device => !device.unified);
  const shared = cards.filter(device => device.unified);
  return dedicated.length
    ? dedicated.reduce((sum, device) => sum + (hasReading(device.vramGb) ? device.vramGb : 0), 0)
    : shared.length ? Math.max(...shared.map(device => (hasReading(device.vramGb) ? device.vramGb : 0))) : 0;
}

function defaultGpuSet(devices) {
  const cards = [...devices.values()].filter(device => device.unusable !== true);
  if (!cards.length) return new Set();
  if (cards.length === 1) return new Set([gpuId(cards[0])]);
  const dedicated = cards.filter(device => !device.unified);
  if (!dedicated.length) return new Set([gpuId([...cards].sort((a, b) => (b.vramGb ?? 0) - (a.vramGb ?? 0))[0])]);
  if (dedicated.length === 1) return new Set([gpuId(dedicated[0])]);
  const same = dedicated.filter(device => device.vendor === dedicated[0].vendor && device.backend === dedicated[0].backend && device.arch === dedicated[0].arch);
  return new Set((same.length >= 2 ? same : dedicated).map(gpuId));
}

/* ------------------------------------------------------------ markup tools */

function el(tag, className, attrs) {
  const node = document.createElement(tag);
  if (className) node.className = className;
  for (const [name, value] of Object.entries(attrs ?? {})) {
    if (value === null || value === undefined || value === false) continue;
    node.setAttribute(name, String(value));
  }
  return node;
}

function text(tag, className, value) {
  const node = el(tag, className);
  node.textContent = value;
  return node;
}

function row(className, ...children) {
  const node = el('div', className);
  node.append(...children.filter(Boolean));
  return node;
}

function svg(name, size, className) {
  const node = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
  node.setAttribute('class', className ? `st-icon ${className}` : 'st-icon');
  node.setAttribute('aria-hidden', 'true');
  node.setAttribute('focusable', 'false');
  node.style.width = `${size}px`;
  node.style.height = `${size}px`;
  const use = document.createElementNS('http://www.w3.org/2000/svg', 'use');
  use.setAttribute('href', `/icons/sprite.svg#i-${name}`);
  node.append(use);
  return node;
}

function modelFamilyIcon(family) {
  return /^qwen/i.test(String(family ?? '')) ? 'family-qwen' : 'models';
}

/** Btn: the kit's button, with the icon before the label. */
function btn(label, { variant = 'secondary', size, icon, onClick, disabled, title } = {}) {
  const classes = ['st-btn', variant !== 'secondary' ? `st-btn--${variant}` : '', size ? `st-btn--${size}` : ''].filter(Boolean).join(' ');
  const node = el('button', classes, { type: 'button', disabled: disabled || null, title: title ?? null });
  if (icon) node.append(svg(icon, 16));
  if (label) node.append(document.createTextNode(label));
  if (onClick) node.addEventListener('click', onClick);
  return node;
}

/** IconBtn: a bare kit icon button. */
function iconButton(name, title, size = 19, onClick, disabled) {
  const node = el('button', 'st-btn st-btn--icon', { type: 'button', 'aria-label': title, title: title, disabled: disabled || null });
  node.append(svg(name, size));
  if (onClick) node.addEventListener('click', onClick);
  return node;
}

/** Bar: the kit's progress bar. */
function bar({ value, tone = 'accent', size, indeterminate, label = 'Progress' }) {
  const classes = ['st-progress', size === 'sm' ? 'st-progress--sm' : '', size === 'lg' ? 'st-progress--lg' : '', indeterminate ? 'st-progress--indeterminate' : ''].filter(Boolean).join(' ');
  const node = el('div', classes, {
    'data-tone': tone === 'accent' ? null : tone, role: 'progressbar', 'aria-label': label,
    'aria-valuenow': indeterminate ? null : Math.round(value ?? 0), 'aria-valuemin': '0', 'aria-valuemax': '100',
  });
  const fill = el('div', 'st-progress__bar');
  fill.style.width = `${Math.max(0, Math.min(100, indeterminate ? 100 : value ?? 0))}%`;
  node.append(fill);
  return node;
}

/** ReadingBar: a labelled bar beside its numbers, as Monitor.tsx uses it. */
/** Gauge: the kit's 270° arc. */
function gauge(value, { size = 150, label, sub, tone = 'var(--st-accent)' } = {}) {
  const clamped = Math.max(0, Math.min(100, value ?? 0));
  const dash = (ARC * clamped) / 100;
  const node = el('div', 'st-gauge');
  node.style.width = `${size}px`;
  node.style.height = `${size}px`;
  const arc = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
  arc.setAttribute('viewBox', '0 0 120 120');
  arc.setAttribute('width', String(size));
  arc.setAttribute('height', String(size));
  arc.setAttribute('role', 'img');
  arc.setAttribute('aria-label', label ?? `${Math.round(clamped)}%`);
  const circle = (cls, stroke, dasharray, opacity) => {
    const shape = document.createElementNS('http://www.w3.org/2000/svg', 'circle');
    shape.setAttribute('class', cls);
    shape.setAttribute('cx', '60'); shape.setAttribute('cy', '60'); shape.setAttribute('r', '50');
    shape.setAttribute('fill', 'none'); shape.setAttribute('stroke', stroke);
    shape.setAttribute('stroke-width', '10'); shape.setAttribute('stroke-linecap', 'round');
    shape.setAttribute('stroke-dasharray', dasharray);
    shape.setAttribute('transform', 'rotate(135 60 60)');
    if (opacity !== undefined) shape.style.opacity = String(opacity);
    return shape;
  };
  const fill = circle('st-gauge__fill', tone, `${dash} ${CIRC}`, dash >= 3 ? 1 : 0);
  fill.style.transition = 'stroke-dasharray 400ms var(--st-ease)';
  arc.append(circle('st-gauge__track', 'var(--st-line)', `${ARC} ${CIRC}`), fill);
  const readout = el('div', 'gauge__readout');
  const big = text('span', null, label ?? `${Math.round(clamped)}%`);
  big.style.fontSize = `${size * 0.2}px`;
  big.style.fontWeight = '900';
  big.style.lineHeight = '1';
  big.style.fontVariantNumeric = 'tabular-nums';
  readout.append(big);
  if (sub) {
    const small = text('span', null, sub);
    small.style.fontSize = '12px';
    small.style.fontWeight = '500';
    small.style.color = 'var(--st-ink-muted)';
    readout.append(small);
  }
  node.append(arc, readout);
  return node;
}

/* --------------------------------------------- chart geometry (reference) */

/** The original dashboard's 100×32 spark: y=30−value/top×26, 12% area, 1.6px stroke. */
function referencePaths(data, maximum) {
  const top = Math.max(maximum ?? 0, ...data.filter(v => hasReading(v)), 1e-9);
  const points = data.map((value, i) => (hasReading(value) ? [data.length > 1 ? (i / (data.length - 1)) * 100 : 0, 30 - value / top * 26] : null));
  const segments = [];
  for (const point of points) {
    if (!point) { if (segments.at(-1)?.length) segments.push([]); continue; }
    if (!segments.length) segments.push([]);
    segments.at(-1).push(point);
  }
  const paths = segments.filter(segment => segment.length > 1).map(segment => {
    const line = segment.map(([x, y], i) => `${i ? 'L' : 'M'}${x.toFixed(2)},${y.toFixed(2)}`).join('');
    return { line, area: `${line}L${segment.at(-1)[0].toFixed(2)},32L${segment[0][0].toFixed(2)},32Z` };
  });
  return { points, paths, top };
}

const CHART = { decode: 'var(--st-chart-decode)', prefill: 'var(--st-chart-prefill)', warn: 'var(--st-warn)', info: 'var(--st-info)' };

/** Charts keep the sample a person is inspecting across refreshes. */
const inspected = new Map();

function pathEl(name, attrs) {
  const node = document.createElementNS('http://www.w3.org/2000/svg', name);
  for (const [key, value] of Object.entries(attrs)) node.setAttribute(key, String(value));
  return node;
}

/** ReferenceSpark: the kit's sparkline with hover/focus inspection of samples. */
function createSpark(spec) {
  const node = el('div', 'spark monitor-spark');
  node.setAttribute('role', 'group');
  const readout = el('span', 'spark__readout num');
  readout.setAttribute('role', 'status');
  const ago = text('span', 'spark__ago', '');
  let chart = { data: [], timestamps: [], unit: spec.unit ?? '', secondary: null };
  let svgNode = null, marker = null;

  function paint(next) {
    chart = { ...chart, ...next };
    const length = Math.max(chart.data.length, 1) - 1;
    node.setAttribute('aria-label', `${spec.label}, last 60 seconds. Use arrow keys to inspect samples.`);
    node.tabIndex = chart.data.length > 1 ? 0 : -1;
    const primary = referencePaths(chart.data, chart.maximum);
    const other = chart.secondary ? referencePaths(chart.secondary.data, primary.top) : null;
    const empty = !chart.data.some(hasReading) && !(chart.secondary?.data ?? []).some(hasReading);
    svgNode = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
    svgNode.setAttribute('viewBox', '0 0 100 32');
    svgNode.setAttribute('preserveAspectRatio', 'none');
    svgNode.setAttribute('role', 'img');
    svgNode.setAttribute('aria-label', `${spec.label}, last 60 seconds`);
    if (empty) svgNode.append(pathEl('path', { d: 'M0,28 L100,28', fill: 'none', stroke: 'var(--st-line)', strokeDasharray: '3 3', strokeWidth: 1, vectorEffect: 'non-scaling-stroke' }));
    const group = (paths, tone) => {
      const g = document.createElementNS('http://www.w3.org/2000/svg', 'g');
      g.style.color = tone;
      for (const path of paths) {
        g.append(pathEl('path', { d: path.area, fill: 'currentColor', opacity: '.12' }));
        g.append(pathEl('path', { d: path.line, fill: 'none', stroke: 'currentColor', strokeWidth: '1.6', strokeLinejoin: 'round', strokeLineCap: 'round', vectorEffect: 'non-scaling-stroke' }));
      }
      return g;
    };
    svgNode.append(group(primary.paths, spec.tone ?? 'var(--st-accent)'));
    if (other && chart.secondary) svgNode.append(group(other.paths, chart.secondary.tone));
    marker = pathEl('line', { y1: 2, y2: 32, stroke: spec.tone ?? 'var(--st-accent)', strokeWidth: 1, opacity: '.45', vectorEffect: 'non-scaling-stroke' });
    svgNode.append(marker);
    node.replaceChildren(svgNode, ...(readout.hidden ? [] : [readout]));
    show();
  }

  function valueOf(values) {
    const index = inspected.get(spec.id);
    const value = index === undefined ? null : values[index];
    return hasReading(value) ? `${Math.round(value * 10) / 10} ${chart.unit}` : 'Unavailable';
  }

  function show() {
    const index = inspected.get(spec.id);
    if (index === undefined || chart.data.length <= 1) {
      readout.hidden = true;
      marker?.setAttribute('d', '');
      marker?.setAttribute('x1', '0'); marker?.setAttribute('x2', '0');
      marker?.setAttribute('y1', '0'); marker?.setAttribute('y2', '0');
      return;
    }
    const at = Math.max(0, Math.min(chart.data.length - 1, index));
    const x = (at / Math.max(chart.data.length - 1, 1)) * 100;
    marker.setAttribute('x1', String(x)); marker.setAttribute('x2', String(x));
    marker.setAttribute('y1', '2'); marker.setAttribute('y2', '32');
    const last = chart.timestamps.at(-1) ?? 0;
    const stamp = chart.timestamps[at];
    const seconds = Number.isFinite(stamp) ? Math.max(0, Math.round((last - stamp))) : 0;
    readout.hidden = false;
    readout.textContent = '';
    if (chart.secondary) readout.append(document.createTextNode('Decode: '));
    readout.append(document.createTextNode(valueOf(chart.data)));
    if (chart.secondary) readout.append(document.createTextNode(` · ${chart.secondary.label}: ${valueOf(chart.secondary.data)}`));
    readout.append(ago);
    ago.textContent = ` · ${seconds ? `${seconds}s ago` : 'now'}`;
    node.replaceChildren(svgNode, readout);
  }

  function hover(index) {
    if (index === null) inspected.delete(spec.id);
    else inspected.set(spec.id, Math.max(0, Math.min(Math.max(chart.data.length - 1, 0), Math.round(index))));
    show();
  }

  node.addEventListener('mousemove', event => {
    const rect = node.getBoundingClientRect();
    if (rect.width && chart.data.length) hover(Math.round(Math.max(0, Math.min(1, (event.clientX - rect.left) / rect.width)) * (chart.data.length - 1)));
  });
  node.addEventListener('mouseleave', () => hover(null));
  node.addEventListener('focus', () => hover(Math.max(chart.data.length - 1, 0)));
  node.addEventListener('blur', () => hover(null));
  node.addEventListener('keydown', event => {
    const last = Math.max(chart.data.length - 1, 0);
    const current = inspected.get(spec.id) ?? last;
    if (event.key === 'Home') { event.preventDefault(); hover(0); }
    else if (event.key === 'End') { event.preventDefault(); hover(last); }
    else if (event.key === 'ArrowLeft') { event.preventDefault(); hover(Math.max(0, current - 1)); }
    else if (event.key === 'ArrowRight') { event.preventDefault(); hover(Math.min(last, current + 1)); }
  });

  return { node, paint };
}

/* ------------------------------------------------------------- the Select */

/** Select: the kit's combobox with the popup on the popover layer. */
function createSelect({ value, options, onChange, ariaLabel, menuMinWidth, optionIcon }) {
  const trigger = el('button', 'st-input select select__trigger', {
    type: 'button', role: 'combobox', 'aria-expanded': 'false', 'aria-haspopup': 'listbox', 'aria-label': ariaLabel,
  });
  const valueSpan = text('span', 'select__value', options.find(option => option.value === value)?.label ?? '');
  trigger.append(valueSpan, svg('chevron', 16));
  let popup = null;

  function close() {
    popup?.remove();
    popup = null;
    trigger.setAttribute('aria-expanded', 'false');
    state.openSelect = null;
  }

  function open() {
    const rect = trigger.getBoundingClientRect();
    popup = el('div', 'select__pop', { role: 'listbox', 'aria-label': ariaLabel });
    popup.style.left = `${rect.left}px`;
    popup.style.top = `${rect.bottom}px`;
    popup.style.width = `${Math.max(rect.width, menuMinWidth ?? 0)}px`;
    popup.style.zIndex = 'var(--layer-popover)';
    for (const option of options) {
      const item = el('div', 'select__opt', { role: 'option', 'aria-selected': String(option.value === value), tabindex: '-1' });
      if (optionIcon) {
        const wrap = el('span', 'select__option-icon');
        wrap.append(svg(optionIcon(option.value), 20));
        item.append(wrap);
      } else {
        const tick = el('span', 'select__tick');
        if (option.value === value) tick.append(svg('check', 14));
        item.append(tick);
      }
      item.append(text('span', 'select__option-label', option.label));
      if (optionIcon && option.value === value) item.append(svg('check', 15, 'select__option-check'));
      item.addEventListener('click', () => { onChange(option.value); close(); });
      popup.append(item);
    }
    document.body.append(popup);
    const room = window.innerHeight - rect.bottom;
    if (room < popup.offsetHeight + 16 && rect.top > popup.offsetHeight) {
      popup.setAttribute('data-up', 'true');
      popup.style.top = `${Math.max(8, rect.top - popup.offsetHeight - 4)}px`;
    }
    trigger.setAttribute('aria-expanded', 'true');
    state.openSelect = close;
  }

  trigger.addEventListener('click', () => (popup ? close() : open()));
  document.addEventListener('pointerdown', event => {
    if (popup && !popup.contains(event.target) && event.target !== trigger) close();
  });
  document.addEventListener('keydown', event => {
    if (event.key === 'Escape' && popup) { close(); trigger.focus(); }
  });
  trigger.__set = next => { valueSpan.textContent = options.find(option => option.value === next)?.label ?? ''; };
  return trigger;
}

/* ------------------------------------------------------- the engine's data */

const GiB = 1024 ** 3;

/** The app's own preference storage key keeps the GPU choice while the page stays open. */
const state = {
  raw: null,
  error: null,
  gpuSelection: (() => { try { return JSON.parse(localStorage.getItem(GPU_KEY) ?? 'null') ?? null; } catch { return null; } })(),
  cpuSelection: 'all',
  showAll: false,
  saving: false,
  screenshot: '',
  snapshotOpen: false,
  saveError: '',
  frozen: null,            /* the picture the screenshot froze, while it is being taken */
  openSelect: null,        /* refresh is held while a picker is open */
};

const STYLE = '/assets/strata.css';  /* the stylesheet the captured picture embeds */

function keep(key, value) {
  try { localStorage.setItem(key, JSON.stringify(value)); } catch { /* storage can be closed */ }
}

/* ------------------------------------------- the kit's GPU device helpers */

/** Sum, mean or max across the selected cards; a partial figure is not usable. */
function gpuMetric(devices, readings, key, mode = 'sum') {
  const values = devices.map(device => readings?.find(reading => reading.id === gpuId(device))?.[key]);
  if (!values.length || !values.every(hasReading)) return null;
  if (key === 'memoryUsedGb' && mode === 'sum') {
    const shared = values.filter((_, index) => devices[index].unified);
    const dedicated = values.filter((_, index) => !devices[index].unified);
    return dedicated.reduce((sum, value) => sum + value, 0) + (shared.length ? Math.max(...shared) : 0);
  }
  return mode === 'max' ? Math.max(...values) : values.reduce((sum, value) => sum + value, 0) / (mode === 'mean' ? values.length : 1);
}

/** gpuReported(): the value over the cards that DO report it, plus which cards that is. */
function gpuReported(devices, readings, key, mode = 'sum') {
  const reporting = devices.filter(device => hasReading(readings?.find(reading => reading.id === gpuId(device))?.[key]));
  return {
    value: reporting.length ? gpuMetric(reporting, readings, key, mode) : null,
    devices: reporting,
    partial: reporting.length > 0 && reporting.length < devices.length,
  };
}

function gpuCapacity(devices) {
  const shared = devices.filter(card => card.unified).map(card => card.vramGb);
  return devices.filter(card => !card.unified).reduce((sum, card) => sum + card.vramGb, 0)
    + (shared.length ? Math.max(...shared) : 0);
}

function defaultGpuSet(devices) {
  const real = card => card.vramGb >= 4 || card.vendor === 'nvidia' || card.backend === 'cuda';
  const small = card => card.backend === 'vulkan' && (card.vendor === 'amd' || card.vendor === 'intel') && card.vramGb < 2 && !card.unified;
  if (!devices.some(real)) return devices;
  const kept = devices.filter(card => !small(card));
  return kept.length ? kept : devices;
}

function shortGpuName(name) {
  return String(name ?? '').replace(/^(NVIDIA|AMD|Intel)(\(R\)|\(TM\))?\s+/i, '')
    .replace(/^(GeForce|Radeon|Arc)(\(TM\))?\s+/i, '').trim() || String(name ?? '');
}

/** What the engine reports about the machines it runs on, in the app's shape. */
function inventoryOf(raw) {
  const fixed = raw.hardware_static ?? {};
  const gpus = [...(raw.hardware?.gpus ?? [])]
    .sort((a, b) => (a.index ?? 0) - (b.index ?? 0))
    .map(card => {
      const name = String(card.name ?? '');
      const vendor = /amd|radeon|ryzen/i.test(name) ? 'amd' : /intel/i.test(name) ? 'intel' : 'nvidia';
      return {
        index: card.index, name, vendor, backend: 'cuda', unified: false, usable: true, arch: null,
        vramGb: val(card.mem_total) === null ? 0 : card.mem_total / GiB,
        id: card.id ?? `${vendor}:${card.index}`,
      };
    });
  const ramTotal = val(fixed.ram_total ?? raw.hardware?.ram_total);
  return {
    gpus,
    cpu: { model: String(fixed.cpu_name ?? 'Processor'), cores: val(fixed.cores) ?? 0, threads: val(fixed.threads) ?? 0, topologyKnown: true },
    memory: { totalGb: ramTotal === null ? null : ramTotal / GiB },
    processors: [],
  };
}

function readingsOf(raw) {
  return (raw.hardware?.gpus ?? []).map(card => {
    const name = String(card.name ?? '');
    const vendor = /amd|radeon|ryzen/i.test(name) ? 'amd' : /intel/i.test(name) ? 'intel' : 'nvidia';
    return {
      id: String(card.id ?? `${vendor}:${card.index}`),
      source: 'sensor',
      utilizationPct: val(card.util),
      memoryUsedGb: val(card.mem_used) === null ? null : card.mem_used / GiB,
      temperatureC: val(card.temp),
      powerW: val(card.power),
      powerLimitW: val(card.power_limit),
      pcieRxMbs: val(card.pcie_rx_mb),
      pcieGen: val(card.pcie_gen),
      pcieGenMax: val(card.pcie_gen_max),
      pcieWidth: val(card.pcie_width),
      fanPct: val(card.fan_pct),
      clockMhz: val(card.clock_mhz),
    };
  });
}

/** The Monitor screen's one object: what the engine reported, as the app would store it. */
function monitorOf(raw, hardware) {
  const engine = raw.engine ?? {}, live = raw.live ?? {}, hardwareNow = raw.hardware ?? {}, totals = raw.totals ?? {};
  const cache = raw.conversation_cache ?? null;
  const history = raw.history ?? {};
  const gpus = readingsOf(raw);
  const numbers = key => (Array.isArray(history[key]) ? history[key].map(value => val(value)) : []);
  const count = numbers('tok_s').length;
  const clock = val(raw.time) ?? Date.now() / 1000;
  const sample = (index, values) => {
    const value = val(values[index]);
    return value === null ? null : value;
  };
  const historySamples = Array.from({ length: count }, (_, index) => {
    const ago = count - 1 - index;
    return {
      t: clock - ago,
      outputTps: sample(index, numbers('tok_s')),
      promptTps: sample(index, numbers('prefill_tok_s_mean')),
      gpuLoad: sample(index, numbers('gpu_util')),
      vramUsedGb: sample(index, numbers('gpu_mem_used')) === null ? null : sample(index, numbers('gpu_mem_used')) / GiB,
      gpuTempC: sample(index, numbers('gpu_temp')),
      powerW: sample(index, numbers('gpu_power')),
      pcieRxMbs: sample(index, numbers('gpu_pcie_rx_mb')),
      cpuLoad: sample(index, numbers('cpu')),
      diskReadGbs: sample(index, numbers('disk_read_mb')) === null ? null : sample(index, numbers('disk_read_mb')) / 1024,
      gpuIds: gpus.map(reading => String(reading.id)),
    };
  });
  const stateName = String(live.state ?? 'idle');
  const phase = stateName === 'reading' ? 'reading'
    : stateName === 'generating' || stateName === 'thinking' ? 'generating'
      : stateName === 'queued' ? 'queued' : stateName === 'error' ? 'error' : 'idle';
  const requests = (raw.requests ?? []).map((request, index) => ({
    id: String(request.id ?? `${request.time}:${index}`),
    at: new Date((request.time ?? 0) * 1000).toISOString(),
    finishReason: request.finish ?? null,
    state: request.finish === 'error' || request.aborted ? 'error' : 'done',
    cancelled: ['cancel', 'disconnect'].includes(String(request.finish ?? '')),
    tokensIn: val(request.prompt_tokens),
    cachedTokens: val(request.reused),
    tokensOut: val(request.output_tokens),
    tps: val(request.decode_tok_s),
    promptTps: hasReading(request.prompt_ms) && request.prompt_ms > 0 && hasReading(request.prompt_tokens) && hasReading(request.reused)
      ? ((request.prompt_tokens - request.reused) * 1000) / request.prompt_ms : null,
    hitRate: val(request.hit_rate),
    pcieShare: val(request.pcie_share),
    durationMs: hasReading(request.duration_s) ? request.duration_s * 1000 : 0,
    usageSource: 'reported',
    model: engine.model ?? null,
    client: 'local',
    endpoint: '/v1/chat/completions',
  })).sort((a, b) => Date.parse(b.at) - Date.parse(a.at));
  const prompt = { done: val(live.prompt_read), total: val(live.prompt_total) };
  return {
    phase,
    phaseLabel: stateName === 'reading' ? 'Reading prompt' : stateName === 'generating' ? 'Generating'
      : stateName === 'thinking' ? 'Thinking' : stateName === 'queued' ? 'Waiting in queue'
        : stateName === 'error' ? 'Engine error' : stateName === 'unloaded' ? 'Model not loaded' : 'Idle',
    stateName,
    live,
    queue: {
      running: val(live.running) ?? (['reading', 'generating'].includes(stateName) ? 1 : 0),
      waiting: val(live.queued) ?? 0,
    },
    prompt: {
      ...prompt,
      pct: prompt.total && prompt.done !== null ? (prompt.done / prompt.total) * 100 : null,
    },
    generation: { done: val(live.generated), total: val(live.max_tokens) },
    outputTps: val(live.tok_s) ?? val(live.tok_s_mean),
    promptTps: val(live.prefill_tok_s_mean),
    telemetry: { throughput: 'engine', context: 'reported', memory: 'engine', thermals: 'engine' },
    context: {
      // The engine reports usage per request; the gauge reads the last one it saw.
      usedTokens: (raw.requests ?? []).reduce((best, item) =>
        (val(item.prompt_total) ?? 0) > (best ?? 0) ? val(item.prompt_total) : best, val(live.prompt_total)) ?? 0,
      maxTokens: val(engine.max_context),
      source: 'reported',
    },
    expertCache: {
      source: val(engine.expert_slots) === null ? 'unknown' : 'engine',
      used: val(engine.expert_slots),
      memoryGb: val(engine.expert_cache_mib) === null ? null : engine.expert_cache_mib / 1024,
      total: val(engine.experts),
    },
    conversationCache: cache ? {
      enabled: Boolean(cache.enabled),
      slots: val(cache.slots),
      parked: val(cache.parked),
      memoryGb: val(cache.bytes) === null ? null : cache.bytes / GiB,
      budgetGb: val(cache.budget_mib) === null ? null : cache.budget_mib / 1024,
      parks: val(cache.parks), restores: val(cache.restores), evictions: val(cache.evictions),
      lastEvent: cache.last_event ?? null, lastTokens: val(cache.last_tokens), lastAt: val(cache.last_at),
      requests: val(cache.requests), requestsReused: val(cache.requests_reused),
    } : null,
    requests,
    totals: {
      requests: val(totals.requests) ?? 0,
      cachedTokens: val(totals.reused),
      tokensOut: val(totals.output_tokens),
      promptMs: val(totals.prompt_ms),
      decodeMs: val(totals.decode_ms),
      uncachedTokens: val(totals.prompt_tokens) === null || val(totals.reused) === null ? null : totals.prompt_tokens - totals.reused,
      since: val(totals.since),
    },
    history: historySamples,
    hardware: {
      gpus,
      gpuCount: hardwareNow.gpu_util === null ? val(raw.hardware_static?.gpu_count) : gpus.length,
      gpuName: raw.hardware_static?.gpu_name ?? null,
      cpuLoad: val(hardwareNow.cpu),
      cpus: [{ id: 'cpu', utilizationPct: val(hardwareNow.cpu) }],
      ramUsedGb: val(hardwareNow.ram_used) === null ? null : hardwareNow.ram_used / GiB,
      ramTotalGb: val(hardwareNow.ram_total) === null ? hardware.memory.totalGb : hardwareNow.ram_total / GiB,
      diskReadGbs: val(hardwareNow.disk_read_mb) === null ? null : hardwareNow.disk_read_mb / 1024,
      diskWriteMbs: val(hardwareNow.disk_write_mb),
      energyWh: val(hardwareNow.energy_wh),
      cpuTempC: val(hardwareNow.cpu_temp),
      ssdTempC: val(hardwareNow.ssd_temp),
      gpuUtil: val(hardwareNow.gpu_util),
      gpuPowerLimit: val(hardwareNow.gpu_power_limit),
      gpuPcieGen: val(hardwareNow.gpu_pcie_gen),
      gpuPcieGenMax: val(hardwareNow.gpu_pcie_gen_max),
      gpuPcieWidth: val(hardwareNow.gpu_pcie_width),
      gpuFan: val(hardwareNow.gpu_fan_pct),
      gpuClock: val(hardwareNow.gpu_clock_mhz),
      tokS: val(hardwareNow.tok_s_mean),
      prefillTokS: val(hardwareNow.prefill_tok_s_mean),
    },
    engine: {
      model: engine.model ?? null, version: val(engine.version), images: Boolean(engine.images),
      context: val(engine.max_context), kv: engine.kv ?? null, drafting: engine.drafting ?? null,
    },
    mcp: null,
  };
}

/** The whole derived picture: everything Monitor.tsx computes inside its screen. */
function inspect(raw) {
  const hardware = inventoryOf(raw);
  const data = monitorOf(raw, hardware);
  // A display adapter with no sensors and no memory of its own cannot be measured.
  const devices = hardware.gpus.filter(card => card.backend !== 'vulkan' || card.vramGb > 0);
  const defaultDevices = defaultGpuSet(devices);
  const processors = hardware.processors?.length
    ? hardware.processors
    : hardware ? [{ ...hardware.cpu, id: 'cpu', socket: '' }] : [];
  const readings = data.hardware.gpus;
  const reportedIds = new Set(readings.map(reading => reading.id));
  const assigned = devices.filter(card => reportedIds.has(gpuId(card)));
  const gpuChoice = state.gpuSelection === 'assigned' && assigned.length ? 'assigned'
    : devices.some(card => gpuId(card) === state.gpuSelection) ? state.gpuSelection
      : state.gpuSelection === 'all' || !assigned.length ? 'all' : 'assigned';
  const cpuChoice = processors.some(item => item.id === state.cpuSelection) ? state.cpuSelection : 'all';
  const selectedGpus = gpuChoice === 'assigned' ? assigned
    : gpuChoice === 'all' ? defaultDevices : devices.filter(card => gpuId(card) === gpuChoice);
  const selectedCpus = cpuChoice === 'all' ? processors : processors.filter(item => item.id === cpuChoice);
  const report = (key, mode = 'sum') => gpuReported(selectedGpus, readings, key, mode);
  const gpuValue = (key, mode = 'sum') => report(key, mode).value;
  const whose = (key, mode = 'sum') => {
    const found = report(key, mode);
    return found.partial ? found.devices.map(card => shortGpuName(card.name)).join(' + ') : null;
  };
  const gpuSource = (key, mode = 'sum') => (hasReading(gpuValue(key, mode))
    ? sourceLabel(readings?.find(reading => reading.id === gpuId(report(key, mode).devices[0] ?? selectedGpus[0]))?.source) : 'Unavailable');
  const gpuLoad = gpuValue('utilizationPct', 'mean');
  const vram = gpuValue('memoryUsedGb');
  const temperature = gpuValue('temperatureC', 'max');
  const power = gpuValue('powerW');
  const powerLimit = gpuValue('powerLimitW') ?? data.hardware.gpuPowerLimit;
  const pcieRx = gpuValue('pcieRxMbs');
  const vramTotal = gpuCapacity(report('memoryUsedGb').partial ? report('memoryUsedGb').devices : selectedGpus);
  const singleReading = selectedGpus.length === 1 ? readings?.find(reading => reading.id === gpuId(selectedGpus[0])) : undefined;
  const gen = singleReading?.pcieGenMax ?? singleReading?.pcieGen;
  const width = singleReading?.pcieWidth;
  const cpu = cpuChoice === 'all' ? data.hardware.cpuLoad : data.hardware.cpus?.find(item => item.id === cpuChoice)?.utilizationPct;
  const requests = data.requests ?? [];
  const last = requests.find(request => request.state === 'done');
  const throughput = sourceLabel(data.telemetry?.throughput);
  const throughputKnown = throughput !== 'Unavailable';
  const writing = ['generating', 'thinking'].includes(data.phase);
  const decode = throughputKnown ? (writing ? data.outputTps : last?.tps) : null;
  const prefill = throughputKnown ? (data.phase === 'reading' || writing ? data.promptTps : last?.promptTps) : null;
  const contextKnown = ['reported', 'demo'].includes(data.telemetry?.context ?? '') || data.phase === 'reading';
  const contextUsed = data.phase === 'reading' ? data.prompt.total : data.context.usedTokens;
  const contextPct = contextKnown ? ratio(contextUsed, data.context.maxTokens) : null;
  const cacheKnown = ['engine', 'demo'].includes(data.expertCache.source ?? '');
  const cacheMemory = cacheKnown ? data.expertCache.memoryGb : null;
  const cachePercent = hasReading(cacheMemory) ? ratio(cacheMemory, gpuCapacity(defaultDevices))
    : cacheKnown ? ratio(data.expertCache.used, data.expertCache.total) : null;
  const ramPct = ratio(data.hardware.ramUsedGb, data.hardware.ramTotalGb);
  const fan = gpuValue('fanPct', 'max'), clock = gpuValue('clockMhz', 'max');
  const readingsStrip = [
    hasReading(data.hardware.energyWh)
      ? { label: 'Energy since start', value: data.hardware.energyWh >= 1000 ? `${number(data.hardware.energyWh / 1000, 2)} kWh` : `${number(data.hardware.energyWh, 1)} Wh` }
      : null,
    hasReading(fan) ? { label: 'GPU fan', value: `${number(fan)} %` } : null,
    hasReading(clock) ? { label: 'GPU clock', value: `${number(clock)} MHz` } : null,
    hasReading(data.hardware.cpuTempC) ? { label: 'CPU temperature', value: `${number(data.hardware.cpuTempC)} °C` } : null,
    hasReading(data.hardware.ssdTempC) ? { label: 'SSD temperature', value: `${number(data.hardware.ssdTempC)} °C` } : null,
  ].filter(Boolean);
  const history = data.history ?? [];
  const timestamps = history.map(entry => entry.t);
  const historyGpu = (key, fallback, mode = 'sum') => history.map(entry => (entry.gpus
    ? gpuMetric(selectedGpus, entry.gpus, key, mode)
    : entry.gpuIds ? selectedGpus.length === entry.gpuIds.length && selectedGpus.every(card => entry.gpuIds.includes(gpuId(card))) : gpuChoice === 'all'
      ? entry[fallback] : null));
  const historyCpu = history.map(entry => (cpuChoice === 'all' ? entry.cpuLoad : entry.cpus?.find(item => item.id === cpuChoice)?.utilizationPct));
  const multipleGpus = selectedGpus.length > 1;
  const shared = selectedGpus.length > 0 && selectedGpus.every(card => card.unified);
  const gpuName = multipleGpus ? `${selectedGpus.length} GPUs · mean utilization`
    : selectedGpus[0]?.name ?? (assigned.length ? 'Automatic GPU placement' : 'No GPU detected');
  const cpuName = !selectedCpus.length ? 'Processor information unavailable'
    : selectedCpus.length > 1 ? `${selectedCpus.length} processors · ${selectedCpus.reduce((sum, item) => sum + item.cores, 0)} cores · ${selectedCpus.reduce((sum, item) => sum + item.threads, 0)} threads`
      : `${selectedCpus[0]?.model ?? 'CPU'} · ${selectedCpus[0]?.topologyKnown === false ? '' : `${selectedCpus[0]?.cores ?? 0} cores · `}${selectedCpus[0]?.threads ?? 0} threads`;
  const phase = writing ? 'generating' : data.queue.waiting > 0 && data.phase === 'idle' ? 'queued' : data.phase;
  const progress = data.phase === 'reading' ? data.prompt.pct
    : writing ? ratio(data.generation?.done, data.generation?.total) : 0;
  const statusDetail = data.phase === 'reading' && data.prompt.total
    ? `${tokens(data.prompt.done)} / ${tokens(data.prompt.total)} tokens · ${Math.round(data.prompt.pct ?? 0)}%`
    : writing && hasReading(data.generation?.done) ? `${tokens(data.generation.done)} tokens · ${tps(data.outputTps)} tok/s`
      : last ? `Last: ${tokens(last.tokensOut)} tokens${hasReading(last.tps) ? ` at ${tps(last.tps)} tok/s` : ''}` : '';
  const cache = data.conversationCache;
  const reused = requests.filter(request => hasReading(request.cachedTokens));
  const lastRequest = requests.find(request => request.state === 'done');
  const lastReused = hasReading(lastRequest?.cachedTokens) ? lastRequest : null;
  const reusedTotal = reused.length ? reused.reduce((sum, request) => sum + (request.cachedTokens ?? 0), 0) : null;
  const lastCacheText = hasReading(cache?.lastReused) && hasReading(cache?.lastPrompt)
    ? `${tokens(cache.lastReused)} of ${tokens(cache.lastPrompt)} prompt tokens reused`
    : lastReused ? `${tokens(lastReused.cachedTokens)} of ${tokens(lastReused.tokensIn)} prompt tokens reused` : 'Reuse not reported';
  const promptSpeed = data.totals.promptMs ? (data.totals.uncachedTokens ?? 0) / (data.totals.promptMs / 1000) : null;
  const outputSpeed = data.totals.decodeMs ? (data.totals.tokensOut ?? 0) / (data.totals.decodeMs / 1000) : null;
  return {
    raw, hardware, data, devices, defaultDevices, processors, readings, gpuChoice, cpuChoice,
    setGpu: value => { state.gpuSelection = value; state.gpuSelectionKept = true; keep(GPU_KEY, value); render(); },
    setCpu: value => { state.cpuSelection = value; render(); },
    selectedGpus, selectedCpus, report, gpuValue, whose, gpuSource, gpuLoad, vram, temperature, power,
    powerLimit, pcieRx, vramTotal, singleReading, gen, width, cpu, requests, last, throughput,
    throughputKnown, writing, decode, prefill, contextKnown, contextUsed, contextPct, cacheKnown,
    cacheMemory, cachePercent, ramPct, readingsStrip, history, timestamps, historyGpu, historyCpu,
    multipleGpus, shared, gpuName, cpuName, phase, progress, statusDetail, cache, lastReused,
    reusedTotal, lastCacheText, promptSpeed, outputSpeed, multipleGpusInScope: multipleGpus,
  };
}

/** ratio(): the app's own two-argument percentage, null when a part is missing. */
function ratio(used, total) {
  return hasReading(used) && hasReading(total) && total > 0 ? Math.max(0, Math.min(100, (used / total) * 100)) : null;
}

/* --------------------------------------------------- the request log table */

function requestStatus(request) {
  if (request.state === 'error') return 'Error';
  if (request.state === 'queued') return 'Queued';
  if (request.state === 'generating') return 'Generating';
  if (request.cancelRequested || ['cancel', 'disconnect'].includes(request.finishReason ?? '')) return 'Stopped';
  return ['length', 'max_tokens'].includes(request.finishReason ?? '') ? 'Max tokens' : 'Done';
}

/** The runtime entry the chip and the header describe. */
const titleCase = word => word ? word.charAt(0).toUpperCase() + word.slice(1) : word;

/** The name a person reads, as the host's own naming does: family and version, not the file id. */
function modelNames(model) {
  const parts = model.split('-').filter(Boolean);
  const family = titleCase(parts[0] ?? '');
  const version = parts.slice(1).filter(part => part !== 'gyro').map(titleCase).join(' ');
  return { family, version };
}

/** "GPU 1 + GPU 2" — the same label the app's deviceLabel builds. */
function deviceLabel(raw) {
  const gpus = raw.hardware?.gpus ?? [];
  if (!gpus.length) return 'CPU only';
  return gpus.map((gpu, index) => `GPU ${index + 1}`).join(' + ');
}

function runtimeOf(raw) {
  const model = String(raw.engine?.model ?? '');
  const context = val(raw.engine?.max_context);
  const stateName = String(raw.live?.state ?? 'idle');
  const { family, version } = modelNames(model);
  const label = model ? [family, version].filter(Boolean).join(' ') : 'No model loaded';
  const quant = [model ? (version || model).toUpperCase() : '', deviceLabel(raw)].filter(Boolean).join(' · ');
  const status = stateName === 'unavailable' ? 'Status unavailable'
    : stateName === 'error' ? 'Error'
      : stateName === 'loading' ? 'Loading'
        : !model ? 'No model loaded'
          : stateName === 'reading' ? 'Reading prompt'
            : stateName === 'thinking' ? 'Thinking'
              : stateName === 'generating' ? 'Generating' : 'Ready';
  // The instance label in the header: family · version · context.
  const detail = model
    ? [family, family && version && !version.toLowerCase().endsWith(family.toLowerCase()) ? version : '',
      context === null || context === 0 ? '' : `${context / 1024}K`].filter(Boolean).join(' · ')
    : 'No model loaded';
  return {
    model,
    family,
    label,
    sub: quant,
    detail,
    status,
    chipState: status,
  };
}

/* ------------------------------------------------------------- the screen */

function h4(title) { return text('h2', 'h4', title); }

function toolbar(title, note) {
  const node = el('div', 'section-toolbar');
  node.append(h4(title));
  if (note) node.append(note);
  return node;
}

/** Brand: the app's own artwork, with the fallback text when the image cannot load. */
function brand(height, variant) {
  const width = variant === 'mark' ? height : (height * 182) / 48;
  const node = el('span', `brand brand--${variant}`);
  node.style.width = `${width}px`;
  node.style.height = `${height}px`;
  node.setAttribute('aria-hidden', 'true');
  const image = el('img', 'brand__img', { width: String(width), height: String(height), alt: '', 'data-variant': variant });
  image.src = `/brand/strata-${variant}-${theme()}.svg`;
  node.append(image, text('span', 'brand__fallback', variant === 'mark' ? 'S' : 'Strata'));
  return node;
}

/** Btn/IconBtn/Bar/ReadingBar/Gauge are defined in the markup tools above. */
function readingBarOf(label, value, tone = 'accent') {
  return hasReading(value) ? bar({ value, tone, label })
    : el('div', 'st-progress', { role: 'img', 'aria-label': `${label}: unavailable` });
}

/** MonitorMetric: the kit's metric markup inside a card, with its own sparkline. */
function metricTile({ label, icon, source, value, unit, sub, secondary, chart }) {
  const section = el('section', 'st-card monitor-metric', { 'aria-label': label });
  const head = el('div', 'st-metric__label');
  head.append(svg(icon, 18), document.createTextNode(label), text('span', 'monitor-metric__source xs', source));
  section.append(head);
  const reading = el('div', secondary ? 'monitor-speed-values' : 'monitor-metric__reading');
  const main = el('div');
  const amount = el('div', 'st-metric__value');
  amount.append(document.createTextNode(value));
  if (unit) amount.append(text('span', 'st-metric__unit', unit));
  main.append(amount, text('div', 'monitor-metric__sub xs muted', sub));
  reading.append(main);
  if (secondary) reading.append(secondary);
  section.append(reading);
  if (chart) section.append(chart);
  return section;
}

function secondaryValue(value, unit, sub) {
  const node = el('div');
  const amount = el('div', 'st-metric__value');
  amount.append(document.createTextNode(value));
  if (unit) amount.append(text('span', 'st-metric__unit', unit));
  node.append(amount, text('div', 'monitor-metric__sub xs muted', sub));
  return node;
}

/** ReferenceSpark: the kit's sparkline wired to a history series. */
function sparkOf(id, label, unit, maximum, tone) {
  return createSpark({ id, label, unit, maximum, tone });
}

/** The state card: badges, the two pickers, the reading line and the progress bar. */
function stateCard(view, context) {
  const section = el('section', 'st-card monitor-state', { 'aria-label': 'Model state', 'data-snapshot-skip': 'true' });
  const head = el('div', 'monitor-state__head');
  head.append(h4('Model state'));
  const badges = el('div', 'monitor-state__badges');
  for (const entry of [
    { id: 'idle', label: 'Idle' }, { id: 'reading', label: 'Reading' }, { id: 'generating', label: 'Generating' },
    { id: 'queued', label: 'Queued' }, { id: 'error', label: 'Error' },
  ]) {
    const active = context.phase === entry.id || (entry.id === 'queued' && view.queue.waiting > 0);
    const badge = text('span', 'st-badge', entry.id === 'queued' && view.queue.waiting > 0
      ? `${entry.label} (${number(view.queue.waiting)})` : entry.label);
    badge.setAttribute('data-phase', entry.id);
    if (active) badge.setAttribute('data-active', 'true');
    badges.append(badge);
  }
  head.append(badges);
  const selectors = el('div', 'monitor-device-selectors');
  if (context.devices.length > 1) {
    selectors.append(createSelect({
      ariaLabel: 'Monitor GPU',
      value: context.gpuChoice,
      options: [
        ...(context.selectedGpus.length ? [{ value: 'assigned', label: 'Assigned GPUs' }] : []),
        { value: 'all', label: `All GPUs (${context.defaultDevices.length})` },
        ...context.devices.map((card, index) => ({ value: gpuId(card), label: `GPU ${index + 1} — ${card.name}` })),
      ],
      menuMinWidth: 340,
      onChange: value => { context.setGpu(value); },
    }));
  }
  if (context.processors.length > 1) {
    selectors.append(createSelect({
      ariaLabel: 'Monitor processor',
      value: context.cpuChoice,
      options: [
        { value: 'all', label: `All processors (${context.processors.length})` },
        ...context.processors.map((processor, index) => ({ value: processor.id, label: `CPU ${index + 1} — ${processor.model}` })),
      ],
      onChange: value => { context.setCpu(value); },
    }));
  }
  if (selectors.childElementCount) head.append(selectors);
  section.append(head);

  const reading = el('div', 'monitor-state__reading small');
  reading.append(text('span', null, view.phase === 'idle' ? 'Waiting for a request' : view.phaseLabel));
  reading.append(text('span', 'muted num', context.statusDetail));
  section.append(reading);
  section.append(bar({
    value: context.progress ?? 0,
    tone: view.phase === 'reading' ? 'info' : 'accent',
    label: 'Model progress',
    indeterminate: context.writing && context.progress === null,
  }));
  return section;
}

/** The eight cards in the kit's grid: each one a MonitorMetric with a sparkline. */
function metricsGrid(context) {
  const view = context.data, history = context.history;
  const grid = el('div', 'monitor-metrics');
  const timestamps = context.timestamps;
  const known = context.throughputKnown;
  const speed = sparkOf('speed', 'Speed', 't/s', undefined, CHART.decode);
  speed.paint({
    data: history.map(entry => (known ? entry.outputTps : null)),
    timestamps,
    unit: 't/s',
    secondary: { data: history.map(entry => (known ? entry.promptTps : null)), label: 'Prefill', tone: CHART.prefill },
  });
  grid.append(metricTile({
    label: 'Speed', icon: 'gauge', source: context.throughput,
    value: number(context.decode, 1), unit: hasReading(context.decode) ? 't/s' : '',
    sub: context.writing ? 'Decode now' : context.last ? 'Decode last request' : 'Decode',
    secondary: secondaryValue(
      number(context.prefill),
      hasReading(context.prefill) ? 't/s' : '',
      view.phase === 'reading' ? 'Prefill now' : context.writing ? 'Prefill this request' : context.last ? 'Prefill last request' : 'Prefill',
    ),
    chart: speed.node,
  }));

  const gpuCharts = [];
  void gpuCharts;
  const chartOf = (id, label, key, fallback, unit, maximum, tone) => {
    const spark = sparkOf(id, label, unit, maximum, tone);
    spark.paint({ data: context.historyGpu(key, fallback), timestamps, unit, maximum });
    return spark.node;
  };

  grid.append(metricTile({
    label: 'GPU load', icon: 'gpu', source: context.gpuSource('utilizationPct', 'mean'),
    value: number(context.gpuLoad), unit: hasReading(context.gpuLoad) ? '%' : '',
    sub: context.whose('utilizationPct', 'mean') ?? context.gpuName,
    chart: chartOf('gpu-load', 'GPU load', 'utilizationPct', 'gpuLoad', '%', 100),
  }));
  grid.append(metricTile({
    label: context.shared ? 'Shared GPU memory' : 'VRAM', icon: 'layers', source: context.gpuSource('memoryUsedGb'),
    value: number(context.vram, 1),
    unit: hasReading(context.vram) ? (context.vramTotal ? `/ ${number(context.vramTotal, 0)} GB` : 'GB') : '',
    sub: context.whose('memoryUsedGb') ?? (context.shared ? 'Same memory pool as system RAM'
      : context.multipleGpusInScope ? 'Total across selected GPUs'
        : context.cacheKnown && context.selectedGpus.length === 1 ? `${number(view.expertCache.used)} experts cached` : 'GPU memory'),
    chart: chartOf('vram', context.shared ? 'Shared GPU memory' : 'VRAM', 'memoryUsedGb', 'vramUsedGb', 'GB', context.vramTotal || undefined),
  }));
  grid.append(metricTile({
    label: 'GPU temp', icon: 'thermometer', source: context.gpuSource('temperatureC', 'max'),
    value: number(context.temperature), unit: hasReading(context.temperature) ? '°C' : '',
    sub: context.whose('temperatureC', 'max') ?? (context.multipleGpusInScope ? 'Hottest selected GPU'
      : context.selectedGpus[0]?.name ?? (context.selectedGpus.length ? 'No GPU detected' : 'Automatic GPU placement')),
    chart: chartOf('gpu-temp', 'GPU temperature', 'temperatureC', 'gpuTempC', '°C', 90, 'var(--st-warn)'),
  }));
  grid.append(metricTile({
    label: 'Power', icon: 'bolt', source: context.gpuSource('powerW'),
    value: number(context.power), unit: hasReading(context.power) ? 'W' : '',
    sub: context.whose('powerW') ?? (hasReading(context.powerLimit) ? `of ${number(context.powerLimit)} W limit`
      : context.multipleGpusInScope ? 'Total across selected GPUs' : 'GPU power draw'),
    chart: chartOf('power', 'GPU power', 'powerW', 'powerW', 'W', context.powerLimit ?? undefined),
  }));
  grid.append(metricTile({
    label: 'PCIe', icon: 'link',
    source: hasReading(context.gen) ? sourceLabel(context.singleReading?.source) : context.gpuSource('pcieRxMbs'),
    value: hasReading(context.gen) ? `Gen${context.gen}` : context.multipleGpusInScope ? number(context.pcieRx, 1) : '—',
    unit: hasReading(context.gen) && hasReading(context.width) ? `x${context.width}`
      : context.multipleGpusInScope && hasReading(context.pcieRx) ? 'MB/s' : '',
    sub: hasReading(context.pcieRx)
      ? `To GPU ${number(context.pcieRx, 1)} MB/s${context.whose('pcieRxMbs') ? ` — ${context.whose('pcieRxMbs')}` : ''}`
      : context.shared ? 'Shared memory — no PCIe link'
        : context.multipleGpusInScope ? 'Total transfer to selected GPUs' : 'Transfer to GPU unavailable',
    chart: chartOf('pcie', 'PCIe transfer', 'pcieRxMbs', 'pcieRxMbs', 'MB/s', undefined, 'var(--st-info)'),
  }));
  const cpuSpark = sparkOf('cpu', 'CPU utilization', '%', 100);
  cpuSpark.paint({ data: context.historyCpu, timestamps, unit: '%', maximum: 100 });
  grid.append(metricTile({
    label: 'CPU', icon: 'cpu', source: hasReading(context.cpu) ? 'Measured' : 'Unavailable',
    value: number(context.cpu), unit: hasReading(context.cpu) ? '%' : '',
    sub: context.cpuName, chart: cpuSpark.node,
  }));
  const diskSpark = sparkOf('disk', 'Disk read', 'MB/s', undefined, 'var(--st-info)');
  diskSpark.paint({
    data: history.map(entry => (hasReading(entry.diskReadGbs) ? entry.diskReadGbs * 1024 : null)),
    timestamps, unit: 'MB/s',
  });
  const diskRead = view.hardware.diskReadGbs;
  grid.append(metricTile({
    label: 'Disk read', icon: 'disk', source: hasReading(diskRead) ? 'Measured' : 'Unavailable',
    value: number(hasReading(diskRead) ? (diskRead >= 1 ? diskRead : diskRead * 1024) : null, 1),
    unit: hasReading(diskRead) ? (diskRead >= 1 ? 'GB/s' : 'MB/s') : '',
    sub: hasReading(view.hardware.diskWriteMbs) ? `Write ${number(view.hardware.diskWriteMbs, 1)} MB/s` : 'Read throughput',
    chart: diskSpark.node,
  }));
  return grid;
}

/** Context fill: the gauge, then each labelled bar as the app draws it. */
function contextCard(context) {
  const view = context.data, section = el('section', 'st-card monitor-context');
  section.append(h4('Context fill'));
  const gaugeWrap = el('div', 'monitor-context__gauge');
  gaugeWrap.append(gauge(context.contextPct ?? 0, {
    label: hasReading(context.contextPct) ? `${Math.round(context.contextPct)}%` : '—',
    sub: context.contextKnown ? `${tokens(context.contextUsed)} / ${contextLabel(view.context.maxTokens)}` : 'No recorded request usage',
  }));
  section.append(gaugeWrap);
  const experts = view.expertCache;
  section.append(barReading('Experts in VRAM', context.cacheKnown
    ? `${number(experts.used)}${hasReading(context.cacheMemory) ? ` · ${number(context.cacheMemory, 1)} GB` : ''}` : '—'));
  section.append(readingBarOf('Experts in VRAM', context.cachePercent));
  section.append(barReading('System RAM', hasReading(view.hardware.ramUsedGb) && hasReading(view.hardware.ramTotalGb)
    ? `${number(view.hardware.ramUsedGb, 1)} / ${number(view.hardware.ramTotalGb)} GB` : '—'));
  section.append(readingBarOf('System RAM', context.ramPct, hasReading(context.ramPct) && context.ramPct > 92 ? 'danger' : 'accent'));
  section.append(barReading('GPU temperature', `${number(context.temperature)}${hasReading(context.temperature) ? ' °C' : ''}`));
  section.append(readingBarOf('GPU temperature', context.temperature, 'warn'));
  return section;
}

function barReading(label, value) {
  const node = el('div', 'monitor-bar-reading');
  node.append(text('span', null, label), text('span', 'muted num', value));
  return node;
}

/** Recent requests: the kit's table, columns in the app's order. */
function requestsCard(context) {
  const view = context.data, section = el('section', 'st-card monitor-requests');
  const head = toolbar('Recent requests');
  if (context.requests.length > 12) {
    head.append(btn(state.showAll ? 'Show fewer' : `Show all (${number(context.requests.length)})`, {
      size: 'sm', onClick: () => { state.showAll = !state.showAll; render(); },
    }));
  }
  section.append(head);
  const wrap = el('div', 'st-tablewrap monitor-request-table', { 'data-expanded': state.showAll ? 'true' : null });
  const table = el('table', 'st-table');
  const headRow = el('tr');
  const columns = [
    ['Time', null], ['Status', null], ['Prompt', 'num'], ['Reused', 'num'], ['Output', 'num'],
    ['Tok/s', 'num'], ['VRAM hit rate', 'num'], ['Duration', 'num'],
  ];
  for (const [label, cls] of columns) {
    const th = text('th', cls, label);
    if (label === 'VRAM hit rate') th.setAttribute('title', 'Experts already in GPU memory; PCIe share is shown separately when reported.');
    headRow.append(th);
  }
  const thead = el('thead');
  thead.append(headRow);
  table.append(thead);
  const body = el('tbody');
  const visible = state.showAll ? context.requests : context.requests.slice(0, 12);
  if (!visible.length) {
    const empty = el('tr');
    const cell = text('td', 'muted', 'No requests yet');
    cell.setAttribute('colspan', '8');
    empty.append(cell);
    body.append(empty);
  }
  for (const request of visible) {
    const tr = el('tr');
    tr.append(text('td', null, clockTime(request.at)));
    const status = el('td');
    const badge = text('span', 'request-status', requestStatus(request));
    badge.setAttribute('data-state', request.state);
    status.append(badge);
    tr.append(status);
    tr.append(text('td', 'num', number(request.tokensIn)));
    tr.append(text('td', 'num', number(request.cachedTokens)));
    tr.append(text('td', 'num', number(request.tokensOut)));
    tr.append(text('td', 'num', number(request.tps, 1)));
    const rate = el('td', 'num');
    rate.append(document.createTextNode(hasReading(request.hitRate) ? `${number(request.hitRate * 100, 1)}%` : '—'));
    if (hasReading(request.pcieShare) && request.pcieShare > 0) {
      rate.append(text('span', 'xs muted', ` +${number(request.pcieShare * 100, 1)}% PCIe`));
    }
    tr.append(rate);
    tr.append(text('td', 'num', request.durationMs ? duration(request.durationMs) : '—'));
    body.append(tr);
  }
  table.append(body);
  wrap.append(table);
  section.append(wrap);
  if (view.totals.requests > 0) {
    section.append(text('p', 'small muted monitor-request-totals', requestSummary(
      { requests: view.totals.requests, output: context.outputSpeed, reading: context.promptSpeed, reused: view.totals.cachedTokens },
      { number, tokens },
    )));
  }
  return section;
}

/** Conversation cache: parked conversations, their memory and reuse. */
function cacheCard(context) {
  const cache = context.cache;
  const section = el('section', 'st-card monitor-cache', { 'data-snapshot-skip': 'true' });
  const note = context.lastReused ? text('span', 'small muted',
    `${number(cache?.requestsReused ?? context.reusedTotal ?? 0)} of ${number(cache?.requests ?? context.requests.length)} requests reused prompt tokens`) : null;
  section.append(toolbar('Conversation cache', note));
  if (cache?.enabled) {
    const bars = el('div', 'monitor-cache-bars');
    const parked = el('div');
    parked.append(barReading('Parked conversations', `${number(cache.parked)} / ${number(cache.slots)}`));
    parked.append(readingBarOf('Parked conversations', ratio(cache.parked, cache.slots)));
    const memory = el('div');
    memory.append(barReading('Their memory (RAM)', `${number(cache.memoryGb, 1)} / ${number(cache.budgetGb, 1)} GB`));
    memory.append(readingBarOf('Conversation cache memory', ratio(cache.memoryGb, cache.budgetGb)));
    bars.append(parked, memory);
    section.append(bars);
  }
  const facts = el('dl', 'monitor-cache-facts');
  const fact = (label, value) => {
    const entry = el('div');
    entry.append(text('dt', null, label), text('dd', null, value));
    return entry;
  };
  facts.append(fact('Last request', context.lastCacheText));
  facts.append(fact('Reused since start', hasReading(context.reusedTotal) ? `${tokens(context.reusedTotal)} tokens` : '—'));
  if (cache?.enabled) {
    facts.append(fact('Parked / restored', `${number(cache.parks)} / ${number(cache.restores)}${cache.evictions ? ` · ${number(cache.evictions)} evicted` : ''}`));
    if (cache.lastEvent) {
      facts.append(fact('Last switch', `${cache.lastEvent === 'parked' ? 'Parked' : 'Restored'} ${tokens(cache.lastTokens)} tokens${cache.lastAt ? ` · ${clockTime(new Date(cache.lastAt * 1000).toISOString())}` : ''}`));
    }
  }
  section.append(facts);
  section.append(text('p', 'small muted', cache?.enabled
    ? 'Parked conversations resume from their saved state. The oldest is removed when the cache fills.'
    : context.lastReused ? 'Follow-up requests can reuse the previous prompt’s cached tokens.'
      : 'Cache details appear when the engine reports prompt reuse.'));
  return section;
}

/** The readings strip under the cards: energy, fan, clock and extra temperatures. */
function readingsCard(context) {
  if (!context.readingsStrip.length) return null;
  const section = el('section', 'st-card monitor-readings', { 'aria-label': 'Energy and temperature readings' });
  const list = el('dl');
  for (const entry of context.readingsStrip) {
    const item = el('div');
    item.append(text('dt', null, entry.label), text('dd', 'num', entry.value));
    list.append(item);
  }
  section.append(list);
  return section;
}

/** The whole Monitor body, in the app's order. */
function overview(context, frozen) {
  const node = el('div', 'stack stack--lg monitor-capture monitor-dashboard');
  node.id = 'snapshot';
  if (frozen) {
    const header = el('header', 'section-toolbar');
    const box = el('div');
    const title = el('div', 'snapshot__brand-title');
    title.append(brand(24, 'lockup'));
    box.append(title, text('p', 'small muted', `${frozen.modelLabel} — ${frozen.time}`));
    header.append(box);
    node.append(header);
  }
  node.append(stateCard(context.data, context));
  node.append(metricsGrid(context));
  const readings = readingsCard(context);
  if (readings) node.append(readings);
  const pair = el('div', 'monitor-context-requests');
  pair.append(contextCard(context), requestsCard(context));
  node.append(pair);
  node.append(cacheCard(context));
  return node;
}

/** requestSummary(): the app's plain sentence under the request table. */
function requestSummary(input, format) {
  const has = n => typeof n === 'number' && Number.isFinite(n) && n > 0;
  const requests = format.tokens(input.requests);
  if (has(input.output) && has(input.reading) && has(input.reused)) {
    return `In ${requests} requests your average output was ${format.number(input.output, 1)} tok/s and prompt reading ${format.number(input.reading)} tok/s, reusing ${format.tokens(input.reused)} tokens.`;
  }
  if (has(input.output) && has(input.reading)) {
    return `In ${requests} requests your average output was ${format.number(input.output, 1)} tok/s and prompt reading ${format.number(input.reading)} tok/s.`;
  }
  if (has(input.output) && has(input.reused)) {
    return `In ${requests} requests your average output was ${format.number(input.output, 1)} tok/s, reusing ${format.tokens(input.reused)} tokens.`;
  }
  if (has(input.output)) return `In ${requests} requests your average output was ${format.number(input.output, 1)} tok/s.`;
  return `${requests} requests so far.`;
}

/* ------------------------------------------------------------ the polling */

/** The engine answers /metrics through this page; the key stays on the server. */
async function poll() {
  try {
    const reply = await fetch('/metrics', { cache: 'no-store' });
    const payload = await reply.json();
    if (!reply.ok) {
      state.error = payload?.error?.message ?? `The engine answered ${reply.status}.`;
      state.raw = null;
    } else {
      state.error = null;
      state.raw = payload;
    }
  } catch {
    state.error = 'The serving engine did not answer. Is Strata serving a model?';
    state.raw = null;
  }
  render();
}

let context = null;
let closeMenu = null;

function render() {
  if (state.openSelect) return;              /* keep the picker a person is using */
  const shell = document.getElementById('screen-body');
  const notice = document.getElementById('screen-error');
  const detail = document.getElementById('title-detail');
  const shot = document.getElementById('snapshot-btn');
  notice.replaceChildren();
  if (state.saveError) {
    const note = text('p', 'inline-error', state.saveError);
    note.setAttribute('role', 'alert');
    notice.append(note);
  } else if (state.error) {
    const note = text('p', 'inline-error', state.error);
    note.setAttribute('role', 'alert');
    notice.append(note);
  }
  if (!state.raw) {
    context = null;
    shell.replaceChildren();
    detail.textContent = 'No model loaded';
    paintChip(null);
    if (shot) shot.disabled = true;
    return;
  }
  context = inspect(state.raw);
  const runtime = runtimeOf(state.raw);
  paintChip(runtime);
  detail.textContent = runtime.detail;
  if (shot) {
    shot.disabled = state.saving;
    const label = state.saving ? 'Preparing screenshot…' : 'Save Monitor screenshot';
    shot.title = label;
    shot.setAttribute('aria-label', label);
  }
  const frozen = state.frozen ? { modelLabel: state.frozen.modelLabel, time: state.frozen.time } : null;
  shell.replaceChildren(overview(context, frozen));
}

/** The sidebar chip: the same state, name and devices as the app's enginechip. */
function paintChip(runtime) {
  const chip = document.getElementById('enginechip');
  if (!chip) return;
  if (!runtime) {
    chip.setAttribute('data-state', 'off');
    chip.querySelector('.enginechip__title').textContent = 'No model loaded';
    chip.querySelector('.enginechip__sub').textContent = 'View model versions';
    return;
  }
  const busy = ['Reading prompt', 'Thinking', 'Generating', 'Loading'].includes(runtime.status);
  chip.setAttribute('data-state', runtime.status === 'Ready' ? 'ready' : busy ? 'busy' : 'off');
  chip.querySelector('.enginechip__title').textContent = runtime.label;
  chip.querySelector('.enginechip__sub').textContent = runtime.sub;
  chip.setAttribute('title', `${runtime.label} · ${runtime.sub} · ${runtime.status}`);
  chip.setAttribute('aria-label', `${runtime.label} · ${runtime.sub}`);
  const use = chip.querySelector('.enginechip__family use');
  if (use) use.setAttribute('href', `/icons/sprite.svg#i-${modelFamilyIcon(runtime.family)}`);
}

/* ------------------------------------------------------------- screenshot */

async function dataUrl(path) {
  const reply = await fetch(path);
  const buffer = await reply.arrayBuffer();
  const kind = path.endsWith('.svg') ? 'image/svg+xml' : path.endsWith('.woff2') ? 'font/woff2' : path.endsWith('.png') ? 'image/png' : 'application/octet-stream';
  let base = '';
  const bytes = new Uint8Array(buffer);
  for (let index = 0; index < bytes.length; index += 8192) base += String.fromCharCode(...bytes.subarray(index, index + 8192));
  return `data:${kind};base64,${btoa(base)}`;
}

/** The kit's own font faces, inlined so a captured picture paints them. */
async function embedFonts(css) {
  const paths = [...new Set([...css.matchAll(/url\((['"]?)(\/[^)'"\s]+)\1\)/g)].map(match => match[2]))];
  const urls = await Promise.all(paths.map(async path => [path, await dataUrl(path)]));
  let out = css;
  for (const [path, url] of urls) out = out.split(`(${path})`).join(`(${url})`);
  return out;
}

/** monitorPng(): the whole view with the sprite symbols inlined, as a PNG data URL. */
async function monitorPng(node) {
  await document.fonts.ready;
  const [cssText, spriteText] = await Promise.all([
    fetch(STYLE).then(reply => reply.text()),
    fetch('/icons/sprite.svg').then(reply => reply.text()),
  ]);
  const css = await embedFonts(cssText);
  const sprite = new DOMParser().parseFromString(spriteText, 'image/svg+xml');
  const clone = node.cloneNode(true);
  clone.removeAttribute('id');
  clone.querySelectorAll('[data-snapshot-skip]').forEach(each => each.remove());
  for (const use of clone.querySelectorAll('svg use')) {
    const id = use.getAttribute('href')?.split('#')[1];
    const symbol = id && sprite.getElementById(id);
    const host = use.parentElement;
    if (!symbol || !host) continue;
    const group = document.createElementNS('http://www.w3.org/2000/svg', 'g');
    for (const attribute of symbol.attributes) {
      if (attribute.name === 'viewBox') host.setAttribute(attribute.name, attribute.value);
      else if (attribute.name !== 'id') group.setAttribute(attribute.name, attribute.value);
    }
    for (const child of symbol.childNodes) group.appendChild(child.cloneNode(true));
    use.replaceWith(group);
  }
  for (const image of clone.querySelectorAll('img')) image.src = await dataUrl(image.getAttribute('src') ?? '');
  clone.querySelectorAll('svg').forEach(each => each.setAttribute('xmlns', 'http://www.w3.org/2000/svg'));
  const computed = getComputedStyle(document.documentElement);
  for (const name of computed) if (name.startsWith('--')) clone.style.setProperty(name, computed.getPropertyValue(name));
  const rect = node.getBoundingClientRect();
  clone.style.width = `${rect.width}px`;
  clone.style.position = 'static';
  const width = Math.ceil(rect.width), height = Math.ceil(rect.height);
  const markup = new XMLSerializer().serializeToString(clone);
  const svgMarkup = `<svg xmlns="http://www.w3.org/2000/svg" width="${width}" height="${height}">`
    + `<style><![CDATA[${css}]]></style>`
    + `<foreignObject width="${width}" height="${height}"><div xmlns="http://www.w3.org/1999/xhtml">${markup}</div></foreignObject></svg>`;
  const image = new Image();
  await new Promise((resolve, reject) => {
    image.onload = resolve;
    image.onerror = () => reject(new Error('The screenshot could not be prepared.'));
    image.src = `data:image/svg+xml;charset=utf-8,${encodeURIComponent(svgMarkup)}`;
  });
  const ratio = 2;
  const canvas = document.createElement('canvas');
  canvas.width = width * ratio;
  canvas.height = height * ratio;
  const painter = canvas.getContext('2d');
  painter.fillStyle = computed.getPropertyValue('--st-surface').trim() || getComputedStyle(document.body).backgroundColor || '#ffffff';
  painter.fillRect(0, 0, canvas.width, canvas.height);
  painter.drawImage(image, 0, 0, canvas.width, canvas.height);
  return canvas.toDataURL('image/png');
}

function downloadSnapshot(data) {
  const encoded = data.slice(data.indexOf(',') + 1);
  const bytes = Uint8Array.from(atob(encoded), character => character.charCodeAt(0));
  const url = URL.createObjectURL(new Blob([bytes], { type: 'image/png' }));
  const link = el('a');
  link.href = url;
  link.download = `Strata-Monitor-${new Date().toISOString().slice(0, 10)}.png`;
  document.body.append(link);
  link.click();
  link.remove();
  setTimeout(() => URL.revokeObjectURL(url), 1000);
}

/** Saves the picture and says so: a download gives no sign of its own in some windows. */
function saveSnapshotWithNotice(data) {
  try {
    downloadSnapshot(data);
    showToast('success', 'Screenshot saved', 'It is in your Downloads folder.');
  } catch {
    showToast('error', 'The screenshot was not saved', 'Try again, or take a screenshot of this window instead.');
  }
}

async function saveScreenshot() {
  if (!state.raw || state.saving) return;
  state.saving = true;
  state.snapshotOpen = true;
  state.screenshot = '';
  state.saveError = '';
  state.frozen = {
    time: new Date().toLocaleString(LOCALE),
    modelLabel: runtimeOf(state.raw).label,
  };
  renderDialog();
  render();
  try {
    state.screenshot = await monitorPng(document.getElementById('snapshot'));
  } catch (error) {
    state.saveError = error instanceof Error ? error.message : 'Screenshot could not be saved.';
  } finally {
    state.frozen = null;
    state.saving = false;
  }
  renderDialog();
  render();
}

/* ----------------------------------------------------- dialogs and toasts */

function removeDialog() {
  document.querySelector('.dialog-layer')?.remove();
}

/** Dialog: the kit's modal surface, mounted on the dialog layer. */
function renderDialog() {
  removeDialog();
  if (!state.snapshotOpen) return;
  const layer = el('div', 'dialog-layer');
  layer.append(el('div', 'dialog-scrim', { 'aria-hidden': 'true' }));
  const surface = el('section', 'dialog-surface', { role: 'dialog', 'aria-modal': 'true', 'aria-labelledby': 'snapshot-title', tabindex: '-1' });
  const head = el('header', 'dialog-head');
  const heading = text('h2', 'h3', 'Monitor screenshot');
  heading.setAttribute('id', 'snapshot-title');
  const actions = el('div', 'dialog-head__actions');
  actions.append(iconButton('x', 'Close Monitor screenshot', 19, closeSnapshot));
  head.append(heading, actions);
  surface.append(head);
  const body = el('div', 'dialog-body');
  const preview = el('div', 'snapshot-preview', { 'aria-busy': state.saving ? 'true' : null });
  if (state.saving) {
    const waiting = text('p', 'small muted', 'Preparing your screenshot…');
    waiting.setAttribute('role', 'status');
    preview.append(waiting);
  } else if (state.screenshot) preview.append(el('img', null, { src: state.screenshot, alt: 'Captured Strata Monitor readings' }));
  else {
    const note = text('p', 'inline-error', state.saveError || 'Screenshot could not be prepared.');
    note.setAttribute('role', 'alert');
    const retry = el('div');
    retry.append(note, btn('Try again', { onClick: () => void saveScreenshot() }));
    preview.append(retry);
  }
  body.append(preview);
  if (state.screenshot && !state.saving) {
    const caption = 'My local AI performance with Strata';
    const project = 'https://github.com/Niko1221/Strata';
    const share = el('div', 'snapshot-share-actions');
    const xLink = el('a', 'st-btn st-btn--secondary', {
      href: `https://x.com/intent/post?text=${encodeURIComponent(`${caption}\n${project}`)}`, target: '_blank', rel: 'noreferrer',
    });
    xLink.append(document.createTextNode('Share to X '), svg('link', 15));
    xLink.addEventListener('click', () => downloadSnapshot(state.screenshot));
    const reddit = el('a', 'st-btn st-btn--secondary', {
      href: `https://www.reddit.com/submit?title=${encodeURIComponent(caption)}&url=${encodeURIComponent(project)}`, target: '_blank', rel: 'noreferrer',
    });
    reddit.append(document.createTextNode('Share to Reddit '), svg('link', 15));
    reddit.addEventListener('click', () => downloadSnapshot(state.screenshot));
    share.append(xLink, reddit);
    body.append(share, text('p', 'small muted', 'Sharing downloads the image and opens a draft. Attach the image to your post.'));
  }
  surface.append(body);
  const footer = el('footer', 'dialog-actions');
  footer.append(
    btn('Close', { onClick: closeSnapshot }),
    btn('Download', { variant: 'primary', icon: 'download', disabled: !state.screenshot || state.saving, onClick: () => saveSnapshotWithNotice(state.screenshot) }),
  );
  surface.append(footer);
  layer.append(surface);
  document.body.append(layer);
  layer.querySelector('.dialog-scrim').addEventListener('click', closeSnapshot);
  surface.querySelector('.dialog-head__actions button')?.focus();
}

function closeSnapshot() {
  state.snapshotOpen = false;
  removeDialog();
}

/** Toasts: the kit's markup, tones and dismiss control. */
function showToast(tone, title, body) {
  const icons = { success: 'check', info: 'info', warn: 'warning', error: 'error' };
  const wrap = document.getElementById('toasts') ?? document.body;
  const node = el('div', 'st-toast st-toast--toned', { 'data-tone': tone });
  const icon = el('span', 'st-toast__icon');
  icon.append(svg(icons[tone] ?? 'info', 20));
  const copy = el('div');
  copy.style.flex = '1';
  copy.style.minWidth = '0';
  copy.append(text('div', 'st-toast__title', title));
  if (body) copy.append(text('div', 'st-toast__body', body));
  const dismiss = iconButton('chevron', 'Dismiss', 15);
  dismiss.classList.add('st-btn--sm');
  dismiss.firstChild.style.transform = 'rotate(90deg)';
  dismiss.addEventListener('click', () => node.remove());
  node.append(icon, copy, dismiss);
  wrap.append(node);
  setTimeout(() => node.remove(), 5000);
}

/* ------------------------------------------------------------------ theme */

function prefs() {
  try { return JSON.parse(localStorage.getItem(PREFS) ?? '{}') ?? {}; } catch { return {}; }
}

function theme() {
  const wanted = prefs().theme ?? 'system';
  return wanted === 'dark' ? 'dark' : wanted === 'light' ? 'light'
    : window.matchMedia('(prefers-color-scheme: dark)').matches ? 'dark' : 'light';
}

function applyTheme() {
  const current = theme();
  document.documentElement.dataset.theme = current;
  document.querySelector('meta[name="theme-color"]')?.setAttribute('content', current === 'dark' ? '#0e1113' : '#f9fafb');
  for (const image of document.querySelectorAll('.brand__img')) {
    image.src = `/brand/strata-${image.dataset.variant ?? 'lockup'}-${current}.svg`;
  }
  for (const button of document.querySelectorAll('.theme-switch, .nav__collapse')) {
    const label = current === 'dark' ? 'Switch to light mode' : 'Switch to dark mode';
    if (button.classList.contains('theme-switch')) {
      button.setAttribute('aria-label', label);
      button.title = label;
      const use = button.querySelector('use');
      if (use) use.setAttribute('href', `/icons/sprite.svg#i-${current === 'dark' ? 'sun' : 'moon'}`);
    }
  }
}

function setTheme(next) {
  localStorage.setItem(PREFS, JSON.stringify({ ...prefs(), theme: next }));
  applyTheme();
}

/* ------------------------------------------------------------------- boot */

/** FloatingMenu: the kit's own menu panel, placed next to the control that opened it. */
function openFloatingMenu(anchor, title, items) {
  closeFloatingMenu();
  const panel = el('div', 'menu', { role: 'menu' });
  panel.setAttribute('aria-label', title);
  panel.style.position = 'fixed';
  panel.style.width = '232px';
  panel.style.maxWidth = 'calc(100dvw - 24px)';
  panel.style.overflowY = 'auto';
  panel.style.zIndex = 'var(--layer-popover)';
  for (const item of items) panel.append(item);
  document.body.append(panel);
  const rect = anchor.getBoundingClientRect();
  const height = panel.getBoundingClientRect().height;
  const left = Math.max(12, Math.min(rect.left ?? 12, window.innerWidth - Math.min(232, window.innerWidth - 24) - 12));
  const below = (rect.bottom ?? 12) + 8;
  const top = below + height + 12 <= window.innerHeight ? below : Math.max(12, (rect.top ?? window.innerHeight) - height - 6);
  panel.style.left = `${left}px`;
  panel.style.top = `${top}px`;
  panel.style.maxHeight = `calc(100dvh - ${top + 12}px)`;
  anchor.setAttribute('aria-expanded', 'true');
  const outside = event => {
    if (!panel.contains(event.target) && !anchor.contains(event.target)) closeFloatingMenu();
  };
  document.addEventListener('pointerdown', outside);
  panel.addEventListener('keydown', event => {
    const nodes = [...panel.querySelectorAll('[role="menuitem"]:not(:disabled)')];
    const at = nodes.indexOf(document.activeElement);
    if (event.key === 'Escape' || event.key === 'Tab') {
      event.preventDefault();
      closeFloatingMenu();
      anchor.focus({ preventScroll: true });
    } else if (event.key === 'ArrowDown') {
      event.preventDefault();
      nodes[Math.min(nodes.length - 1, at + 1)]?.focus();
    } else if (event.key === 'ArrowUp') {
      event.preventDefault();
      nodes[Math.max(0, at - 1)]?.focus();
    }
  });
  panel.querySelector('[role="menuitem"]:not(:disabled)')?.focus();
  closeMenu = () => {
    document.removeEventListener('pointerdown', outside);
    panel.remove();
    anchor.setAttribute('aria-expanded', 'false');
    anchor.focus({ preventScroll: true });
    closeMenu = null;
  };
}

function closeFloatingMenu() {
  closeMenu?.();
}

function wire() {
  const app = document.getElementById('app');
  const collapse = document.getElementById('collapse-btn');
  const compact = window.matchMedia('(max-width: 1279px)');
  const narrow = window.matchMedia('(max-width: 767px)');
  let collapsed = false;                    /* the icon-only rail on a wide window */
  let navOpen = false;                      /* the overlay on a compact window */

  function navVisible() {
    return navOpen && compact.matches;
  }

  function sync() {
    app.dataset.layout = narrow.matches ? 'mobile' : compact.matches ? 'compact' : 'desktop';
    app.dataset.rail = compact.matches ? String(!navVisible()) : String(collapsed);
    if (navOpen && !compact.matches) navOpen = false;
    if (navOpen && !compact.matches) app.removeAttribute('data-nav-open');
    else if (navVisible()) app.setAttribute('data-nav-open', 'true');
    else app.removeAttribute('data-nav-open');
    const scrim = document.querySelector('.nav-scrim');
    if (navVisible() && !scrim) {
      const node = el('button', 'nav-scrim', { tabindex: '-1', 'aria-hidden': 'true', 'aria-label': 'Close navigation', type: 'button' });
      node.addEventListener('click', () => { navOpen = false; sync(); });
      app.prepend(node);
    } else if (!navVisible() && scrim) scrim.remove();
    if (collapse) {
      const label = compact.matches ? (navOpen ? 'Hide sidebar' : 'Show sidebar') : (collapsed ? 'Show sidebar' : 'Hide sidebar');
      collapse.setAttribute('aria-label', label);
      collapse.title = label;
      collapse.setAttribute('aria-pressed', String(collapsed));
    }
  }

  collapse?.addEventListener('click', () => {
    if (compact.matches) navOpen = !navOpen;
    else collapsed = !collapsed;
    sync();
  });
  document.getElementById('open-nav-btn')?.addEventListener('click', () => { navOpen = true; sync(); });
  document.getElementById('snapshot-btn')?.addEventListener('click', () => void saveScreenshot());
  document.getElementById('snapshot-btn-mobile')?.addEventListener('click', () => void saveScreenshot());
  document.getElementById('theme-btn')?.addEventListener('click', () => setTheme(theme() === 'dark' ? 'light' : 'dark'));
  document.getElementById('more-btn')?.addEventListener('click', event => {
    const anchor = event.currentTarget;
    if (closeMenu) { closeFloatingMenu(); return; }
    const item = (route, label, icon) => {
      const link = el('a', 'menu__item', { href: route, role: 'menuitem' });
      link.append(svg(icon, 18));
      link.append(document.createTextNode(label));
      link.addEventListener('click', () => closeFloatingMenu());
      return link;
    };
    openFloatingMenu(anchor, 'More', [item('/serving', 'Serving', 'link'), item('/settings', 'Settings', 'settings')]);
  });
  document.addEventListener('keydown', event => {
    if (event.key !== 'Escape') return;
    if (state.snapshotOpen && document.querySelector('.dialog-layer')) closeSnapshot();
    else if (closeMenu) closeFloatingMenu();
    else if (navVisible()) { navOpen = false; sync(); }
  });
  compact.addEventListener('change', sync);
  narrow.addEventListener('change', sync);
  window.matchMedia('(prefers-color-scheme: dark)').addEventListener('change', applyTheme);
  applyTheme();
  sync();
}

wire();
poll();
setInterval(poll, POLL_MS);
