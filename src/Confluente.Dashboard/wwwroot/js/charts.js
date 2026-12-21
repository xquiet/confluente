// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

/**
 * Chart primitives, drawn as plain SVG against the CSS custom properties in
 * dashboard.css. No charting library and no CDN: the page runs under a CSP
 * with no 'unsafe-inline' and ships inside an RPM, so every byte it executes
 * is one this package carries.
 *
 * Every label is inserted with textContent. Model ids, provider names and
 * incident details all originate in config files and upstream error bodies —
 * untrusted by the time they reach here — so none of them is ever
 * concatenated into markup.
 * @module
 */

import { tickFormatter } from './format.js';

const SVG_NS = 'http://www.w3.org/2000/svg';

/**
 * Categorical slots, in the data-viz reference palette's fixed order. That
 * order is the colourblind-safety mechanism: assign from slot 1 upward and
 * never cycle past slot 8 — a ninth series folds into "Other" instead.
 * @type {string[]}
 */
export const SERIES = [
  'var(--cf-s1)', 'var(--cf-s2)', 'var(--cf-s3)', 'var(--cf-s4)',
  'var(--cf-s5)', 'var(--cf-s6)', 'var(--cf-s7)', 'var(--cf-s8)',
];

/** The four reserved status tokens. Never used as a series colour. */
export const STATUS = {
  good: 'var(--cf-good)',
  warning: 'var(--cf-warning)',
  serious: 'var(--cf-serious)',
  critical: 'var(--cf-critical)',
};

/** Maximum categorical series before the tail folds into "Other". */
export const MAX_SERIES = 8;

/**
 * Stable colour for a named entity. Keyed on the name so a filter that drops
 * a series never repaints the survivors — a reader who learned "deepseek is
 * blue" must not be told otherwise by an unrelated change.
 */
const assigned = new Map();

/**
 * The colour for an entity, assigned on first sight and kept for the session.
 * @param {string} name Entity name (provider, model, kind).
 * @returns {string} A CSS colour value.
 */
export function colorFor(name) {
  if (!assigned.has(name)) {
    const slot = assigned.size % MAX_SERIES;
    assigned.set(name, SERIES[slot]);
  }
  return assigned.get(name);
}

function el(tag, attrs = {}) {
  const node = document.createElementNS(SVG_NS, tag);
  for (const [k, v] of Object.entries(attrs)) {
    if (v !== null && v !== undefined) node.setAttribute(k, String(v));
  }
  return node;
}

function text(content, attrs = {}) {
  const node = el('text', attrs);
  node.textContent = content;
  return node;
}

/**
 * Nice round axis maximum at or above the data maximum, so ticks land on
 * readable numbers rather than on the data's own extremes.
 * @param {number} max
 * @returns {number}
 */
function niceMax(max) {
  if (max <= 0) return 1;
  const mag = 10 ** Math.floor(Math.log10(max));
  const norm = max / mag;
  const step = norm <= 1 ? 1 : norm <= 2 ? 2 : norm <= 2.5 ? 2.5 : norm <= 5 ? 5 : 10;
  return step * mag;
}

/** Evenly spaced tick values from 0 to max. */
function ticks(max, n = 4) {
  const out = [];
  for (let i = 0; i <= n; i += 1) out.push((max / n) * i);
  return out;
}

// ---- tooltip ----

let tipNode = null;

function tooltip() {
  if (!tipNode) {
    tipNode = document.createElement('div');
    tipNode.className = 'cf-tooltip d-none';
    tipNode.setAttribute('role', 'status');
    document.body.appendChild(tipNode);
  }
  return tipNode;
}

/**
 * Shows the tooltip near a pointer or focused mark.
 *
 * Rows are built as DOM nodes with textContent — never an innerHTML string —
 * because the names flowing through here come from config and from upstream
 * error bodies.
 *
 * @param {{clientX: number, clientY: number}} at Pointer position.
 * @param {string} title Context line (a category, a timestamp).
 * @param {Array<{name: string, value: string, color?: string}>} rows
 *   Value leads, name follows: the reader already has the series and wants
 *   the number.
 */
