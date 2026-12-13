#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
pin=b87c2c415072bb40be8fd2fdbd1e1e5eaddcbaea
src="$PWD/build/amnezia-client"
if [[ ! -d "$src/.git" ]]; then
    git init -q "$src"
    git -C "$src" remote add origin https://github.com/amnezia-vpn/amnezia-client.git
fi
if ! git -C "$src" rev-parse --verify HEAD >/dev/null 2>&1; then
    git -C "$src" fetch --depth=1 origin "$pin"
    git -C "$src" checkout --detach "$pin"
fi
[[ "$(git -C "$src" rev-parse HEAD)" == "$pin" ]]
if ! git -C "$src" apply --reverse --check "$PWD/lore-service.patch" 2>/dev/null; then
    git -C "$src" apply "$PWD/lore-service.patch"
fi
if [[ "${1:-}" == --full ]]; then
    git -C "$src" submodule update --init --recursive
fi
