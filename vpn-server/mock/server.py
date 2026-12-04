import hmac
import json
import os
import threading
from datetime import datetime, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

SECRET = os.environ["VPN_AGENT_SECRET"]
peer_sets = {}
lock = threading.Lock()


class Agent(BaseHTTPRequestHandler):
    def do_GET(self):
        if self.path != "/healthz":
            self.send_error(404)
            return
        self.send_response(204)
        self.end_headers()

    def do_PUT(self):
        if self.path != "/v1/peers":
            self.send_error(404)
            return
        authorization = self.headers.get("Authorization", "")
        if not hmac.compare_digest(authorization.encode(), f"Bearer {SECRET}".encode()):
            self.send_error(401)
            return
        try:
            length = int(self.headers.get("Content-Length", "0"))
            if not 0 < length < 2 * 1024 * 1024:
                raise ValueError()
            data = json.loads(self.rfile.read(length))
            now = datetime.now(timezone.utc)
            peers = {
                row["public_key"]: row for row in data["peers"]
                if datetime.fromisoformat(row["expires_at"]) > now
            }
            with lock:
                peer_sets[data["server_public_key"]] = peers
        except (ValueError, KeyError, TypeError):
            self.send_error(400)
            return
        response = json.dumps({"load_percent": min(len(peers), 100)}).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(response)))
        self.end_headers()
        self.wfile.write(response)

    def log_message(self, *_):
        pass


ThreadingHTTPServer(("0.0.0.0", 9090), Agent).serve_forever()
