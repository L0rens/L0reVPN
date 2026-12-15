#!/usr/bin/env bash
# Writes a signed list of the API server addresses: the apps learn a new server IP without a new build.
# Usage: UPDATE_KEY_FILE=key.pem tools/sign-endpoints.sh <api-host> <out-file>
# File: {"payload": base64(json), "signature": base64(ECDSA P-256 / SHA-256, DER)}
# Payload: {"host", "serial", "addresses"}; apps accept only their own API host and a higher serial.
set -euo pipefail
[[ $# -eq 2 ]] || { echo "Usage: $0 <api-host> <out-file>" >&2; exit 2; }
host=$1 out=$2
key=${UPDATE_KEY_FILE:?Set UPDATE_KEY_FILE to the PEM private key}
[[ $host =~ ^[A-Za-z0-9.-]+$ ]] || { echo "Bad host: $host" >&2; exit 2; }
addresses=$(bash "$(dirname -- "${BASH_SOURCE[0]}")/api-addresses.sh")
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
python3 - "$host" "$addresses" "$(date +%s)" > "$work/payload.json" <<'PY'
import json, sys
host, addresses, serial = sys.argv[1:]
sys.stdout.write(json.dumps({"host": host, "serial": int(serial), "addresses": addresses.split("|")},
                            separators=(",", ":")))
PY
openssl dgst -sha256 -sign "$key" -out "$work/payload.sig" "$work/payload.json"
printf '{"payload":"%s","signature":"%s"}' \
    "$(base64 -w0 "$work/payload.json")" "$(base64 -w0 "$work/payload.sig")" > "$out"
echo "Signed $out:"; cat "$work/payload.json"; echo
