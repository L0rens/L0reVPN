import ipaddress
import secrets
from datetime import timedelta
from typing import Annotated, Literal
from uuid import UUID

from fastapi import APIRouter, Header, HTTPException, Request, Response
from pydantic import Field, field_validator

from .auth import Input
from .awg_profile import parameters
from .db import connect
from .peers import (
    ACTIVE_USERS, DEVICE_FIELDS, LEASE, SERVER_FIELDS, SESSION_SECONDS, endpoint, event, find_device, revoke,
    sync_server, wireguard_key,
)
from .security import CurrentUser, client_address, clock, digest, rate_limit, require_vip, unauthorized

router = APIRouter()

CATALOG_FIELDS = f"""{SERVER_FIELDS}, NULL::integer AS ping_ms, NULL::integer AS load_percent,
    CASE WHEN vpn_servers.status = 'online' THEN (
        SELECT count(DISTINCT d.user_id)
        FROM server_peers p
        JOIN devices d ON d.id = p.device_id
        JOIN users u ON u.id = d.user_id
        JOIN subscriptions s ON s.user_id = u.id
        WHERE p.server_id = vpn_servers.id AND p.status = 'active'
          AND p.lease_expires_at > now() AND p.last_handshake_at > now() - interval '3 minutes'
          AND d.revoked_at IS NULL AND u.status = 'active' AND s.status = 'active'
          AND s.starts_at <= now() AND s.expires_at > now()
    ) END AS connected_users,
    (max_users IS NOT NULL AND {ACTIVE_USERS} >= max_users) AS is_full"""


class DeviceInput(Input):
    device_name: Annotated[str, Field(min_length=1, max_length=100, pattern=r"[^\x00-\x1f]+")]
    platform: Literal["android", "windows", "linux"]
    platform_version: Annotated[str | None, Field(max_length=100)] = None
    app_version: Annotated[str | None, Field(max_length=40)] = None
    public_key: Annotated[str, Field(min_length=44, max_length=44)]

    _validate_key = field_validator("public_key")(wireguard_key)


class Provision(Input):
    server_id: UUID


class Connection(Provision):
    device_id: UUID


class ConnectionEvent(Connection):
    event_type: Literal[
        "connect_started", "connected", "disconnect_started", "disconnected",
        "reconnect_started", "connection_error", "subscription_expired",
    ]
    error_code: Annotated[str | None, Field(max_length=40, pattern=r"^[a-zA-Z0-9_]+$")] = None


def lock_user(db, user_id):
    row = db.execute("SELECT status FROM users WHERE id = %s FOR UPDATE", (user_id,)).fetchone()
    if not row or row["status"] != "active":
        raise unauthorized()


def public_server(db, server_id):
    row = db.execute(
        f"SELECT {CATALOG_FIELDS} FROM vpn_servers WHERE id = %s AND is_active AND deleted_at IS NULL",
        (server_id,),
    ).fetchone()
    if not row:
        raise HTTPException(404, "server_not_found")
    return row


@router.get("/servers")
def list_servers(user: CurrentUser, x_vpn_amneziawg: Annotated[str | None, Header()] = None):
    with connect() as db:
        require_vip(db, user["id"])
        return db.execute(
            f"""SELECT {CATALOG_FIELDS} FROM vpn_servers
                WHERE is_active AND deleted_at IS NULL AND status <> 'disabled'
                  AND (protocol = 'wireguard' OR %s) ORDER BY country, city, name""",
            (x_vpn_amneziawg == '1',)
        ).fetchall()


@router.get("/servers/{server_id}")
def get_server(server_id: UUID, user: CurrentUser):
    with connect() as db:
        require_vip(db, user["id"])
        return public_server(db, server_id)


@router.post("/servers/{server_id}/ping")
def ping_server(server_id: UUID, user: CurrentUser):
    rate_limit("ping", str(user["id"]), 12)
    with connect() as db:
        require_vip(db, user["id"])
        public_server(db, server_id)
    sync_server(server_id)
    return get_server(server_id, user)


@router.get("/me/devices")
def devices(user: CurrentUser):
    with connect() as db:
        return db.execute(
            f"SELECT {DEVICE_FIELDS} FROM devices WHERE user_id = %s ORDER BY created_at DESC LIMIT 200",
            (user["id"],),
        ).fetchall()


@router.post("/devices/register")
def register_device(data: DeviceInput, user: CurrentUser, request: Request):
    rate_limit("register-device", str(user["id"]), 12)
    source = client_address(request)
    try:
        source = str(ipaddress.ip_address(source))
    except ValueError:
        source = None
    with connect() as db:
        lock_user(db, user["id"])
        require_vip(db, user["id"])
        row = db.execute(
            f"""INSERT INTO devices (user_id, device_name, platform, platform_version, app_version, public_key, last_ip)
                VALUES (%s, %s, %s, %s, %s, %s, %s)
                ON CONFLICT (public_key) DO UPDATE SET device_name = EXCLUDED.device_name,
                    platform_version = EXCLUDED.platform_version, app_version = EXCLUDED.app_version,
                    last_ip = EXCLUDED.last_ip, last_seen_at = now(), updated_at = now()
                WHERE devices.user_id = EXCLUDED.user_id AND devices.revoked_at IS NULL
                RETURNING {DEVICE_FIELDS}""",
            (user["id"], data.device_name, data.platform, data.platform_version, data.app_version, data.public_key, source),
        ).fetchone()
        if not row:
            raise HTTPException(409, "device_registration_denied")
        return row


