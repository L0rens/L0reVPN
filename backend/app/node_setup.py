"""Enroll VPN nodes using verified SSH credentials from the bot."""
import base64
import hashlib
import hmac
import io
import ipaddress
import json
import logging
import os
import re
import select
import shlex
import socket
import socketserver
import tarfile
import threading
import time
from dataclasses import dataclass, field
from pathlib import Path
from uuid import UUID

import paramiko
from cryptography.hazmat.primitives import serialization
from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey


class SetupFailure(Exception):
    pass


LOG = logging.getLogger(__name__)
INSTALL_FAILURES = {
    b"platform": "На VPS нужен Ubuntu с настроенным маршрутом IPv4.",
    b"existing_config": "На VPS осталась неполная установка L0reVPN.",
    b"pool": "Подсеть узла в каталоге не совпадает с уже настроенной подсетью на VPS.",
    b"protocol": "Выбранный протокол не совпадает с протоколом уже настроенного узла.",
    b"packages": "На VPS не удалось обновить или установить пакеты через apt.",
    b"bundle": "На VPS не удалось распаковать пакет L0reVPN.",
    b"runtime": "На VPS не удалось установить инструменты VPN.",
    b"initial_setup": "На VPS прервалась первичная настройка интерфейса VPN и его служб.",
    b"firewall": "На VPS не удалось настроить правила UFW для VPN-порта, DNS или маршрутизации.",
    b"relay": "На VPS не удалось настроить SSH-доступ к агенту.",
    b"api_relay": "На VPS не удалось запустить пересылку API (TCP 443).",
    b"tunnel": "VPN-интерфейс не запустился или слушает другой порт.",
    b"wg-quick@l0revpn": "Служба VPN-интерфейса не запустилась.",
    b"agent": "Служба агента L0reVPN не запустилась.",
    b"vipvpn-agent": "Служба агента L0reVPN не запустилась.",
    b"dns": "Служба DNS туннеля не запустилась.",
    b"latency": "Не удалось настроить TCP-замер задержки на узле.",
    b"vipvpn-latency": "Служба TCP-замера задержки на узле не запустилась.",
    b"vipvpn-dns": "Служба DNS туннеля не запустилась.",
    b"result": "На VPS не удалось получить параметры настроенного узла.",
}


@dataclass
class Enrollment:
    expires: float
    values: list[str] = field(default_factory=list)


QUESTIONS = (
    "Выбери протокол. Отправь 1 для AmneziaWG или 2 для WireGuard.",
    "Публичный IPv4 сервера, например 31.56.177.110.",
    "SSH-логин (root или пользователь с беспарольным sudo).",
    "Отпечаток SSH ED25519 из панели хостинга или из команды ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub. Пришли значение SHA256:…",
    "SSH-пароль. Бот удалит это сообщение после получения.",
    "Как назвать сервер в приложении?",
    "Где расположен сервер? Пришли код страны и город через пробел, например LT Vilnius.",
)


PASSWORD_STEP = 4


def parse_answer(step, value):
    if step == PASSWORD_STEP:
        if not value or len(value) > 1024 or any(c in value for c in '\x00\r\n'):
            raise ValueError
        return value
    value = value.strip()
    if step == 0:
        protocol = {'amneziawg': 'amneziawg', 'wireguard': 'wireguard', '1': 'amneziawg', '2': 'wireguard'}.get(value.lower())
        if protocol is None:
            raise ValueError
        return protocol
    if step == 1:
        address = ipaddress.IPv4Address(value)
        if not address.is_global or address.is_multicast:
            raise ValueError
        return str(address)
    if step == 2 and not re.fullmatch(r'[a-z_][a-z0-9_-]{0,31}', value):
        raise ValueError
    if step == 3 and not re.fullmatch(r'SHA256:[A-Za-z0-9+/]{43}', value):
        raise ValueError
    if step == 5 and (not 1 <= len(value) <= 100 or not value.isprintable()):
        raise ValueError
    if step == 6:
        country, _, city = value.partition(' ')
        if not re.fullmatch(r'[A-Z]{2}', country.upper()) or not 1 <= len(city.strip()) <= 100 or not city.isprintable():
            raise ValueError
        return f'{country.upper()} {city.strip()}'
    return value


