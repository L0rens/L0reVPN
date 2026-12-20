import base64
import os
import unittest
from datetime import datetime, timedelta, timezone
from uuid import uuid4

from fastapi.testclient import TestClient

from app.cli import seed
from app.main import app


class Administration(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        seed()
        cls.client = TestClient(app)
        cls.source = {"X-VPN-Client-IP": str(uuid4())}
        cls.admin = cls.login("admin@vpn.test", "dev-only-vpn-password")

    @classmethod
    def login(cls, login, password):
        response = cls.client.post(
            "/auth/login", json={"login": login, "password": password}, headers=cls.source,
        )
        return {"Authorization": f"Bearer {response.json()['access_token']}"}

    def call(self, method, path, body=None, headers=None, status=200):
        response = self.client.request(method, path, json=body, headers=headers or self.admin)
        self.assertEqual(response.status_code, status, response.text)
        return response.json() if response.content else None

    def test_role_vip_peer_revocation_and_block(self):
        login = f"operator-test-{uuid4().hex}"
        password = "dev-only-new-user-password"
        user = self.call("POST", "/admin/users", {"login": login, "password": password}, status=201)
        user_id = user["id"]
        auth = self.login(login, password)
        self.call("GET", "/admin/users", headers=auth, status=403)
        self.call("GET", "/servers", headers=auth, status=403)
        date = datetime.now(timezone.utc)
        self.call("POST", f"/admin/users/{user_id}/vip", {
            "starts_at": (date - timedelta(minutes=1)).isoformat(),
            "expires_at": (date + timedelta(days=1)).isoformat(),
        })
        server = self.call("GET", "/servers", headers=auth)[0]
        device = self.call("POST", "/devices/register", {
            "device_name": "Test device", "platform": "linux",
            "public_key": base64.b64encode(os.urandom(32)).decode(),
        }, headers=auth)
        base = f"/devices/{device['id']}"
        provision = {"server_id": server["id"]}
        self.call("POST", base + "/provision", provision, headers=auth)
        peers = self.call("GET", "/admin/peers")
        peer = next(row for row in peers if row["device_id"] == device["id"])
        self.call("POST", f"/admin/peers/{peer['id']}/revoke", status=204)
        self.call("POST", base + "/provision", provision, headers=auth, status=403)
        self.call("POST", f"/admin/users/{user_id}/block", status=204)
        self.call("GET", "/me", headers=auth, status=401)
        logs = self.call("GET", "/admin/audit-logs")
        self.assertTrue(any(row["target_id"] == user_id and row["action"] == "user.block" for row in logs))
        self.assertNotIn(password, str(logs))

    def test_catalog_metadata_and_controls(self):
        marker = base64.b64encode(os.urandom(32)).decode()
        server = self.call("POST", "/admin/servers", {
            "hostname": "node.vpn.test", "name": "Development test", "country": "LT",
            "city": "Vilnius", "public_key": marker,
        }, status=201)
        path = f"/admin/servers/{server['id']}"
        try:
            changed = self.call("PATCH", path, {"hostname": "updated.vpn.test", "current_ip": "192.0.2.90"})
            self.assertEqual(changed["hostname"], "updated.vpn.test")
            self.assertEqual(changed["current_ip"], "192.0.2.90")
            self.call("PATCH", path, {"hostname": "127.0.0.1"}, status=422)
            self.call("POST", path + "/enable", status=204)
            self.assertEqual(self.call("GET", path)["status"], "online")
            self.call("POST", path + "/disable", status=204)
            self.assertEqual(self.call("GET", path)["status"], "disabled")
        finally:
            self.call("DELETE", path, status=204)
        self.call("GET", path, status=404)

    def test_server_user_limit(self):
        server = self.call("GET", "/admin/servers")[0]
        try:
            limited = self.call("POST", f"/admin/servers/{server['id']}/limit", {"max_users": 5})
            self.assertEqual(limited["max_users"], 5)
            self.assertIsInstance(limited["active_users"], int)
            self.call("POST", f"/admin/servers/{server['id']}/limit", {"max_users": 0}, status=422)
            self.call("POST", f"/admin/servers/{server['id']}/limit", {"max_users": 10001}, status=422)
            self.assertIsNone(self.call("POST", f"/admin/servers/{server['id']}/limit", {"max_users": None})["max_users"])
        finally:
            self.call("POST", f"/admin/servers/{server['id']}/limit", {})
