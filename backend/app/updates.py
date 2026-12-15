"""Mirror of the app updates on our own server.

GitHub is blocked in Russia, so clients there cannot download updates from the GitHub releases. The API
server copies the signed manifests and parts of the latest releases and serves them under /api/updates/.
The server does not need to be trusted: every client checks the manifest's ECDSA signature and the SHA-256
of the joined parts before installing anything.
"""
import asyncio
import base64
import hashlib
import json
import logging
import os
import re
import secrets
import shutil
from pathlib import Path
from typing import Literal

import httpx
from fastapi import APIRouter, HTTPException
from fastapi.responses import FileResponse

logger = logging.getLogger(__name__)
router = APIRouter()

CHANNELS = {
    "windows": ("latest/download", "windows-update.json"),
    "linux": ("download/linux-latest", "linux-update.json"),
    "android": ("download/android-latest", "android-update.json"),
    # Signed list of the API server's addresses (deploy/api-endpoints.txt): no parts, only the manifest.
    "endpoints": ("download/api-endpoints", "api-endpoints.json"),
}
MANIFEST_LIMIT = 16 * 1024
RELEASE_LIMIT = 320 * 1024 * 1024
INTERVAL = int(os.getenv("UPDATE_MIRROR_INTERVAL", "600"))
PART = re.compile(r"^[a-z0-9][a-z0-9-]{0,80}\.bin$")
FILE = re.compile(r"^[a-z0-9][a-z0-9-]{0,80}\.(bin|json)$")


def mirror_root():
    return Path(os.getenv("UPDATE_MIRROR_DIR", "/var/lib/lorevpn-updates"))


def source():
    return os.getenv("UPDATE_SOURCE", "https://github.com/L0rens/L0reVPN/releases").rstrip("/")


def enabled():
    return os.getenv("UPDATE_MIRROR", "1") != "0"


def download(client, url, target, limit, digest=None):
    size = 0
    with client.stream("GET", url) as response:
        response.raise_for_status()
        with open(target, "wb") as output:
            for chunk in response.iter_bytes(1 << 16):
                size += len(chunk)
                if size > limit:
                    raise ValueError("update_too_large")
                if digest is not None:
                    digest.update(chunk)
                output.write(chunk)
    return size


def release_of(manifest):
    signed = json.loads(manifest)
    payload = json.loads(base64.b64decode(signed["payload"], validate=True))
    base64.b64decode(signed["signature"], validate=True)
    parts = payload["parts"]
    if (not isinstance(parts, list) or not 0 < len(parts) <= 16 or len(set(parts)) != len(parts)
            or not all(isinstance(part, str) and PART.match(part) for part in parts)
            or not isinstance(payload["size"], int) or not 0 < payload["size"] <= RELEASE_LIMIT
            or not re.fullmatch(r"[0-9a-f]{64}", payload["sha256"])):
        raise ValueError("invalid_manifest")
    return payload


def endpoints_of(manifest):
    signed = json.loads(manifest)
    payload = json.loads(base64.b64decode(signed["payload"], validate=True))
    base64.b64decode(signed["signature"], validate=True)
    addresses = payload["addresses"]
    if (not isinstance(payload["host"], str) or not isinstance(payload["serial"], int) or payload["serial"] <= 0
            or not isinstance(addresses, list) or not 0 < len(addresses) <= 8
            or not all(isinstance(address, str) and len(address) <= 45 for address in addresses)):
        raise ValueError("invalid_endpoints")
    return payload


def sync_channel(client, channel):
    """Copies one release if it changed. Returns True when a new release was mirrored."""
    path, manifest_name = CHANNELS[channel]
    base = f"{source()}/{path}/"
    root = mirror_root()
    root.mkdir(parents=True, exist_ok=True)
    staging = root / f".{channel}-{secrets.token_hex(6)}"
    staging.mkdir()
    try:
        download(client, base + manifest_name, staging / manifest_name, MANIFEST_LIMIT)
        manifest = (staging / manifest_name).read_bytes()
        current = root / channel
        if (current / manifest_name).is_file() and (current / manifest_name).read_bytes() == manifest:
            return False
        if channel == "endpoints":
            endpoints_of(manifest)
            release = {"parts": [], "size": 0, "sha256": hashlib.sha256(b"").hexdigest(), "version": "endpoints"}
        else:
            release = release_of(manifest)
        digest = hashlib.sha256()
        size = 0
        for part in release["parts"]:
            size += download(client, base + part, staging / part, release["size"] - size, digest)
        if size != release["size"] or digest.hexdigest() != release["sha256"]:
            raise ValueError("release_does_not_match_manifest")
        # Swap the whole directory, so a manifest is never served next to parts of another release.
        previous = root / f".{channel}-old-{secrets.token_hex(6)}"
        if current.exists():
            current.rename(previous)
        staging.rename(current)
        shutil.rmtree(previous, ignore_errors=True)
        logger.info("Mirrored %s update %s", channel, release.get("version"))
        return True
    finally:
        shutil.rmtree(staging, ignore_errors=True)


def sync_all(client=None):
    own = client is None
    client = client or httpx.Client(follow_redirects=True, timeout=httpx.Timeout(30, read=120))
    try:
        for channel in CHANNELS:
            try:
                sync_channel(client, channel)
            except (httpx.HTTPError, OSError, ValueError, KeyError, TypeError) as error:
                logger.warning("Could not mirror the %s update: %s", channel, type(error).__name__)
    finally:
        if own:
            client.close()


async def mirror_updates():
    await asyncio.sleep(5)
    while True:
        await asyncio.to_thread(sync_all)
        await asyncio.sleep(INTERVAL)


@router.get("/updates/{channel}/{name}", include_in_schema=False)
def update_file(channel: Literal["windows", "linux", "android", "endpoints"], name: str):
    if not FILE.match(name):
        raise HTTPException(404, "not_found")
    path = mirror_root() / channel / name
    if not path.is_file():
        raise HTTPException(404, "not_found")
    manifest = name.endswith(".json")
    return FileResponse(path, media_type="application/json" if manifest else "application/octet-stream",
                        headers={"Cache-Control": "no-cache"})
