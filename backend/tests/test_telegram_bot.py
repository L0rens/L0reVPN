import base64
import os
import tempfile
import time
import unittest
from datetime import datetime, timedelta
from pathlib import Path
from unittest.mock import patch
from uuid import uuid4
from zoneinfo import ZoneInfo

import httpx
from fastapi.testclient import TestClient

from app.cli import seed
from app.main import app
from app.telegram_bot import HELP, MEMBER_START, AdminApi, AdminError, BotCommands, TelegramApi, run


def message(text, user_id=31, chat_type="private", chat_id=None, update_id=12):
    return {
        "update_id": update_id,
        "message": {
            "from": {"id": user_id, "is_bot": False},
            "chat": {"type": chat_type, "id": user_id if chat_id is None else chat_id},
            "text": text,
        },
    }


class TelegramBot(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        seed()
        cls.api = TestClient(app)

    def setUp(self):
        def forward(request):
            result = self.api.request(
                request.method, str(request.url), headers=request.headers, content=request.content,
            )
            return httpx.Response(result.status_code, content=result.content)

        client = httpx.Client(base_url="http://testserver", transport=httpx.MockTransport(forward))
        self.addCleanup(client.close)
        self.admin = AdminApi(client, "admin@vpn.test", "dev-only-vpn-password")
        self.commands = BotCommands(self.admin, {31}, ZoneInfo("Europe/Moscow"))

    def test_only_allowlisted_private_chat_calls_admin(self):
        for update in (
            message("/create test-member", user_id=32),
            message("/create test-member", chat_type="group"),
            message("/create test-member", chat_id=45),
        ):
            self.assertIsNone(self.commands.handle(update))
        self.assertIsNone(self.admin.access_token)
        self.assertEqual(self.commands.handle(message("/whoami", user_id=32)), (32, "Твой Telegram ID: 32"))
        self.assertEqual(self.commands.handle(message("/start", user_id=32)), (32, MEMBER_START))
        self.assertEqual(self.commands.handle(message("/start")), (31, HELP))

    def test_create_grant_revoke_and_reset(self):
        login = f"telegram-{uuid4().hex}"
        reply = self.commands.handle(message(f"/create {login}"))[1]
        credentials = dict(line.split(": ", 1) for line in reply.splitlines())
        password = credentials["Пароль"]
        self.assertEqual(credentials["Логин"], login)
        self.assertGreaterEqual(len(password), 18)
        self.assertIn("уже занят", self.commands.handle(message(f"/create {login}"))[1])

        def sign_in(value):
            return self.api.post("/auth/login", json={"login": login, "password": value})

        self.assertEqual(sign_in(password).json()["subscription"]["status"], "pending")
        tomorrow = datetime.now(self.commands.tz).date() + timedelta(days=1)
        self.assertIn("включительно", self.commands.handle(message(f"/vip {login} {tomorrow}"))[1])
        self.assertEqual(sign_in(password).json()["subscription"]["status"], "active")
        self.assertIn(login, self.commands.handle(message(f"/users {login}"))[1])
        self.commands.handle(message(f"/unvip {login}"))
        self.assertEqual(sign_in(password).json()["subscription"]["status"], "cancelled")
        reset = self.commands.handle(message(f"/password {login}"))[1]
        replacement = reset.split("Пароль: ", 1)[1]
        self.assertEqual(sign_in(password).status_code, 401)
        self.assertEqual(sign_in(replacement).status_code, 200)

    def test_check_and_delete_server_requires_fresh_confirmation_from_same_admin(self):
        name = f"Telegram test {uuid4().hex}"
        server = self.admin.call("POST", "/servers", data={
            "name": name, "country": "LT", "city": "Vilnius", "hostname": "telegram-node.vpn.test",
            "current_ip": "192.0.2.232", "public_key": base64.b64encode(os.urandom(32)).decode(),
        })
        path = f"/servers/{server['id']}"
        try:
            result = self.commands.handle(message(f"/checkserver {name}"))[1]
            self.assertIn("в сети", result)
            self.commands.allowed_ids.add(33)
            confirmation = self.commands.handle(message("/delserver 192.0.2.232"))[1].split("/confirmdelete ", 1)[1].split()[0]
            self.assertIn("Проверь код", self.commands.handle(message("/confirmdelete wrong"))[1])
            self.assertIn("Запроса", self.commands.handle(message(f"/confirmdelete {confirmation}", user_id=33))[1])
            self.assertEqual(self.admin.call("GET", path)["name"], name)
            with patch("app.telegram_bot.time.monotonic", return_value=time.monotonic() + 121):
                self.assertIn("истёк", self.commands.handle(message(f"/confirmdelete {confirmation}"))[1])
            confirmation = self.commands.handle(message(f"/delserver {server['id']}"))[1].split("/confirmdelete ", 1)[1].split()[0]
            self.assertIn("удалён из каталога", self.commands.handle(message(f"/confirmdelete {confirmation}"))[1])
            with self.assertRaises(AdminError) as error:
                self.admin.call("GET", path)
            self.assertEqual(error.exception.status, 404)
        finally:
            try:
                self.admin.call("DELETE", path)
            except AdminError as error:
                if error.status != 404:
                    raise

    def test_cursor_survives_restart_without_replaying_update(self):
        class FakeTelegram:
            def __init__(self, update_id=12):
                self.offsets = []
                self.replies = []
                self.update = message("/whoami", update_id=update_id)

            def updates(self, offset):
                self.offsets.append(offset)
                if len(self.offsets) == 1:
                    return [self.update, self.update]
                raise StopIteration

            def send(self, *reply):
                self.replies.append(reply)

        with tempfile.TemporaryDirectory() as directory:
            cursor = Path(directory) / "offset"
            first = FakeTelegram()
            with self.assertRaises(StopIteration):
                run(first, self.commands, cursor)
            self.assertEqual(first.offsets, [0, 13])
            self.assertEqual(len(first.replies), 1)
            second = FakeTelegram()
            with self.assertRaises(StopIteration):
                run(second, self.commands, cursor)
            self.assertEqual(second.offsets, [13, 13])
            self.assertEqual(second.replies, [])
            last_week = time.time() - timedelta(days=7).total_seconds()
            os.utime(cursor, (last_week, last_week))
            after_idle = FakeTelegram(update_id=2)
            with self.assertRaises(StopIteration):
                run(after_idle, self.commands, cursor)
            self.assertEqual(after_idle.offsets, [0, 3])
            self.assertEqual(len(after_idle.replies), 1)

    def test_polling_uses_message_updates(self):
        def respond(request):
            self.assertEqual(request.url.path, "/bot1:sample/getUpdates")
            self.assertIn(b'"offset":27', request.content)
            self.assertIn(b'"allowed_updates":["message"]', request.content)
            return httpx.Response(200, json={"ok": True, "result": []})

        with httpx.Client(base_url="https://api.telegram.org/bot1:sample/", transport=httpx.MockTransport(respond)) as client:
            self.assertEqual(TelegramApi(client).updates(27), [])

    def test_problem_reports_reach_admin_once(self):
        class Outbox:
            def __init__(self):
                self.messages = []
                self.documents = []

            def send(self, chat_id, text):
                self.messages.append((chat_id, text))

            def send_document(self, chat_id, name, content):
                self.documents.append((chat_id, name, content))

        user = self.api.post("/auth/login", headers={"X-VPN-Client-IP": str(uuid4())},
                             json={"login": "vip@vpn.test", "password": "dev-only-vpn-password"}).json()
        headers = {"Authorization": f"Bearer {user['access_token']}"}
        for report in self.admin.call("GET", "/reports", params={"pending": "true", "limit": 50}):
            self.admin.call("POST", f"/reports/{report['id']}/delivered")
        short = self.api.post("/reports", headers=headers, json={
            "platform": "android", "app_version": "0.1.9", "comment": "Не подключается",
            "details": "stage=Error",
        })
        self.assertEqual(short.status_code, 201, short.text)
        long = self.api.post("/reports", headers=headers, json={
            "platform": "linux", "details": "строка журнала\n" * 600,
        })
        self.assertEqual(long.status_code, 201, long.text)
        outbox = Outbox()
        self.commands.deliver_reports(outbox)
        self.assertEqual(len(outbox.messages), 2)
        first = outbox.messages[0][1]
        self.assertEqual(outbox.messages[0][0], 31)
        self.assertIn("vip@vpn.test", first)
        self.assertIn("Android 0.1.9", first)
        self.assertIn("Не подключается", first)
        self.assertIn("stage=Error", first)
        self.assertIn("Подробности в файле", outbox.messages[1][1])
        self.assertEqual(len(outbox.documents), 1)
        self.assertIn("строка журнала".encode(), outbox.documents[0][2])
        again = Outbox()
        self.commands.deliver_reports(again)
        self.assertEqual(again.messages, [])

    def test_undelivered_report_is_retried(self):
        class Offline:
            def send(self, chat_id, text):
                raise httpx.ConnectError("offline")

        user = self.api.post("/auth/login", headers={"X-VPN-Client-IP": str(uuid4())},
                             json={"login": "expired@vpn.test", "password": "dev-only-vpn-password"}).json()
        created = self.api.post("/reports", headers={"Authorization": f"Bearer {user['access_token']}"},
                                json={"platform": "windows", "details": "retry me"})
        self.assertEqual(created.status_code, 201, created.text)
        self.commands.deliver_reports(Offline())
        pending = self.admin.call("GET", "/reports", params={"pending": "true", "limit": 50})
        self.assertIn(created.json()["id"], [report["id"] for report in pending])
        for report in pending:
            self.admin.call("POST", f"/reports/{report['id']}/delivered")

