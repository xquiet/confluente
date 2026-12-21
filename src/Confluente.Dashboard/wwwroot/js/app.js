// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

/**
 * Entry point: the sign-in gate, the live stream, and the controls that scope
 * it. An ES module, so it is deferred and scoped by default and the CSP needs
 * no 'unsafe-inline' — every handler here is addEventListener, never an
 * inline attribute.
 * @module
 */

import * as api from './api.js';
import * as view from './render.js';
import { hideTooltip } from './charts.js';

const $ = (id) => document.getElementById(id);

const state = {
  days: 7,
  closeStream: null,
  pollTimer: null,
  /** Dim the frame while a reload is in flight, rather than blanking it. */
  loading: false,
};

/** How often the polling fallback runs when SSE is not delivering. */
const POLL_MS = 10000;

// ---- gate ----

function showGate(message) {
  $('gate').classList.remove('d-none');
  $('shell').classList.add('d-none');
  const err = $('gate-error');
  if (message) {
    err.textContent = message;
    err.classList.remove('d-none');
  } else {
    err.classList.add('d-none');
  }
  $('gate-token').focus();
}

function showShell() {
  $('gate').classList.add('d-none');
  $('shell').classList.remove('d-none');
}

$('gate-form').addEventListener('submit', async (ev) => {
  ev.preventDefault();
  const input = $('gate-token');
  const token = input.value.trim();
  if (!token) return;
  if (await api.signIn(token)) {
    // Drop the token from the field as soon as it is exchanged: the cookie is
    // HttpOnly, and leaving the raw value in a DOM node undoes that.
    input.value = '';
    showShell();
    start();
  } else {
    input.value = '';
    showGate('That token was not accepted.');
  }
});

$('sign-out').addEventListener('click', async () => {
  stop();
  await api.signOut();
  showGate(null);
});

// ---- data flow ----

/**
 * Renders a payload and clears the dimmed state. A failed refresh keeps the
 * previous frame rather than blanking the page: the dashboard is most useful
 * exactly when the thing it watches is misbehaving.
 */
function apply(data) {
  state.loading = false;
  document.querySelectorAll('.cf-chart, .cf-chart-sm').forEach((n) => n.classList.remove('cf-stale'));
  view.render(data);
}

function markStale() {
  state.loading = true;
  document.querySelectorAll('.cf-chart, .cf-chart-sm').forEach((n) => n.classList.add('cf-stale'));
}

async function refresh() {
  try {
    apply(await api.overview(state.days));
  } catch (err) {
    if (err instanceof api.Unauthorized) {
      stop();
      showGate('The session expired. Paste the token again.');
      return;
    }
    // Any other failure leaves the last frame in place, dimmed.
    markStale();
  }
}

function start() {
  stop();
  markStale();
  refresh();

  state.closeStream = api.stream(state.days, apply, (up) => {
    if (!up) markStale();
  });

  // Polling fallback alongside the stream. EventSource reconnects on its own
  // but cannot surface a 401, so this is both the backstop for a stalled
  // stream and the only thing that notices an expired session.
  state.pollTimer = window.setInterval(() => {
    if (document.hidden) return;
    refresh();
  }, POLL_MS);
}

function stop() {
  if (state.closeStream) {
    state.closeStream();
    state.closeStream = null;
  }
  if (state.pollTimer) {
    window.clearInterval(state.pollTimer);
    state.pollTimer = null;
  }
}

// ---- controls ----

// Date range: scopes everything below it, so changing it restarts the stream
// at the new window rather than mixing two.
document.querySelectorAll('[data-range]').forEach((btn) => {
  btn.addEventListener('click', () => {
    document.querySelectorAll('[data-range]').forEach((b) => b.classList.remove('active'));
    btn.classList.add('active');
    state.days = Number(btn.dataset.range);
    start();
  });
});

document.querySelectorAll('[data-measure]').forEach((btn) => {
  btn.addEventListener('click', () => {
    document.querySelectorAll('[data-measure]').forEach((b) => b.classList.remove('active'));
    btn.classList.add('active');
    view.setMeasure(btn.dataset.measure);
  });
});

$('filter-incidents').addEventListener('change', (ev) => {
  view.setIncidentsOnly(ev.target.checked);
});

// The table view behind every chart — the accessibility floor, so no value is
// reachable only by hovering.
document.querySelectorAll('[data-table]').forEach((btn) => {
  btn.addEventListener('click', () => {
    const name = btn.dataset.table;
    const table = $(`table-${name}`);
    const chart = $(`chart-${name}`);
    const showing = !table.classList.contains('d-none');
    table.classList.toggle('d-none', showing);
    if (chart) chart.classList.toggle('d-none', !showing);
    btn.textContent = showing ? 'Table' : 'Chart';
  });
});

// Theme toggle. Dark is the shipped default; both modes have their own
// selected palette steps rather than one being a filter of the other.
const THEME_KEY = 'confluente-theme';
function applyTheme(theme) {
  document.documentElement.setAttribute('data-bs-theme', theme);
  $('theme-toggle').textContent = theme === 'dark' ? 'Light' : 'Dark';
  try { window.localStorage.setItem(THEME_KEY, theme); } catch { /* private mode */ }
}
$('theme-toggle').addEventListener('click', () => {
  const now = document.documentElement.getAttribute('data-bs-theme');
  applyTheme(now === 'dark' ? 'light' : 'dark');
  // The SVG reads its colours from CSS custom properties, so a redraw is only
  // needed for the values baked into attributes at draw time.
  const data = view.snapshot();
  if (data) view.render(data);
});

// Charts are sized from the container's width at draw time, so a resize needs
// a redraw. Debounced: a drag fires this continuously.
let resizeTimer = null;
window.addEventListener('resize', () => {
  if (resizeTimer) window.clearTimeout(resizeTimer);
  resizeTimer = window.setTimeout(() => {
    const data = view.snapshot();
    if (data) view.render(data);
  }, 160);
});

// A tooltip left floating over a scrolled-away mark is worse than none.
window.addEventListener('scroll', hideTooltip, { passive: true });

// Stop polling in a hidden tab and catch up on return, so a dashboard left
// open in a background tab costs nothing.
document.addEventListener('visibilitychange', () => {
  if (!document.hidden && !$('shell').classList.contains('d-none')) refresh();
});

// ---- boot ----

(async function boot() {
  try { applyTheme(window.localStorage.getItem(THEME_KEY) || 'dark'); }
  catch { applyTheme('dark'); }

  // The gate is already on screen (it is the markup's resting state, so there
  // is no blank frame while this check runs); only a confirmed session
  // replaces it.
  if (await api.hasSession()) {
    showShell();
    start();
  } else {
    $('gate-token').focus();
  }
}());
