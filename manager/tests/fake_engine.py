#!/usr/bin/env python3
"""Minimal engine stub for tests/integration.test.js: serves the few endpoints the
manager probes while a model is "loaded"."""
from __future__ import annotations

import json
import os
import sys
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

PORT = int(sys.argv[1])
MODEL = "fake-model"
DELAY_MS = int(os.environ.get("FAKE_ENGINE_DELAY_MS", "0"))


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *args):  # keep the test output clean
        pass

    def _send(self, obj):
        data = json.dumps(obj).encode("utf-8")
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self):
        if self.path.startswith("/v1/models"):
            self._send({
                "object": "list",
                "data": [{
                    "id": MODEL,
                    "object": "model",
                    "meta": {"n_ctx": 1024, "preset": "fake"},
                    "status": {"value": "loaded"},
                    "architecture": {"input_modalities": ["text"]},
                }],
            })
            return
        if self.path.startswith("/metrics"):
            self._send({
                "engine": {"model": MODEL, "max_context": 1024, "version": "fake"},
                "live": {"state": "idle"},
                "hardware": {
                    "gpu_name": "Fake GPU", "gpu_mem_used": 1, "gpu_mem_total": 2,
                    "gpu_util": 0, "gpu_temp": 30, "ram_used": 1, "ram_total": 2, "cpu": 0,
                },
                "totals": {},
                "requests": [],
                "history": {"tok_s": [], "prefill_tok_s_mean": []},
                "conversation_cache": {},
            })
            return
        self._send({"ok": True})

    def do_POST(self):
        length = int(self.headers.get("Content-Length") or 0)
        self.rfile.read(length)
        if DELAY_MS > 0:
            time.sleep(DELAY_MS / 1000.0)
        self._send({"ok": True})


if __name__ == "__main__":
    ThreadingHTTPServer(("127.0.0.1", PORT), Handler).serve_forever()
