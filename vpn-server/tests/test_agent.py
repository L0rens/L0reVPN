import base64
import contextlib
import http.client
import json
import os
import socket
import subprocess
import sys
import tempfile
import time
import unittest
from datetime import datetime, timedelta, timezone
from pathlib import Path

SERVER_KEY = base64.b64encode(b"s" * 32).decode()
DEVICE_KEY = base64.b64encode(b"d" * 32).decode()
SCRIPT = Path(__file__).resolve().parents[1] / "agent.py"
SECRET = "test-agent-secret-" + "0" * 32


class UnixConnection(http.client.HTTPConnection):
    def __init__(self, path):
        super().__init__("agent", timeout=5)
        self.path = path

    def connect(self):
        self.sock = socket.socket(socket.AF_UNIX)
        self.sock.settimeout(self.timeout)
        self.sock.connect(str(self.path))


class AgentTest(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        directory = Path(temporary.name)
        self.state = directory / "state.json"
        self.path = directory / "agent.sock"
        mock_wg = directory / "wg"
        mock_wg.write_text(f"""#!{sys.executable}
import json
import sys
from pathlib import Path
path = Path({str(self.state)!r})
state = json.loads(path.read_text()) if path.exists() else {{}}
command, interface, *args = sys.argv[1:]
assert interface == 'testwg'
if command == 'show':
    if args[0] == 'public-key':
        print({SERVER_KEY!r})
    elif args[0] == 'peers':
        print(' '.join(state))
    elif args[0] == 'allowed-ips':
        for k,routes in state.items():
            print(k, routes.replace(',', ' '))
    elif args[0] == 'latest-handshakes':
        for key in state:
            print(key, 0)
else:
    action = args[2]
    if action == 'remove':
        state.pop(args[1], None)
    else:
        assert action == 'allowed-ips'
        state[args[1]] = args[3]
    path.write_text(json.dumps(state))
""")
        mock_wg.chmod(0o700)
        self.process = subprocess.Popen(
            [sys.executable, SCRIPT, "--interface", "testwg", "--pool-index", "1",
             "--socket", str(self.path), "--wg", str(mock_wg)],
            env={**os.environ, "VPN_AGENT_SECRET": SECRET},
            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
        )
        self.addCleanup(self.stop)
        deadline = time.monotonic() + 4
        while not self.path.exists() and self.process.poll() is None and time.monotonic() < deadline:
            time.sleep(.025)
        self.assertTrue(self.path.exists())

    def stop(self):
        if self.process.poll() is None:
            self.process.terminate()
            self.process.wait(timeout=3)

    def push(self, peers, *, secret=SECRET, public_key=SERVER_KEY):
        with contextlib.closing(UnixConnection(self.path)) as conn:
            data = {"server_public_key": public_key, "peers": peers}
            conn.request("PUT", "/v1/peers", body=json.dumps(data), headers={"Authorization": f"Bearer {secret}"})
            response = conn.getresponse()
            body = response.read()
            return response.status, json.loads(body) if response.status == 200 else None

    def peer(self, ttl=20, ipv4="10.1.0.2"):
        return {
            "public_key": DEVICE_KEY, "ipv4": ipv4, "ipv6": "fd64:7669:7076:1::2",
            "expires_at": (datetime.now(timezone.utc) + timedelta(seconds=ttl)).isoformat(),
        }

    def test_apply_and_revoke(self):
        status, metrics = self.push([self.peer()])
        self.assertEqual(status, 200)
        for field in ("load_percent", "disk_percent", "memory_percent"):
            self.assertIn(metrics[field], range(101))
        self.assertIn(DEVICE_KEY, json.loads(self.state.read_text()))
        self.assertEqual(self.push([])[0], 200)
        self.assertEqual(json.loads(self.state.read_text()), {})

    def test_checks_authorization_key_pool_and_limits(self):
        for peers, kwargs, expected in (
            ([self.peer()], {"secret": "wrong"}, 401),
            ([self.peer()], {"public_key": DEVICE_KEY}, 400),
            ([self.peer(ipv4="10.2.0.2")], {}, 400),
            ([self.peer(ttl=106)], {}, 400),
        ):
            self.assertEqual(self.push(peers, **kwargs)[0], expected)
        self.assertFalse(self.state.exists())

    def test_restores_peer_removed_from_live_interface(self):
        self.assertEqual(self.push([self.peer()])[0], 200)
        expected = json.loads(self.state.read_text())
        self.state.write_text("{}")
        self.assertEqual(self.push([self.peer()])[0], 200)
        self.assertEqual(json.loads(self.state.read_text()), expected)

    def test_repairs_wrong_allowed_ips_and_leaves_valid_peer_alone(self):
        self.assertEqual(self.push([self.peer()])[0], 200)
        expected = json.loads(self.state.read_text())
        self.state.write_text(json.dumps({DEVICE_KEY: "10.1.0.44/32"}))
        self.assertEqual(self.push([self.peer()])[0], 200)
        self.assertEqual(json.loads(self.state.read_text()), expected)
        before = self.state.stat().st_mtime_ns
        self.assertEqual(self.push([self.peer()])[0], 200)
        self.assertEqual(self.state.stat().st_mtime_ns, before)

    def test_expiry_without_backend(self):
        self.assertEqual(self.push([self.peer(ttl=1)])[0], 200)
        deadline = time.monotonic() + 5
        while json.loads(self.state.read_text()) and time.monotonic() < deadline:
            time.sleep(.05)
        self.assertEqual(json.loads(self.state.read_text()), {})