class EnrollmentFlow:
    def __init__(self, installer, telegram):
        self.installer = installer
        self.telegram = telegram
        self.drafts = {}

    def expire(self):
        now = time.monotonic()
        for uid, draft in list(self.drafts.items()):
            if draft.expires <= now:
                self.drafts.pop(uid)

    def handle(self, user_id, message):
        value = message['text']
        command = value.split(maxsplit=1)[0].split('@', 1)[0].lower() if value.strip() else ''
        now = time.monotonic()
        self.expire()
        if command == '/addserver':
            if self.installer.busy.locked():
                return 'Сейчас уже идёт установка узла.'
            self.drafts[user_id] = Enrollment(now + 600)
            return QUESTIONS[0]
        if command == '/cancel':
            if self.drafts.pop(user_id, None):
                return 'Ввод данных отменён.'
            return 'Активного ввода данных нет.'
        if user_id not in self.drafts or command in ('/start', '/help', '/whoami'):
            return None
        draft = self.drafts[user_id]
        step = len(draft.values)
        if step == PASSWORD_STEP:
            try:
                self.telegram.delete(user_id, message['message_id'])
            except Exception:
                self.drafts.pop(user_id, None)
                return 'Не удалось удалить сообщение с паролем. Удали его вручную и начни заново через /addserver.'
        try:
            draft.values.append(parse_answer(step, value))
        except ValueError:
            return 'Проверь формат. ' + QUESTIONS[step]
        draft.expires = now + (300 if step >= PASSWORD_STEP else 600)
        if len(draft.values) < len(QUESTIONS):
            return QUESTIONS[step + 1]
        del self.drafts[user_id]
        if not self.installer.start(user_id, draft.values, self.telegram):
            return 'Сейчас уже идёт установка узла. Запусти /addserver позже.'
        return 'Устанавливаю VPN-узел. Это может занять несколько минут.'


def open_ssh(address, fingerprint, timeout):
    sock = socket.create_connection((address, 22), timeout=timeout)
    try:
        transport = paramiko.Transport(sock)
    except BaseException:
        sock.close()
        raise
    try:
        transport.get_security_options().key_types = ('ssh-ed25519',)
        transport.banner_timeout = timeout
        transport.auth_timeout = timeout
        transport.start_client(timeout=timeout)
        key = transport.get_remote_server_key()
        observed = 'SHA256:' + base64.b64encode(hashlib.sha256(key.asbytes()).digest()).decode().rstrip('=')
        if fingerprint is not None and not hmac.compare_digest(observed, fingerprint):
            raise SetupFailure('SSH-отпечаток не совпадает. Сверь его с панелью VPS.')
        return transport
    except BaseException:
        transport.close()
        raise


def api_upstream():
    """IP of the main API server that new nodes forward TCP 443 to (VPN_API_UPSTREAM), or ''."""
    value = os.getenv("VPN_API_UPSTREAM", "").strip()
    try:
        return str(ipaddress.ip_address(value)) if value else ""
    except ValueError:
        LOG.warning("VPN_API_UPSTREAM is not an IP address; new nodes get no API relay")
        return ""


def remote_install(transport, archive, username, pool, relay_key, protocol, upstream=None):
    with transport.open_session(timeout=10) as channel:
        channel.settimeout(30)
        channel.exec_command('bash -se' if username == 'root' else 'sudo -n bash -se')
        encoded = base64.b64encode(archive).decode()
        install = Path(__file__).with_name('node_remote.sh').read_text(encoding='utf-8')
        upstream = api_upstream() if upstream is None else upstream
        header = (f'POOL={pool}\nPROTOCOL={shlex.quote(protocol)}\nRELAY_KEY={shlex.quote(relay_key)}\n'
                  f'API_UPSTREAM={shlex.quote(upstream)}\nNODE_ARCHIVE={encoded}\n')
        channel.sendall((header + install).encode())
        channel.shutdown_write()
        deadline = time.monotonic() + 900
        output = bytearray()
        while not channel.exit_status_ready() or channel.recv_ready() or channel.recv_stderr_ready():
            if time.monotonic() >= deadline:
                raise SetupFailure('Установка на VPS превысила 15 минут.')
            if channel.recv_ready():
                output.extend(channel.recv(32768))
                del output[:-65536]
            if channel.recv_stderr_ready():
                channel.recv_stderr(32768)
            if not channel.recv_ready() and not channel.recv_stderr_ready():
                time.sleep(0.1)
        if channel.recv_exit_status() != 0:
            failures = re.findall(rb'^LOREVPN_INSTALL_FAILED ([a-z0-9_@-]+)\r?$', output, re.MULTILINE)
            stage = failures[-1] if failures else None
            raise SetupFailure(INSTALL_FAILURES.get(stage, 'Команда установки на VPS не запустилась. Проверь права root или беспарольный sudo.'))
    result = re.search(rb'^LOREVPN_RESULT ([A-Za-z0-9+/]{43}=) ([a-f0-9]{64})$', output, re.MULTILINE)
    if not result:
        raise SetupFailure('Установка не вернула ключ VPN и параметры агента.')
    return tuple(value.decode() for value in result.groups())


