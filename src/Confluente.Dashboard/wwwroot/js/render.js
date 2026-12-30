// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

/**
 * Turns one overview payload into the rendered page.
 *
 * Every string written here goes in through textContent. Model ids and
 * provider names come from YAML the user edits; incident details come from
 * upstream error bodies by way of the gateway's scrubber. None of it is
 * trusted enough to concatenate into markup, and the CSP would not save a
 * page that did.
 * @module
 */

import * as fmt from './format.js';
import {
  rankedBars, columns, segmentedBar, tableView, colorFor, STATUS, MAX_SERIES, empty,
} from './charts.js';

const $ = (id) => document.getElementById(id);

/** Last payload, kept so a measure or filter toggle redraws without refetching. */
let current = null;

/** Which activity measure the toggle has selected. */
let measure = 'requests';

/** Whether the recent feed is filtered to incidents only. */
let incidentsOnly = false;

/** @returns {object|null} The payload currently on screen. */
export const snapshot = () => current;

/**
 * Sets the activity measure and redraws that panel.
 * @param {'requests'|'cost'|'tokens'} next
 */
export function setMeasure(next) {
  measure = next;
  if (current) drawActivity(current.report);
}

/**
 * Filters the recent feed to incidents only.
 * @param {boolean} on
 */
export function setIncidentsOnly(on) {
  incidentsOnly = on;
  if (current) drawFeed(current.report, current.live);
}

/**
 * Renders a whole overview payload.
 * @param {object} data The /api/overview body.
 */
export function render(data) {
  current = data;
  const report = data.report || {};
  const live = data.live || {};

  drawLiveStrip(live, data);
  drawAlerts(live);
  drawTiles(report, live);
  drawProviders(report);
  drawBilling(report, live);
  drawActivity(report);
  drawModels(report, live);
  drawIncidents(report);
  drawFeed(report, live);
  drawRegistry(live);
  drawFooter(report, live, data);
}

// ---- live strip ----

function drawLiveStrip(live, data) {
  const dot = $('live-dot');
  const status = $('live-status');
  const detail = $('live-detail');

  const stats = live.stats || null;

  if (!live.configured) {
    dot.dataset.state = 'stale';
    status.textContent = 'Ledger only';
    detail.textContent = 'No gateway URL configured — history is from the files on disk.';
  } else if (live.reachable && stats) {
    dot.dataset.state = 'up';
    const pin = stats.gateway && stats.gateway.pin;
    const dryRun = stats.gateway && stats.gateway.dry_run;
    status.textContent = dryRun ? 'Gateway up (dry run)' : 'Gateway up';
    const bits = [`uptime ${fmt.uptime(stats.uptime_seconds)}`];
    if (stats.process) bits.push(`${fmt.count(stats.process.served)} served this run`);
    // A pin bypasses both routing drivers, so it is the single most important
    // thing to see at the top: every number below is explained by it.
    if (pin) bits.push(`pinned to ${pin}`);
    detail.textContent = bits.join(' · ');
  } else {
    dot.dataset.state = 'down';
    status.textContent = 'Gateway not answering';
    detail.textContent = live.error
      ? `${live.error}. Showing history from the ledger.`
      : 'Showing history from the ledger.';
  }

  $('gateway-version').textContent = stats && stats.version
    ? `gateway ${stats.version}`
    : `dashboard ${data.dashboard_version || 'dev'}`;
  $('live-updated').textContent = `updated ${fmt.ago(data.generated_at)}`;
}

/**
 * The alert row: each condition the operator should act on, as an icon, a word
 * and a colour — never a colour alone.
 */
