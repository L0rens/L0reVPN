"""Connection-count and failure regressions for the managed-node SSH relay."""
import base64
import hashlib
import socket
import tempfile
import threading
import unittest
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
from pathlib import Path
from unittest.mock import Mock, patch
from uuid import uuid4

import httpx
import paramiko

from app.node_setup import Provisioner, RelayConnection, SetupFailure, SSHConnection


FAILURES = (SetupFailure, OSError, EOFError, paramiko.SSHException)


def ready_transport():
    transport = Mock(spec=paramiko.Transport)
    transport.is_active.return_value = True
    transport.is_authenticated.return_value = True
    return transport


class SSHConnectionTests(unittest.TestCase):
    def setUp(self):
        self.node = {'address': '192.0.2.1', 'fingerprint': 'SHA256:test'}
        self.key = object()
        self.connection = SSHConnection(self.node, self.key)
        self.addCleanup(self.connection.close)
        self.clock = self.enterContext(patch('app.node_setup.time.monotonic', return_value=1000.0))
        self.open_ssh = self.enterContext(patch('app.node_setup.open_ssh'))
        self.transport = ready_transport()
        self.open_ssh.return_value = self.transport

    def advance(self, seconds):
        self.clock.return_value += seconds

    def test_many_requests_reuse_one_authenticated_transport(self):
        for _ in range(50):
            self.assertIs(self.connection.transport(), self.transport)
        self.open_ssh.assert_called_once()
        self.transport.auth_publickey.assert_called_once_with('lorevpn-link', self.key)
        self.transport.close.assert_not_called()

    def test_simultaneous_first_requests_only_dial_once(self):
        started, release = threading.Event(), threading.Event()

        def connect(*args):
            started.set()
            if not release.wait(2):
                raise TimeoutError('test did not release handshake')
            return self.transport

        self.open_ssh.side_effect = connect
        with ThreadPoolExecutor(max_workers=12) as workers:
            pending = [workers.submit(self.connection.transport) for _ in range(12)]
            self.assertTrue(started.wait(2))
            release.set()
            self.assertTrue(all(result.result(timeout=3) is self.transport for result in pending))
        self.open_ssh.assert_called_once()
        self.transport.auth_publickey.assert_called_once()

    def test_failed_attempts_share_an_exponential_capped_cooldown(self):
        self.open_ssh.side_effect = OSError('node unreachable')
        for attempt in range(7):
            with self.assertRaises(FAILURES):
                self.connection.transport()
            self.assertEqual(self.open_ssh.call_count, attempt + 1)
            delay = min(SSHConnection.RETRY_MIN * 2 ** attempt, SSHConnection.RETRY_MAX)
            self.advance(delay - 0.1)
            for _ in range(25):
                with self.assertRaises(FAILURES):
                    self.connection.transport()
            self.assertEqual(self.open_ssh.call_count, attempt + 1)
            self.advance(0.1)

    def test_authentication_failure_closes_transport_and_does_not_retry_per_request(self):
        self.transport.auth_publickey.side_effect = paramiko.AuthenticationException('denied')
        for _ in range(20):
            with self.assertRaises(FAILURES):
                self.connection.transport()
        self.open_ssh.assert_called_once()
        self.transport.auth_publickey.assert_called_once()
        self.transport.close.assert_called_once()

    def test_partial_authentication_is_not_treated_as_an_authenticated_connection(self):
        self.transport.is_authenticated.return_value = False
        for _ in range(10):
            with self.assertRaises(FAILURES):
                self.connection.transport()
        self.open_ssh.assert_called_once()
        self.transport.close.assert_called_once()

    def test_authentication_then_immediate_disconnect_keeps_increasing_cooldown(self):
        second, third = ready_transport(), ready_transport()
        self.open_ssh.side_effect = [self.transport, second, third]
        self.assertIs(self.connection.transport(), self.transport)
        self.connection.invalidate(self.transport)
        with self.assertRaises(FAILURES):
            self.connection.transport()
        self.advance(SSHConnection.RETRY_MIN)
        self.assertIs(self.connection.transport(), second)
        self.connection.invalidate(second)
        self.advance(SSHConnection.RETRY_MIN)
        with self.assertRaises(FAILURES):
            self.connection.transport()
        self.assertEqual(self.open_ssh.call_count, 2)
        self.advance(SSHConnection.RETRY_MIN)
        self.assertIs(self.connection.transport(), third)

    def test_stable_connection_resets_reconnect_delay(self):
        second, third = ready_transport(), ready_transport()
        self.open_ssh.side_effect = [self.transport, second, third]
        self.connection.transport()
        self.connection.invalidate(self.transport)
        self.advance(SSHConnection.RETRY_MIN)
        self.connection.transport()
        self.advance(SSHConnection.STABLE_AFTER + 1)
        self.connection.invalidate(second)
        self.advance(SSHConnection.RETRY_MIN)
        self.assertIs(self.connection.transport(), third)

    def test_stale_failure_does_not_close_a_replacement_transport(self):
        second = ready_transport()
        self.open_ssh.side_effect = [self.transport, second]
        self.connection.transport()
        self.connection.invalidate(self.transport)
        self.advance(SSHConnection.RETRY_MIN)
        self.assertIs(self.connection.transport(), second)
        self.connection.invalidate(self.transport)
        self.assertIs(self.connection.transport(), second)
        second.close.assert_not_called()
        self.assertEqual(self.open_ssh.call_count, 2)

    def test_close_is_idempotent_and_waiting_users_cannot_reopen(self):
        self.connection.transport()
        self.connection.close()
        self.connection.close()
        self.advance(SSHConnection.RETRY_MAX * 10)
        with self.assertRaises(FAILURES):
            self.connection.transport()
        self.transport.close.assert_called_once()
        self.open_ssh.assert_called_once()

    def test_close_during_authentication_rejects_pending_and_waiting_callers(self):
        authenticating, release = threading.Event(), threading.Event()

        def authenticate(*args):
            authenticating.set()
            if not release.wait(1):
                raise TimeoutError('test did not release authentication')

        self.transport.auth_publickey.side_effect = authenticate
        with ThreadPoolExecutor(max_workers=3) as workers:
            pending = workers.submit(self.connection.transport)
            try:
                self.assertTrue(authenticating.wait(1))
                waiting = workers.submit(self.connection.transport)
                closing = workers.submit(self.connection.close)
                # Closing must be visible while the authentication still holds the lock.
                self.assertTrue(self.connection._closed.wait(1))
            finally:
                release.set()
            for request in (pending, waiting):
                with self.assertRaises(SetupFailure):
                    request.result(timeout=1)
            closing.result(timeout=1)
        with self.assertRaises(SetupFailure):
            self.connection.transport()
        self.open_ssh.assert_called_once()
        self.transport.auth_publickey.assert_called_once()
        self.transport.close.assert_called_once()

    def test_dead_cached_transport_is_not_reconnected_for_every_caller(self):
        self.connection.transport()
        self.transport.is_active.return_value = False
        for _ in range(30):
            with self.assertRaises(FAILURES):
                self.connection.transport()
        self.open_ssh.assert_called_once()
        self.transport.close.assert_called_once()


