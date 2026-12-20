import base64
import binascii
import json
import os
import time
from datetime import timedelta
from pathlib import Path
from urllib.parse import urlsplit

import httpx
from fastapi import HTTPException

from .db import connect

# Users that hold a live lease on a server right now (renewed every 25 s by the apps' heartbeat).
ACTIVE_USERS = """(SELECT count(DISTINCT d.user_id) FROM server_peers p JOIN devices d ON d.id = p.device_id
    WHERE p.server_id = vpn_servers.id AND p.status = 'active' AND p.lease_expires_at > now()
      AND d.revoked_at IS NULL)"""
SERVER_FIELDS = """id, name, country, city, hostname, host(current_ip) AS current_ip,
    wireguard_port, public_key, protocol, status, is_active, last_health_check_at, disk_percent, memory_percent, vpn_traffic_bps,
    max_users"""
ADMIN_SERVER_FIELDS = f"{SERVER_FIELDS}, load_percent, ping_ms, {ACTIVE_USERS} AS active_users"
DEVICE_FIELDS = """id, device_name, platform, platform_version, app_version, public_key,
    peer_identifier, host(last_ip) AS last_ip, last_seen_at, revoked_at, created_at, updated_at"""
LEASE = timedelta(seconds=90)
SESSION_SECONDS = 35


def wireguard_key(value: str):
    try:
        raw = base64.b64decode(value, validate=True)
    except (ValueError, binascii.Error):
        raise ValueError("invalid_wireguard_key") from None
    if len(raw) != 32 or not any(raw) or base64.b64encode(raw).decode() != value:
        raise ValueError("invalid_wireguard_key")
    return value


def event(db, user_id, event_type, device_id=None, server_id=None, error_code=None):
    db.execute(
        """INSERT INTO connection_events (user_id, device_id, server_id, event_type, error_code)
           VALUES (%s, %s, %s, %s, %s)""",
        (user_id, device_id, server_id, event_type, error_code),
    )


def revoke(db, predicate: str, values: tuple):
    rows = db.execute(
        f"""UPDATE server_peers p SET status = 'revoked', revoked_at = now()
            FROM devices d WHERE p.device_id = d.id AND p.status = 'active' AND ({predicate})
            RETURNING p.id, p.device_id, p.server_id, d.user_id""",
        values,
    ).fetchall()
    for row in rows:
        event(db, row["user_id"], "peer_revoked", row["device_id"], row["server_id"])
    return {row["server_id"] for row in rows}


def find_device(db, user_id, device_id, *, allow_revoked=False, lock=False):
    row = db.execute(
        f"SELECT {DEVICE_FIELDS} FROM devices WHERE id = %s AND user_id = %s"
        + (" FOR UPDATE" if lock else ""),
        (device_id, user_id),
    ).fetchone()
    if not row:
        raise HTTPException(404, "device_not_found")
    if row["revoked_at"] and not allow_revoked:
        raise HTTPException(403, "device_revoked")
    return row


def endpoint(server):
    return f'{server["hostname"]}:{server["wireguard_port"]}'


def agent_config(key):
    # Credentials and agent addresses are controlled by deployment configuration.
    # An administrator changes the public WireGuard endpoint through the API.
    if os.getenv("APP_ENV") == "development":
        return os.environ["VPN_AGENT_URL"], os.environ["VPN_AGENT_SECRET"], None
    managed = os.getenv("VPN_MANAGED_AGENTS_FILE")
    spec = None
    if managed and Path(managed).exists():
        spec = json.loads(Path(managed).read_text()).get(key)
    if spec is None:
        spec = json.loads(Path(os.environ["VPN_AGENTS_FILE"]).read_text())[key]
    if spec.get("socket"):
        socket_path = Path(spec["socket"])
        if not socket_path.is_absolute():
            raise ValueError("invalid agent socket")
        return "http://agent", spec["secret"], str(socket_path)
    url = urlsplit(spec["url"])
    if url.scheme != "https" or not url.hostname or url.username or url.password or url.query or url.fragment:
        raise ValueError("invalid agent URL")
    return spec["url"], spec["secret"], None