function drawAlerts(live) {
  const host = $('alerts');
  host.textContent = '';
  const stats = live.stats;
  if (!stats) return;

  const add = (level, label) => {
    const chip = document.createElement('span');
    chip.className = 'cf-alert';
    chip.dataset.level = level;
    const icon = document.createElement('span');
    icon.setAttribute('aria-hidden', 'true');
    icon.textContent = level === 'critical' ? '\u25CF' : level === 'warning' ? '\u25B2' : '\u2713';
    chip.appendChild(icon);
    const word = document.createElement('span');
    word.textContent = label;
    chip.appendChild(word);
    host.appendChild(chip);
  };

  const q = stats.quarantine || {};
  for (const p of q.providers || []) add('critical', `Provider benched: ${p}`);
  for (const m of q.models || []) add('critical', `Model benched: ${m}`);
  if (q.subscription_blocked) add('warning', 'Subscription quota reached — routing to paid providers');

  const sub = stats.subscription || {};
  for (const m of sub.exhausted || []) add('warning', `Quota exhausted: ${m}`);

  // Local model servers (auth: none providers — Colibri, Ollama). Unreachable
  // means requests naming their models die, while auto quietly routes around
  // them; a warning, not critical, because the gateway itself still works.
  for (const u of stats.local_upstreams || []) {
    if (u && u.reachable === false) add('warning', `Local model server down: ${u.provider} (${u.api_base})`);
  }
  // Two local servers at once fight over the GPU and both crawl; the launcher
  // offers to stop one, the dashboard can only point at it.
  const localUp = (stats.local_upstreams || []).filter((u) => u && u.reachable === true);
  if (localUp.length > 1) {
    add('warning', `${localUp.map((u) => u.provider).join(' and ')} are both running — they compete for the GPU`);
  }

  // A registered model whose provider key does not resolve routes nowhere:
  // auto skips it silently, a pin answers 529. Status only — the gateway
  // never reports material, just where the key was looked for.
  const noKey = (stats.models || []).filter((m) => m && m.key_state === 'missing');
  if (noKey.length) {
    const provs = [...new Set(noKey.map((m) => m.provider))];
    add('warning', `Provider key missing: ${provs.join(', ')} — run confluente-key`);
  }

  if (stats.process && stats.process.incident_write_failures > 0) {
    add('critical', `${stats.process.incident_write_failures} incident writes failed — check disk`);
  }
  if (stats.gateway && stats.gateway.dry_run) {
    add('warning', 'Dry run — no backend calls are being made');
  }
  if (!host.childElementCount) add('good', 'No providers benched');
}

// ---- tiles ----

function drawTiles(report, live) {
  const req = report.requests || {};
  const cost = report.cost_usd || {};
  const lat = report.latency_ms || {};
  const inc = report.incidents || {};
  const days = (report.window && report.window.days) || 1;

  $('tile-requests').textContent = fmt.count(req.total);
  const reqBits = [];
  if (req.with_failover) reqBits.push(`${fmt.count(req.with_failover)} needed a failover`);
  if (req.classifier) reqBits.push(`${fmt.count(req.classifier)} classifier`);
  $('tile-requests-sub').textContent = reqBits.length
    ? reqBits.join(' · ')
    : `over ${days} day${days === 1 ? '' : 's'}`;

  $('tile-cost').textContent = fmt.usd(cost.actual);
  // Subscription rows cost nothing marginal, so a spend figure without that
  // count is misread as "the gateway is cheap" when it is really "most of this
  // went on a subscription".
  $('tile-cost-sub').textContent = cost.subscription_rows
    ? `${fmt.count(cost.subscription_rows)} on subscription (no marginal cost)`
    : `${fmt.usd(cost.estimated)} estimated at routing time`;

  $('tile-latency').textContent = fmt.duration(lat.p95);
  $('tile-latency-sub').textContent = lat.samples
    ? `p50 ${fmt.duration(lat.p50)} · max ${fmt.duration(lat.max)}`
    : 'no samples';

  $('tile-incidents').textContent = fmt.count(inc.total);
  const kinds = inc.by_kind || {};
  const worst = Object.keys(kinds)[0];
  $('tile-incidents-sub').textContent = worst
    ? `most common: ${fmt.incidentLabel(worst)} (${fmt.count(kinds[worst])})`
    : 'none in this window';

  // The live tile sub-line is the one number the files cannot carry.
  if (live.stats && live.stats.process) {
    $('tile-requests-sub').title = `${fmt.count(live.stats.process.served)} served since the gateway started`;
  }
}