def revoke_owned_device(device_id, user):
    with connect() as db:
        lock_user(db, user["id"])
        find_device(db, user["id"], device_id, allow_revoked=True, lock=True)
        db.execute(
            "UPDATE devices SET revoked_at = COALESCE(revoked_at, now()), updated_at = now() WHERE id = %s",
            (device_id,),
        )
        servers = revoke(db, "d.id = %s", (device_id,))
    for server_id in servers:
        sync_server(server_id)


@router.delete("/me/devices/{device_id}", status_code=204)
@router.post("/devices/{device_id}/revoke", status_code=204)
def delete_device(device_id: UUID, user: CurrentUser):
    revoke_owned_device(device_id, user)


def address_pair(db, server):
    slot = db.execute(
        """SELECT n FROM generate_series(2, 65534) AS n
           WHERE NOT EXISTS (
               SELECT 1 FROM server_peers p
               WHERE p.server_id = %s AND p.allowed_ip = (('10.' || %s || '.0.0')::inet + n)::inet
           ) ORDER BY n LIMIT 1""",
        (server["id"], str(server["pool_index"])),
    ).fetchone()
    if not slot:
        raise HTTPException(503, "address_pool_exhausted")
    number, pool = slot["n"], server["pool_index"]
    return f"10.{pool}.{number // 256}.{number % 256}", f"fd64:7669:7076:{pool:x}::{number:x}"


@router.post("/devices/{device_id}/provision")
def provision(device_id: UUID, data: Provision, user: CurrentUser, response: Response,
              x_vpn_amneziawg: Annotated[str | None, Header()] = None):
    rate_limit("provision", str(user["id"]), 20)
    token = secrets.token_urlsafe(48)
    with connect() as db:
        lock_user(db, user["id"])
        vip = require_vip(db, user["id"])
        device = find_device(db, user["id"], device_id, lock=True)
        server = db.execute(
            """SELECT id, pool_index, status, protocol, max_users FROM vpn_servers
               WHERE id = %s AND is_active AND deleted_at IS NULL FOR UPDATE""",
            (data.server_id,),
        ).fetchone()
        if not server:
            raise HTTPException(404, "server_not_found")
        if server["status"] != "online":
            raise HTTPException(503, "server_unavailable")
        if server["max_users"] is not None:
            # The row lock above serializes provisioning on this server, so the count cannot race.
            others = db.execute(
                """SELECT count(DISTINCT d.user_id) AS n FROM server_peers p JOIN devices d ON d.id = p.device_id
                   WHERE p.server_id = %s AND p.status = 'active' AND p.lease_expires_at > now()
                     AND d.revoked_at IS NULL AND d.user_id <> %s""",
                (server["id"], user["id"]),
            ).fetchone()["n"]
            if others >= server["max_users"]:
                raise HTTPException(409, "server_full")
        if server["protocol"] == "amneziawg" and x_vpn_amneziawg != "1":
            raise HTTPException(409, "client_update_required")
        affected = revoke(db, "d.id = %s AND p.server_id <> %s", (device_id, data.server_id))
        existing = db.execute(
            """SELECT id, status, blocked_at FROM server_peers WHERE device_id = %s AND server_id = %s""",
            (device_id, data.server_id),
        ).fetchone()
        lease = min(clock() + LEASE, vip["expires_at"])
        if existing:
            if existing["blocked_at"]:
                raise HTTPException(403, "peer_revoked")
            peer_id = existing["id"]
            db.execute(
                """UPDATE server_peers SET lease_expires_at = %s, status = 'active', revoked_at = NULL,
                          last_handshake_at = CASE WHEN status = 'active' AND lease_expires_at > now()
                                                   THEN last_handshake_at END
                   WHERE id = %s""",
                (lease, peer_id),
            )
        else:
            ipv4, ipv6 = address_pair(db, server)
            peer_id = db.execute(
                """INSERT INTO server_peers (device_id, server_id, public_key, allowed_ip, allowed_ipv6, status, lease_expires_at)
                   VALUES (%s, %s, %s, %s, %s, 'active', %s) RETURNING id""",
                (device_id, data.server_id, device["public_key"], ipv4, ipv6, lease),
            ).fetchone()["id"]
        if not existing or existing["status"] != "active":
            event(db, user["id"], "peer_created", device_id, data.server_id)
        db.execute("DELETE FROM one_time_tokens WHERE device_id = %s AND purpose = 'client_session'", (device_id,))
        db.execute(
            """INSERT INTO one_time_tokens (token_hash, user_id, purpose, device_id, peer_id, expires_at)
               VALUES (%s, %s, 'client_session', %s, %s, %s)""",
            (digest(token), user["id"], device_id, peer_id, min(lease, clock() + timedelta(seconds=SESSION_SECONDS))),
        )
    for server_id in affected:
        sync_server(server_id)
    if not sync_server(data.server_id):
        raise HTTPException(503, "server_unavailable")
    response.headers["Cache-Control"] = "no-store"
    return {"client_session_token": token, "expires_in": SESSION_SECONDS}



