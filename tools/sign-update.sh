#!/usr/bin/env bash
# Splits a release file into parts and writes a signed update manifest next to them.
# Usage: UPDATE_KEY_FILE=key.pem tools/sign-update.sh <file> <version> <manifest.json> <out-dir> [android-version-code]
# Manifest: {"payload": base64(json), "signature": base64(ECDSA P-256 / SHA-256, DER)}
# Payload:  {"version", "size", "sha256", "parts"[, "code"]}; clients join the parts and check size and SHA-256.
set -euo pipefail
[[ $# -ge 4 ]] || { echo "Usage: $0 <file> <version> <manifest.json> <out-dir> [version-code]" >&2; exit 2; }
file=$1 version=$2 manifest=$3 out=$4 code=${5:-}
key=${UPDATE_KEY_FILE:?Set UPDATE_KEY_FILE to the PEM private key}
[[ $manifest =~ ^[a-z0-9-]+\.json$ ]] || { echo "Bad manifest name: $manifest" >&2; exit 2; }
[[ $version =~ ^[0-9]+(\.[0-9]+){1,3}$ ]] || { echo "Bad version: $version" >&2; exit 2; }
[[ -z $code || $code =~ ^[0-9]+$ ]] || { echo "Bad version code: $code" >&2; exit 2; }
prefix="${manifest%-update.json}-part-"
mkdir -p "$out"
rm -f "$out/$prefix"*.bin "$out/$manifest"
split -b 32M -d -a 2 --additional-suffix=.bin "$file" "$out/$prefix"
parts=$(cd "$out" && ls "$prefix"*.bin | python3 -c 'import json,sys; print(json.dumps(sys.stdin.read().split()))')
size=$(stat -c %s "$file")
sha=$(sha256sum "$file" | cut -d' ' -f1)
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
python3 - "$version" "$size" "$sha" "$parts" "$code" > "$work/payload.json" <<'PY'
import json, sys
version, size, sha, parts, code = sys.argv[1:]
payload = {"version": version, "size": int(size), "sha256": sha, "parts": json.loads(parts)}
if code:
    payload["code"] = int(code)
sys.stdout.write(json.dumps(payload, separators=(",", ":")))
PY
openssl dgst -sha256 -sign "$key" -out "$work/payload.sig" "$work/payload.json"
printf '{"payload":"%s","signature":"%s"}' \
    "$(base64 -w0 "$work/payload.json")" "$(base64 -w0 "$work/payload.sig")" > "$out/$manifest"
echo "Signed $manifest:"; cat "$work/payload.json"; echo