// ---- charts ----

function drawProviders(report) {
  const rows = (report.by_provider || []).slice(0, MAX_SERIES).map((p) => ({
    label: p.provider,
    value: p.requests,
    color: colorFor(p.provider),
    detail: [
      { name: 'requests', value: fmt.count(p.requests), color: colorFor(p.provider) },
      { name: 'cost', value: fmt.usd(p.cost_usd) },
      { name: 'p50 latency', value: fmt.duration(p.latency_p50_ms) },
      { name: 'p95 latency', value: fmt.duration(p.latency_p95_ms) },
      { name: 'needed a failover', value: fmt.count(p.with_failover) },
    ],
  }));

  rankedBars($('chart-provider'), rows, { valueFormat: fmt.count, unit: 'requests' });

  tableView($('table-provider'),
    ['Provider', 'Requests', 'Cost', 'p50', 'p95', 'Failovers'],
    (report.by_provider || []).map((p) => [
      p.provider, fmt.count(p.requests), fmt.usd(p.cost_usd),
      fmt.duration(p.latency_p50_ms), fmt.duration(p.latency_p95_ms), fmt.count(p.with_failover),
    ]));
}

/**
 * How requests were billed. The distinction that actually matters on this
 * gateway: a subscription request has no marginal cost, a local one has none
 * at all, and a paid one is what the spend tile is counting.
 */
function billingSplit(report, live) {
  const localProviders = new Set();
  if (live && live.stats && Array.isArray(live.stats.models)) {
    for (const m of live.stats.models) if (m.local) localProviders.add(m.provider);
  }

  let subscription = 0;
  let local = 0;
  let paid = 0;
  for (const p of report.by_provider || []) {
    // Read straight off the ledger's own billing field, per provider. The
    // anthropic provider serves both subscription and API-key requests, so a
    // split by provider name alone would mis-attribute every paid Anthropic
    // call as free.
    const sub = p.subscription_requests || 0;
    subscription += sub;
    const rest = p.requests - sub;
    if (localProviders.has(p.provider)) local += rest;
    else paid += rest;
  }

  return [
    { label: 'Subscription', value: subscription, color: colorFor('__billing_subscription') },
    { label: 'Paid API', value: paid, color: colorFor('__billing_paid') },
    { label: 'Local', value: local, color: colorFor('__billing_local') },
  ];
}

function drawBilling(report, live) {
  const parts = billingSplit(report, live);
  const total = parts.reduce((a, p) => a + p.value, 0);
  segmentedBar($('chart-billing'), parts, { total, valueFormat: fmt.count });

  tableView($('table-billing'),
    ['Billing', 'Requests', 'Share'],
    parts.map((p) => [
      p.label, fmt.count(p.value),
      total > 0 ? `${Math.round((p.value / total) * 100)}%` : '—',
    ]));
}

