#!/usr/bin/env python3
"""Fake `strata` CLI for tests/integration.test.js.

It starts a stub engine (fake_engine.py), reports it as ready, and stops it on
`launch --stop`. `launch --status` intentionally always reports "nothing running":
that is the CLI lag that used to abort a real 90 s load through the status tick.
"""
from __future__ import annotations

import json
import os
import subprocess
import sys
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
PID_FILE = HERE / "fake_engine.pid"
CREATE_NO_WINDOW = 0x08000000


def emit(obj):
    print(json.dumps(obj))
    sys.stdout.flush()


def stop():
    if PID_FILE.exists():
        try:
            pid = int(PID_FILE.read_text(encoding="utf-8").strip())
            subprocess.run(["taskkill", "/PID", str(pid), "/T", "/F"],
                           stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        except Exception:
            pass
        try:
            PID_FILE.unlink()
        except OSError:
            pass
    time.sleep(1.0)  # keep the unloading phase observable for the test


def launch(argv):
    port = 8081
    for i, arg in enumerate(argv):
        if arg == "--port" and i + 1 < len(argv):
            try:
                port = int(argv[i + 1])
            except ValueError:
                pass
    delay_ms = int(os.environ.get("FAKE_STRATA_LAUNCH_DELAY_MS", "2000"))
    if delay_ms > 0:
        time.sleep(delay_ms / 1000.0)
    stop()
    proc = subprocess.Popen(
        [sys.executable, str(HERE / "fake_engine.py"), str(port)],
        stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
        creationflags=CREATE_NO_WINDOW,
    )
    PID_FILE.write_text(str(proc.pid), encoding="utf-8")
    time.sleep(0.7)
    emit({"ok": True, "ready": True})
    return 0


def main(argv):
    calls = os.environ.get("FAKE_STRATA_CALLS")
    if calls:
        try:
            with open(calls, "a", encoding="utf-8") as fh:
                fh.write(json.dumps({"argv": argv, "time": time.time()}) + "\n")
        except OSError:
            pass
    if "launch" in argv and "--status" in argv:
        emit({"running": [], "presets": []})
        return 0
    if "launch" in argv and "--list-presets" in argv:
        emit({"presets": [{"name": "fake"}]})
        return 0
    if "launch" in argv and "--stop" in argv:
        stop()
        emit({"ok": True})
        return 0
    if "runtime" in argv and "status" in argv:
        emit({"host_pid": 0, "child_pid": 0})
        return 0
    if "launch" in argv and "--plan" in argv:
        emit({"ok": True})
        return 0
    if "launch" in argv:
        return launch(argv)
    emit({"ok": True})
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
