import re
from typing import Annotated, Literal
from uuid import UUID

from fastapi import APIRouter, HTTPException, Query
from psycopg.errors import UniqueViolation
from psycopg.types.json import Jsonb
from pydantic import AwareDatetime, Field, IPvAnyAddress, field_validator, model_validator

from .auth import Input, NewLogin, NewPassword
from .db import connect
from .peers import ADMIN_SERVER_FIELDS, DEVICE_FIELDS, revoke, sync_server, wireguard_key
from .security import ACCOUNT_COLUMNS, AdminUser, password_hasher, subscription

router = APIRouter(prefix="/admin", tags=["admin"])
Offset = Annotated[int, Query(ge=0)]
Limit = Annotated[int, Query(ge=1, le=200)]


class CreateAccount(Input):
    login: NewLogin
    password: NewPassword


class UpdateAccount(Input):
    login: NewLogin | None = None
    password: NewPassword | None = None

    @model_validator(mode="after")
    def require_change(self):
        if self.login is None and self.password is None:
            raise ValueError("missing_account_change")
        return self


class VIP(Input):
    starts_at: AwareDatetime
    expires_at: AwareDatetime
    status: Literal["active", "expired", "suspended", "cancelled", "pending"] = "active"

    @model_validator(mode="after")
    def check_period(self):
        if self.expires_at <= self.starts_at:
            raise ValueError("invalid_period")
        return self


class Server(Input):
    name: Annotated[str, Field(min_length=1, max_length=100)]
    country: Annotated[str, Field(pattern=r"^[A-Z]{2}$")]
    city: Annotated[str, Field(min_length=1, max_length=100)]
    hostname: Annotated[str, Field(min_length=4, max_length=253)]
    current_ip: IPvAnyAddress | None = None
    wireguard_port: Annotated[int, Field(ge=1, le=65535)] = 51820
    public_key: Annotated[str, Field(min_length=44, max_length=44)]
    status: Literal["online", "offline", "maintenance", "disabled"] = "offline"
    is_active: bool = True
    protocol: Literal["wireguard", "amneziawg"] = "wireguard"

    _key = field_validator("public_key")(wireguard_key)

    @field_validator("hostname")
    @classmethod
    def validate_dns(cls, value):
        name = value.rstrip(".").lower()
        labels = name.split(".")
        label = r"[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?"
        if len(labels) < 2 or labels[-1].isdigit() or any(not re.fullmatch(label, part) for part in labels):
            raise ValueError("invalid_hostname")
        return name

    def values(self):
        values = self.model_dump(mode="json")
        if not values["is_active"] or values["status"] == "disabled":
            values.update(status="disabled", is_active=False)
        return values


def audit(db, admin, action, kind, object_id=None, details=None):
    db.execute(
        """INSERT INTO admin_audit_logs (admin_user_id, action, target_type, target_id, metadata)
           VALUES (%s, %s, %s, %s, %s)""",
        (admin["id"], action, kind, object_id, Jsonb(details or {})),
    )


def user_row(db, user_id, *, lock=False):
    row = db.execute(
        f"SELECT {ACCOUNT_COLUMNS} FROM users WHERE id = %s" + (" FOR UPDATE" if lock else ""),
        (user_id,),
    ).fetchone()
    if not row:
        raise HTTPException(404, "user_not_found")
    return row


def server_row(db, server_id, *, lock=False):
    row = db.execute(
        f"SELECT {ADMIN_SERVER_FIELDS} FROM vpn_servers WHERE id = %s AND deleted_at IS NULL"
        + (" FOR UPDATE" if lock else ""),
        (server_id,),
    ).fetchone()
    if not row:
        raise HTTPException(404, "server_not_found")
    return row


def sync_affected(servers):
    for server_id in servers:
        sync_server(server_id)