class SSHRelayFailureTests(unittest.TestCase):
    def setUp(self):
        self.transport = ready_transport()
        self.connection = Mock()
        self.connection.transport.return_value = self.transport
        self.handler = RelayConnection.__new__(RelayConnection)
        self.handler.server = Mock(connection=self.connection)
        self.handler.request = Mock()
        self.channel = self.transport.open_session.return_value

    def test_rejected_channel_does_not_redial_healthy_transport(self):
        self.transport.open_session.side_effect = paramiko.ChannelException(1, 'rejected')
        self.handler.handle()
        self.connection.invalidate.assert_not_called()
        self.transport.close.assert_not_called()

    def test_rejected_exec_does_not_redial_healthy_transport(self):
        self.channel.exec_command.side_effect = paramiko.SSHException('Channel closed')
        self.handler.handle()
        self.connection.invalidate.assert_not_called()
        self.transport.close.assert_not_called()
        self.channel.close.assert_called()

    def test_cancelled_local_client_only_closes_its_channel(self):
        self.handler.request.recv.side_effect = ConnectionResetError('local client cancelled')
        with patch('app.node_setup.select.select', return_value=([self.handler.request], [], [])):
            self.handler.handle()
        self.connection.invalidate.assert_not_called()
        self.transport.close.assert_not_called()
        self.channel.close.assert_called()

    def test_unresponsive_transport_is_invalidated_after_channel_open_timeout(self):
        self.transport.open_session.side_effect = paramiko.SSHException('Timeout opening channel.')
        self.handler.handle()
        self.connection.invalidate.assert_called_once_with(self.transport)

    def test_missing_exec_acknowledgement_is_bounded_and_enters_cooldown(self):
        closed = threading.Event()
        real_timer = threading.Timer
        connection = SSHConnection({'address': '192.0.2.1', 'fingerprint': 'SHA256:test'}, object())
        self.addCleanup(connection.close)
        self.handler.server.connection = connection

        def close_transport():
            self.transport.is_active.return_value = False
            closed.set()

        def exec_without_reply(*args):
            if not closed.wait(1):
                raise AssertionError('missing exec acknowledgement was not bounded')
            raise paramiko.SSHException('transport closed while waiting for exec acknowledgement')

        def short_timer(interval, function, args=()):
            return real_timer(0.05, function, args=args)

        self.transport.close.side_effect = close_transport
        self.channel.exec_command.side_effect = exec_without_reply
        with (patch('app.node_setup.open_ssh', return_value=self.transport) as connect,
              patch('app.node_setup.threading.Timer', side_effect=short_timer)):
            self.handler.handle()
            self.assertTrue(closed.is_set())
            self.transport.close.assert_called_once()
            self.channel.close.assert_called()
            with self.assertRaises(SetupFailure):
                connection.transport()
            connect.assert_called_once()


