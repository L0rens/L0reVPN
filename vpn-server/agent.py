"""Reconcile a short-lived WireGuard peer set on a dedicated Linux interface."""
import argparse
import base64
import hmac
import ipaddress
import json
import logging
import os
import socketserver
import subprocess
import threading
import time
from datetime import datetime, timedelta, timezone
from http.server import BaseHTTPRequestHandler
from pathlib import Path
from shutil import disk_usage

LOG = logging.getLogger("vipvpn-agent")
MAX_BODY = 2 * 1024 * 1024
MAX_PEERS = 10000


def now():
    return datetime.now(timezone.utc)


def key(value):
    raw = base64.b64decode(value, validate=True)
    if len(raw) != 32 or not any(raw) or base64.b64encode(raw).decode() != value:
        raise ValueError("invalid WireGuard key")
    return value


class WireGuard:
    def __init__(self, interface, pool_index, executable="/usr/bin/wg"):
        self.interface = interface
        self.executable = executable
        self.ipv4 = ipaddress.IPv4Network(f"10.{pool_index}.0.0/16")
        self.ipv6 = ipaddress.IPv6Network(f"fd64:7669:7076:{pool_index:x}::/64")
        self.lock = threading.Lock()
        self.applied = {}
        self.traffic_sample = None
        self.traffic_bps = None
        self.public_key = key(self.run("show", interface, "public-key"))

    def run(self, *args):
        return subprocess.run(
            [self.executable, *args], check=True, capture_output=True, text=True, timeout=5,
        ).stdout.strip()

    def clear(self):
        for peer in self.run("show", self.interface, "peers").split():
            self.run("set", self.interface, "peer", key(peer), "remove")
        self.applied.clear()

    def validate(self, message):
        if message["server_public_key"] != self.public_key:
            raise ValueError("unexpected server public key")
        peers = message["peers"]
        if not isinstance(peers, list) or len(peers) > MAX_PEERS:
            raise ValueError("invalid peer list")
        wanted = {}
        used_addresses = set()
        current = now()
        for row in peers:
            public_key = key(row["public_key"])
            ip4 = ipaddress.IPv4Address(row["ipv4"])
            ip6 = ipaddress.IPv6Address(row["ipv6"])
            expires = datetime.fromisoformat(row["expires_at"])
            if (
                public_key == self.public_key or ip4 not in self.ipv4 or ip6 not in self.ipv6
                or int(ip4) - int(self.ipv4.network_address) not in range(2, 65535)
                or int(ip6) - int(self.ipv6.network_address) != int(ip4) - int(self.ipv4.network_address)
                or expires.tzinfo is None or expires > current + timedelta(seconds=105)
                or public_key in wanted or ip4 in used_addresses
            ):
                raise ValueError("invalid peer")
            if expires > current:
                wanted[public_key] = (f"{ip4}/32,{ip6}/128", expires)
                used_addresses.add(ip4)
        return wanted

    def live_routes(self):
        # Read only public routing metadata. A dump would include private keys.
        if key(self.run("show", self.interface, "public-key")) != self.public_key:
            raise OSError("VPN interface identity changed")
        result = {}
        for line in self.run("show", self.interface, "allowed-ips").splitlines():
            peer, *routes = line.replace(",", " ").split()
            result[key(peer)] = frozenset(
                str(ipaddress.ip_network(route)) for route in routes if route != "(none)"
            )
        return result

    def reconcile(self, wanted, *, verify=True):
        # The interface can lose a peer without the agent process restarting.
        # Never reinstate a peer from the expiry timer's stale snapshot.
        live = self.live_routes() if verify and wanted else {}
        changed = False
        for peer in set(self.applied) - set(wanted):
            self.run("set", self.interface, "peer", peer, "remove")
            del self.applied[peer]
        if not verify:
            return
        for peer, (routes, expiry) in wanted.items():
            if live.get(peer) != frozenset(routes.split(",")):
                self.run("set", self.interface, "peer", peer, "allowed-ips", routes)
                changed = True
            self.applied[peer] = (routes, expiry)
        if changed:
            actual = self.live_routes()
            if any(actual.get(peer) != frozenset(routes.split(","))
                   for peer, (routes, _) in wanted.items()):
                raise OSError("VPN peer routes were not applied")

    def expire(self):
        while True:
            time.sleep(2)
            try:
                with self.lock:
                    current = now()
                    self.reconcile({peer: value for peer, value in self.applied.items() if value[1] > current}, verify=False)
            except (subprocess.SubprocessError, OSError):
                LOG.error("WireGuard lease cleanup failed")

    def status(self):
        disk = disk_usage("/")
        memory = {}
        with open("/proc/meminfo", encoding="ascii") as info:
            for line in info:
                name, value = line.split(":", 1)
                if name in ("MemTotal", "MemAvailable"):
                    memory[name] = int(value.split()[0])
        handshakes = {}
        for peer, timestamp in map(str.split, self.run("show", self.interface, "latest-handshakes").splitlines()):
            if peer in self.applied and int(timestamp) > 0:
                handshakes[peer] = int(timestamp)
        return {
            "load_percent": min(100, round(os.getloadavg()[0] * 100 / max(1, os.cpu_count() or 1))),
            "disk_percent": round(100 * disk.used / disk.total),
            "memory_percent": round(100 * (1 - memory["MemAvailable"] / memory["MemTotal"])),
            "handshakes": handshakes,
            "vpn_traffic_bps": self.traffic_rate(),
        }

    def traffic_rate(self):
        stats = Path("/sys/class/net") / self.interface / "statistics"
        try:
            total = sum(int((stats / name).read_text()) for name in ("rx_bytes", "tx_bytes"))
        except (OSError, ValueError):
            self.traffic_sample = self.traffic_bps = None
            return None
        timestamp = time.monotonic()
        if self.traffic_sample is None or total < self.traffic_sample[1]:
            self.traffic_sample = (timestamp, total)
            self.traffic_bps = None
        else:
            last_time, last_total = self.traffic_sample
            elapsed = timestamp - last_time
            if elapsed >= 2:
                self.traffic_bps = round((total - last_total) * 8 / elapsed)
                self.traffic_sample = (timestamp, total)
        return self.traffic_bps


