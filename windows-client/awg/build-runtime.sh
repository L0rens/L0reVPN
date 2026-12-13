#!/usr/bin/env bash
set -euo pipefail
[[ $# == 1 ]] || { echo 'Usage: build-runtime.sh <output-directory>' >&2; exit 2; }
root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
mkdir -p "$1"
output=$(cd -- "$1" && pwd)
scratch=$(mktemp -d)
trap 'rm -rf -- "$scratch"' EXIT
commit=e90531d15802cb976773f3b63443bc281f738ca3
mkdir "$scratch/source"
curl -fsSL --retry 2 "https://codeload.github.com/amnezia-vpn/amneziawg-windows/tar.gz/$commit" |
    tar -xz --strip-components=1 -C "$scratch/source"
cp "$root/service-main.go" "$scratch/source/main.go"
(cd "$scratch/source" && GOOS=windows GOARCH=amd64 CGO_ENABLED=0 go build -buildvcs=false -trimpath -ldflags '-H=windowsgui' -o "$output/lorevpn-awg-service.exe" .)
curl -fsSL --retry 2 -o "$scratch/wintun.zip" https://www.wintun.net/builds/wintun-0.14.1.zip
printf '%s  %s\n' 07c256185d6ee3652e09fa55c0b673e2624b565e02c4b9091c79ca7d2f24ef51 "$scratch/wintun.zip" | sha256sum -c -
unzip -p "$scratch/wintun.zip" wintun/bin/amd64/wintun.dll > "$output/wintun.dll"
unzip -p "$scratch/wintun.zip" wintun/LICENSE.txt > "$output/wintun-LICENSE.txt"
curl -fsSL --retry 2 -o "$scratch/awg.zip" https://github.com/amnezia-vpn/amneziawg-tools/releases/download/v3.1.20260812/windows-amneziawg-tools.zip
printf '%s  %s\n' 72814f64d818065b3063da4b052661cd48b25b1e6f1fd35c4165939134b02f7a "$scratch/awg.zip" | sha256sum -c -
unzip -p "$scratch/awg.zip" windows-amneziawg-tools/x64/awg.exe > "$output/awg.exe"
test -s "$output/awg.exe"
cp "$scratch/source/README.md" "$output/amneziawg-windows-NOTICE.md"
cat > "$output/SOURCE.txt" <<MANIFEST
AmneziaWG source and licenses
https://github.com/amnezia-vpn/amneziawg-windows/tree/$commit
https://github.com/amnezia-vpn/amneziawg-tools/tree/v3.1.20260812
https://www.wintun.net/
MANIFEST
