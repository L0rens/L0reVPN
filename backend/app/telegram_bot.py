"""Private Telegram administration for L0reVPN."""
import logging
import os
import re
import secrets
import signal
import time
from contextlib import contextmanager
from dataclasses import dataclass
from datetime import date, datetime, time as day_time, timedelta, timezone
from pathlib import Path
from zoneinfo import ZoneInfo

import httpx

LOG = logging.getLogger(__name__)
ADMIN_ROOT = "/admin"
OFFSET_MAX_AGE = timedelta(days=6).total_seconds()
REPORT_INTERVAL = 20
API_WATCH_INTERVAL = 600
API_ALERT_REPEAT = 6 * 3600
TEXT_LIMIT = 4000
PLATFORMS = {"windows": "Windows", "linux": "Linux", "android": "Android"}
MEMBER_START = "Привет! Аккаунт L0reVPN выдаёт администратор. В приложении войди с логином и паролем, которые он тебе передаст."
HELP = """Управление L0reVPN

/create логин — создать аккаунт и выдать пароль
/users [поиск] — аккаунты и сроки VIP
/password логин — задать новый пароль
/vip логин ГГГГ-ММ-ДД — выдать или продлить VIP по указанную дату включительно
/unvip логин — отозвать VIP
/block логин — заблокировать аккаунт
/unblock логин — снять блокировку
/disconnect логин — завершить VPN-сессии
/servers — состояние VPN-узлов
/checkserver название или IP — проверить VPN-узел сейчас
/delserver название или IP — запросить удаление узла из каталога
/limit название или IP число — не больше стольких людей на узле одновременно (/limit … off — снять)
/backup — отправить владельцу зашифрованный архив БД и данных сервиса\n/whoami — показать свой Telegram ID

Отчёты о проблемах из приложений приходят сюда автоматически."""
ERRORS = {
    "login_in_use": "Этот логин уже занят. Для смены пароля используй /password.",
    "user_deleted": "Аккаунт удалён.",
    "server_not_found": "VPN-узел не найден.",
    "cannot_disable_self": "Служебный аккаунт бота нельзя заблокировать.",
    "invalid_input": "Проверь данные. Для нового аккаунта логин должен содержать 3–64 символа: латиницу, цифры, точку, подчёркивание или дефис.",
}
ACTIONS = {
    "/block": ("block", "Аккаунт заблокирован"),
    "/unblock": ("unblock", "Блокировка снята"),
    "/disconnect": ("disconnect", "VPN-сессии завершены"),
}
SERVER_COMMANDS = {"/servers", "/checkserver", "/delserver", "/confirmdelete", "/limit", "/backup"}
SERVER_STATUSES = {
    "online": "в сети",
    "offline": "недоступен",
    "maintenance": "обслуживание",
    "disabled": "отключён",
}


@dataclass(frozen=True)
class PendingDeletion:
    server: dict
    code: str
    deadline: float


class AdminError(Exception):
    def __init__(self, status, detail=""):
        self.status = status
        self.detail = detail


class AdminApi:
    def __init__(self, client, login, password):
        self.client = client
        self.login = login
        self.password = password
        self.access_token = None
        self.refresh_token = None

    def authenticate(self):
        if self.refresh_token:
            response = self.client.post("/auth/refresh", json={"refresh_token": self.refresh_token})
            if response.is_success:
                self.save_session(response.json())
                return
            if response.status_code != 401:
                raise AdminError(response.status_code)
        response = self.client.post("/auth/login", json={"login": self.login, "password": self.password})
        if not response.is_success:
            raise AdminError(response.status_code)
        self.save_session(response.json())

    def save_session(self, tokens):
        self.access_token = tokens["access_token"]
        self.refresh_token = tokens["refresh_token"]

    def call(self, method, path, *, data=None, params=None):
        target = ADMIN_ROOT + path
        for attempt in range(2):
            if self.access_token is None:
                self.authenticate()
            response = self.client.request(
                method, target, json=data, params=params,
                headers={"Authorization": f"Bearer {self.access_token}"},
            )
            if response.status_code != 401 or attempt == 1:
                break
            self.access_token = None
        if not response.is_success:
            try:
                detail = response.json().get("detail", "")
            except (ValueError, AttributeError):
                detail = ""
            raise AdminError(response.status_code, detail if isinstance(detail, str) else "")
        return response.json() if response.content else None

    def find_user(self, identifier):
        prefix = identifier.casefold()[:100]
        page_size = 100
        offset = 0
        while True:
            users = self.call("GET", "/users", params={"search": prefix, "limit": page_size, "offset": offset})
            for user in users:
                if user["login"] == identifier.casefold() and user["status"] != "deleted":
                    return user
            if len(users) < page_size:
                raise AdminError(404)
            offset += page_size

    def find_servers(self, identifier):
        identifier = identifier.casefold()
        matches = []
        for offset in (0, 100, 200):
            page = self.call("GET", "/servers", params={"limit": 100, "offset": offset})
            matches.extend(
                server for server in page
                if identifier in {
                    server["id"], " ".join(server["name"].casefold().split()), server["hostname"].casefold(),
                    (server["current_ip"] or "").casefold(),
                }
            )
            if len(page) < 100:
                break
        return matches


