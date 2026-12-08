#!/usr/bin/env python3
"""Strata Monitor dashboard, served on its own port.

The page is the desktop app's Monitor screen: its stylesheet, icon sprite, fonts
and brand artwork are served straight from `app/host/dist`, so the dashboard's
appearance is the app's own, not a copy of it. `/metrics` is relayed to the
serving engine with the engine's own API key, so the page needs none of its own.

Run:  python server.py [--port 8090] [--engine http://127.0.0.1:8080] [--key ...]
"""

from __future__ import annotations

import argparse
import json
import mimetypes
import os
import sys
import urllib.error
import urllib.parse
import urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

HERE = Path(__file__).resolve().parent
APP_DIST = Path(os.environ.get("STRATA_APP_DIST", str(HERE.parent / "app" / "host" / "dist")))
ENGINE = os.environ.get("STRATA_ENGINE_URL", "http://127.0.0.1:8080").rstrip("/")
DEFAULT_PORT = int(os.environ.get("STRATA_DASHBOARD_PORT", "8090"))
# 0.0.0.0: the dashboard is read over the network, like the engine it proxies.
# Use --host 127.0.0.1 to keep it local only.
DEFAULT_HOST = os.environ.get("STRATA_DASHBOARD_HOST", "0.0.0.0")
TEXT = "utf-8"

# The desktop bundle's own files, under the URLs the app uses. Resolved at start
# because the bundle names carry a build hash.
def _bundle(stem: str, suffix: str) -> Path | None:
    hits = sorted(APP_DIST.glob(f"assets/{stem}-*.{suffix}"))
    return hits[0] if hits else None


STATIC: dict[str, Path] = {}


def _static() -> dict[str, Path]:
    map_ = {
        "/": HERE / "index.html",
        "/index.html": HERE / "index.html",
        "/monitor.js": HERE / "monitor.js",
        "/assets/strata.css": _bundle("index", "css"),
        "/assets/strata.js": _bundle("index", "js"),
        "/icons/sprite.svg": APP_DIST / "icons" / "sprite.svg",
        "/debug.html": HERE / "debug.html",
    }
    for file in HERE.glob("*.html"):                      # local pages, e.g. the debug harness
        map_[f"/{file.name}"] = file
    for name in ("favicon.svg", "favicon-16.png", "favicon-32.png", "favicon-48.png",
                 "favicon-dark-16.png", "favicon-dark-32.png", "favicon-dark-48.png",
                 "apple-touch-icon.png", "icon-192.png", "icon-512.png", "site.webmanifest"):
        map_[f"/{name}"] = APP_DIST / name
    for folder in ("fonts", "brand"):
        root = APP_DIST / folder
        if root.is_dir():
            for file in root.iterdir():
                map_[f"/{folder}/{file.name}"] = file
    return {url: path for url, path in map_.items() if path and Path(path).is_file()}


def _engine_port() -> int:
    netloc = urllib.parse.urlsplit(ENGINE).netloc
    port = urllib.parse.urlsplit(ENGINE).port
    return int(port) if port else 8080 if netloc in ("localhost", "127.0.0.1", "0.0.0.0") else 80


def engine_key(explicit: str | None = None) -> str | None:
    """The key the serving engine was started with, so the page can read /metrics.

    Read from the environment, then from the launch configs Strata Control writes
    when it starts the engine, then from the app's own saved serving settings. The
    dashboard never stores a key of its own.
    """
    if explicit:
        return explicit.strip()
    env = os.environ.get("STRATA_API_KEY", "").strip()
    if env:
        return env
    port = _engine_port()
    roots = []
    local = os.environ.get("LOCALAPPDATA")
    if local:
        roots.append(Path(local) / "Strata" / "launch")
    roots.append(Path.home() / ".strata" / "launch")
    for root in roots:
        if not root.is_dir():
            continue
        for file in sorted(root.glob("*.json")):
            try:
                config = json.loads(file.read_text(TEXT))
            except (OSError, ValueError):
                continue
            if config.get("port") == port and config.get("api_key"):
                return str(config["api_key"])
    state = Path.home() / ".strata" / "data" / "state.json"
    try:
        saved = json.loads(state.read_text(TEXT)).get("serving") or {}
        if saved.get("apiKey"):
            return str(saved["apiKey"])
    except (OSError, ValueError):
        pass
    return None


