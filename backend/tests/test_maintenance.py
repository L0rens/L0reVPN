import base64
import os
import unittest
from datetime import datetime, timedelta, timezone
from uuid import uuid4

from fastapi.testclient import TestClient

from app.cli import seed
from app.db import connect
from app.main import app
from app.maintenance import maintenance_tick


class Maintenance(unittest.TestCase):
    def test_expired_vip_revokes_an_existing_peer(self):
        seed()
        api = TestClient(app)
        identifier = f"expiry-{uuid4().hex}"
        credentials = {"login": identifier, "password": "dev-only-test-password"}
        source = {"X-VPN-Client-IP": str(uuid4())}
        admin = api.post("/auth/login", json={
            "login": "admin@vpn.test", "password": "dev-only-vpn-password",
        }, headers=source).json()["access_token"]
        user = api.post("/admin/users", json=credentials, headers={"Authorization": f"Bearer {admin}"}).json()
        token = api.post("/auth/login", json=credentials, headers=source).json()["access_token"]
        auth = {"Authorization": f"Bearer {token}"}
        with connect() as db:
            db.execute(
                """INSERT INTO subscriptions (user_id, status, starts_at, expires_at)
                   VALUES (%s, 'active', now() - interval '1 day', now() + interval '1 hour')""",
                (user["id"],),
            )
        server = api.get("/servers", headers=auth).json()[0]
        device = api.post("/devices/register", headers=auth, json={
            "device_name": "Expiry unit test", "platform": "linux",
            "public_key": base64.b64encode(os.urandom(32)).decode(),
        }).json()
        setup = api.post(f"/devices/{device['id']}/provision", headers=auth, json={"server_id": server["id"]})
        self.assertEqual(setup.status_code, 200, setup.text)
        with connect() as db:
            db.execute(
                "UPDATE subscriptions SET expires_at = %s WHERE user_id = %s",
                (datetime.now(timezone.utc) - timedelta(minutes=10), user["id"]),
            )
        maintenance_tick()
        with connect() as db:
            peer = db.execute(
                "SELECT status, revoked_at FROM server_peers WHERE device_id = %s", (device["id"],),
            ).fetchone()
        self.assertEqual(peer["status"], "revoked")
        self.assertIsNotNone(peer["revoked_at"])
        self.assertEqual(api.get("/servers", headers=auth).status_code, 403)

    def test_legal_pages_are_public(self):
        api = TestClient(app)
        for path in ("/legal/terms", "/legal/privacy"):
            response = api.get(path)
            self.assertEqual(response.status_code, 200)
            self.assertIn("L0reVPN", response.text)