class BotCommands:
    def __init__(self, admin, allowed_ids, tz, enrollment=None, node_owner=None, backup_manager=None):
        self.admin = admin
        self.allowed_ids = allowed_ids
        self.tz = tz
        self.enrollment = enrollment
        if node_owner is None and len(allowed_ids) == 1:
            node_owner = next(iter(allowed_ids))
        self.node_owner = node_owner
        self.backup_manager = backup_manager
        self.pending_deletions = {}
        # Public API hostname (VPN_API_HOST): checked against DNS by watch_api.
        self.api_host = ""
        self.api_alert = None
        self.api_alerted_at = 0.0

    def handle(self, update):
        message = update.get("message", {})
        sender = message.get("from", {})
        chat = message.get("chat", {})
        text = message.get("text")
        user_id = sender.get("id")
        if (
            chat.get("type") != "private" or type(user_id) is not int
            or chat.get("id") != user_id or sender.get("is_bot") or not isinstance(text, str)
        ):
            return None
        parts = text.split()
        command = parts[0].split("@", 1)[0].lower() if parts else ""
        if command == "/addserver" and user_id in self.allowed_ids and user_id != self.node_owner:
            return user_id, "Добавлять VPN-узлы может только владелец L0reVPN."
        if self.enrollment and user_id == self.node_owner and user_id in self.allowed_ids and command not in SERVER_COMMANDS:
            reply = self.enrollment.handle(user_id, message)
            if reply:
                return user_id, reply
        if not command.startswith("/"):
            return None
        args = parts[1:]
        if command == "/backup" and user_id == self.node_owner and user_id in self.allowed_ids and not args:
            if self.backup_manager is None:
                return user_id, "Резервирование не настроено."
            if self.backup_manager.start(user_id):
                return user_id, "Запрос резервной копии принят."
            return user_id, "Резервная копия уже создаётся."
        if command == "/backup":
            return None
        if command == "/whoami":
            return user_id, f"Твой Telegram ID: {user_id}"
        if user_id not in self.allowed_ids:
            if command == "/start":
                return user_id, MEMBER_START
            return None
        try:
            return user_id, self.dispatch(command, args, user_id)
        except AdminError as error:
            if error.detail in ERRORS:
                return user_id, ERRORS[error.detail]
            if error.status == 404:
                return user_id, "Аккаунт не найден."
            if error.status in (401, 403):
                return user_id, "Проверь служебный аккаунт бота и его права в L0reVPN."
            return user_id, "API не выполнил запрос. Проверь состояние аккаунта перед повтором."
        except (httpx.HTTPError, KeyError, TypeError, ValueError):
            return user_id, "Связь с API прервалась. Проверь состояние аккаунта перед повтором."

    def report_recipients(self):
        return [self.node_owner] if self.node_owner else sorted(self.allowed_ids)

    def report_message(self, report):
        created = datetime.fromisoformat(report["created_at"]).astimezone(self.tz)
        platform = PLATFORMS.get(report["platform"], report["platform"])
        version = f" {report['app_version']}" if report.get("app_version") else ""
        head = (
            f"Отчёт о проблеме\n"
            f"Аккаунт: {report['login'][:100]}\n"
            f"Приложение: {platform}{version}\n"
            f"Время: {created:%d.%m.%Y %H:%M} ({self.tz.key})"
        )
        if report.get("comment"):
            head += f"\nКомментарий: {report['comment'][:1000]}"
        details = report["details"]
        full = f"{head}\n\n{details}"
        if len(full) <= TEXT_LIMIT:
            return full, None
        return head + "\n\nПодробности в файле.", details.encode("utf-8")

    def deliver_reports(self, telegram):
        """Forward pending app reports. A report is marked delivered once one administrator got it."""
        try:
            reports = self.admin.call("GET", "/reports", params={"pending": "true", "limit": 10}) or []
        except (AdminError, httpx.HTTPError, KeyError, TypeError, ValueError):
            LOG.warning("Could not load problem reports")
            return
        for report in reports:
            try:
                text, attachment = self.report_message(report)
            except (KeyError, TypeError, ValueError):
                LOG.warning("Skipping a malformed problem report")
                continue
            delivered = False
            for chat_id in self.report_recipients():
                try:
                    telegram.send(chat_id, text)
                    if attachment is not None:
                        created = report["created_at"][:10]
                        telegram.send_document(chat_id, f"report-{report['login'][:40]}-{created}.txt", attachment)
                    delivered = True
                except (httpx.HTTPError, ValueError, KeyError):
                    LOG.warning("A problem report could not be delivered to an administrator")
            if not delivered:
                return
            try:
                self.admin.call("POST", f"/reports/{report['id']}/delivered")
            except (AdminError, httpx.HTTPError, KeyError, TypeError, ValueError):
                LOG.warning("Could not mark a problem report as delivered")
                return

    def watch_api(self, telegram, check=None, now=None):
        """Warn the administrators when an address that DNS gives for the API does not reach this server."""
        if not self.api_host:
            return
        from .dns_watch import check as default_check
        failing, checked = (check or default_check)(self.api_host)
        now = time.monotonic() if now is None else now
        failing = tuple(sorted(failing))
        if failing:
            if failing == self.api_alert and now - self.api_alerted_at < API_ALERT_REPEAT:
                return
            text = (
                f"⚠️ API L0reVPN не отвечает по адресу из DNS: {', '.join(failing)}\n"
                f"Хост: {self.api_host}\n"
                "Приложения, которые идут по этому адресу, не могут войти и подключиться. "
                "Новые версии клиентов попробуют и запасные адреса, старые — нет.\n\n"
                "Что сделать: поправь A/AAAA-запись у хостера на текущий IP сервера "
                "и проверь deploy/api-endpoints.txt в репозитории."
            )
        elif self.api_alert:
            text = f"✅ API снова отвечает по всем адресам из DNS: {', '.join(checked)}"
        else:
            return
        delivered = False
        for chat_id in self.report_recipients():
            try:
                telegram.send(chat_id, text)
                delivered = True
            except (httpx.HTTPError, ValueError, KeyError):
                LOG.warning("An API address alert could not be delivered")
        if delivered:
            self.api_alert = failing or None
            self.api_alerted_at = now

    def dispatch(self, command, args, user_id):
        if command in ("/start", "/help"):
            return HELP + ("\n/addserver — установить VPN-узел через SSH\n/cancel — отменить ввод"
                           if self.enrollment and user_id == self.node_owner else "")
        if command == "/users" and len(args) <= 1:
            return self.users(args[0] if args else "")
        if command == "/servers" and not args:
            return self.servers()
        if command in ("/checkserver", "/delserver"):
            return self.server_command(command, " ".join(args), user_id)
        if command == "/limit":
            return self.set_limit(args)
        if command == "/confirmdelete":
            return self.confirm_delete(args, user_id)
        if command == "/create" and len(args) == 1:
            password = secrets.token_urlsafe(18)
            user = self.admin.call("POST", "/users", data={"login": args[0], "password": password})
            return self.credentials(user["login"], password)
        if command == "/vip" and len(args) == 2:
            return self.set_vip(*args)
        if (command in ACTIONS or command in ("/unvip", "/password")) and len(args) == 1:
            user = self.admin.find_user(args[0])
            return self.change_account(command, user)
        return HELP

    def change_account(self, command, user):
        path = f"/users/{user['id']}"
        if command == "/password":
            password = secrets.token_urlsafe(18)
            self.admin.call("PATCH", path, data={"password": password})
            return self.credentials(user["login"], password)
        if command == "/unvip":
            self.admin.call("DELETE", path + "/vip")
            return f"VIP отозван: {user['login']}."
        action, label = ACTIONS[command]
        self.admin.call("POST", f"{path}/{action}")
        return f"{label}: {user['login']}."

    @staticmethod
    def credentials(login, password):
        return f"Логин: {login}\nПароль: {password}"

    def users(self, search):
        users = self.admin.call("GET", "/users", params={"search": search[:100], "limit": 20})
        if not users:
            return "Аккаунтов нет."
        lines = []
        for user in users:
            expiry = user.get("expires_at")
            until = ""
            if expiry:
                local = datetime.fromisoformat(expiry).astimezone(self.tz)
                until = f" до {local:%d.%m.%Y %H:%M}"
            status = {"active": "активен", "blocked": "заблокирован", "deleted": "удалён"}[user["status"]]
            vip = {
                "active": "активен", "expired": "истёк", "pending": "ожидает",
                "cancelled": "отозван", "suspended": "приостановлен",
            }.get(user["vip_status"], user["vip_status"])
            lines.append(f"{user['login'][:100]} · {status} · VIP {vip}{until}")
        if len(users) == 20:
            lines.append("Для точного поиска: /users логин")
        return "\n".join(lines)

    def servers(self):
        servers = self.admin.call("GET", "/servers", params={"limit": 20})
        if not servers:
            return "VPN-узлов пока нет."
        return "\n".join(self.server_status(server) for server in servers)

    @staticmethod
    def server_status(server):
        status = SERVER_STATUSES.get(server["status"], server["status"])
        protocol = "AmneziaWG" if server.get("protocol") == "amneziawg" else "WireGuard"
        traffic = server.get("vpn_traffic_bps")
        users = server.get("active_users")
        limit = server.get("max_users")
        people = ""
        if users is not None or limit is not None:
            people = f" · людей {users if users is not None else '—'}" + (f"/{limit}" if limit is not None else "")
        return f"{server['name'][:100]} · {protocol} · {status}{people}" + (
            f" · VPN {traffic / 1_000_000:.2f} Мбит/с" if traffic is not None else ""
        )

    def set_limit(self, args):
        usage = ("Укажи узел и число людей. Например:\n/limit LoreVPN-HK 20 — не больше 20 одновременно\n"
                 "/limit LoreVPN-HK off — снять ограничение")
        if len(args) < 2:
            return usage
        raw = args[-1].casefold()
        if raw in ("off", "0", "нет", "-"):
            limit = None
        elif raw.isdigit() and 1 <= int(raw) <= 10000:
            limit = int(raw)
        else:
            return usage
        matches = self.admin.find_servers(" ".join(args[:-1]))
        if not matches:
            return "VPN-узел не найден. Посмотри список через /servers."
        if len(matches) > 1:
            choices = "\n".join(f"{row['name']} · {row['hostname']} · {row['id']}" for row in matches[:8])
            return f"Найдено несколько узлов. Повтори команду с ID нужного узла.\n{choices}"
        server = self.admin.call("POST", f"/servers/{matches[0]['id']}/limit", data={"max_users": limit})
        if limit is None:
            return f"Ограничение снято: {server['name']}.\n" + self.server_status(server)
        return (f"{server['name']}: не больше {limit} человек одновременно. Уже подключённые остаются, "
                f"новых сверх лимита приложение попросит выбрать другой узел.\n" + self.server_status(server))

    def server_command(self, command, identifier, user_id):
        if command == "/delserver":
            self.pending_deletions.pop(user_id, None)
        if not identifier:
            return f"Укажи название, IP или ID узла. Например {command} LoreVPN-01."
        matches = self.admin.find_servers(identifier)
        if not matches:
            return "VPN-узел не найден. Посмотри список через /servers."
        if len(matches) > 1:
            choices = "\n".join(f"{row['name']} · {row['hostname']} · {row['id']}" for row in matches[:8])
            return f"Найдено несколько узлов. Повтори команду с ID нужного узла.\n{choices}"
        server = matches[0]
        if command == "/checkserver":
            result = self.admin.call("POST", f"/servers/{server['id']}/health-check")
            agent_time = result["ping_ms"]
            return self.server_status(result) + (f" · проверка агента {agent_time} мс" if agent_time is not None else "")
        code = secrets.token_hex(4)
        self.pending_deletions[user_id] = PendingDeletion(server, code, time.monotonic() + 120)
        return (
            f"Удалить {server['name']} ({server['hostname']}) из каталога и завершить VPN-сеансы на нём?\n"
            f"Подтверди командой /confirmdelete {code} в течение 2 минут."
        )

    def confirm_delete(self, args, user_id):
        pending = self.pending_deletions.get(user_id)
        if not pending or pending.deadline <= time.monotonic():
            self.pending_deletions.pop(user_id, None)
            return "Запроса на удаление нет или он истёк. Используй /delserver."
        if len(args) != 1 or args[0] != pending.code:
            return "Проверь код из сообщения для подтверждения удаления."
        installer = self.enrollment.installer if self.enrollment else None
        if installer and not installer.busy.acquire(blocking=False):
            return "Сейчас устанавливается VPN-узел. Повтори после завершения установки."
        try:
            path = f"/servers/{pending.server['id']}"
            current = self.admin.call("GET", path)
            fields = ("name", "hostname", "current_ip", "wireguard_port", "public_key")
            if any(current[field] != pending.server[field] for field in fields):
                self.pending_deletions.pop(user_id, None)
                return "Параметры узла изменились. Снова запроси удаление через /delserver."
            self.admin.call("DELETE", path)
            self.pending_deletions.pop(user_id, None)
            if installer:
                try:
                    installer.forget(current["id"])
                except OSError:
                    LOG.warning("Could not remove the relay for a deleted node")
            return f"Узел {current['name']} удалён из каталога."
        finally:
            if installer:
                installer.busy.release()

    def set_vip(self, login, raw_date):
        now = datetime.now(timezone.utc)
        try:
            end = date.fromisoformat(raw_date)
            if raw_date != end.isoformat():
                raise ValueError
            expires_at = datetime.combine(end + timedelta(days=1), day_time.min, self.tz)
        except (ValueError, OverflowError):
            return "Укажи дату в формате ГГГГ-ММ-ДД."
        if expires_at <= now:
            return "Укажи сегодняшнюю или будущую дату."
        user = self.admin.find_user(login)
        starts_at = now
        if user["vip_status"] == "active" and user.get("starts_at"):
            starts_at = datetime.fromisoformat(user["starts_at"])
        self.admin.call("POST", f"/users/{user['id']}/vip", data={
            "starts_at": starts_at.isoformat(),
            "expires_at": expires_at.isoformat(),
            "status": "active",
        })
        return f"VIP для {user['login']} действует по {end:%d.%m.%Y} включительно ({self.tz.key})."