def _content_type(url: str) -> str:
    if url.endswith(".css"):
        return "text/css; charset=utf-8"
    if url.endswith(".js"):
        return "text/javascript; charset=utf-8"
    if url.endswith(".svg"):
        return "image/svg+xml"
    if url.endswith(".woff2"):
        return "font/woff2"
    if url.endswith(".webmanifest"):
        return "application/manifest+json"
    return mimetypes.guess_type(url)[0] or "application/octet-stream"


class Dashboard(BaseHTTPRequestHandler):
    server_version = "StrataMonitor/1.0"
    key: str | None = None
    engine = ENGINE

    def log_message(self, *args) -> None:
        pass  # The dashboard serves itself quietly; the engine's log is the noisy one.

    # -- response helpers -----------------------------------------------------
    def _send(self, code: int, body: bytes, kind: str, *, cache: str = "no-store") -> None:
        self.send_response(code)
        self.send_header("Content-Type", kind)
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", cache)
        self.end_headers()
        if self.command != "HEAD":
            self.wfile.write(body)

    def _file(self, path: Path) -> None:
        try:
            body = path.read_bytes()
        except OSError:
            self._send(404, b'{"error":"not found"}', "application/json")
            return
        self._send(200, body, _content_type(path.name), cache="no-cache" if path.name != "index.html" else "no-store")

    def _metrics(self) -> None:
        """The engine's /metrics, with its API key attached."""
        key = self.headers.get("Authorization") or (f"Bearer {self.key}" if self.key else None)
        request = urllib.request.Request(f"{self.engine}/metrics")
        if key:
            request.add_header("Authorization", key if key.lower().startswith("bearer ") else f"Bearer {key}")
        try:
            with urllib.request.urlopen(request, timeout=10) as reply:
                body, code = reply.read(), reply.getcode()
        except urllib.error.HTTPError as error:
            body, code = error.read(), error.code
        except OSError as error:
            note = json.dumps({"error": {"type": "unavailable",
                                         "message": f"The serving engine at {self.engine} did not answer ({error})."}})
            self._send(502, note.encode(TEXT), "application/json")
            return
        self._send(code, body, "application/json")

    # -- routing --------------------------------------------------------------
    def route(self) -> None:
        path = urllib.parse.urlsplit(self.path).path
        if path in ("/metrics", "/api/monitor"):
            self._metrics()
            return
        if path == "/favicon.ico":
            self._send(204, b"", "text/plain")
            return
        file = STATIC.get(path)
        if file is None and path.startswith("/fonts/"):
            file = APP_DIST / path.lstrip("/")
        if file is not None and Path(file).is_file():
            self._file(Path(file))
            return
        if "." not in path.rsplit("/", 1)[-1]:
            # The app's own navigation routes: this page hosts the Monitor screen.
            self._file(HERE / "index.html")
            return
        self._send(404, b'{"error":"not found"}', "application/json")

    def do_GET(self) -> None:
        self.route()

    def do_HEAD(self) -> None:
        self.route()


def serve(port: int, host: str, engine: str, key: str | None) -> None:
    global STATIC
    STATIC = _static()
    Dashboard.key = engine_key(key)
    Dashboard.engine = engine.rstrip("/")
    missing = [url for url in ("/assets/strata.css", "/icons/sprite.svg") if url not in STATIC]
    if missing:
        print(f"Missing from the app bundle: {', '.join(missing)} (checked {APP_DIST})", file=sys.stderr)
        sys.exit(1)
    if not Dashboard.key:
        print("No engine API key found: /metrics will answer 401. Pass --key or STRATA_API_KEY.", file=sys.stderr)
    httpd = ThreadingHTTPServer((host, port), Dashboard)
    where = "http://127.0.0.1" if host in ("127.0.0.1", "localhost") else f"http://{host}"
    print(f"Strata Monitor: {where}:{port}  (bind {host})  engine {Dashboard.engine}"
          f"  key {'found' if Dashboard.key else 'missing'}")
    try:
        httpd.serve_forever()
    except KeyboardInterrupt:
        httpd.shutdown()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--port", type=int, default=DEFAULT_PORT, help="dashboard port (8090)")
    parser.add_argument("--host", default=DEFAULT_HOST,
                        help="interface to bind (0.0.0.0 for the whole network, 127.0.0.1 for local only)")
    parser.add_argument("--engine", default=ENGINE, help="serving engine URL (http://127.0.0.1:8080)")
    parser.add_argument("--key", default=None, help="engine API key; discovered from the launch configs by default")
    arguments = parser.parse_args()
    serve(arguments.port, arguments.host, arguments.engine, arguments.key)
