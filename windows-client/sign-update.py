#!/usr/bin/env python3
"""Sign the setup manifest published alongside the Windows installer chunks."""

import argparse
import base64
import hashlib
import json
import re
import subprocess
from pathlib import Path


parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("version")
parser.add_argument("key", type=Path)
parser.add_argument("setup_directory", type=Path)
args = parser.parse_args()
if not re.fullmatch(r"\d+\.\d+\.\d+(?:\.\d+)?", args.version):
    parser.error("Use a three- or four-part version.")

manifest = json.loads((args.setup_directory / "manifest.json").read_text())
digest = hashlib.sha256()
size = 0
for part in manifest["parts"]:
    if not re.fullmatch(r"[a-z0-9][a-z0-9-]{0,80}\.bin", part):
        parser.error(f"Invalid installer part: {part}")
    with (args.setup_directory / part).open("rb") as source:
        while chunk := source.read(1024 * 1024):
            size += len(chunk)
            digest.update(chunk)
if digest.hexdigest() != manifest["sha256"]:
    parser.error("The installer chunks do not match manifest.json.")

payload = json.dumps({
    "version": args.version, "size": size,
    "sha256": digest.hexdigest(), "parts": manifest["parts"],
}, separators=(",", ":")).encode()
signature = subprocess.check_output(
    ["openssl", "dgst", "-sha256", "-sign", str(args.key)], input=payload)
(args.setup_directory / "windows-update.json").write_text(json.dumps({
    "payload": base64.b64encode(payload).decode(),
    "signature": base64.b64encode(signature).decode(),
}) + "\n")