@router.get("/dashboard")
def dashboard(_admin: AdminUser):
    with connect() as db:
        return db.execute("""
            SELECT
              (SELECT count(*) FROM users WHERE status <> 'deleted') AS users,
              (SELECT count(*) FROM subscriptions s JOIN users u ON u.id = s.user_id
               WHERE s.status = 'active' AND s.starts_at <= now() AND s.expires_at > now()
               AND u.status = 'active') AS active_vip,
              (SELECT count(*) FROM vpn_servers WHERE is_active AND status = 'online' AND deleted_at IS NULL) AS online_servers,
              (SELECT count(*) FROM server_peers WHERE status = 'active' AND last_handshake_at > now() - interval '3 minutes'
               AND lease_expires_at > now()) AS connected_devices,
              (SELECT count(*) FROM connection_events WHERE event_type = 'connection_error'
               AND created_at >= now() - interval '24 hours') AS connection_errors
        """).fetchone()


@router.get("/users")
def list_users(
    _admin: AdminUser, search: Annotated[str, Query(max_length=100)] = "",
    status: Literal["active", "blocked", "deleted"] | None = None, limit: Limit = 100, offset: Offset = 0,
):
    with connect() as db:
        return db.execute(
            """SELECT u.id, u.login, u.role, u.status, u.created_at, u.updated_at, u.last_login_at,
                      COALESCE(CASE WHEN s.status = 'active' AND s.expires_at <= now() THEN 'expired'
                               WHEN s.status = 'active' AND s.starts_at > now() THEN 'pending'
                               ELSE s.status END, 'pending') AS vip_status, s.starts_at, s.expires_at
               FROM users u LEFT JOIN subscriptions s ON u.id = s.user_id
               WHERE strpos(u.login, lower(%s)) > 0 AND (%s::text IS NULL OR u.status = %s)
               ORDER BY u.created_at DESC, u.id LIMIT %s OFFSET %s""",
            (search, status, status, limit, offset),
        ).fetchall()


@router.post("/users", status_code=201)
def create_user(data: CreateAccount, admin: AdminUser):
    try:
        with connect() as db:
            row = db.execute(
                f"INSERT INTO users (login, password_hash) VALUES (%s, %s) RETURNING {ACCOUNT_COLUMNS}",
                (data.login.casefold(), password_hasher.hash(data.password)),
            ).fetchone()
            audit(db, admin, "user.create", "user", row["id"])
    except UniqueViolation:
        raise HTTPException(409, "login_in_use") from None
    return row


@router.get("/users/{user_id}")
def user_info(user_id: UUID, _admin: AdminUser):
    with connect() as db:
        row = user_row(db, user_id)
        return {**row, "subscription": subscription(db, user_id)}


@router.patch("/users/{user_id}")
def edit_user(user_id: UUID, data: UpdateAccount, admin: AdminUser):
    login = data.login.casefold() if data.login is not None else None
    password_hash = password_hasher.hash(data.password) if data.password is not None else None
    affected = set()
    try:
        with connect() as db:
            row = user_row(db, user_id, lock=True)
            if row["status"] == "deleted":
                raise HTTPException(409, "user_deleted")
            result = db.execute(
                f"""UPDATE users SET login = COALESCE(%s, login), password_hash = COALESCE(%s, password_hash),
                       updated_at = now() WHERE id = %s RETURNING {ACCOUNT_COLUMNS}""",
                (login, password_hash, user_id),
            ).fetchone()
            if password_hash is not None:
                db.execute("UPDATE refresh_sessions SET revoked_at = now() WHERE user_id = %s", (user_id,))
                db.execute("DELETE FROM one_time_tokens WHERE user_id = %s", (user_id,))
                affected = revoke(db, "d.user_id = %s", (user_id,))
            audit(db, admin, "user.update", "user", user_id, {
                "login_changed": login is not None, "password_changed": password_hash is not None,
            })
    except UniqueViolation:
        raise HTTPException(409, "login_in_use") from None
    sync_affected(affected)
    return result


def change_user_state(user_id, admin, action, status=None):
    with connect() as db:
        row = user_row(db, user_id, lock=True)
        if row["status"] == "deleted":
            raise HTTPException(409, "user_deleted")
        if row["id"] == admin["id"] and status in ("blocked", "deleted"):
            raise HTTPException(409, "cannot_disable_self")
        if status:
            db.execute("UPDATE users SET status = %s, updated_at = now() WHERE id = %s", (status, user_id))
        if status in ("blocked", "deleted"):
            db.execute("UPDATE refresh_sessions SET revoked_at = now() WHERE user_id = %s", (user_id,))
            db.execute("DELETE FROM one_time_tokens WHERE user_id = %s", (user_id,))
        if status == "deleted":
            db.execute(
                """UPDATE devices SET revoked_at = COALESCE(revoked_at, now()), updated_at = now()
                   WHERE user_id = %s""",
                (user_id,),
            )
        affected = revoke(db, "d.user_id = %s", (user_id,)) if status != "active" else set()
        audit(db, admin, action, "user", user_id)
    sync_affected(affected)


