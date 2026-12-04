import argparse
import getpass

from .auth import Register
from .db import connect
from .security import APP_ENV, password_hasher


def create_admin(email):
    data = Register(email=email, password=getpass.getpass("Administrator password: "))
    with connect() as db:
        db.execute(
            "INSERT INTO users (email, password_hash, role) VALUES (%s, %s, 'admin')",
            (data.email, password_hasher.hash(data.password)),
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
                """INSERT INTO users (email, password_hash, role, status)
                   VALUES (%s, %s, %s, %s) ON CONFLICT (email) DO NOTHING RETURNING id""",
                (f"{name}@vpn.test", password_hash, role, status),
            ).fetchone()
            if row and name in ("vip", "expired"):
                db.execute(
                    """INSERT INTO subscriptions (user_id, status, starts_at, expires_at)
                       VALUES (%s, 'active', now() - interval '2 days', now() + %s::interval)""",
                    (row["id"], "30 days" if name == "vip" else "-1 day"),
                )


def main():
    parser = argparse.ArgumentParser()
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("seed")
    admin = commands.add_parser("create-admin")
    admin.add_argument("email")
    args = parser.parse_args()
    if args.command == "seed":
        seed()
    else:
        create_admin(args.email)


if __name__ == "__main__":
    main()
