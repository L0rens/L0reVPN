#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
bash prepare.sh
cmake -S . -B build/native -G Ninja -DCMAKE_BUILD_TYPE=Release -DAMNEZIA="$PWD/build/amnezia-client"
cmake --build build/native --parallel 3
build/native/lore-amnezia --self-test
export LORE_TEST_AMNEZIA_PARSER="$PWD/build/native/lore-amnezia"
dotnet test ../windows-client/Tests -c Release
dotnet publish ../windows-client/App -c Release -o "$PWD/build/app" \
    -p:VpnApiUrl=https://dac3bd1e7d9350b4.c30.vm.mydomain.zone -p:VpnApiRelayIp=13.140.195.236
touch build/app/lore-amnezia.enabled
