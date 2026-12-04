import unittest
from unittest.mock import patch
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

    def login(self, email):
        return self.client.post(
            "/auth/login", json={"email": email, "password": self.password}, headers=self.ip,
        )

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
        token = self.login("admin@vpn.test").json()["access_token"]
        self.assertEqual(admin_user(self.client.get("/me", headers=self.auth(token)).json())["role"], "admin")

    def test_register_rotate_and_logout(self):
        email = f"case-{uuid4().hex}@vpn.test"
        request = {"email": email, "password": self.password}
        self.assertEqual(self.client.post("/auth/register", json=request, headers=self.ip).status_code, 201)
        first = self.login(email).json()
        self.assertEqual(first["subscription"]["status"], "pending")
        refresh = {"refresh_token": first["refresh_token"]}
        second = self.client.post("/auth/refresh", json=refresh, headers=self.ip).json()
        self.assertEqual(self.client.post("/auth/refresh", json=refresh, headers=self.ip).status_code, 401)
        auth = self.auth(second["access_token"])
        self.assertEqual(self.client.post("/auth/logout", headers=auth).status_code, 204)
        self.assertEqual(self.client.get("/me", headers=auth).status_code, 401)
        self.assertEqual(self.client.post("/auth/refresh", json={"refresh_token": second["refresh_token"]}, headers=self.ip).status_code, 401)

    def test_reset_is_one_time_and_revokes_sessions(self):
        email = f"reset-{uuid4().hex}@vpn.test"
        self.client.post("/auth/register", json={"email": email, "password": self.password}, headers=self.ip)
        auth = self.auth(self.login(email).json()["access_token"])
        with patch.dict("os.environ", {"SMTP_HOST": "smtp.vpn.test"}), patch("app.auth.send_reset") as send:
            response = self.client.post("/auth/forgot-password", json={"email": email}, headers=self.ip)
        self.assertEqual(response.status_code, 202)
        destination, token = send.call_args.args
        self.assertEqual(destination, email)
        reset = {"password": "dev-only-new-password", "reset_token": token}
        self.assertEqual(self.client.post("/auth/reset-password", json=reset, headers=self.ip).status_code, 204)
        self.assertEqual(self.client.post("/auth/reset-password", json=reset, headers=self.ip).status_code, 400)
        self.assertEqual(self.client.get("/me", headers=auth).status_code, 401)

    def test_validation_does_not_echo_password(self):
        value = "too-short"
        response = self.client.post("/auth/register", json={"email": "invalid", "password": value})
        self.assertEqual(response.status_code, 422)
        self.assertNotIn(value, response.text)

    def test_registration_rate_limit(self):
        source = {"X-VPN-Client-IP": str(uuid4())}
        payload = {"email": f"rate-{uuid4().hex}@vpn.test", "password": self.password}
        self.assertEqual(self.client.post("/auth/register", json=payload, headers=source).status_code, 201)
        for _ in range(5):
            self.assertEqual(self.client.post("/auth/register", json=payload, headers=source).status_code, 409)
        self.assertEqual(self.client.post("/auth/register", json=payload, headers=source).status_code, 429)
