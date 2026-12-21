// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

/**
 * Number, time and label formatting. Everything the UI prints goes through
 * here, so a count is rendered the same way in a tile, a tooltip, an axis and
 * a table view — a figure that disagreed with its own table would undermine
 * the whole point of offering both.
 * @module
 */

/**
 * Compact count: 1,284 / 12.9K / 4.2M. Under 10,000 in full, because that is
 * where the exact figure still reads at a glance.
 * @param {number|null|undefined} n
 * @returns {string}
 */
export function count(n) {
  if (n === null || n === undefined || Number.isNaN(n)) return '—';
  const v = Number(n);
  if (Math.abs(v) < 10000) return v.toLocaleString('en-US');
  if (Math.abs(v) < 1e6) return `${(v / 1e3).toFixed(1).replace(/\.0$/, '')}K`;
  if (Math.abs(v) < 1e9) return `${(v / 1e6).toFixed(1).replace(/\.0$/, '')}M`;
  return `${(v / 1e9).toFixed(1).replace(/\.0$/, '')}B`;
}

/**
 * USD. Sub-cent amounts keep four decimals rather than rounding to $0.00 —
 * most single requests through this gateway cost less than a cent, and a
 * column of $0.00 would say nothing.
 * @param {number|null|undefined} v
 * @returns {string}
 */
export function usd(v) {
  if (v === null || v === undefined || Number.isNaN(v)) return '—';
  const n = Number(v);
  if (n === 0) return '$0';
  if (Math.abs(n) < 0.01) return `$${n.toFixed(4)}`;
  if (Math.abs(n) < 1000) return `$${n.toFixed(2)}`;
  return `$${count(Math.round(n))}`;
}

/**
 * Milliseconds as a duration: 840ms / 6.6s / 2m 10s.
 * @param {number|null|undefined} ms
 * @returns {string}
 */
export function duration(ms) {
  if (ms === null || ms === undefined || Number.isNaN(ms)) return '—';
  const v = Number(ms);
  if (v < 1000) return `${Math.round(v)}ms`;
  if (v < 60000) return `${(v / 1000).toFixed(1)}s`;
  const m = Math.floor(v / 60000);
  const s = Math.round((v % 60000) / 1000);
  return `${m}m ${s}s`;
}

/**
 * Seconds as a coarse uptime: 42s / 18m / 3h 05m / 2d 4h.
 * @param {number|null|undefined} sec
 * @returns {string}
 */
export function uptime(sec) {
  if (sec === null || sec === undefined) return '—';
  const v = Math.max(0, Math.round(Number(sec)));
  if (v < 60) return `${v}s`;
  if (v < 3600) return `${Math.floor(v / 60)}m`;
  if (v < 86400) return `${Math.floor(v / 3600)}h ${String(Math.floor((v % 3600) / 60)).padStart(2, '0')}m`;
  return `${Math.floor(v / 86400)}d ${Math.floor((v % 86400) / 3600)}h`;
}

/**
 * Local clock time for a UTC ISO timestamp. The ledger is written in UTC; the
 * reader is sitting in a timezone, so the display converts and the title
 * attribute keeps the exact original.
 * @param {string|null|undefined} iso
 * @returns {string}
 */
export function clock(iso) {
  if (!iso) return '—';
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return '—';
  return d.toLocaleTimeString('en-GB', { hour: '2-digit', minute: '2-digit', second: '2-digit' });
}

/**
 * Date and time, for a row that may be days old.
 * @param {string|null|undefined} iso
 * @returns {string}
 */
export function stamp(iso) {
  if (!iso) return '—';
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return '—';
  const today = new Date();
  const sameDay = d.toDateString() === today.toDateString();
  return sameDay
    ? d.toLocaleTimeString('en-GB', { hour: '2-digit', minute: '2-digit', second: '2-digit' })
    : d.toLocaleString('en-GB', { day: '2-digit', month: 'short', hour: '2-digit', minute: '2-digit' });
}

/**
 * "4 minutes ago" for a timestamp, used where staleness is the point.
 * @param {string|null|undefined} iso
 * @returns {string}
 */
export function ago(iso) {
  if (!iso) return 'never';
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return 'never';
  const sec = Math.round((Date.now() - d.getTime()) / 1000);
  if (sec < 5) return 'just now';
  if (sec < 60) return `${sec}s ago`;
  if (sec < 3600) return `${Math.floor(sec / 60)}m ago`;
  if (sec < 86400) return `${Math.floor(sec / 3600)}h ago`;
  return `${Math.floor(sec / 86400)}d ago`;
}

/**
 * Axis tick labels: full under 10,000, compact on an axis that reaches it.
 * One style per axis, decided from the axis maximum rather than per tick.
 * @param {number} max Axis maximum.
 * @returns {(v: number) => string}
 */
export function tickFormatter(max) {
  if (max >= 10000) return (v) => count(v);
  return (v) => Math.round(v).toLocaleString('en-US');
}

/**
 * Prose for an incident kind — the ledger's snake_case is a field name, not
 * something to show a reader.
 * @param {string} kind
 * @returns {string}
 */
export function incidentLabel(kind) {
  const names = {
    upstream_error: 'Upstream error',
    transport_error: 'Transport error',
    failover: 'Failover',
    credit_exhausted: 'Credits exhausted',
    provider_quarantined: 'Provider benched',
    model_quarantined: 'Model benched',
    quota_utilization: 'Subscription quota',
    no_candidate: 'No candidate model',
    no_key: 'Missing key',
    auth_rejected: 'Auth rejected',
    bad_request: 'Bad request',
    concurrency_rejected: 'Concurrency limit',
    host_rejected: 'Host rejected',
  };
  return names[kind] || kind;
}

/**
 * Severity for an incident kind, mapped onto the four reserved status tokens.
 * Drives the icon and the word beside it, never colour alone.
 * @param {string} kind
 * @returns {'critical'|'serious'|'warning'|'good'}
 */
export function incidentSeverity(kind) {
  switch (kind) {
    // The account cannot serve a request at all: nothing routes until a human
    // adds credit or fixes a key.
    case 'credit_exhausted':
    case 'no_key':
    case 'no_candidate':
      return 'critical';
    // A provider or model left the pool; requests still serve, more expensively.
    case 'provider_quarantined':
    case 'model_quarantined':
    case 'upstream_error':
    case 'transport_error':
      return 'serious';
    // Worked around without the client noticing.
    case 'failover':
    case 'quota_utilization':
    case 'concurrency_rejected':
      return 'warning';
    // A rejected client is the gateway doing its job, not a fault.
    default:
      return 'good';
  }
}