class LocalAgentSSH:
    """An SSH agent endpoint using socketpair, with one HTTP response per channel."""

    def __init__(self, key, parallel=0):
        self.key = key
        self.lock = threading.Lock()
        self.stop = threading.Event()
        self.transports = []
        self.threads = []
        self.errors = []
        self.connections = 0
        self.authentications = 0
        self.channels = 0
        self.barrier = threading.Barrier(parallel) if parallel else None

    def connect(self, address, timeout):
        client, server = socket.socketpair()
        with self.lock:
            self.connections += 1
        self.start_thread(self.serve, server)
        return client

    def start_thread(self, target, *args):
        thread = threading.Thread(target=target, args=args, daemon=True)
        self.threads.append(thread)
        thread.start()

    def serve(self, sock):
        owner = self

        class Server(paramiko.ServerInterface):
            def check_auth_publickey(self, username, key):
                with owner.lock:
                    owner.authentications += 1
                if username == 'lorevpn-link' and key.asbytes() == owner.key.asbytes():
                    return paramiko.AUTH_SUCCESSFUL
                return paramiko.AUTH_FAILED

            def check_channel_request(self, kind, chanid):
                if kind != 'session':
                    return paramiko.OPEN_FAILED_ADMINISTRATIVELY_PROHIBITED
                with owner.lock:
                    owner.channels += 1
                return paramiko.OPEN_SUCCEEDED

            def check_channel_exec_request(self, channel, command):
                return command == b'forward-agent'

        try:
            with paramiko.Transport(sock) as transport:
                self.transports.append(transport)
                transport.add_server_key(self.key)
                transport.start_server(server=Server())
                while not self.stop.is_set() and transport.is_active():
                    channel = transport.accept(0.1)
                    if channel is not None:
                        self.start_thread(self.respond, channel)
        except Exception as error:
            if not self.stop.is_set():
                self.errors.append(error)

    def respond(self, channel):
        try:
            with channel:
                channel.settimeout(3)
                received = bytearray()
                while b'\r\n\r\n' not in received:
                    chunk = channel.recv(8192)
                    if not chunk:
                        return  # A local client may cancel without sending a request.
                    received.extend(chunk)
                head, body = bytes(received).split(b'\r\n\r\n', 1)
                length = next((int(line.split(b':', 1)[1]) for line in head.split(b'\r\n')
                               if line.lower().startswith(b'content-length:')), 0)
                while len(body) < length:
                    chunk = channel.recv(8192)
                    if not chunk:
                        raise EOFError('request body incomplete')
                    body += chunk
                path = head.split(b' ', 2)[1]
                if path.startswith(b'/parallel/'):
                    self.barrier.wait(timeout=3)
                payload = path + b':' + body
                channel.sendall(b'HTTP/1.0 200 OK\r\nContent-Length: ' + str(len(payload)).encode()
                                + b'\r\nConnection: close\r\n\r\n' + payload)
                channel.send_exit_status(0)
        except Exception as error:
            if not self.stop.is_set():
                self.errors.append(error)

    def close(self):
        self.stop.set()
        for transport in self.transports:
            transport.close()
        for thread in self.threads:
            thread.join(timeout=1)