export function showTooltip(at, title, rows) {
  const tip = tooltip();
  tip.textContent = '';

  if (title) {
    const head = document.createElement('div');
    head.className = 'cf-tooltip-title';
    head.textContent = title;
    tip.appendChild(head);
  }
  for (const row of rows) {
    const line = document.createElement('div');
    line.className = 'cf-tooltip-row';
    if (row.color) {
      const key = document.createElement('span');
      key.className = 'cf-tooltip-key';
      key.style.background = row.color;
      line.appendChild(key);
    }
    const value = document.createElement('span');
    value.className = 'cf-tooltip-value';
    value.textContent = row.value;
    line.appendChild(value);

    const name = document.createElement('span');
    name.className = 'cf-tooltip-name';
    name.textContent = row.name;
    line.appendChild(name);

    tip.appendChild(line);
  }

  tip.classList.remove('d-none');
  // Place after measuring, and flip near the viewport edge so a tooltip at the
  // right-hand column is not cut off.
  const box = tip.getBoundingClientRect();
  let x = at.clientX + 14;
  let y = at.clientY + 14;
  if (x + box.width > window.innerWidth - 8) x = at.clientX - box.width - 14;
  if (y + box.height > window.innerHeight - 8) y = at.clientY - box.height - 14;
  tip.style.left = `${Math.max(8, x)}px`;
  tip.style.top = `${Math.max(8, y)}px`;
}

/** Hides the tooltip. */
export function hideTooltip() {
  if (tipNode) tipNode.classList.add('d-none');
}

/**
 * Wires hover, focus and keyboard access onto a mark. The hit target is passed
 * separately and is always larger than the painted mark — an 8px dot is a
 * pinpoint nobody hits reliably.
 * @param {SVGElement} hit The transparent hit rectangle.
 * @param {string} title Tooltip context line.
 * @param {Array<{name: string, value: string, color?: string}>} rows
 * @param {string} label Accessible name for the mark.
 */
function bindHover(hit, title, rows, label) {
  hit.setAttribute('tabindex', '0');
  hit.setAttribute('role', 'img');
  hit.setAttribute('aria-label', label);
  const show = (ev) => showTooltip(ev, title, rows);
  hit.addEventListener('pointermove', show);
  hit.addEventListener('pointerenter', show);
  hit.addEventListener('pointerleave', hideTooltip);
  // Keyboard focus gets the same detail as hover, anchored on the mark itself.
  hit.addEventListener('focus', () => {
    const box = hit.getBoundingClientRect();
    showTooltip({ clientX: box.left + box.width / 2, clientY: box.top }, title, rows);
  });
  hit.addEventListener('blur', hideTooltip);
}

/**
 * Horizontal ranked bars — the form for comparing magnitude across named
 * categories whose names need room to read.
 *
 * One series, so one colour (no legend, no value-ramp): colouring each bar
 * darker-where-bigger would double-encode length as hue and spend the only
 * free channel on information the bar already shows. The exception is an
 * explicit per-row `color`, used where the row *is* a status.
 *
 * @param {HTMLElement} host Container; emptied first.
 * @param {Array<{label: string, value: number, color?: string, meta?: string, detail?: Array}>} rows
 * @param {{valueFormat?: (v: number) => string, unit?: string}} [opts]
 */
export function rankedBars(host, rows, opts = {}) {
  host.textContent = '';
  const fmt = opts.valueFormat || ((v) => v.toLocaleString('en-US'));
  if (!rows.length) {
    empty(host, 'No requests in this window');
    return;
  }

  const barH = 20;          // <= 24px: never fill the band; leftover is air
  const gap = 12;
  const labelW = 132;
  const valueW = 72;
  const top = 6;
  const width = Math.max(host.clientWidth || 560, 320);
  const plotW = Math.max(width - labelW - valueW, 80);
  const height = top + rows.length * (barH + gap);

  const svg = el('svg', {
    viewBox: `0 0 ${width} ${height}`,
    height,
    role: 'group',
    'aria-label': opts.unit ? `Ranked bars, ${opts.unit}` : 'Ranked bars',
  });

  const max = niceMax(Math.max(...rows.map((r) => r.value)));

  rows.forEach((row, i) => {
    const y = top + i * (barH + gap);
    const w = max > 0 ? Math.max((row.value / max) * plotW, row.value > 0 ? 2 : 0) : 0;
    const color = row.color || SERIES[0];

    // Row label in a text token, with the colour carried by the mark beside
    // it — a light categorical hue is illegible as text on either surface.
    const name = text(row.label, {
      x: 0, y: y + barH / 2 + 4, class: 'cf-label-text',
    });
    svg.appendChild(name);

    // 4px rounded data-end, square at the baseline: drawn as a path rather
    // than a rect so only the far end is rounded.
    const r = Math.min(4, w / 2);
    const x0 = labelW;
    const bar = el('path', {
      d: w <= 0
        ? `M ${x0} ${y} L ${x0} ${y}`
        : `M ${x0} ${y} H ${x0 + w - r} Q ${x0 + w} ${y} ${x0 + w} ${y + r}` +
          ` V ${y + barH - r} Q ${x0 + w} ${y + barH} ${x0 + w - r} ${y + barH} H ${x0} Z`,
      fill: color,
      class: 'cf-mark',
    });
    svg.appendChild(bar);

    // Value at the tip: one number, read off the data. A second number would
    // compete with the first, so anything else goes to the tooltip.
    svg.appendChild(text(fmt(row.value), {
      x: x0 + w + 8, y: y + barH / 2 + 4, class: 'cf-value-text',
    }));

    const hit = el('rect', {
      x: 0, y: y - gap / 2, width, height: barH + gap, class: 'cf-hit',
    });
    const detail = row.detail && row.detail.length
      ? row.detail
      : [{ name: opts.unit || '', value: fmt(row.value), color }];
    bindHover(hit, row.label, detail, `${row.label}: ${fmt(row.value)}`);
    svg.appendChild(hit);
  });

  host.appendChild(svg);
}