class SSHConnection:
    """One verified SSH transport per node, shared by independent request channels."""
    RETRY_MIN = 30
    RETRY_MAX = 300
    STABLE_AFTER = 300

    def __init__(self, node, private_key):
        self.node = dict(node)
        self.private_key = private_key
        self._lock = threading.Lock()
        self._closed = threading.Event()
        self._transport = None
        self._connected_at = 0.0
        self._retry_at = 0.0
        self._retry_delay = self.RETRY_MIN

    def _failed(self, reason):
        """Called with the lock held. All callers share the same retry deadline."""
        now = time.monotonic()
        if self._transport is not None:
            if now - self._connected_at >= self.STABLE_AFTER:
                self._retry_delay = self.RETRY_MIN
            self._transport.close()
            self._transport = None
        delay = self._retry_delay
        self._retry_at = now + delay
        self._retry_delay = min(delay * 2, self.RETRY_MAX)
        LOG.warning('Node SSH unavailable: %s (%s); retry in %ss', self.node['address'], reason, delay)

    def transport(self):
        # Serialize only connection establishment, never forwarding request data.
        with self._lock:
            if self._closed.is_set():
                raise SetupFailure('SSH-связь с узлом закрыта.')
            if self._transport is not None:
                if self._transport.is_active() and self._transport.is_authenticated():
                    return self._transport
                self._failed('disconnected')
            if time.monotonic() < self._retry_at:
                raise SetupFailure('Узел недоступен. Повторное SSH-подключение отложено.')
            transport = None
            try:
                transport = open_ssh(self.node['address'], self.node['fingerprint'], 3)
                transport.auth_publickey('lorevpn-link', self.private_key)
                if not transport.is_authenticated():
                    raise paramiko.AuthenticationException('Public-key authentication was not completed')
                transport.set_keepalive(30)
                if self._closed.is_set():
                    raise SetupFailure('SSH-связь с узлом закрыта.')
            except BaseException as error:
                if transport is not None:
                    transport.close()
                if not self._closed.is_set():
                    self._failed(type(error).__name__)
                raise
            self._transport = transport
            self._connected_at = time.monotonic()
            LOG.info('Node SSH connected: %s', self.node['address'])
            return transport

    def invalidate(self, transport):
        with self._lock:
            # A late error on an old channel must not close a replacement session.
            if transport is self._transport and transport is not None:
                self._failed('transport failure')

    def close(self):
        # Mark closed before waiting for an in-flight handshake or another caller.
        self._closed.set()
        with self._lock:
            if self._transport is not None:
                self._transport.close()
                self._transport = None


class AgentRelay(socketserver.ThreadingUnixStreamServer):
    daemon_threads = True
    slots = threading.BoundedSemaphore(8)

    def __init__(self, path, node, private_key):
        self.node = dict(node)
        self.connection = SSHConnection(node, private_key)
        super().__init__(path, RelayConnection)

    def update(self, node, private_key):
        if any(self.node.get(key) != node.get(key) for key in ('address', 'fingerprint')):
            previous = self.connection
            self.connection = SSHConnection(node, private_key)
            previous.close()
        self.node = dict(node)

    def server_close(self):
        self.connection.close()
        super().server_close()

    def process_request_thread(self, request, client_address):
        if not self.slots.acquire(blocking=False):
            self.shutdown_request(request)
            return
        try:
            super().process_request_thread(request, client_address)
        finally:
            self.slots.release()