@router.delete("/users/{user_id}", status_code=204)
def delete_user(user_id: UUID, admin: AdminUser):
    change_user_state(user_id, admin, "user.delete", "deleted")


@router.post("/users/{user_id}/block", status_code=204)
def block_user(user_id: UUID, admin: AdminUser):
    change_user_state(user_id, admin, "user.block", "blocked")


@router.post("/users/{user_id}/unblock", status_code=204)
def unblock_user(user_id: UUID, admin: AdminUser):
    change_user_state(user_id, admin, "user.unblock", "active")


@router.post("/users/{user_id}/disconnect", status_code=204)
def disconnect_user(user_id: UUID, admin: AdminUser):
    change_user_state(user_id, admin, "user.disconnect")


@router.post("/users/{user_id}/vip")
@router.patch("/users/{user_id}/vip")
def set_vip(user_id: UUID, data: VIP, admin: AdminUser):
    with connect() as db:
        user = user_row(db, user_id, lock=True)
        if user["status"] == "deleted":
            raise HTTPException(409, "user_deleted")
        db.execute(
            """INSERT INTO subscriptions (user_id, status, starts_at, expires_at, created_by)
               VALUES (%s, %s, %s, %s, %s)
               ON CONFLICT (user_id) DO UPDATE SET status = EXCLUDED.status,
               starts_at = EXCLUDED.starts_at, expires_at = EXCLUDED.expires_at, updated_at = now()""",
            (user_id, data.status, data.starts_at, data.expires_at, admin["id"]),
        )
        result = subscription(db, user_id)
        if result["status"] != "active":
            affected = revoke(db, "d.user_id = %s", (user_id,))
        else:
            db.execute(
                """UPDATE server_peers p SET lease_expires_at = LEAST(lease_expires_at, %s)
                   FROM devices d WHERE p.device_id = d.id AND p.status = 'active' AND d.user_id = %s""",
                (data.expires_at, user_id),
            )
            affected = {
                row["server_id"] for row in db.execute(
                    """SELECT DISTINCT p.server_id FROM server_peers p JOIN devices d ON p.device_id = d.id
                       WHERE d.user_id = %s AND p.status = 'active'""", (user_id,),
                )
            }
        audit(db, admin, "vip.set", "user", user_id, {"status": result["status"]})
    sync_affected(affected)
    return result


@router.delete("/users/{user_id}/vip", status_code=204)
def cancel_vip(user_id: UUID, admin: AdminUser):
    with connect() as db:
        user_row(db, user_id, lock=True)
        db.execute(
            "UPDATE subscriptions SET status = 'cancelled', updated_at = now() WHERE user_id = %s",
            (user_id,),
        )
        affected = revoke(db, "d.user_id = %s", (user_id,))
        audit(db, admin, "vip.cancel", "user", user_id)
    sync_affected(affected)


@router.get("/servers")
def list_servers(_admin: AdminUser, limit: Limit = 100, offset: Offset = 0):
    with connect() as db:
        return db.execute(
            f"""SELECT {ADMIN_SERVER_FIELDS}, pool_index FROM vpn_servers
                WHERE deleted_at IS NULL ORDER BY country, city, name, id LIMIT %s OFFSET %s""",
            (limit, offset),
        ).fetchall()


@router.get("/servers/{server_id}")
def get_server(server_id: UUID, _admin: AdminUser):
    with connect() as db:
        return server_row(db, server_id)


@router.post("/servers", status_code=201)
def create_server(data: Server, admin: AdminUser):
    try:
        with connect() as db:
            row = db.execute(
                f"""INSERT INTO vpn_servers (name, country, city, hostname, current_ip, wireguard_port,
                       public_key, status, is_active, protocol)
                    VALUES (%(name)s, %(country)s, %(city)s, %(hostname)s, %(current_ip)s,
                       %(wireguard_port)s, %(public_key)s, %(status)s, %(is_active)s, %(protocol)s)
                    RETURNING {ADMIN_SERVER_FIELDS}, pool_index""",
                data.values(),
            ).fetchone()
            audit(db, admin, "server.create", "server", row["id"])
    except UniqueViolation:
        raise HTTPException(409, "server_key_in_use") from None
    return row