function drawActivity(report) {
  const hours = report.by_hour || [];
  // The server widens the bucket as the window grows (hour / 6h / day), so the
  // axis label has to say which — "21 Dec, 10" on a daily bucket would claim a
  // precision the bar does not have.
  const bucketSec = report.bucket_seconds || 3600;
  const daily = bucketSec >= 86400;
  const axisLabel = (iso) => new Date(iso).toLocaleString('en-GB', daily
    ? { day: '2-digit', month: 'short' }
    : { day: '2-digit', month: 'short', hour: '2-digit' });
  const titleLabel = (iso) => {
    const start = new Date(iso);
    if (daily) return start.toLocaleDateString('en-GB', { day: '2-digit', month: 'short', year: 'numeric' });
    const end = new Date(start.getTime() + bucketSec * 1000);
    return `${start.toLocaleString('en-GB', { day: '2-digit', month: 'short', hour: '2-digit', minute: '2-digit' })}` +
      `–${end.toLocaleTimeString('en-GB', { hour: '2-digit', minute: '2-digit' })}`;
  };
  const spec = {
    requests: {
      pick: (h) => h.requests,
      format: fmt.count,
      unit: 'requests',
      sub: daily ? 'requests per day' : `requests per ${bucketSec / 3600} hour${bucketSec === 3600 ? '' : 's'}`,
    },
    cost: {
      pick: (h) => h.cost_usd,
      format: fmt.usd,
      unit: 'cost',
      sub: `spend per ${daily ? 'day' : `${bucketSec / 3600}h`} (subscription requests cost nothing marginal)`,
    },
    tokens: {
      pick: (h) => h.input_tokens + h.output_tokens,
      format: fmt.count,
      unit: 'tokens',
      sub: `tokens per ${daily ? 'day' : `${bucketSec / 3600}h`}, input and output`,
    },
  }[measure];

  $('activity-sub').textContent = spec.sub;

  const points = hours.map((h) => ({
    label: axisLabel(h.hour),
    value: spec.pick(h) || 0,
    title: titleLabel(h.hour),
    detail: [
      { name: 'requests', value: fmt.count(h.requests), color: 'var(--cf-s1)' },
      { name: 'cost', value: fmt.usd(h.cost_usd) },
      { name: 'input tokens', value: fmt.count(h.input_tokens) },
      { name: 'output tokens', value: fmt.count(h.output_tokens) },
      { name: 'incidents', value: fmt.count(h.incidents) },
    ],
  }));

  columns($('chart-activity'), points, { valueFormat: spec.format, unit: spec.unit });

  tableView($('table-activity'),
    [daily ? 'Day (UTC)' : 'Bucket start (UTC)', 'Requests', 'Cost', 'Input', 'Output', 'Incidents'],
    hours.map((h) => [
      daily ? h.hour.slice(0, 10) : h.hour.replace('T', ' ').slice(0, 16),
      fmt.count(h.requests), fmt.usd(h.cost_usd),
      fmt.count(h.input_tokens), fmt.count(h.output_tokens), fmt.count(h.incidents),
    ]));
}

function drawModels(report, live) {
  const body = $('model-rows');
  body.textContent = '';

  const benchedModels = new Set((live.stats && live.stats.quarantine && live.stats.quarantine.models) || []);
  const benchedProviders = new Set((live.stats && live.stats.quarantine && live.stats.quarantine.providers) || []);
  const models = report.by_model || [];

  if (!models.length) {
    const tr = document.createElement('tr');
    const td = document.createElement('td');
    td.colSpan = 7;
    td.className = 'text-secondary text-center py-3';
    td.textContent = 'No requests in this window';
    tr.appendChild(td);
    body.appendChild(tr);
    return;
  }

  for (const m of models) {
    const tr = document.createElement('tr');
    const cells = [
      m.model,
      m.provider || '—',
      fmt.count(m.requests),
      fmt.usd(m.cost_usd),
      fmt.duration(m.latency_p50_ms),
      fmt.duration(m.latency_p95_ms),
    ];
    cells.forEach((value, i) => {
      const td = document.createElement('td');
      td.textContent = value;
      if (i >= 2) td.className = 'text-end';
      tr.appendChild(td);
    });

    // State: colour is carried by a word, never by the row's background.
    const state = document.createElement('td');
    const benched = benchedModels.has(m.model) || benchedProviders.has(m.provider);
    const chip = document.createElement('span');
    chip.className = 'cf-alert';
    chip.dataset.level = benched ? 'critical' : 'good';
    const icon = document.createElement('span');
    icon.setAttribute('aria-hidden', 'true');
    icon.textContent = benched ? '\u25CF' : '\u2713';
    chip.appendChild(icon);
    const word = document.createElement('span');
    word.textContent = benched ? 'benched' : 'ok';
    chip.appendChild(word);
    state.appendChild(chip);
    tr.appendChild(state);

    body.appendChild(tr);
  }
}