class RelayConnection(socketserver.BaseRequestHandler):
    def handle(self):
        connection = self.server.connection
        transport = None
        channel = None
        try:
            transport = connection.transport()
            try:
                channel = transport.open_session(timeout=3)
            except paramiko.ChannelException:
                # A rejected channel is not a reason to redial a healthy SSH server.
                raise
            except (OSError, EOFError, paramiko.SSHException):
                # Includes an unresponsive SSH session whose active flag is still set.
                connection.invalidate(transport)
                raise
            channel.settimeout(4)
            # Paramiko's channel timeout does not bound the exec acknowledgement.
            # Only a missing reply, not an explicit channel rejection, redials SSH.
            timer = threading.Timer(3, connection.invalidate, args=(transport,))
            timer.daemon = True
            timer.start()
            try:
                channel.exec_command('forward-agent')
            finally:
                timer.cancel()
            self.request.settimeout(4)
            inputs = [self.request, channel]
            deadline = time.monotonic() + 15
            while time.monotonic() < deadline:
                readable, _, _ = select.select(inputs, [], [], 4)
                if not readable:
                    break
                if self.request in readable:
                    data = self.request.recv(65536)
                    if data:
                        channel.sendall(data)
                    else:
                        channel.shutdown_write()
                        inputs.remove(self.request)
                if channel in readable:
                    data = channel.recv(65536)
                    if not data:
                        break
                    self.request.sendall(data)
        except (OSError, EOFError, paramiko.SSHException, SetupFailure):
            pass
        finally:
            if channel is not None:
                channel.close()
            if transport is not None and not transport.is_active():
                connection.invalidate(transport)