class TelegramApi:
    def __init__(self, client):
        self.client = client

    def call(self, method, payload):
        response = self.client.post(method, json=payload)
        response.raise_for_status()
        result = response.json()
        if not result.get("ok"):
            raise ValueError("telegram_error")
        return result["result"]

    def updates(self, offset):
        return self.call("getUpdates", {"offset": offset, "timeout": 25, "allowed_updates": ["message"]})

    def send(self, chat_id, message):
        self.call("sendMessage", {"chat_id": chat_id, "text": message})

    def send_document(self, chat_id, filename, content):
        response = self.client.post("sendDocument", data={"chat_id": str(chat_id)},
                                    files={"document": (filename, content, "text/plain")})
        response.raise_for_status()
        if not response.json().get("ok"):
            raise ValueError("telegram_error")

    def delete(self, chat_id, message_id):
        if self.call("deleteMessage", {"chat_id": chat_id, "message_id": message_id}) is not True:
            raise ValueError("telegram_delete_failed")


def save_offset(path, offset):
    temporary = path.with_suffix(".tmp")
    temporary.write_text(str(offset), encoding="ascii")
    temporary.replace(path)


def run(telegram, commands, offset_path):
    offset = 0
    last_update = 0
    if offset_path.exists():
        offset = int(offset_path.read_text(encoding="ascii"))
        last_update = offset_path.stat().st_mtime
    LOG.info("Telegram bot started")
    next_reports = 0.0
    next_api_check = time.monotonic() + 60
    while True:
        if time.monotonic() >= next_reports:
            next_reports = time.monotonic() + REPORT_INTERVAL
            commands.deliver_reports(telegram)
        if time.monotonic() >= next_api_check:
            next_api_check = time.monotonic() + API_WATCH_INTERVAL
            try:
                commands.watch_api(telegram)
            except Exception:  # The watchdog must never stop the bot.
                LOG.exception("API address check failed")
        if commands.enrollment:
            commands.enrollment.expire()
        # Telegram may choose a new update ID sequence after a week without updates.
        if offset and time.time() - last_update >= OFFSET_MAX_AGE:
            offset = 0
        try:
            updates = telegram.updates(offset)
        except (httpx.HTTPError, ValueError, KeyError):
            LOG.warning("Telegram polling failed. Retrying.")
            time.sleep(5)
            continue
        for update in updates:
            next_offset = update["update_id"] + 1
            if next_offset <= offset:
                continue
            # Reserve the update before mutating an account, so a restart never replays a password change.
            save_offset(offset_path, next_offset)
            offset = next_offset
            last_update = time.time()
            reply = commands.handle(update)
            if reply:
                for attempt in range(2):
                    try:
                        telegram.send(*reply)
                        break
                    except (httpx.HTTPError, ValueError, KeyError):
                        if attempt == 0:
                            time.sleep(2)
                        else:
                            LOG.warning("Telegram reply could not be delivered")


