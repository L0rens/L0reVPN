import base64
import json
import os
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch
from zoneinfo import ZoneInfo

import httpx

from app import dns_watch, updates
from app.telegram_bot import BotCommands


class Outbox:
    def __init__(self):
        self.messages = []

    def send(self, chat_id, text):
        self.messages.append((chat_id, text))


class ApiAddressWatch(unittest.TestCase):
    def test_check_reports_addresses_that_do_not_answer(self):
        answers = {"104.143.207.93": True, "132.243.254.202": False, "2605:e440:17::20": None}
        failing, checked = dns_watch.check(
            "api.vpn.test", resolver=lambda host, port: list(answers), prober=lambda host, address, port: answers[address])
        self.assertEqual(failing, ["132.243.254.202"])
        self.assertEqual(checked, ["104.143.207.93", "132.243.254.202"])

        def broken(host, port):
            raise OSError("no such host")
        self.assertEqual(dns_watch.check("api.vpn.test", resolver=broken), (["DNS: имя не разрешается"], []))

    def test_probe_treats_an_unreachable_ipv6_family_as_unchecked(self):
        with patch("socket.create_connection", side_effect=OSError(dns_watch.errno.ENETUNREACH, "unreachable")):
            self.assertIsNone(dns_watch.probe("api.vpn.test", "2001:db8::1"))
            self.assertFalse(dns_watch.probe("api.vpn.test", "192.0.2.1"))

    def test_bot_warns_once_and_reports_recovery(self):
        commands = BotCommands(None, {31}, ZoneInfo("UTC"))
        commands.api_host = "api.vpn.test"
        outbox = Outbox()
        stale = lambda host: (["132.243.254.202"], ["132.243.254.202"])
        commands.watch_api(outbox, check=stale, now=1000)
        self.assertEqual(len(outbox.messages), 1)
        self.assertEqual(outbox.messages[0][0], 31)
        self.assertIn("132.243.254.202", outbox.messages[0][1])
        commands.watch_api(outbox, check=stale, now=1600)
        self.assertEqual(len(outbox.messages), 1)
        commands.watch_api(outbox, check=stale, now=1000 + 6 * 3600)
        self.assertEqual(len(outbox.messages), 2)
        commands.watch_api(outbox, check=lambda host: ([], ["104.143.207.93"]), now=30000)
        self.assertIn("снова отвечает", outbox.messages[-1][1])
        commands.watch_api(outbox, check=lambda host: ([], ["104.143.207.93"]), now=31000)
        self.assertEqual(len(outbox.messages), 3)

    def test_no_host_means_no_check(self):
        commands = BotCommands(None, {31}, ZoneInfo("UTC"))
        outbox = Outbox()
        commands.watch_api(outbox, check=lambda host: (["x"], []))
        self.assertEqual(outbox.messages, [])


class EndpointsMirror(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)
        environment = patch.dict(os.environ, {"UPDATE_MIRROR_DIR": str(self.root),
                                              "UPDATE_SOURCE": "https://github.test/L0rens/L0reVPN/releases"})
        environment.start()
        self.addCleanup(environment.stop)

    def manifest(self, **payload):
        return json.dumps({"payload": base64.b64encode(json.dumps(payload).encode()).decode(),
                           "signature": base64.b64encode(b"signature").decode()}).encode()

    def test_mirrors_the_signed_address_list(self):
        document = self.manifest(host="api.vpn.test", serial=5, addresses=["104.143.207.93"])

        def serve(request):
            if request.url.path.endswith("/download/api-endpoints/api-endpoints.json"):
                return httpx.Response(200, content=document)
            return httpx.Response(404)

        with httpx.Client(transport=httpx.MockTransport(serve)) as client:
            self.assertTrue(updates.sync_channel(client, "endpoints"))
            self.assertFalse(updates.sync_channel(client, "endpoints"))
        self.assertEqual((self.root / "endpoints" / "api-endpoints.json").read_bytes(), document)

    def test_rejects_a_malformed_list(self):
        with self.assertRaises((ValueError, KeyError)):
            updates.endpoints_of(self.manifest(host="api.vpn.test", serial=0, addresses=["1.2.3.4"]))
        with self.assertRaises((ValueError, KeyError)):
            updates.endpoints_of(self.manifest(host="api.vpn.test", serial=1, addresses=[]))