class Provisioner:
    def __init__(self, directory, source, admin_factory):
        self.directory = directory
        self.registry_path = directory / 'managed-agents.json'
        self.source = source
        self.admin_factory = admin_factory
        self.busy = threading.Lock()
        self._relays_lock = threading.Lock()
        self._closed = False
        self.relays = {}
        key_path = directory / 'node-relay-key'
        if not key_path.exists():
            payload = Ed25519PrivateKey.generate().private_bytes(
                serialization.Encoding.PEM, serialization.PrivateFormat.OpenSSH, serialization.NoEncryption(),
            )
            with os.fdopen(os.open(key_path, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600), 'wb') as key_file:
                key_file.write(payload)
        self.key = paramiko.Ed25519Key.from_private_key_file(str(key_path))
        self.nodes = json.loads(self.registry_path.read_text()) if self.registry_path.exists() else {}
        for node in self.nodes.values():
            self.relay(node)

    def relay(self, node):
        with self._relays_lock:
            if self._closed:
                raise SetupFailure('Управление узлами остановлено.')
            path = node['socket']
            if path in self.relays:
                self.relays[path].update(node, self.key)
                return
            Path(path).unlink(missing_ok=True)
            relay = AgentRelay(path, node, self.key)
            Path(path).chmod(0o600)
            self.relays[path] = relay
            threading.Thread(target=relay.serve_forever, daemon=True).start()

    def save_nodes(self, nodes):
        temp = self.registry_path.with_suffix('.tmp')
        temp.write_text(json.dumps(nodes))
        temp.chmod(0o600)
        temp.replace(self.registry_path)
        self.nodes = nodes

    def forget(self, server_id):
        with self._relays_lock:
            path = str(self.directory / f'node-{UUID(server_id)}.sock')
            updated = {key: value for key, value in self.nodes.items() if value['socket'] != path}
            if len(updated) != len(self.nodes):
                self.save_nodes(updated)
                relay = self.relays.pop(path, None)
                if relay:
                    relay.connection.close()
                    relay.shutdown()
                    relay.server_close()
                Path(path).unlink(missing_ok=True)

    def close(self):
        with self._relays_lock:
            self._closed = True
            relays, self.relays = self.relays, {}
            for relay in relays.values():
                relay.connection.close()
            for path, relay in relays.items():
                relay.shutdown()
                relay.server_close()
                Path(path).unlink(missing_ok=True)

    def start(self, user_id, fields, telegram):
        if not self.busy.acquire(blocking=False):
            return False
        threading.Thread(target=self.worker, args=(user_id, fields, telegram), daemon=True).start()
        return True

    def worker(self, user_id, fields, telegram):
        try:
            self.install(fields)
            reply = 'Узел в сети. Пользователи с VIP увидят его после обновления списка.'
        except SetupFailure as error:
            reply = str(error)
        except paramiko.AuthenticationException:
            reply = 'SSH отклонил логин или пароль.'
        except (OSError, EOFError, paramiko.SSHException):
            reply = 'Не удалось подключиться к SSH. Проверь доступность порта 22.'
        except Exception:
            reply = 'Узел не удалось добавить. Проверь доступ API и настройки VPS.'
        finally:
            fields.clear()
            self.busy.release()
        try:
            telegram.send(user_id, reply)
        except Exception:
            pass

    def install(self, fields):
        protocol, address, username, fingerprint, password, name, location = fields
        fields[PASSWORD_STEP] = ''
        with open_ssh(address, fingerprint, 10) as transport:
            transport.auth_password(username, password, fallback=False)
            self.install_authenticated(fields, transport)

    def open_hostvds_ssh(self, address, fingerprint):
        """Open an SSH connection; TOFU is restricted by OpenStack inventory and bootstrap key."""
        return open_ssh(address, fingerprint, 10)

    def install_authenticated(self, fields, transport):
        """Provision using an already authenticated SSH transport (password or cloud key)."""
        protocol, address, username, fingerprint, password, name, location = fields
        fields[PASSWORD_STEP] = ''
        country, city = location.split(' ', 1)
        hostname = address.replace('.', '-') + '.sslip.io'
        if socket.gethostbyname(hostname) != address:
            raise SetupFailure('Публичное DNS-имя для этого IP пока недоступно.')
        with self.admin_factory() as api:
            server = self.reserve(api, address, hostname, name, country, city, protocol)
            node_id = str(UUID(server['id']))
            path = f'/servers/{node_id}'
            buffer = io.BytesIO()
            with tarfile.open(fileobj=buffer, mode='w:gz') as archive:
                for entry in ('setup-ubuntu.sh', 'agent.py', 'latency.py', 'api-relay.sh', 'systemd'):
                    archive.add(self.source / entry, arcname=entry)
                if protocol == 'amneziawg':
                    for entry in ('install-awg-tools.sh', 'amneziawg-go'):
                        archive.add(self.source / entry, arcname=entry)
                    archive.add(Path(__file__).with_name('awg_profile.py'), arcname='awg_profile.py')
            key = f'{self.key.get_name()} {self.key.get_base64()}'
            public_key, secret = remote_install(transport, buffer.getvalue(), username, int(server['pool_index']), key, protocol)
            node = {'address': address, 'fingerprint': fingerprint, 'secret': secret,
                    'socket': str(self.directory / f'node-{node_id}.sock')}
            previous = self.nodes.get(public_key)
            if previous and previous['socket'] != node['socket']:
                raise SetupFailure('Этот ключ WireGuard уже принадлежит другому узлу.')
            if (server['public_key'], server['name'], server['country'], server['city']) != (public_key, name, country, city):
                api.call('PATCH', path, data={'public_key': public_key, 'name': name, 'country': country, 'city': city})
            updated = {key: value for key, value in self.nodes.items() if value['socket'] != node['socket']}
            updated[public_key] = node
            self.relay(node)
            self.save_nodes(updated)
            if not server['is_active']:
                api.call('POST', path + '/enable')
            if api.call('POST', path + '/health-check')['status'] != 'online':
                raise SetupFailure('Узел добавлен, но агент пока не вышел в сеть. Проверь /servers.')

    def reserve(self, api, address, hostname, name, country, city, protocol):
        for offset in (0, 100, 200):
            page = api.call('GET', '/servers', params={'limit': 100, 'offset': offset})
            for server in page:
                if server['current_ip'] == address:
                    if (server['hostname'] != hostname or server['protocol'] != protocol or server['wireguard_port'] != 51820
                        or (server['is_active'] and server['public_key'] not in self.nodes)):
                        raise SetupFailure('Этот IP уже используется в каталоге. Проверь /servers.')
                    return server
            if len(page) < 100:
                break
        return api.call('POST', '/servers', data={
            'name': name, 'country': country, 'city': city, 'hostname': hostname, 'current_ip': address,
            'wireguard_port': 51820, 'public_key': base64.b64encode(os.urandom(32)).decode(),
            'status': 'disabled', 'is_active': False, 'protocol': protocol,
        })