@router.patch("/servers/{server_id}")
def edit_server(server_id: UUID, changes: dict, admin: AdminUser):
    try:
        with connect() as db:
            previous = server_row(db, server_id, lock=True)
            values = {key: previous[key] for key in Server.model_fields}
            from pydantic import ValidationError
            try:
                new = Server.model_validate({**values, **changes}).values()
            except ValidationError:
                raise HTTPException(422, "invalid_input") from None
            if new["protocol"] != previous["protocol"]:
                raise HTTPException(422, "protocol_immutable")
            if new["public_key"] != previous["public_key"]:
                revoke(db, "p.server_id = %s", (server_id,))
                new["status"] = "offline" if new["is_active"] else "disabled"
            if new["status"] in ("maintenance", "disabled"):
                revoke(db, "p.server_id = %s", (server_id,))
            result = db.execute(
                f"""UPDATE vpn_servers SET name = %(name)s, country = %(country)s, city = %(city)s,
                       hostname = %(hostname)s, current_ip = %(current_ip)s, wireguard_port = %(wireguard_port)s,
                       public_key = %(public_key)s, status = %(status)s, is_active = %(is_active)s, updated_at = now()
                    WHERE id = %(id)s RETURNING {ADMIN_SERVER_FIELDS}""",
                {**new, "id": server_id},
            ).fetchone()
            audit(db, admin, "server.update", "server", server_id, {"fields": sorted(changes)})
    except UniqueViolation:
        raise HTTPException(409, "server_key_in_use") from None
    if result["status"] in ("maintenance", "disabled"):
        sync_server(server_id)
    return result


def change_server_state(server_id, admin, action, status, active, *, delete=False):
    with connect() as db:
        server_row(db, server_id, lock=True)
        db.execute(
            """UPDATE vpn_servers SET status = %s, is_active = %s, updated_at = now(),
                      deleted_at = CASE WHEN %s THEN now() ELSE deleted_at END WHERE id = %s""",
            (status, active, delete, server_id),
        )
        if not active:
            revoke(db, "p.server_id = %s", (server_id,))
        audit(db, admin, action, "server", server_id)
    sync_server(server_id)


@router.delete("/servers/{server_id}", status_code=204)
def delete_server(server_id: UUID, admin: AdminUser):
    change_server_state(server_id, admin, "server.delete", "disabled", False, delete=True)


@router.post("/servers/{server_id}/disable", status_code=204)
def disable_server(server_id: UUID, admin: AdminUser):
    change_server_state(server_id, admin, "server.disable", "disabled", False)


@router.post("/servers/{server_id}/enable", status_code=204)
def enable_server(server_id: UUID, admin: AdminUser):
    change_server_state(server_id, admin, "server.enable", "offline", True)


class ServerLimit(Input):
    max_users: Annotated[int | None, Field(ge=1, le=10000)] = None


@router.post("/servers/{server_id}/limit")
def set_server_limit(server_id: UUID, data: ServerLimit, admin: AdminUser):
    """Limit of simultaneous users on a server; null removes it. People already connected stay."""
    with connect() as db:
        server_row(db, server_id, lock=True)
        db.execute("UPDATE vpn_servers SET max_users = %s WHERE id = %s", (data.max_users, server_id))
        audit(db, admin, "server.limit", "server", server_id, {"max_users": data.max_users})
        return server_row(db, server_id)


@router.post("/servers/{server_id}/health-check")
def health_check(server_id: UUID, admin: AdminUser):
    with connect() as db:
        server_row(db, server_id)
        audit(db, admin, "server.health_check", "server", server_id)
    sync_server(server_id)
    return get_server(server_id, admin)