/**
 * Column chart over time — one measure on one axis.
 *
 * Deliberately not a dual-axis chart: requests and cost live on scales that
 * have no honest shared alignment, so the panel switches measure instead of
 * plotting both. That switch is the whole reason the measure toggle exists.
 *
 * @param {HTMLElement} host Container; emptied first.
 * @param {Array<{label: string, value: number, title: string, detail: Array}>} points
 * @param {{valueFormat?: (v: number) => string, unit?: string, color?: string}} [opts]
 */
export function columns(host, points, opts = {}) {
  host.textContent = '';
  const fmt = opts.valueFormat || ((v) => v.toLocaleString('en-US'));
  if (!points.length) {
    empty(host, 'No activity in this window');
    return;
  }

  const width = Math.max(host.clientWidth || 900, 320);
  const height = 240;
  const padL = 56;
  const padR = 12;
  const padT = 10;
  const padB = 28;
  const plotW = width - padL - padR;
  const plotH = height - padT - padB;
  const color = opts.color || SERIES[0];

  const svg = el('svg', {
    viewBox: `0 0 ${width} ${height}`,
    height,
    role: 'group',
    'aria-label': opts.unit ? `Columns over time, ${opts.unit}` : 'Columns over time',
  });

  const max = niceMax(Math.max(...points.map((p) => p.value)));
  const tf = tickFormatter(max);
  const y = (v) => padT + plotH - (max > 0 ? (v / max) * plotH : 0);

  // Gridlines first, so data draws over them.
  for (const t of ticks(max)) {
    const gy = y(t);
    svg.appendChild(el('line', {
      x1: padL, y1: gy, x2: width - padR, y2: gy, class: 'cf-grid-line',
    }));
    svg.appendChild(text(tf(t), {
      x: padL - 8, y: gy + 4, 'text-anchor': 'end', class: 'cf-axis-text',
    }));
  }
  svg.appendChild(el('line', {
    x1: padL, y1: padT + plotH, x2: width - padR, y2: padT + plotH, class: 'cf-axis-line',
  }));

  // 2px of surface between neighbours; cap thickness so a sparse window does
  // not render a few enormous slabs.
  const band = plotW / points.length;
  const barW = Math.min(Math.max(band - 2, 1), 24);

  points.forEach((p, i) => {
    const x = padL + i * band + (band - barW) / 2;
    const h = padT + plotH - y(p.value);
    if (h > 0) {
      const r = Math.min(4, barW / 2, h);
      svg.appendChild(el('path', {
        d: `M ${x} ${padT + plotH} V ${y(p.value) + r}` +
           ` Q ${x} ${y(p.value)} ${x + r} ${y(p.value)}` +
           ` H ${x + barW - r} Q ${x + barW} ${y(p.value)} ${x + barW} ${y(p.value) + r}` +
           ` V ${padT + plotH} Z`,
        fill: color,
        class: 'cf-mark',
      }));
    }
    const hit = el('rect', {
      x: padL + i * band, y: padT, width: band, height: plotH, class: 'cf-hit',
    });
    bindHover(hit, p.title, p.detail, `${p.title}: ${fmt(p.value)}`);
    svg.appendChild(hit);
  });

  // Axis labels on a subset only: a label under every hour is unreadable.
  const every = Math.max(1, Math.ceil(points.length / 8));
  points.forEach((p, i) => {
    if (i % every !== 0 && i !== points.length - 1) return;
    svg.appendChild(text(p.label, {
      x: padL + i * band + band / 2,
      y: height - 8,
      'text-anchor': 'middle',
      class: 'cf-axis-text',
    }));
  });

  host.appendChild(svg);
}

/**
 * Tall segmented bar — one whole split into parts, for a part-to-whole read at
 * a glance. No baseline, so no end is square; a part at zero draws nothing.
 *
 * Preferred over a pie or donut: close values are unreadable as angles.
 *
 * @param {HTMLElement} host Container; emptied first.
 * @param {Array<{label: string, value: number, color: string}>} parts
 * @param {{total?: number, valueFormat?: (v: number) => string}} [opts]
 */
