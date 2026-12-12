"""Private Telegram administration for L0reVPN."""
import logging
import os
import re
import secrets
import time
from contextlib import contextmanager
from datetime import date, datetime, time as day_time, timedelta, timezone
from pathlib import Path
from zoneinfo import ZoneInfo

import httpx

LOG = logging.getLogger(__name__)
ADMIN_ROOT = "/admin"
OFFSET_MAX_AGE = timedelta(days=6).total_seconds()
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
/whoami — показать свой Telegram ID"""
ERRORS = {
    "login_in_use": "Этот логин уже занят. Для смены пароля используй /password.",
    "user_deleted": "Аккаунт удалён.",
    "cannot_disable_self": "Служебный аккаунт бота нельзя заблокировать.",
    "invalid_input": "Проверь данные. Для нового аккаунта логин должен содержать 3–64 символа: латиницу, цифры, точку, подчёркивание или дефис.",
}
ACTIONS = {
    "/block": ("block", "Аккаунт заблокирован"),
    "/unblock": ("unblock", "Блокировка снята"),
    "/disconnect": ("disconnect", "VPN-сессии завершены"),
}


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


class BotCommands:
    def __init__(self, admin, allowed_ids, tz, enrollment=None):
        self.admin = admin
        self.allowed_ids = allowed_ids
        self.tz = tz
        self.enrollment = enrollment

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
        if self.enrollment and user_id in self.allowed_ids:
            reply = self.enrollment.handle(user_id, message)
            if reply:
                return user_id, reply
        parts = text.split()
        if not parts or not parts[0].startswith("/"):
            return None
        command, *args = parts
        command = command.split("@", 1)[0].lower()
        if command == "/whoami":
            return user_id, f"Твой Telegram ID: {user_id}"
        if user_id not in self.allowed_ids:
            if command == "/start":
                return user_id, MEMBER_START
            return None
        try:
            return user_id, self.dispatch(command, args)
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

    def dispatch(self, command, args):
        if command in ("/start", "/help"):
            return HELP + ("\n/addserver — установить VPN-узел через SSH\n/cancel — отменить ввод" if self.enrollment else "")
        if command == "/users" and len(args) <= 1:
            return self.users(args[0] if args else "")
        if command == "/servers" and not args:
            return self.servers()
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
        lines = []
        for server in servers:
            status = {"online": "в сети", "offline": "недоступен", "maintenance": "обслуживание",
                      "disabled": "отключён"}.get(server["status"], server["status"])
            load = server["load_percent"]
            lines.append(f"{server['name'][:100]} · {status}" + (f" · {load}% нагрузки" if load is not None else ""))
        return "\n".join(lines)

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
    while True:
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
        if os.getenv("TELEGRAM_NODE_SETUP") == "1":
            from .node_setup import EnrollmentFlow, Provisioner

            @contextmanager
            def installer_api():
                with httpx.Client(base_url="http://backend:8000", timeout=15, trust_env=False) as client:
                    yield AdminApi(client, login, password)

            installer = Provisioner(offset_path.parent, Path("/opt/lorevpn-node"), installer_api)
            enrollment = EnrollmentFlow(installer, telegram)
        run(telegram, BotCommands(AdminApi(admin_client, login, password), admin_ids, tz, enrollment), offset_path)


if __name__ == "__main__":
    main()
