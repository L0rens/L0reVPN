import base64
import os
import unittest
from uuid import uuid4

from fastapi.testclient import TestClient

from app.awg_profile import parameters
from app.cli import seed
from app.db import connect
from app.main import app


class VPN(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        seed()
        cls.client = TestClient(app)
        cls.ip = {"X-VPN-Client-IP": str(uuid4())}
        cls.vip = cls.login("vip")
        cls.expired = cls.login("expired")

    @classmethod
    def login(cls, name):
        response = cls.client.post(
            "/auth/login", headers=cls.ip,
            json={"login": f"{name}@vpn.test", "password": "dev-only-vpn-password"},
        )
        return {"Authorization": f"Bearer {response.json()['access_token']}"}

    def call(self, method, route, body=None, headers=None, status=200):
        response = self.client.request(method, route, json=body, headers=headers or self.vip)
        self.assertEqual(response.status_code, status, response.text)
        return response.json() if response.content else None

    def new_device(self):
        return self.call("POST", "/devices/register", {
            "device_name": "Test Linux", "platform": "linux",
            "public_key": base64.b64encode(os.urandom(32)).decode(),
        })

    def provision(self, device_id, server_id, status=200):
        return self.call("POST", f"/devices/{device_id}/provision", {"server_id": server_id}, status=status)

    def redeem(self, entry, status=200):
        return self.call("GET", "/config/client-session", headers={
            **self.vip, "X-Client-Session": entry["client_session_token"],
        }, status=status)

    def test_expired_cannot_list_or_register(self):
        self.call("GET", "/servers", headers=self.expired, status=403)
        self.call("POST", "/devices/register", {
            "device_name": "Test Linux", "platform": "linux",
            "public_key": base64.b64encode(os.urandom(32)).decode(),
        }, headers=self.expired, status=403)

    def test_amneziawg_catalog_and_lease_require_client_capability(self):
        server = self.call("GET", "/servers")[0]
        device = self.new_device()["id"]
        with connect() as db:
            db.execute("UPDATE vpn_servers SET protocol = 'amneziawg' WHERE id = %s", (server["id"],))
        try:
            self.assertNotIn(server["id"], {row["id"] for row in self.call("GET", "/servers")})
            supported = {**self.vip, "X-VPN-Amneziawg": "1"}
            catalog = {row["id"]: row for row in self.call("GET", "/servers", headers=supported)}
            self.assertEqual(catalog[server["id"]]["protocol"], "amneziawg")
            failure = self.provision(device, server["id"], status=409)
            self.assertEqual(failure["detail"], "client_update_required")
            entry = self.call("POST", f"/devices/{device}/provision", {"server_id": server["id"]}, headers=supported)
            self.assertEqual(self.redeem(entry)["amnezia"], parameters(server["public_key"]))
        finally:
            self.call("DELETE", f"/me/devices/{device}", status=204)
            with connect() as db:
                db.execute("UPDATE vpn_servers SET protocol = 'wireguard' WHERE id = %s", (server["id"],))

    def test_catalog_counts_established_accounts_once_per_server(self):
        server = next(row for row in self.call("GET", "/servers") if row["country"] == "LT")
        route = f"/servers/{server['id']}"
        devices = [self.new_device()["id"] for _ in range(3)]
        try:
            for device in devices:
                self.provision(device, server["id"])
            self.assertEqual(self.call("GET", route)["connected_users"], 0)
            with connect() as db:
                db.execute(
                    """UPDATE server_peers SET last_handshake_at = now()
                       WHERE server_id = %s AND device_id = ANY(%s::uuid[])""",
                    (server["id"], devices[:2]),
                )
                db.execute(
                    "UPDATE server_peers SET last_handshake_at = now() - interval '4 minutes' WHERE device_id = %s",
                    (devices[2],),
                )
            listed = next(row for row in self.call("GET", "/servers") if row["id"] == server["id"])
            self.assertEqual(listed["connected_users"], 1)
            self.assertEqual(self.call("GET", route)["connected_users"], 1)
            with connect() as db:
                db.execute(
                    "UPDATE server_peers SET lease_expires_at = now() WHERE device_id = ANY(%s::uuid[])",
                    (devices[:2],),
                )
            self.provision(devices[0], server["id"])
            self.assertEqual(self.call("GET", route)["connected_users"], 0)
        finally:
            for device in devices:
                self.call("DELETE", f"/me/devices/{device}", status=204)

    def test_server_user_limit_set_by_the_administrators(self):
        server = next(row for row in self.call("GET", "/servers") if row["country"] == "LT")
        with connect() as db:
            password_hash = db.execute("SELECT password_hash FROM users WHERE login = 'vip@vpn.test'").fetchone()["password_hash"]
            second = db.execute(
                """INSERT INTO users (login, password_hash, role, status) VALUES ('limit@vpn.test', %s, 'vip_user', 'active')
                   ON CONFLICT (login) DO UPDATE SET status = 'active' RETURNING id""",
                (password_hash,),
            ).fetchone()["id"]
            db.execute(
                """INSERT INTO subscriptions (user_id, status, starts_at, expires_at)
                   SELECT %s, 'active', now() - interval '1 day', now() + interval '30 days'
                   WHERE NOT EXISTS (SELECT 1 FROM subscriptions WHERE user_id = %s)""",
                (second, second),
            )
        other = self.login("limit")
        mine = self.new_device()["id"]
        theirs = self.client.post("/devices/register", headers=other, json={
            "device_name": "Second", "platform": "android",
            "public_key": base64.b64encode(os.urandom(32)).decode(),
        }).json()["id"]
        try:
            with connect() as db:
                db.execute("UPDATE vpn_servers SET max_users = 1 WHERE id = %s", (server["id"],))
            self.provision(mine, server["id"])
            listed = next(row for row in self.call("GET", "/servers", headers=other) if row["id"] == server["id"])
            self.assertTrue(listed["is_full"])
            self.assertEqual(listed["max_users"], 1)
            refused = self.call("POST", f"/devices/{theirs}/provision", {"server_id": server["id"]}, headers=other, status=409)
            self.assertEqual(refused["detail"], "server_full")
            # The person already on the server keeps reconnecting.
            self.provision(mine, server["id"])
            with connect() as db:
                db.execute("UPDATE vpn_servers SET max_users = NULL WHERE id = %s", (server["id"],))
            self.call("POST", f"/devices/{theirs}/provision", {"server_id": server["id"]}, headers=other)
        finally:
            with connect() as db:
                db.execute("UPDATE vpn_servers SET max_users = NULL WHERE id = %s", (server["id"],))
            self.call("DELETE", f"/me/devices/{mine}", status=204)
            self.client.delete(f"/me/devices/{theirs}", headers=other)

    def test_switch_address_change_and_revoke(self):
        servers = self.call("GET", "/servers")
        first = next(server for server in servers if server["country"] == "LT")
        second = next(server for server in servers if server["country"] == "NL")
        device = self.new_device()
        other = self.new_device()
        entry = self.provision(device["id"], first["id"])
        config = self.redeem(entry)
        self.assertEqual(config["server_public_key"], first["public_key"])
        self.assertNotIn("private_key", config)
        self.redeem(entry, status=404)
        other_config = self.redeem(self.provision(other["id"], first["id"]))
        self.assertNotEqual(config["addresses"], other_config["addresses"])
        connection = {"device_id": device["id"], "server_id": first["id"]}
        updated = "lt-new.vpn.test"
        try:
            with connect() as db:
                db.execute(
                    "UPDATE vpn_servers SET hostname = %s, current_ip = %s WHERE id = %s",
                    (updated, "192.0.2.99", first["id"]),
                )
            health = self.call("POST", f"/servers/{first['id']}/ping")
            self.assertEqual(health["current_ip"], "192.0.2.99")
            self.assertIsNone(health["ping_ms"])
            self.assertIsNone(health["load_percent"])
            listed = next(row for row in self.call("GET", "/servers") if row["id"] == first["id"])
            self.assertIsNone(listed["ping_ms"])
            self.assertIsNone(listed["load_percent"])
            current = self.call("POST", "/connections/heartbeat", connection)
            self.assertTrue(current["endpoint"].startswith(updated + ":"))
        finally:
            with connect() as db:
                db.execute(
                    "UPDATE vpn_servers SET hostname = %s, current_ip = %s WHERE id = %s",
                    (first["hostname"], first["current_ip"], first["id"]),
                )
        second_config = self.redeem(self.provision(device["id"], second["id"]))
        self.assertEqual(second_config["server_id"], second["id"])
        self.call("POST", "/connections/validate", connection, status=409)
        self.call("POST", f"/devices/{device['id']}/revoke", status=204)
        self.provision(device["id"], second["id"], status=403)
        self.call("DELETE", f"/me/devices/{other['id']}", status=204)

    def test_unavailable_server(self):
        server = self.call("GET", "/servers")[0]
        device = self.new_device()
        with connect() as db:
            db.execute("UPDATE vpn_servers SET status = 'maintenance' WHERE id = %s", (server["id"],))
        try:
            self.provision(device["id"], server["id"], status=503)
        finally:
            with connect() as db:
                db.execute("UPDATE vpn_servers SET status = %s WHERE id = %s", (server["status"], server["id"]))

    def test_problem_reports_are_validated_and_limited_to_owners(self):
        report = {"platform": "windows", "app_version": "1.1.16", "comment": "Не грузит Discord",
                  "details": "stage=Error\nmessage=broker_no_traffic"}
        created = self.client.post("/reports", json=report, headers=self.expired)
        self.assertEqual(created.status_code, 201, created.text)
        self.call("POST", "/reports", {**report, "platform": "ios"}, headers=self.expired, status=422)
        self.call("POST", "/reports", {**report, "details": ""}, headers=self.expired, status=422)
        self.call("POST", "/reports", {**report, "comment": "x" * 1001}, headers=self.expired, status=422)
        self.call("POST", "/reports", {**report, "details": "a\x00b"}, headers=self.expired, status=422)
        self.call("GET", "/admin/reports", headers=self.expired, status=403)
        self.client.post("/admin/reports/" + created.json()["id"] + "/delivered", headers=self.expired)
        with connect() as db:
            db.execute("UPDATE client_reports SET delivered_at = now() WHERE delivered_at IS NULL")