class Request(BaseHTTPRequestHandler):
    def do_PUT(self):
        if self.path != "/v1/peers":
            self.send_error(404)
            return
        provided = self.headers.get("Authorization", "").encode()
        if not hmac.compare_digest(provided, self.server.authorization):
            self.send_error(401)
            return
        self.connection.settimeout(4)
        try:
            length = int(self.headers.get("Content-Length", "0"))
            if not 0 < length <= MAX_BODY:
                raise ValueError("invalid request size")
            data = json.loads(self.rfile.read(length))
            with self.server.wireguard.lock:
                wanted = self.server.wireguard.validate(data)
                self.server.wireguard.reconcile(wanted)
                payload = json.dumps(self.server.wireguard.status()).encode()
        except (ValueError, KeyError, TypeError):
            self.send_error(400)
            return
        except (OSError, subprocess.SubprocessError):
            LOG.error("WireGuard synchronization failed")
            self.send_error(503)
            return
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(payload)))
        self.end_headers()
        self.wfile.write(payload)

    def address_string(self):
        return "local"

    def log_message(self, *_):
        pass


class AgentServer(socketserver.ThreadingUnixStreamServer):
    daemon_threads = True


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--interface", required=True)
    parser.add_argument("--pool-index", required=True, type=int, choices=range(1, 256), metavar="N")
    parser.add_argument("--socket", type=Path, default=Path("/run/vipvpn/agent.sock"))
    parser.add_argument("--wg", default=os.environ.get("VPN_CONTROL_PROGRAM", "/usr/bin/wg"))
    parser.add_argument("--clear", action="store_true")
    args = parser.parse_args()
    wg = WireGuard(args.interface, args.pool_index, args.wg)
    wg.clear()
    if args.clear:
        return
    secret = os.environ.get("VPN_AGENT_SECRET", "")
    if len(secret) < 32 or secret.startswith("dev-only"):
        raise SystemExit("Set a 32-character or longer deployment secret")
    args.socket.unlink(missing_ok=True)
    with AgentServer(str(args.socket), Request) as server:
        args.socket.chmod(0o660)
        server.wireguard = wg
        server.authorization = f"Bearer {secret}".encode()
        threading.Thread(target=wg.expire, daemon=True).start()
        LOG.warning("WireGuard agent listening")
        server.serve_forever()


if __name__ == "__main__":
    main()
