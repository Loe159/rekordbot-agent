"""Loopback stand-in for the Rekordbot server, driven by files in the current directory.

`pending`: one change is waiting (the feed is empty otherwise). `delay`: seconds before each answer.
Requests are appended to `requests` as "METHOD path authorization".
"""

import json
import os
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

REVISION = "a" * 64
SHA256 = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"
TRACK = {
    "revision": REVISION,
    "track": {"schema_version": 2, "id": "x", "isrc": "USABC1234567", "audio": {"sha256": SHA256}, "genres": ["House"]},
    "audio": {"sha256": SHA256, "size_bytes": 3, "content_type": "audio/mpeg", "available": True},
}


class Handler(BaseHTTPRequestHandler):
    def answer(self):
        path = self.path.split("?")[0]
        with open("requests", "a") as log:
            body = self.rfile.read(int(self.headers.get("Content-Length") or 0)).decode()
            log.write(f"{self.command} {path} {self.headers.get('Authorization')}")
            # The heartbeat body carries the presence state the tests assert on.
            if path == "/api/v1/sync/heartbeat":
                log.write(" " + body)
            log.write("\n")
        if os.path.exists("delay"):
            time.sleep(float(open("delay").read()))
        status, body = 200, {}
        if path == "/api/v1/sync/changes":
            change = {"track_id": "x", "change": "upsert", "revision": REVISION}
            changes = [change] if os.path.exists("pending") else []
            body = {"changes": changes, "since": None, "until": "u", "has_more": False, "next_cursor": "c1"}
        elif path == "/api/v1/sync/tracks/x":
            body = TRACK
        elif path == "/api/v1/sync/retries":
            body = {"retries": []}
        elif path == "/api/v1/sync/heartbeat":
            body = {"agent": {"online": True}}
        elif path == "/api/v1/sync/results":
            status = 201
        else:
            status, body = 404, {"error": {"code": "not_found", "message": "unexpected", "request_id": "r"}}
        data = json.dumps(body).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    do_GET = do_POST = answer


ThreadingHTTPServer(("127.0.0.1", 8000), Handler).serve_forever()
