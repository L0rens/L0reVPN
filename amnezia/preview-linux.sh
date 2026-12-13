#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
[[ $(id -u) != 0 && -c /dev/net/tun && -x /opt/lorevpn/awg/amneziawg-go ]] || {
    echo 'Нужны обычная учётная запись, TUN и уже установленный L0reVPN с AmneziaWG.' >&2
    exit 1
}
for command in readelf pgrep systemd-run ip iptables ip6tables dotnet; do command -v "$command" >/dev/null; done
systemctl is-active --quiet systemd-resolved || { echo 'Требуется systemd-resolved.'; exit 1; }
if ip link show l0revpn &>/dev/null || ip link show amn0 &>/dev/null || pgrep -x -u "$(id -u)" LoreVpn >/dev/null; then
    echo 'Текущий VPN или клиент активен. Ничего не изменено.'
    exit 1
fi
id -nG | tr ' ' '\n' | grep -Fxq lorevpn || { echo 'Нужна группа lorevpn в текущем сеансе.'; exit 1; }
[[ -x build/app/LoreVpn && -f build/app/lore-amnezia.enabled ]]
build/native/lore-amnezia --self-test
dynamic=$(LC_ALL=C readelf -d build/native/lore-amnezia)
if [[ "$dynamic" == *RPATH* || "$dynamic" == *RUNPATH* ]]; then
    echo 'Для службы требуется сборка с системной Qt без пользовательских путей.'
    exit 1
fi
unit=lorevpn-amnezia-preview
if systemctl is-active --quiet "$unit"; then echo 'Служба уже запущена.'; exit 1; fi
sudo install -d -m 0755 /opt/lorevpn-amnezia-preview
sudo install -m 0755 build/native/lore-amnezia /opt/lorevpn/awg/amneziawg-go /opt/lorevpn-amnezia-preview/
sudo systemd-run --collect --unit="$unit" -p Group=lorevpn -p RuntimeDirectory=lorevpn-amnezia \
    -p RuntimeDirectoryMode=0750 -p UMask=0077 -p NoNewPrivileges=yes -p ProtectHome=yes \
    -p KillMode=mixed -p TimeoutStopSec=30 /opt/lorevpn-amnezia-preview/lore-amnezia
trap 'sudo systemctl stop "$unit" || true' EXIT
for i in {1..50}; do
    if [[ -S /run/lorevpn-amnezia/daemon.socket ]]; then
        build/app/LoreVpn
        exit 0
    fi
    sleep .1
done
echo 'Служба не запустилась.' >&2
exit 1