def sync_server(server_id):
    """Serialize agent updates for each server and send its current desired peer set."""
    with connect() as db:
        db.execute("SELECT pg_advisory_xact_lock(hashtextextended(%s, 17))", (str(server_id),))
        server = db.execute(
            "SELECT id, public_key, status, is_active, deleted_at FROM vpn_servers WHERE id = %s",
            (server_id,),
        ).fetchone()
        if not server:
            return False
        peers = []
        if server["is_active"] and not server["deleted_at"] and server["status"] not in ("maintenance", "disabled"):
            peers = db.execute(
                """SELECT p.public_key, host(p.allowed_ip) AS ipv4, host(p.allowed_ipv6) AS ipv6,
                          LEAST(p.lease_expires_at, s.expires_at) AS expires_at
                   FROM server_peers p JOIN devices d ON d.id = p.device_id
                   JOIN users u ON u.id = d.user_id JOIN subscriptions s ON s.user_id = u.id
                   WHERE p.server_id = %s AND p.status = 'active' AND p.lease_expires_at > now()
                     AND d.revoked_at IS NULL AND u.status = 'active' AND s.status = 'active'
                     AND s.starts_at <= now() AND s.expires_at > now()""",
                (server_id,),
            ).fetchall()
        for row in peers:
            row["expires_at"] = row["expires_at"].isoformat()
        started = time.monotonic()
        try:
            url, secret, socket = agent_config(server["public_key"])
            transport = httpx.HTTPTransport(uds=socket, trust_env=False) if socket else None
            with httpx.Client(timeout=4, trust_env=False, transport=transport) as client:
                response = client.put(
                    url.rstrip("/") + "/v1/peers",
                    headers={"Authorization": "Bearer " + secret},
                    json={"server_public_key": server["public_key"], "peers": peers},
                )
                response.raise_for_status()
                metrics = response.json()
                load = metrics["load_percent"]
                disk = metrics.get("disk_percent")
                memory = metrics.get("memory_percent")
                traffic = metrics.get("vpn_traffic_bps")
                if traffic is not None and (type(traffic) is not int or not 0 <= traffic <= 2**63 - 1):
                    raise ValueError("invalid_traffic_rate")
                for value in (load, disk, memory):
                    if value is not None and (type(value) is not int or not 0 <= value <= 100):
                        raise ValueError("invalid_metrics")
                handshakes = metrics.get("handshakes", {})
                if not isinstance(handshakes, dict):
                    raise ValueError("invalid_handshakes")
        except (httpx.HTTPError, ValueError, KeyError, TypeError, OSError):
            db.execute(
                """UPDATE vpn_servers SET load_percent = NULL, ping_ms = NULL, memory_percent = NULL,
                          disk_percent = NULL, vpn_traffic_bps = NULL, last_health_check_at = now(),
                       status = CASE WHEN status IN ('online', 'offline') THEN 'offline' ELSE status END
                   WHERE id = %s""",
                (server_id,),
            )
            return False
        agent_time_ms = round((time.monotonic() - started) * 1000)
        db.execute(
            """UPDATE vpn_servers SET load_percent = %s, ping_ms = %s, memory_percent = %s,
                      disk_percent = %s, vpn_traffic_bps = %s, last_health_check_at = now(),
                   status = CASE WHEN status IN ('online', 'offline') THEN 'online' ELSE status END
               WHERE id = %s""",
            (load, agent_time_ms, memory, disk, traffic, server_id),
        )
        keys = {peer["public_key"] for peer in peers}
        records = [
            (value, server_id, key) for key, value in handshakes.items()
            if key in keys and type(value) is int and 0 < value <= time.time() + 10
        ]
        if records:
            with db.cursor() as cursor:
                cursor.executemany(
                    """UPDATE server_peers SET last_handshake_at = to_timestamp(%s)
                       WHERE server_id = %s AND public_key = %s AND status = 'active'""",
                    records,
                )
        return True