function drawIncidents(report) {
  const kinds = (report.incidents && report.incidents.by_kind) || {};
  const byProvider = (report.incidents && report.incidents.by_provider) || {};

  const rows = Object.entries(kinds).slice(0, MAX_SERIES).map(([kind, n]) => ({
    label: fmt.incidentLabel(kind),
    value: n,
    // These rows *are* status, which is the one case a status token is the
    // right fill: the bar means "how bad", not "which series".
    color: STATUS[fmt.incidentSeverity(kind)],
    detail: [
      { name: 'occurrences', value: fmt.count(n), color: STATUS[fmt.incidentSeverity(kind)] },
      { name: 'severity', value: fmt.incidentSeverity(kind) },
    ],
  }));

  if (!rows.length) {
    const host = $('chart-incidents');
    host.textContent = '';
    empty(host, 'No incidents in this window');
  } else {
    rankedBars($('chart-incidents'), rows, { valueFormat: fmt.count, unit: 'occurrences' });
  }

  tableView($('table-incidents'),
    ['Kind', 'Count', 'Severity'],
    Object.entries(kinds).map(([k, n]) => [fmt.incidentLabel(k), fmt.count(n), fmt.incidentSeverity(k)])
      .concat(Object.entries(byProvider).map(([p, n]) => [`by provider: ${p}`, fmt.count(n), '—'])));
}

function drawFeed(report) {
  const body = $('feed-rows');
  body.textContent = '';

  const rows = (report.recent || []).filter((r) => !incidentsOnly || r.type === 'incident');
  if (!rows.length) {
    const tr = document.createElement('tr');
    const td = document.createElement('td');
    td.colSpan = 8;
    td.className = 'text-secondary text-center py-3';
    td.textContent = incidentsOnly ? 'No incidents in this window' : 'Nothing recorded in this window';
    tr.appendChild(td);
    body.appendChild(tr);
    return;
  }

  for (const r of rows.slice(0, 100)) {
    const tr = document.createElement('tr');

    const time = document.createElement('td');
    time.textContent = fmt.stamp(r.ts);
    time.title = r.ts || '';
    tr.appendChild(time);

    const event = document.createElement('td');
    if (r.type === 'incident') {
      const chip = document.createElement('span');
      chip.className = 'cf-alert';
      chip.dataset.level = fmt.incidentSeverity(r.kind);
      const icon = document.createElement('span');
      icon.setAttribute('aria-hidden', 'true');
      icon.textContent = '\u25B2';
      chip.appendChild(icon);
      const word = document.createElement('span');
      word.textContent = fmt.incidentLabel(r.kind);
      chip.appendChild(word);
      event.appendChild(chip);
    } else {
      const label = document.createElement('span');
      label.textContent = r.classifier ? 'classifier' : (r.reason || 'served');
      label.className = 'text-secondary';
      event.appendChild(label);
    }
    tr.appendChild(event);

    const cells = [
      r.model || '—',
      r.provider || '—',
    ];
    cells.forEach((v) => {
      const td = document.createElement('td');
      td.textContent = v;
      tr.appendChild(td);
    });

    const detail = document.createElement('td');
    detail.className = 'text-secondary';
    if (r.type === 'incident') {
      const bits = [];
      if (r.status) bits.push(`HTTP ${r.status}`);
      if (r.detail) bits.push(r.detail);
      if (r.cooldown_seconds) bits.push(`benched ${r.cooldown_seconds}s`);
      detail.textContent = bits.join(' — ') || '—';
    } else {
      const bits = [];
      if (r.billing === 'subscription') bits.push('subscription');
      if (r.switched_from) bits.push(`switched from ${r.switched_from}`);
      if (Array.isArray(r.failovers) && r.failovers.length) bits.push(`after ${r.failovers.join(', ')}`);
      if (r.cache_read_tokens) bits.push(`${fmt.count(r.cache_read_tokens)} cached`);
      detail.textContent = bits.join(' · ') || '—';
    }
    tr.appendChild(detail);

    const tokens = document.createElement('td');
    tokens.className = 'text-end';
    tokens.textContent = r.type === 'request'
      ? `${fmt.count(r.input_tokens)} / ${r.output_tokens === null ? '?' : fmt.count(r.output_tokens)}`
      : '—';
    tr.appendChild(tokens);

    const cost = document.createElement('td');
    cost.className = 'text-end';
    cost.textContent = r.type === 'request'
      ? (r.billing === 'subscription' ? 'sub' : fmt.usd(r.cost_actual ?? r.cost_est))
      : '—';
    tr.appendChild(cost);

    const latency = document.createElement('td');
    latency.className = 'text-end';
    latency.textContent = r.type === 'request' ? fmt.duration(r.latency_ms) : '—';
    tr.appendChild(latency);

    body.appendChild(tr);
  }
}

