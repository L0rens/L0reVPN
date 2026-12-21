"""Offline tests for owner-only encrypted Telegram backups."""
import io
import os
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch
from zoneinfo import ZoneInfo

import pyzipper

from app.telegram_backup import BackupError, BackupManager, build_archive
from app.telegram_bot import BotCommands


def message(text, user_id=31, chat_type="private"):
    return {"message": {"text": text, "from": {"id": user_id, "is_bot": False},
                        "chat": {"type": chat_type, "id": user_id}}}


class BackupTest(unittest.TestCase):
    def test_owner_only_private_chat(self):
        class FakeManager:
            def __init__(self):
                self.calls = []
            def start(self, owner):
                self.calls.append(owner)
                return True

        manager = FakeManager()
        commands = BotCommands(None, {31, 32}, ZoneInfo("UTC"), node_owner=31, backup_manager=manager)
        self.assertIsNone(commands.handle(message("/backup", 32)))
        self.assertIsNone(commands.handle(message("/backup", 31, "group")))
        self.assertEqual(commands.handle(message("/backup", 31)), (31, "Запрос резервной копии принят."))
        self.assertEqual(manager.calls, [31])

    def test_encrypted_archive_contains_postgres_and_config(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            (root / "project").mkdir()
            (root / "project" / ".env.production").write_text("APP_SECRET=secret\n")
            (root / "project" / ".git").mkdir()
            (root / "project" / ".git" / "ignored").write_text("ignored")
            archive = root / "backup.zip"
            def dump(argv, **kwargs):
                Path(argv[argv.index("--file") + 1]).write_bytes(b"fake-pg-dump")
            env = {"POSTGRES_USER": "vpn", "POSTGRES_DB": "vpn", "POSTGRES_PASSWORD": "fake-secret"}
            with patch.dict(os.environ, env), \
                 patch("app.telegram_backup.BACKUP_ROOTS", ((root / "project", "project"),)), \
                 patch("app.telegram_backup.subprocess.run", side_effect=dump):
                build_archive(archive, "strong-archive-password-123")
            with pyzipper.AESZipFile(archive) as zip_file:
                self.assertEqual(set(zip_file.namelist()),
                                 {"postgresql/database.dump", "project/.env.production"})
                with self.assertRaises((RuntimeError, ValueError)):
                    zip_file.read("postgresql/database.dump")
                zip_file.setpassword(b"strong-archive-password-123")
                self.assertEqual(zip_file.read("postgresql/database.dump"), b"fake-pg-dump")
                self.assertEqual(zip_file.read("project/.env.production"), b"APP_SECRET=secret\n")

    def test_rejects_missing_password_and_database_credentials(self):
        with tempfile.TemporaryDirectory() as temp:
            with self.assertRaises(BackupError):
                build_archive(Path(temp) / "backup.zip", "weak")
            with patch.dict(os.environ, {"POSTGRES_USER": "", "POSTGRES_DB": "", "POSTGRES_PASSWORD": ""}):
                with self.assertRaises(BackupError):
                    build_archive(Path(temp) / "backup.zip", "valid-long-password")


if __name__ == "__main__":
    unittest.main()
