#!/usr/bin/env python3
"""Minimal OpenAI-compatible SSE mock for gateway smoke tests (no API key needed).

Usage: python3 mock-upstream.py <port> <fixture.sse>
Streams the fixture file (OpenAI chat.completion.chunk lines + [DONE]) in
response to any POST /v1/chat/completions.
"""
import sys
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

FIXTURE = sys.argv[2] if len(sys.argv) > 2 else "deepseek_stream.sse"


class Handler(BaseHTTPRequestHandler):
    def do_POST(self):
        n = int(self.headers.get("Content-Length") or 0)
        if n:
            self.rfile.read(n)
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.end_headers()
        with open(FIXTURE, "r", encoding="utf-8") as f:
            for line in f:
                self.wfile.write(line.encode())
                self.wfile.flush()
                time.sleep(0.02)

    def log_message(self, *args):
        pass


ThreadingHTTPServer(("127.0.0.1", int(sys.argv[1])), Handler).serve_forever()
