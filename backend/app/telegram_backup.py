"""Owner-only encrypted disaster recovery backups for the L0reVPN Telegram bot.

Creates a consistent PostgreSQL custom-format dump and packages application
configuration + bot state, without access to the Docker socket or SSH nodes.
"""
import logging
import os
import subprocess
import tempfile
import threading
from datetime import datetime, timezone
from pathlib import Path

import pyzipper

LOG = logging.getLogger(__name__)
MAX_ARCHIVE_BYTES = 45 * 1024 * 1024
MAX_INPUT_BYTES = 160 * 1024 * 1024
EXCLUDED_DIRS = {".git", ".venv", "venv", "node_modules", "__pycache__", "build", "dist", ".gradle", ".idea", ".next", "obj", "bin"}
EXCLUDED_FILES = {".DS_Store"}
BACKUP_ROOTS = (
    (Path("/backup/project"), "project"),
    (Path("/backup/vipvpn"), "host-vipvpn"),
    (Path("/backup/wireguard"), "host-wireguard"),
    (Path("/backup/caddy-data"), "caddy-data"),
    (Path("/backup/caddy-config"), "caddy-config"),
    (Path("/var/lib/lorevpn-bot"), "telegram-state"),
)


class BackupError(Exception):
    pass


def _add_tree(archive, root, prefix, budget):
    if not root.is_dir():
        return 0
    count = 0
    for directory, dirs, filenames in os.walk(root, followlinks=False):
        dirs[:] = sorted(
            name for name in dirs
            if name not in EXCLUDED_DIRS and not (Path(directory) / name).is_symlink()
        )
        for filename in sorted(filenames):
            path = Path(directory) / filename
            if filename in EXCLUDED_FILES or path.is_symlink() or not path.is_file():
                continue
            # The bot's update cursor is ephemeral, not part of disaster recovery.
            if prefix == "telegram-state" and filename in {"offset", "offset.tmp"}:
                continue
            size = path.stat().st_size
            budget -= size
            if budget < 0:
                raise BackupError("Данные превышают лимит безопасной Telegram-выгрузки (160 МБ).")
            archive.write(path, arcname=f"{prefix}/{path.relative_to(root).as_posix()}")
            count += 1
    return count, budget


def build_archive(destination, password):
    """Write an AES-256 encrypted ZIP. Never send or store the password in Telegram."""
    if len(password) < 16:
        raise BackupError("Задай TELEGRAM_BACKUP_PASSWORD (не меньше 16 символов) в .env.telegram.")
    env = os.environ.copy()
    env["PGPASSWORD"] = env.get("POSTGRES_PASSWORD", "")
    if not env["PGPASSWORD"] or not env.get("POSTGRES_USER") or not env.get("POSTGRES_DB"):
        raise BackupError("Для резервирования БД нужны POSTGRES_USER, POSTGRES_DB и POSTGRES_PASSWORD.")
    with tempfile.TemporaryDirectory(prefix="lorevpn-dump-") as directory:
        dump = Path(directory) / "database.dump"
        try:
            subprocess.run(
                ["pg_dump", "--format=custom", "--no-owner", "--no-acl", "--file", str(dump),
                 "--host", "db", "--username", env["POSTGRES_USER"], env["POSTGRES_DB"]],
                env=env, check=True, timeout=180, capture_output=True,
            )
        except (OSError, subprocess.SubprocessError) as error:
            LOG.exception("PostgreSQL backup failed")
            raise BackupError("Не удалось выгрузить PostgreSQL. Проверь доступность БД.") from error
        os.chmod(dump, 0o600)
        budget = MAX_INPUT_BYTES - dump.stat().st_size
        if budget < 0:
            raise BackupError("Дамп PostgreSQL слишком большой для Telegram.")
        with pyzipper.AESZipFile(destination, "w", compression=pyzipper.ZIP_DEFLATED,
                                encryption=pyzipper.WZ_AES, compresslevel=6,
                                allowZip64=True) as archive:
            archive.setpassword(password.encode("utf-8"))
            archive.setencryption(pyzipper.WZ_AES, nbits=256)
            archive.write(dump, "postgresql/database.dump")
            for root, name in BACKUP_ROOTS:
                _, budget = _add_tree(archive, root, name, budget)
        if Path(destination).stat().st_size > MAX_ARCHIVE_BYTES:
            raise BackupError("Архив больше 45 МБ: Telegram Bot API не примет файл. Сделай резервную копию через SSH.")


class BackupManager:
    def __init__(self, telegram):
        self.telegram = telegram
        self.lock = threading.Lock()

    def start(self, owner_id):
        if not self.lock.acquire(blocking=False):
            return False
        threading.Thread(target=self._worker, args=(owner_id,), daemon=True).start()
        return True

    def _worker(self, owner_id):
        try:
            self.telegram.send(owner_id, "Начинаю зашифрованную резервную копию L0reVPN…")
            password = os.getenv("TELEGRAM_BACKUP_PASSWORD", "")
            with tempfile.TemporaryDirectory(prefix="lorevpn-backup-") as tmp:
                archive = Path(tmp) / ("lorevpn-" + datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%S") + ".zip")
                build_archive(archive, password)
                with archive.open("rb") as stream:
                    self.telegram.send_document(owner_id, archive.name, stream)
            self.telegram.send(owner_id, "Готово. Сохрани ZIP вне Telegram; для распаковки нужен пароль из .env.telegram.")
        except BackupError as error:
            self.telegram.send(owner_id, f"Резервная копия не создана: {error}")
        except Exception:
            LOG.exception("Telegram backup failed")
            try:
                self.telegram.send(owner_id, "Не удалось создать или отправить архив. Смотри журнал бота.")
            except Exception:
                LOG.warning("Could not report backup failure")
        finally:
            self.lock.release()
