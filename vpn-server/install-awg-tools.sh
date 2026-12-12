#!/usr/bin/env bash
set -euo pipefail
[[ $(dpkg --print-architecture) == amd64 ]] || { echo 'AWG node installer requires Ubuntu amd64.' >&2; exit 1; }
source_dir=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
[[ -f "$source_dir/amneziawg-go" ]] || { echo 'AmneziaWG userspace binary missing.' >&2; exit 1; }
apt-get install -y --no-install-recommends curl ca-certificates unzip libmnl0
scratch=$(mktemp -d)
trap 'rm -rf -- "$scratch"' EXIT
archive="$scratch/tools.zip"
curl -fsSL --retry 2 -o "$archive" https://github.com/amnezia-vpn/amneziawg-tools/releases/download/v3.1.20260812/ubuntu-22.04-amneziawg-tools.zip
printf '%s  %s\n' 919e9d0a367c7c72f9c16b7d0a9e4840b943628353b2210a33cb4b582785ba56 "$archive" | sha256sum -c -
unzip -q "$archive" -d "$scratch"
install -m 0755 "$source_dir/amneziawg-go" "$scratch/ubuntu-22.04-amneziawg-tools/awg" "$scratch/ubuntu-22.04-amneziawg-tools/awg-quick" /usr/local/bin/
/usr/local/bin/awg --version