export function segmentedBar(host, parts, opts = {}) {
  host.textContent = '';
  const live = parts.filter((p) => p.value > 0);
  if (!live.length) {
    empty(host, 'No requests in this window');
    return;
  }
  const total = opts.total || live.reduce((a, p) => a + p.value, 0);
  const fmt = opts.valueFormat || ((v) => v.toLocaleString('en-US'));

  const width = Math.max(host.clientWidth || 420, 240);
  const barH = 28;  // tall variant: 28px and never more
  const height = barH + 8;

  const svg = el('svg', {
    viewBox: `0 0 ${width} ${height}`,
    height,
    role: 'group',
    'aria-label': 'Share of requests by billing mode',
  });

  const gap = 2;  // the surface does the separating
  let x = 0;
  live.forEach((p, i) => {
    const share = p.value / total;
    const w = Math.max(share * (width - gap * (live.length - 1)), 1);
    svg.appendChild(el('rect', {
      x, y: 4, width: w, height: barH, rx: 4, fill: p.color, class: 'cf-mark',
    }));

    // The share prints inside at the leading edge only when it genuinely fits:
    // a clipped label is worse than none, and the value stays in the table view
    // and the tooltip either way.
    const pct = `${Math.round(share * 100)}%`;
    if (w > 42) {
      svg.appendChild(text(pct, {
        x: x + 8,
        y: 4 + barH / 2 + 4,
        // Inside a filled mark, white or near-black by the fill's luminance —
        // the one place a label does not wear a text token. Yellow takes the
        // near-black.
        fill: p.color === 'var(--cf-s4)' ? '#0b0b0b' : '#ffffff',
        'font-size': '11px',
        'font-weight': '600',
      }));
    }

    const hit = el('rect', { x, y: 0, width: w, height, class: 'cf-hit' });
    bindHover(hit, p.label, [
      { name: 'requests', value: fmt(p.value), color: p.color },
      { name: 'of total', value: pct },
    ], `${p.label}: ${fmt(p.value)} requests, ${pct}`);
    svg.appendChild(hit);

    x += w + gap;
  });

  host.appendChild(svg);
  host.appendChild(legend(live.map((p) => ({ label: p.label, color: p.color }))));
}

/**
 * A legend — the dependable identity channel for two or more series, so
 * nothing depends on colour-matching alone.
 * @param {Array<{label: string, color: string}>} items
 * @returns {HTMLElement}
 */
export function legend(items) {
  const box = document.createElement('div');
  box.className = 'cf-legend';
  for (const item of items) {
    const row = document.createElement('span');
    row.className = 'cf-legend-item';
    const swatch = document.createElement('span');
    swatch.className = 'cf-legend-swatch';
    swatch.style.background = item.color;
    row.appendChild(swatch);
    const name = document.createElement('span');
    name.textContent = item.label;
    row.appendChild(name);
    box.appendChild(row);
  }
  return box;
}

/**
 * The empty state. A chart with no data says so in words rather than drawing
 * an axis around nothing.
 * @param {HTMLElement} host
 * @param {string} message
 */
export function empty(host, message) {
  const p = document.createElement('p');
  p.className = 'text-secondary small mb-0 py-4 text-center';
  p.textContent = message;
  host.appendChild(p);
}

/**
 * The table view behind every chart — the accessibility floor, so no value is
 * reachable only by hovering.
 * @param {HTMLElement} host Container; emptied first.
 * @param {string[]} headers
 * @param {Array<string[]>} rows
 */
export function tableView(host, headers, rows) {
  host.textContent = '';
  const wrap = document.createElement('div');
  wrap.className = 'table-responsive';
  const table = document.createElement('table');
  table.className = 'table table-sm cf-data-table mb-0';

  const thead = document.createElement('thead');
  const hr = document.createElement('tr');
  headers.forEach((h, i) => {
    const th = document.createElement('th');
    th.scope = 'col';
    th.textContent = h;
    if (i > 0) th.className = 'text-end';
    hr.appendChild(th);
  });
  thead.appendChild(hr);
  table.appendChild(thead);

  const tbody = document.createElement('tbody');
  for (const row of rows) {
    const tr = document.createElement('tr');
    row.forEach((cell, i) => {
      const td = document.createElement('td');
      td.textContent = cell;
      if (i > 0) td.className = 'text-end';
      tr.appendChild(td);
    });
    tbody.appendChild(tr);
  }
  table.appendChild(tbody);
  wrap.appendChild(table);
  host.appendChild(wrap);
}
