import base64
import os
import hashlib
import socket
import tempfile
import threading
import unittest
from unittest.mock import MagicMock, Mock, patch
from pathlib import Path
from uuid import uuid4
from zoneinfo import ZoneInfo

import httpx
import paramiko

from app.node_setup import (Enrollment, EnrollmentFlow, Provisioner, SetupFailure, api_upstream, open_ssh, parse_answer,
                            remote_install)
from app.telegram_bot import BotCommands


class EnrollmentTest(unittest.TestCase):
    def setUp(self):
        self.installer = Mock(busy=threading.Lock())
        self.telegram = Mock()
        self.flow = EnrollmentFlow(self.installer, self.telegram)
        self.bot = BotCommands(Mock(), {31}, ZoneInfo('UTC'), self.flow)

    def reply(self, text, actor=31, message_id=1, chat_type='private'):
        return self.bot.handle({'message': {
            'text': text, 'message_id': message_id, 'from': {'id': actor},
            'chat': {'type': chat_type, 'id': actor},
        }})

    def test_only_admins_can_open_enrollment_and_password_is_deleted(self):
        self.assertIsNone(self.reply('/addserver', actor=32))
        self.assertIsNone(self.reply('/addserver', chat_type='group'))
        self.assertIn('AmneziaWG', self.reply('/addserver')[1])
        self.assertIn('IPv4', self.reply('AmneziaWG')[1])
        self.assertIn('Проверь формат', self.reply('127.0.0.1')[1])
        for text in ('31.56.177.110', 'root', 'SHA256:' + 'A' * 43):
            self.reply(text)
        secret = ' example password with spaces '
        self.assertIn('Как назвать', self.reply(secret, message_id=6)[1])
        self.telegram.delete.assert_called_once_with(31, 6)
        self.reply('Test node')
        result = self.reply('lt Vilnius')[1]
        self.assertIn('Устанавливаю', result)
        self.assertNotIn(secret, result)
        self.installer.start.assert_called_once_with(31, [
            'amneziawg', '31.56.177.110', 'root', 'SHA256:' + 'A' * 43, secret, 'Test node', 'LT Vilnius',
        ], self.telegram)
        self.assertFalse(self.flow.drafts)

    def test_turn_drops_credentials_if_telegram_cannot_delete_message(self):
        self.telegram.delete.side_effect = ValueError('failed')
        for text in ('/addserver', 'AmneziaWG', '31.56.177.110', 'root', 'SHA256:' + 'A' * 43):
            self.reply(text)
        self.assertIn('удали', self.reply('private password')[1].lower())
        self.assertFalse(self.flow.drafts)
        self.installer.start.assert_not_called()

    def test_only_the_owner_can_enroll_when_there_are_multiple_admins(self):
        self.bot = BotCommands(Mock(), {31, 32}, ZoneInfo('UTC'), self.flow, node_owner=31)
        self.assertIn('только владелец', self.reply('/addserver', actor=32)[1])
        self.assertFalse(self.flow.drafts)
        self.assertIn('AmneziaWG', self.reply('/addserver')[1])
        self.assertIn('IPv4', self.reply('AmneziaWG')[1])

    def test_expired_input_is_removed_and_nonpublic_addresses_are_rejected(self):
        self.flow.drafts[31] = Enrollment(0, ['amneziawg', '31.56.177.110', 'root', 'fingerprint', 'secret'])
        self.flow.expire()
        self.assertFalse(self.flow.drafts)
        for address in ('10.0.0.1', '169.254.169.254', '127.0.0.1', '239.1.1.1', '::1'):
            with self.assertRaises(ValueError):
                parse_answer(1, address)

    @patch('app.node_setup.paramiko.Transport')
    @patch('app.node_setup.socket.create_connection')
    def test_wrong_fingerprint_closes_transport_before_authentication(self, connect, transport_type):
        transport = transport_type.return_value
        transport.get_remote_server_key.return_value.asbytes.return_value = b'server-key'
        with self.assertRaises(SetupFailure):
            open_ssh('31.56.177.110', 'SHA256:' + 'A' * 43, 3)
        connect.assert_called_once_with(('31.56.177.110', 22), timeout=3)
        transport.close.assert_called_once_with()
        transport.auth_password.assert_not_called()

    def test_remote_failure_reports_the_stage_without_exposing_ssh_output(self):
        transport = MagicMock()
        channel = transport.open_session.return_value.__enter__.return_value
        channel.exit_status_ready.return_value = True
        channel.recv_ready.side_effect = lambda: not channel.recv.called
        channel.recv_stderr_ready.side_effect = lambda: not channel.recv_stderr.called
        channel.recv.return_value = b"LOREVPN_INSTALL_FAILED pool\n"
        channel.recv_stderr.return_value = b"private output"
        channel.recv_exit_status.return_value = 1

        with self.assertRaises(SetupFailure) as error:
            remote_install(transport, b"", "root", 6, "public key", "amneziawg")

        self.assertIn("Подсеть узла", str(error.exception))
        self.assertNotIn("private output", str(error.exception))

    def test_new_nodes_get_the_api_relay_when_an_upstream_is_set(self):
        transport = MagicMock()
        channel = transport.open_session.return_value.__enter__.return_value
        channel.exit_status_ready.return_value = True
        channel.recv_ready.side_effect = lambda: not channel.recv.called
        channel.recv_stderr_ready.return_value = False
        channel.recv.return_value = b"LOREVPN_INSTALL_FAILED api_relay\n"
        channel.recv_exit_status.return_value = 1
        with patch.dict(os.environ, {"VPN_API_UPSTREAM": "104.143.207.93"}):
            with self.assertRaises(SetupFailure) as error:
                remote_install(transport, b"", "root", 6, "public key", "amneziawg")
        sent = channel.sendall.call_args[0][0].decode()
        self.assertIn("API_UPSTREAM=104.143.207.93\n", sent)
        self.assertIn('bash "$work/api-relay.sh" "$API_UPSTREAM"', sent)
        self.assertIn("пересылку API", str(error.exception))
        with patch.dict(os.environ, {"VPN_API_UPSTREAM": "not-an-ip; reboot"}):
            self.assertEqual(api_upstream(), "")

    def test_api_reaches_agent_through_unix_socket_and_ssh(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory)
            provisioner = Provisioner(path, path, None)
            server_key = provisioner.key
            fingerprint = 'SHA256:' + base64.b64encode(hashlib.sha256(server_key.asbytes()).digest()).decode().rstrip('=')
            request_received = threading.Event()
            started = threading.Event()

            class Server(paramiko.ServerInterface):
                def check_auth_publickey(self, username, key):
                    if username == 'lorevpn-link' and key.asbytes() == server_key.asbytes():
                        return paramiko.AUTH_SUCCESSFUL
                    return paramiko.AUTH_FAILED

                def check_channel_request(self, kind, chanid):
                    if kind == 'session':
                        return paramiko.OPEN_SUCCEEDED
                    return paramiko.OPEN_FAILED_ADMINISTRATIVELY_PROHIBITED

                def check_channel_exec_request(self, channel, command):
                    if command != b'forward-agent':
                        return False
                    started.set()
                    return True

            def connect(*args, **kwargs):
                client_socket, server_socket = socket.socketpair()

                def serve():
                    with paramiko.Transport(server_socket) as transport:
                        transport.add_server_key(server_key)
                        transport.start_server(server=Server())
                        with transport.accept(3) as channel:
                            channel.settimeout(3)
                            if started.wait(3) and b'GET /healthz ' in channel.recv(8192):
                                request_received.set()
                                channel.sendall(b'HTTP/1.0 200 OK\r\nContent-Length: 2\r\n\r\nok')
                                channel.send_exit_status(0)

                threading.Thread(target=serve, daemon=True).start()
                return client_socket

            local = str(path / 'agent.sock')
            provisioner.relay({'address': '31.56.177.110', 'fingerprint': fingerprint, 'socket': local})
            relay = provisioner.relays[local]
            try:
                with patch('app.node_setup.socket.create_connection', side_effect=connect):
                    with httpx.Client(transport=httpx.HTTPTransport(uds=local), timeout=4) as client:
                        response = client.get('http://agent/healthz')
                self.assertEqual(response.text, 'ok')
                self.assertTrue(request_received.is_set())
            finally:
                relay.shutdown()
                relay.server_close()

    def test_forget_releases_only_the_selected_managed_agent(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory)
            provisioner = Provisioner(path, path, None)
            first, second = uuid4(), uuid4()
            one = {'socket': str(path / f'node-{first}.sock')}
            two = {'socket': str(path / f'node-{second}.sock')}
            provisioner.save_nodes({'one': one, 'two': two})
            provisioner.relay(one)
            provisioner.forget(str(first))
            self.assertFalse(Path(one['socket']).exists())
            self.assertEqual(provisioner.nodes, {'two': two})
            self.assertFalse(provisioner.relays)