/**
 * The registry: every model the router may choose, so a model absent from the
 * breakdown above can be told apart from one that is not eligible at all.
 */
function drawRegistry(live) {
  const host = $('registry');
  host.textContent = '';
  const models = (live.stats && live.stats.models) || [];
  if (!models.length) {
    const p = document.createElement('span');
    p.className = 'text-secondary small';
    p.textContent = live.configured
      ? 'Registry unavailable — the gateway is not answering.'
      : 'Registry unavailable — no gateway URL configured.';
    host.appendChild(p);
    return;
  }

  const benchedModels = new Set((live.stats.quarantine && live.stats.quarantine.models) || []);
  const benchedProviders = new Set((live.stats.quarantine && live.stats.quarantine.providers) || []);

  for (const m of models) {
    const chip = document.createElement('span');
    chip.className = 'cf-chip';
    const benched = benchedModels.has(m.id) || benchedProviders.has(m.provider);
    chip.dataset.benched = String(benched);

    const swatch = document.createElement('span');
    swatch.className = 'cf-chip-swatch';
    swatch.style.background = colorFor(m.provider);
    chip.appendChild(swatch);

    const name = document.createElement('span');
    name.textContent = m.id;
    chip.appendChild(name);

    const tags = [];
    if (m.local) tags.push('local');
    if (m.subscription) tags.push('subscription');
    if (!m.auto_eligible) tags.push('not in auto');
    if (benched) tags.push('benched');
    if (m.key_state === 'missing') tags.push('no key');
    if (tags.length) {
      const tag = document.createElement('span');
      tag.textContent = `· ${tags.join(' · ')}`;
      chip.appendChild(tag);
    }

    chip.title = `${m.id} — ${m.provider} (${m.wire || '?'} wire), ` +
      `${fmt.count(m.context)} token context, caps: ${(m.caps || []).join(', ') || 'none'}` +
      (m.key_state === 'missing' ? ` — key missing (${m.key_source || 'no key source configured'})` : '');
    host.appendChild(chip);
  }
}

function drawFooter(report, live, data) {
  const src = report.source || {};
  const bits = [];
  if (report.window) {
    const since = new Date(report.window.since);
    bits.push(`Window: ${report.window.days} day${report.window.days === 1 ? '' : 's'} ` +
      `from ${since.toLocaleDateString('en-GB', { day: '2-digit', month: 'short', year: 'numeric' })}`);
  }
  bits.push(`${src.request_files || 0} ledger + ${src.incident_files || 0} incident files`);
  if (live.stats && live.stats.started_at) {
    bits.push(`gateway up since ${new Date(live.stats.started_at).toLocaleString('en-GB')}`);
  }
  bits.push(`dashboard ${data.dashboard_version || 'dev'}`);
  if (data.read_only) bits.push('read-only');
  bits.push('© 2026 Matteo Pasotti <me@matteopasotti.it>');
  $('footer-text').textContent = bits.join(' · ');
}
