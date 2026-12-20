import unittest
from zoneinfo import ZoneInfo

from app.telegram_bot import BotCommands

SERVER = {"id": "6f1c3a9e-0000-4000-8000-000000000001", "name": "LoreVPN-HK", "hostname": "185-178-73-149.sslip.io",
          "current_ip": "185.178.73.149", "status": "online", "protocol": "amneziawg", "vpn_traffic_bps": None,
          "active_users": 3, "max_users": None}


class FakeAdmin:
    def __init__(self):
        self.calls = []

    def find_servers(self, identifier):
        return [SERVER] if identifier.casefold() in ("lorevpn-hk", "185.178.73.149") else []

    def call(self, method, path, data=None, params=None):
        self.calls.append((method, path, data))
        return {**SERVER, "max_users": (data or {}).get("max_users")}


class BotLimits(unittest.TestCase):
    def setUp(self):
        self.admin = FakeAdmin()
        self.commands = BotCommands(self.admin, {31}, ZoneInfo("UTC"))

    def test_limit_sets_and_removes_the_cap(self):
        reply = self.commands.dispatch("/limit", ["LoreVPN-HK", "20"], 31)
        self.assertEqual(self.admin.calls[-1], ("POST", f"/servers/{SERVER['id']}/limit", {"max_users": 20}))
        self.assertIn("не больше 20", reply)
        self.assertIn("людей 3/20", reply)
        self.commands.dispatch("/limit", ["185.178.73.149", "off"], 31)
        self.assertEqual(self.admin.calls[-1][2], {"max_users": None})

    def test_limit_explains_bad_input(self):
        self.assertIn("/limit LoreVPN-HK 20", self.commands.dispatch("/limit", ["LoreVPN-HK"], 31))
        self.assertIn("/limit LoreVPN-HK 20", self.commands.dispatch("/limit", ["LoreVPN-HK", "много"], 31))
        self.assertIn("не найден", self.commands.dispatch("/limit", ["nope", "5"], 31))
        self.assertEqual(self.admin.calls, [])