@router.get("/config/client-session")
def client_session(
    user: CurrentUser, response: Response,
    token: Annotated[str, Header(alias="X-Client-Session", min_length=32, max_length=128)],
):
    with connect() as db:
        lock_user(db, user["id"])
        require_vip(db, user["id"])
        entry = db.execute(
            """DELETE FROM one_time_tokens
               WHERE token_hash = %s AND user_id = %s AND purpose = 'client_session' AND expires_at > now()
               RETURNING device_id, peer_id, expires_at""",
            (digest(token), user["id"]),
        ).fetchone()
        if not entry:
            raise HTTPException(404, "client_session_unavailable")
        find_device(db, user["id"], entry["device_id"])
        peer = db.execute(
            """SELECT p.server_id, host(p.allowed_ip) AS ipv4, host(p.allowed_ipv6) AS ipv6,
                      p.lease_expires_at, s.pool_index
               FROM server_peers p JOIN vpn_servers s ON s.id = p.server_id
               WHERE p.id = %s AND p.status = 'active' AND p.lease_expires_at > now()""",
            (entry["peer_id"],),
        ).fetchone()
        if not peer:
            raise HTTPException(409, "peer_unavailable")
        server = public_server(db, peer["server_id"])
        if server["status"] != "online":
            raise HTTPException(503, "server_unavailable")
    response.headers["Cache-Control"] = "no-store"
    return {
        "server_id": peer["server_id"], "device_id": entry["device_id"],
        "endpoint": endpoint(server), "server_public_key": server["public_key"],
        "amnezia": parameters(server["public_key"]) if server["protocol"] == "amneziawg" else None,
        "addresses": [peer["ipv4"] + "/32", peer["ipv6"] + "/128"],
        "allowed_ips": ["0.0.0.0/0", "::/0"], "dns": [f"10.{peer['pool_index']}.0.1"],
        "keepalive_seconds": 25, "lease_expires_at": peer["lease_expires_at"],
    }


def active_connection(db, data, user_id):
    vip = require_vip(db, user_id)
    find_device(db, user_id, data.device_id)
    server = public_server(db, data.server_id)
    if server["status"] != "online":
        raise HTTPException(503, "server_unavailable")
    peer = db.execute(
        """SELECT id, lease_expires_at FROM server_peers WHERE device_id = %s AND server_id = %s
           AND status = 'active' AND lease_expires_at > now()""",
        (data.device_id, data.server_id),
    ).fetchone()
    if not peer:
        raise HTTPException(409, "peer_unavailable")
    return {**peer, "endpoint": endpoint(server), "server_public_key": server["public_key"]}, vip


@router.post("/connections/validate")
def validate_connection(data: Connection, user: CurrentUser):
    with connect() as db:
        peer, vip = active_connection(db, data, user["id"])
        return {"endpoint": peer["endpoint"], "server_public_key": peer["server_public_key"],
                "lease_expires_at": min(peer["lease_expires_at"], vip["expires_at"])}


@router.post("/connections/heartbeat")
def heartbeat(data: Connection, user: CurrentUser):
    rate_limit("heartbeat", str(user["id"]), 90)
    with connect() as db:
        lock_user(db, user["id"])
        peer, vip = active_connection(db, data, user["id"])
        lease = min(clock() + LEASE, vip["expires_at"])
        db.execute("UPDATE server_peers SET lease_expires_at = %s WHERE id = %s AND status = 'active'", (lease, peer["id"]))
        db.execute("UPDATE devices SET last_seen_at = now() WHERE id = %s", (data.device_id,))
    if not sync_server(data.server_id):
        raise HTTPException(503, "server_unavailable")
    return {"lease_expires_at": lease, "endpoint": peer["endpoint"], "server_public_key": peer["server_public_key"]}


@router.post("/connections/disconnect", status_code=204)
def disconnect(data: Connection, user: CurrentUser):
    with connect() as db:
        lock_user(db, user["id"])
        find_device(db, user["id"], data.device_id, allow_revoked=True)
        servers = revoke(db, "d.id = %s AND p.server_id = %s", (data.device_id, data.server_id))
        if servers:
            event(db, user["id"], "disconnected", data.device_id, data.server_id)
    for server_id in servers:
        sync_server(server_id)


@router.post("/connections/events", status_code=204)
def connection_event(data: ConnectionEvent, user: CurrentUser):
    rate_limit("connection-event", str(user["id"]), 120)
    with connect() as db:
        find_device(db, user["id"], data.device_id, allow_revoked=True)
        if not db.execute("SELECT id FROM vpn_servers WHERE id = %s", (data.server_id,)).fetchone():
            raise HTTPException(404, "server_not_found")
        event(db, user["id"], data.event_type, data.device_id, data.server_id, data.error_code)
