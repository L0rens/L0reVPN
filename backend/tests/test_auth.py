import unittest
from uuid import uuid4

from fastapi.testclient import TestClient

from app.cli import seed
from app.db import connect
from app.main import app
from app.security import admin_user, require_vip
from fastapi import HTTPException


class Authentication(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        seed()
        cls.client = TestClient(app, raise_server_exceptions=True)
        cls.password = "dev-only-vpn-password"
        cls.ip = {"X-VPN-Client-IP": str(uuid4())}
        admin = cls.client.post(
            "/auth/login", json={"login": "admin@vpn.test", "password": cls.password}, headers=cls.ip,
        ).json()
        cls.admin = cls.auth(admin["access_token"])

    def login(self, login, password=None, *, source=None, legacy=False):
        field = "email" if legacy else "login"
        return self.client.post(
            "/auth/login", json={field: login, "password": password or self.password}, headers=source or self.ip,
        )

    def admin_headers(self):
        return self.admin

    @staticmethod
    def auth(token):
        return {"Authorization": f"Bearer {token}"}

    def test_vip_and_expired(self):
        for name, status in (("vip", "active"), ("expired", "expired")):
            data = self.login(f"{name}@vpn.test").json()
            self.assertEqual(data["subscription"]["status"], status)
            user = self.client.get("/me", headers=self.auth(data["access_token"])).json()
            with connect() as db:
                if status == "active":
                    self.assertEqual(require_vip(db, user["id"])["status"], "active")
                else:
                    with self.assertRaises(HTTPException):
                        require_vip(db, user["id"])
            with self.assertRaises(HTTPException):
                admin_user(user)

    def test_admin_and_blocked(self):
        self.assertEqual(self.login("blocked@vpn.test").status_code, 401)
        self.assertEqual(admin_user(self.client.get("/me", headers=self.admin).json())["role"], "admin")

    def test_admin_creates_login_then_user_rotates_and_logs_out(self):
        identifier = f"Member-{uuid4().hex}"
        body = {"login": identifier, "password": self.password}
        self.assertEqual(self.client.post("/auth/register", json=body).status_code, 404)
        self.assertEqual(self.client.post("/admin/users", json=body).status_code, 401)
        admin = self.admin_headers()
        created = self.client.post("/admin/users", json=body, headers=admin)
        self.assertEqual(created.status_code, 201)
        self.assertEqual(created.json()["login"], identifier.lower())
        self.assertNotIn("password_hash", created.json())
        self.assertEqual(self.client.post("/admin/users", json=body, headers=admin).status_code, 409)
        first = self.login(identifier).json()
        member = self.auth(first["access_token"])
        self.assertEqual(self.client.post("/admin/users", json=body, headers=member).status_code, 403)
        self.assertEqual(first["subscription"]["status"], "pending")
        refresh = {"refresh_token": first["refresh_token"]}
        second = self.client.post("/auth/refresh", json=refresh, headers=self.ip).json()
        self.assertEqual(self.client.post("/auth/refresh", json=refresh, headers=self.ip).status_code, 401)
        auth = self.auth(second["access_token"])
        self.assertEqual(self.client.post("/auth/logout", headers=auth).status_code, 204)
        self.assertEqual(self.client.get("/me", headers=auth).status_code, 401)
        self.assertEqual(self.client.post("/auth/refresh", json={"refresh_token": second["refresh_token"]}, headers=self.ip).status_code, 401)

    def test_admin_changes_password_and_revokes_sessions(self):
        identifier = f"change-{uuid4().hex}"
        admin = self.admin_headers()
        created = self.client.post(
            "/admin/users", json={"login": identifier, "password": self.password}, headers=admin,
        ).json()
        session = self.login(identifier).json()
        auth = self.auth(session["access_token"])
        password = "dev-only-new-password"
        path = f"/admin/users/{created['id']}"
        self.assertEqual(self.client.patch(path, json={"password": password}, headers=auth).status_code, 403)
        self.assertEqual(self.client.patch(path, json={"password": password}, headers=admin).status_code, 200)
        self.assertEqual(self.client.get("/me", headers=auth).status_code, 401)
        self.assertEqual(self.client.post("/auth/refresh", json={"refresh_token": session["refresh_token"]}, headers=self.ip).status_code, 401)
        self.assertEqual(self.login(identifier).status_code, 401)
        self.assertEqual(self.login(identifier, password).status_code, 200)

    def test_legacy_client_login(self):
        response = self.login("vip@vpn.test", legacy=True)
        self.assertEqual(response.status_code, 200)
        profile = self.client.get("/me", headers=self.auth(response.json()["access_token"])).json()
        self.assertEqual(profile["login"], "vip@vpn.test")
        self.assertEqual(profile["email"], profile["login"])

    def test_validation_does_not_echo_password(self):
        value = "too-short"
        response = self.client.post(
            "/admin/users", json={"login": "invalid", "password": value}, headers=self.admin_headers(),
        )
        self.assertEqual(response.status_code, 422)
        self.assertNotIn(value, response.text)

    def test_login_rate_limit(self):
        source = {"X-VPN-Client-IP": str(uuid4())}
        identifier = f"rate-{uuid4().hex}"
        for _ in range(8):
            self.assertEqual(self.login(identifier, source=source).status_code, 401)
        self.assertEqual(self.login(identifier, source=source).status_code, 429)