def main():
    logging.basicConfig(level=logging.INFO, format="%(levelname)s %(message)s")
    # HTTPX request URLs can contain the Telegram token.
    logging.getLogger("httpx").setLevel(logging.WARNING)
    logging.getLogger("httpcore").setLevel(logging.WARNING)
    logging.getLogger("paramiko").setLevel(logging.WARNING)
    token = os.environ.get("TELEGRAM_BOT_TOKEN", "").strip()
    if not re.fullmatch(r"[0-9]+:[A-Za-z0-9_-]+", token):
        raise SystemExit("Set TELEGRAM_BOT_TOKEN in the private bot environment file.")
    try:
        admin_ids = {int(value.strip()) for value in os.getenv("TELEGRAM_ADMIN_IDS", "").split(",") if value.strip()}
        if any(value <= 0 for value in admin_ids):
            raise ValueError
    except ValueError:
        raise SystemExit("TELEGRAM_ADMIN_IDS must contain comma-separated positive Telegram user IDs.") from None
    raw_owner = os.getenv("TELEGRAM_OWNER_ID", "").strip()
    if raw_owner and (not raw_owner.isascii() or not raw_owner.isdigit() or int(raw_owner) not in admin_ids):
        raise SystemExit("TELEGRAM_OWNER_ID must be a positive ID from TELEGRAM_ADMIN_IDS.")
    node_owner = int(raw_owner) if raw_owner else None
    login, password = os.getenv("TELEGRAM_API_LOGIN", ""), os.getenv("TELEGRAM_API_PASSWORD", "")
    if not login or not password:
        raise SystemExit("Set TELEGRAM_API_LOGIN and TELEGRAM_API_PASSWORD.")
    tz = ZoneInfo(os.getenv("TELEGRAM_TIMEZONE", "Europe/Moscow"))
    offset_path = Path("/var/lib/lorevpn-bot/offset")
    with (
        httpx.Client(base_url=f"https://api.telegram.org/bot{token}/", timeout=35) as bot_client,
        httpx.Client(base_url="http://backend:8000", timeout=10, trust_env=False) as admin_client,
    ):
        telegram = TelegramApi(bot_client)
        enrollment = None
        installer = None
        try:
            if os.getenv("TELEGRAM_NODE_SETUP") == "1":
                from .node_setup import EnrollmentFlow, Provisioner

                @contextmanager
                def installer_api():
                    with httpx.Client(base_url="http://backend:8000", timeout=15, trust_env=False) as client:
                        yield AdminApi(client, login, password)

                installer = Provisioner(offset_path.parent, Path("/opt/lorevpn-node"), installer_api)
                enrollment = EnrollmentFlow(installer, telegram)
            from .telegram_backup import BackupManager
            effective_owner = node_owner or (next(iter(admin_ids)) if len(admin_ids) == 1 else None)
            commands = BotCommands(AdminApi(admin_client, login, password), admin_ids, tz, enrollment, effective_owner,
                                   backup_manager=BackupManager(telegram) if effective_owner else None)
            commands.api_host = os.getenv("VPN_API_HOST", "").strip()
            run(telegram, commands, offset_path)
        finally:
            if installer is not None:
                installer.close()


def stop_bot(_signum, _frame):
    raise SystemExit(0)


if __name__ == "__main__":
    signal.signal(signal.SIGTERM, stop_bot)
    main()