@router.get("/devices")
def list_devices(_admin: AdminUser, user_id: UUID | None = None, limit: Limit = 100, offset: Offset = 0):
    with connect() as db:
        return db.execute(
            f"""SELECT user_id, {DEVICE_FIELDS} FROM devices WHERE (%s::uuid IS NULL OR user_id = %s)
                ORDER BY created_at DESC, id LIMIT %s OFFSET %s""",
            (user_id, user_id, limit, offset),
        ).fetchall()


@router.get("/devices/{device_id}")
def get_device(device_id: UUID, _admin: AdminUser):
    with connect() as db:
        row = db.execute(
            f"SELECT user_id, {DEVICE_FIELDS} FROM devices WHERE id = %s", (device_id,),
        ).fetchone()
        if not row:
            raise HTTPException(404, "device_not_found")
        return row


def change_device_state(device_id, admin, revoked):
    with connect() as db:
        current = db.execute("SELECT user_id FROM devices WHERE id = %s", (device_id,)).fetchone()
        if not current:
            raise HTTPException(404, "device_not_found")
        user = user_row(db, current["user_id"], lock=True)
        if not revoked and user["status"] == "deleted":
            raise HTTPException(409, "user_deleted")
        db.execute(
            """UPDATE devices SET revoked_at = CASE WHEN %s THEN COALESCE(revoked_at, now()) ELSE NULL END,
                updated_at = now() WHERE id = %s""",
            (revoked, device_id),
        )
        affected = revoke(db, "d.id = %s", (device_id,)) if revoked else set()
        audit(db, admin, "device.revoke" if revoked else "device.restore", "device", device_id)
    sync_affected(affected)


@router.post("/devices/{device_id}/revoke", status_code=204)
def revoke_device(device_id: UUID, admin: AdminUser):
    change_device_state(device_id, admin, True)


@router.post("/devices/{device_id}/restore", status_code=204)
def restore_device(device_id: UUID, admin: AdminUser):
    change_device_state(device_id, admin, False)


@router.get("/peers")
def list_peers(_admin: AdminUser, limit: Limit = 100, offset: Offset = 0):
    with connect() as db:
        return db.execute(
            """SELECT p.id, p.device_id, p.server_id, p.public_key, host(p.allowed_ip) AS allowed_ip,
                      host(p.allowed_ipv6) AS allowed_ipv6, p.status, p.last_handshake_at, p.created_at,
                      p.revoked_at, p.lease_expires_at, p.blocked_at, d.device_name, s.name AS server_name
               FROM server_peers p JOIN devices d ON d.id = p.device_id JOIN vpn_servers s ON s.id = p.server_id
               ORDER BY p.created_at DESC, p.id LIMIT %s OFFSET %s""",
            (limit, offset),
        ).fetchall()


@router.post("/peers/{peer_id}/revoke", status_code=204)
def revoke_peer(peer_id: UUID, admin: AdminUser):
    with connect() as db:
        row = db.execute(
            """SELECT d.user_id FROM server_peers p JOIN devices d ON d.id = p.device_id
               WHERE p.id = %s""", (peer_id,),
        ).fetchone()
        if not row:
            raise HTTPException(404, "peer_not_found")
        user_row(db, row["user_id"], lock=True)
        db.execute("UPDATE server_peers SET blocked_at = COALESCE(blocked_at, now()) WHERE id = %s", (peer_id,))
        affected = revoke(db, "p.id = %s", (peer_id,))
        audit(db, admin, "peer.revoke", "peer", peer_id)
    sync_affected(affected)


@router.get("/audit-logs")
def audit_logs(_admin: AdminUser, limit: Limit = 100, offset: Offset = 0):
    with connect() as db:
        return db.execute(
            """SELECT l.*, u.login AS admin_login FROM admin_audit_logs l JOIN users u ON u.id = l.admin_user_id
               ORDER BY l.id DESC LIMIT %s OFFSET %s""", (limit, offset),
        ).fetchall()


@router.get("/connection-events")
def connection_events(_admin: AdminUser, limit: Limit = 100, offset: Offset = 0):
    with connect() as db:
        return db.execute(
            """SELECT e.*, u.login, s.name AS server_name FROM connection_events e JOIN users u ON u.id = e.user_id
               LEFT JOIN vpn_servers s ON e.server_id = s.id ORDER BY e.id DESC LIMIT %s OFFSET %s""",
            (limit, offset),
        ).fetchall()
