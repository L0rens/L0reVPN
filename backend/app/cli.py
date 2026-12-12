import argparse
import base64
import hashlib
import getpass

from .admin import CreateAccount
from .db import connect
from .security import APP_ENV, password_hasher


def create_admin(login):
    data = CreateAccount(login=login, password=getpass.getpass("Administrator password: "))
    with connect() as db:
        db.execute(
            "INSERT INTO users (login, password_hash, role) VALUES (%s, %s, 'admin')",
            (data.login.casefold(), password_hasher.hash(data.password)),
        )


def seed():
    if APP_ENV != "development":
        raise SystemExit("Development seed disabled")
    password_hash = password_hasher.hash("dev-only-vpn-password")
    with connect() as db:
        for name, role, status in (
            ("admin", "admin", "active"), ("vip", "vip_user", "active"),
            ("expired", "vip_user", "active"), ("blocked", "vip_user", "blocked"),
        ):
            row = db.execute(
                """INSERT INTO users (login, password_hash, role, status)
                   VALUES (%s, %s, %s, %s) ON CONFLICT (login) DO NOTHING RETURNING id""",
                (f"{name}@vpn.test", password_hash, role, status),
            ).fetchone()
            if row and name in ("vip", "expired"):
                db.execute(
                    """INSERT INTO subscriptions (user_id, status, starts_at, expires_at)
                       VALUES (%s, 'active', now() - interval '2 days', now() + %s::interval)""",
                    (row["id"], "30 days" if name == "vip" else "-1 day"),
                )

        for name, city, hostname, ip in (
            ("Lithuania mock", "Vilnius", "lt.vpn.test", "192.0.2.10"),
            ("Netherlands mock", "Amsterdam", "nl.vpn.test", "192.0.2.20"),
        ):
            marker = base64.b64encode(hashlib.sha256(name.encode()).digest()).decode()
            db.execute(
                """INSERT INTO vpn_servers
                       (name, country, city, hostname, current_ip, wireguard_port, public_key, status, last_health_check_at)
                   SELECT %s, %s, %s, %s, %s, 51820, %s, 'online', now()
                   WHERE NOT EXISTS (SELECT 1 FROM vpn_servers WHERE public_key = %s)""",
                (name, "LT" if city == "Vilnius" else "NL", city, hostname, ip, marker, marker),
            )
        marker = base64.b64encode(hashlib.sha256(b"development-only device placeholder").digest()).decode()
        device = db.execute(
            """INSERT INTO devices (user_id, device_name, platform, public_key)
               SELECT id, 'Test laptop', 'linux', %s FROM users WHERE login = 'vip@vpn.test'
               ON CONFLICT (public_key) DO NOTHING RETURNING id, user_id""",
            (marker,),
        ).fetchone()
        if device:
            db.execute(
                """INSERT INTO connection_events (user_id, device_id, server_id, event_type)
                   SELECT %s, %s, id, 'connect_started' FROM vpn_servers WHERE hostname = 'lt.vpn.test'
                   ORDER BY id LIMIT 1""",
                (device["user_id"], device["id"]),
            )


def main():
    parser = argparse.ArgumentParser()
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("seed")
    admin = commands.add_parser("create-admin")
    admin.add_argument("login")
    args = parser.parse_args()
    if args.command == "seed":
        seed()
    else:
        create_admin(args.login)


if __name__ == "__main__":
    main()
