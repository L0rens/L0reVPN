import base64
import hashlib
import json
import os
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import httpx
from fastapi.testclient import TestClient

from app import updates
from app.main import app


def release(files, version="1.2.3", corrupt=False):
    package = os.urandom(150_000)
    parts = {"windows-part-00.bin": package[:100_000], "windows-part-01.bin": package[100_000:]}
    payload = {"version": version, "size": len(package), "sha256": hashlib.sha256(package).hexdigest(),
               "parts": list(parts)}
    files["windows-update.json"] = json.dumps({
        "payload": base64.b64encode(json.dumps(payload).encode()).decode(),
        "signature": base64.b64encode(b"signature").decode(),
    }).encode()
    if corrupt:
        parts["windows-part-01.bin"] = b"x" + parts["windows-part-01.bin"][1:]
    files.update(parts)
    return package


class UpdateMirror(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)
        environment = patch.dict(os.environ, {"UPDATE_MIRROR_DIR": str(self.root),
                                              "UPDATE_SOURCE": "https://github.test/L0rens/L0reVPN/releases"})
        environment.start()
        self.addCleanup(environment.stop)
        self.files = {}
        self.requested = []

        def serve(request):
            self.requested.append(request.url.path)
            name = request.url.path.rsplit("/", 1)[-1]
            if "/latest/download/" not in request.url.path or name not in self.files:
                return httpx.Response(404)
            return httpx.Response(200, content=self.files[name])

        self.client = httpx.Client(transport=httpx.MockTransport(serve))
        self.addCleanup(self.client.close)

    def test_mirrors_a_release_and_serves_it(self):
        package = release(self.files)
        self.assertTrue(updates.sync_channel(self.client, "windows"))
        self.assertFalse(updates.sync_channel(self.client, "windows"))
        api = TestClient(app)
        manifest = api.get("/updates/windows/windows-update.json")
        self.assertEqual(manifest.status_code, 200)
        self.assertEqual(manifest.content, self.files["windows-update.json"])
        self.assertEqual(manifest.headers["cache-control"], "no-cache")
        joined = b"".join(api.get(f"/updates/windows/windows-part-0{index}.bin").content for index in range(2))
        self.assertEqual(joined, package)
        self.assertEqual(api.get("/updates/windows/..%2Fsecret.json").status_code, 404)
        self.assertEqual(api.get("/updates/ios/windows-update.json").status_code, 422)
        self.assertEqual(api.get("/updates/linux/linux-update.json").status_code, 404)

    def test_keeps_the_old_release_when_a_download_does_not_match(self):
        release(self.files, "1.2.3")
        updates.sync_channel(self.client, "windows")
        old = (self.root / "windows" / "windows-update.json").read_bytes()
        self.files.clear()
        release(self.files, "1.2.4", corrupt=True)
        with self.assertRaises(ValueError):
            updates.sync_channel(self.client, "windows")
        self.assertEqual((self.root / "windows" / "windows-update.json").read_bytes(), old)
        self.assertEqual([path.name for path in self.root.iterdir()], ["windows"])

    def test_rejects_unsafe_part_names(self):
        payload = {"version": "1.0.0", "size": 10, "sha256": "0" * 64, "parts": ["../../etc/passwd"]}
        manifest = json.dumps({"payload": base64.b64encode(json.dumps(payload).encode()).decode(),
                               "signature": "c2ln"}).encode()
        with self.assertRaises(ValueError):
            updates.release_of(manifest)

    def test_sync_all_survives_an_unreachable_source(self):
        updates.sync_all(self.client)
        self.assertFalse((self.root / "windows").exists())
