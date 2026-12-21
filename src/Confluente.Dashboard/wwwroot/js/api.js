// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

/**
 * Transport: the dashboard's own HTTP API and its SSE stream.
 *
 * The token never passes through here after sign-in — it lives in an HttpOnly
 * cookie the browser attaches, so script cannot read it back and an injected
 * script cannot exfiltrate it.
 * @module
 */

/** Thrown when the server says the session is no longer good. */
export class Unauthorized extends Error {
  constructor() {
    super('unauthorized');
    this.name = 'Unauthorized';
  }
}

async function getJson(path, signal) {
  const res = await fetch(path, {
    signal,
    credentials: 'same-origin',
    headers: { Accept: 'application/json' },
  });
  if (res.status === 401) throw new Unauthorized();
  if (!res.ok) throw new Error(`${path} answered ${res.status}`);
  return res.json();
}

/**
 * Whether the browser already holds a good session cookie.
 * @returns {Promise<boolean>}
 */
export async function hasSession() {
  try {
    const body = await getJson('/api/session');
    return body.authenticated === true;
  } catch {
    return false;
  }
}

/**
 * Exchanges a token for the session cookie.
 * @param {string} token
 * @returns {Promise<boolean>} True when the token was accepted.
 */
export async function signIn(token) {
  const res = await fetch('/api/session', {
    method: 'POST',
    credentials: 'same-origin',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ token }),
  });
  return res.ok;
}

/** Drops the session cookie. */
export async function signOut() {
  await fetch('/api/session', { method: 'DELETE', credentials: 'same-origin' });
}

/**
 * The whole view in one response — history plus live state at one instant.
 * Fetched as a unit so every panel on the page agrees; panels that each
 * fetched their own slice would disagree during a busy minute.
 * @param {number} days Window length.
 * @param {AbortSignal} [signal]
 * @returns {Promise<object>}
 */
export function overview(days, signal) {
  return getJson(`/api/overview?days=${encodeURIComponent(days)}`, signal);
}

/**
 * Opens the SSE stream and calls back on each overview the server pushes.
 *
 * EventSource reconnects on its own after a drop, which is the behaviour we
 * want when the dashboard restarts — but it cannot report a 401, so the
 * caller also polls as a fallback and detects an expired session there.
 *
 * @param {number} days Window length.
 * @param {(data: object) => void} onData
 * @param {(up: boolean) => void} onStatus Stream open/closed.
 * @returns {() => void} Closes the stream.
 */
export function stream(days, onData, onStatus) {
  const source = new EventSource(`/api/stream?days=${encodeURIComponent(days)}`, {
    withCredentials: false,
  });

  source.addEventListener('overview', (ev) => {
    try {
      onData(JSON.parse(ev.data));
    } catch {
      // A torn frame is not worth tearing the page down for: the next push,
      // or the polling fallback, will carry a whole one.
    }
  });
  source.addEventListener('open', () => onStatus(true));
  source.addEventListener('error', () => onStatus(false));

  return () => source.close();
}
