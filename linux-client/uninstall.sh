#!/usr/bin/env bash
set -euo pipefail

[[ $(id -u) == 0 ]] || { echo "Run the uninstaller as root." >&2; exit 1; }
systemctl disable --now lorevpn-broker.service
rm -f -- /etc/systemd/system/lorevpn-broker.service /usr/local/libexec/lorevpn-broker /usr/local/bin/lorevpn
rm -rf -- /opt/lorevpn /run/lorevpn
systemctl daemon-reload
