#!/usr/bin/env python3
# SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
# SPDX-License-Identifier: AGPL-3.0-or-later
"""Minimal mock upstream for gateway smoke tests (no API key needed).

Usage:
  python3 mock-upstream.py <port> [fixture.sse] [--anthropic] [--429-once]

Default: OpenAI-compat — any POST /v1/chat/completions streams the fixture
(chat.completion.chunk lines + [DONE]).

Flags:
  --anthropic  serve POST /v1/messages with the Anthropic SSE fixture
               (event:/data: lines) and unified-* utilization headers
  --429-once   first POST returns 429 with Retry-After (Anthropic error
               body), every later POST succeeds — exercises the gateway's
               per-model quarantine + failover
"""
import os
import sys
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

SCRIPT_DIR = os.path.dirname(os.path.abspath(__file__))
PORT = int(sys.argv[1])
FIXTURE = next((a for a in sys.argv[2:] if not a.startswith("--")), "deepseek_stream.sse")
if not os.path.isabs(FIXTURE):
    FIXTURE = os.path.join(SCRIPT_DIR, FIXTURE)
ANTHROPIC = "--anthropic" in sys.argv
FAIL_ONCE = "--429-once" in sys.argv

requests_seen = 0


class Handler(BaseHTTPRequestHandler):
    def do_POST(self):
        global requests_seen
        n = int(self.headers.get("Content-Length") or 0)
        if n:
            self.rfile.read(n)
        requests_seen += 1
        if FAIL_ONCE and requests_seen == 1:
            self.send_response(429)
            self.send_header("Retry-After", "1")
            self.send_header("Content-Type", "application/json")
            self.end_headers()
            body = (
                '{"type":"error","error":{"type":"rate_limit_error",'
                '"message":"subscription quota exhausted (mock)"}}'
            )
            self.wfile.write(body.encode())
            return
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        if ANTHROPIC:
            self.send_header("unified-5h-utilization", "0.42")
            self.send_header("unified-7d-utilization", "0.11")
            self.send_header("unified-overage-status", "within_limit")
        self.end_headers()
        with open(FIXTURE, "r", encoding="utf-8") as f:
            for line in f:
                self.wfile.write(line.encode())
                self.wfile.flush()
                time.sleep(0.02)

    def log_message(self, *args):
        pass


ThreadingHTTPServer(("127.0.0.1", PORT), Handler).serve_forever()
