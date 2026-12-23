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
PRESET = sys.argv[2] if len(sys.argv) > 2 else "fake"
if PRESET == "fake":
    MODEL = "fake-model"
elif PRESET.startswith("fake-"):
    MODEL = "fake-model-" + PRESET[len("fake-"):]
else:
    MODEL = PRESET
DELAY_MS = int(os.environ.get("FAKE_ENGINE_DELAY_MS", "0"))
REQUESTS_LOG = os.environ.get("FAKE_ENGINE_REQUESTS", "")


def record(event, req_model="", delay_ms=0):
    if not REQUESTS_LOG:
        return
    try:
        with open(REQUESTS_LOG, "a", encoding="utf-8") as fh:
            fh.write(json.dumps({
                "event": event, "engine_model": MODEL, "req_model": req_model,
                "delay_ms": delay_ms, "ts": time.time(),
            }) + "\n")
    except OSError:
        pass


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
                    "meta": {"n_ctx": 1024, "preset": PRESET},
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
        raw = self.rfile.read(length) if length > 0 else b""
        req_model = ""
        delay_ms = DELAY_MS
        try:
            body = json.loads(raw.decode("utf-8")) if raw else {}
            if isinstance(body, dict):
                req_model = str(body.get("model", ""))
                if isinstance(body.get("delay_ms"), (int, float)):
                    delay_ms = int(body["delay_ms"])
        except Exception:
            pass
        record("start", req_model, delay_ms)
        if delay_ms > 0:
            time.sleep(delay_ms / 1000.0)
        record("end", req_model, delay_ms)
        self._send({"ok": True, "engine_model": MODEL, "req_model": req_model})


if __name__ == "__main__":
    ThreadingHTTPServer(("127.0.0.1", PORT), Handler).serve_forever()