class SSHRelayIntegrationTests(unittest.TestCase):
    @contextmanager
    def relay(self, parallel=0):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            provisioner = Provisioner(root, root, None)
            remote = LocalAgentSSH(provisioner.key, parallel)
            fingerprint = 'SHA256:' + base64.b64encode(
                hashlib.sha256(provisioner.key.asbytes()).digest()).decode().rstrip('=')
            path = str(root / 'agent.sock')
            provisioner.relay({'address': '192.0.2.1', 'fingerprint': fingerprint, 'socket': path})
            try:
                with patch('app.node_setup.socket.create_connection', side_effect=remote.connect):
                    yield path, remote
            finally:
                remote.stop.set()
                provisioner.close()
                remote.close()
            self.assertEqual(remote.errors, [])

    def request(self, path, number, prefix='request'):
        with httpx.Client(transport=httpx.HTTPTransport(uds=path), timeout=5) as client:
            response = client.put(f'http://agent/{prefix}/{number}', content=f'payload-{number}')
            self.assertEqual(response.status_code, 200)
            self.assertEqual(response.text, f'/{prefix}/{number}:payload-{number}')

    def test_twenty_http_syncs_dial_and_authenticate_only_once(self):
        with self.relay() as (path, remote):
            for number in range(20):
                self.request(path, number)
            self.assertEqual(remote.connections, 1)
            self.assertEqual(remote.authentications, 1)
            self.assertEqual(remote.channels, 20)

    def test_parallel_http_requests_use_independent_channels_on_one_connection(self):
        with self.relay(parallel=6) as (path, remote):
            with ThreadPoolExecutor(max_workers=6) as workers:
                requests = [workers.submit(self.request, path, number, 'parallel') for number in range(6)]
                for request in requests:
                    request.result(timeout=6)
            self.assertEqual(remote.connections, 1)
            self.assertEqual(remote.authentications, 1)
            self.assertEqual(remote.channels, 6)

    def test_cancelled_local_request_does_not_disconnect_other_requests(self):
        with self.relay() as (path, remote):
            self.request(path, 0)
            with socket.socket(socket.AF_UNIX) as cancelled:
                cancelled.connect(path)
            self.request(path, 1)
            self.assertEqual(remote.connections, 1)
            self.assertEqual(remote.authentications, 1)


class SSHRelayLifecycleTests(unittest.TestCase):
    def setUp(self):
        directory = self.enterContext(tempfile.TemporaryDirectory())
        self.root = Path(directory)
        self.provisioner = Provisioner(self.root, self.root, None)
        self.addCleanup(self.provisioner.close)
        self.open_ssh = self.enterContext(patch('app.node_setup.open_ssh'))

    def node(self, address='192.0.2.1'):
        return {'address': address, 'fingerprint': 'SHA256:test', 'secret': 'test-token',
                'socket': str(self.root / f'node-{uuid4()}.sock')}

    def test_updated_address_or_fingerprint_closes_previous_connection(self):
        node = self.node()
        self.provisioner.relay(node)
        original = self.provisioner.relays[node['socket']].connection
        first, second = ready_transport(), ready_transport()
        self.open_ssh.side_effect = [first, second]
        self.assertIs(original.transport(), first)
        updated = dict(node, address='192.0.2.2', fingerprint='SHA256:replacement')
        self.provisioner.relay(updated)
        replacement = self.provisioner.relays[node['socket']].connection
        self.assertIsNot(replacement, original)
        first.close.assert_called_once()
        with self.assertRaises(FAILURES):
            original.transport()
        self.assertIs(replacement.transport(), second)
        self.assertEqual(self.open_ssh.call_args.args[:2], ('192.0.2.2', 'SHA256:replacement'))

    def test_secret_only_update_keeps_existing_ssh_connection(self):
        node = self.node()
        self.provisioner.relay(node)
        original = self.provisioner.relays[node['socket']].connection
        transport = ready_transport()
        self.open_ssh.return_value = transport
        original.transport()
        self.provisioner.relay(dict(node, secret='replacement-token'))
        current = self.provisioner.relays[node['socket']].connection
        self.assertIs(current, original)
        self.assertIs(current.transport(), transport)
        self.open_ssh.assert_called_once()
        transport.close.assert_not_called()

    def test_forget_closes_only_removed_node_and_old_reference_cannot_redial(self):
        first_node, second_node = self.node(), self.node('192.0.2.2')
        self.provisioner.save_nodes({'first': first_node, 'second': second_node})
        self.provisioner.relay(first_node)
        self.provisioner.relay(second_node)
        first = self.provisioner.relays[first_node['socket']].connection
        second = self.provisioner.relays[second_node['socket']].connection
        first_transport, second_transport = ready_transport(), ready_transport()
        self.open_ssh.side_effect = [first_transport, second_transport]
        first.transport()
        second.transport()
        server_id = Path(first_node['socket']).stem.removeprefix('node-')
        self.provisioner.forget(server_id)
        first_transport.close.assert_called_once()
        second_transport.close.assert_not_called()
        self.assertFalse(Path(first_node['socket']).exists())
        self.assertEqual(self.provisioner.nodes, {'second': second_node})
        with self.assertRaises(FAILURES):
            first.transport()
        self.assertIs(second.transport(), second_transport)
        self.assertEqual(self.open_ssh.call_count, 2)

    def test_shutdown_prevents_late_enrollment_from_starting_a_new_relay(self):
        node = self.node()
        self.provisioner.close()
        self.provisioner.close()
        with self.assertRaises(SetupFailure):
            self.provisioner.relay(node)
        self.assertEqual(self.provisioner.relays, {})
        self.assertFalse(Path(node['socket']).exists())
        self.open_ssh.assert_not_called()


if __name__ == '__main__':
    unittest.main()
