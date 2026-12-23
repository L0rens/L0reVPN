#!/usr/bin/env bash
set -euo pipefail

[[ $(id -u) == 0 ]] || { echo "Run the uninstaller as root." >&2; exit 1; }
systemctl disable --now lorevpn-broker.service
rm -f -- /etc/systemd/system/lorevpn-broker.service /usr/local/libexec/lorevpn-broker /usr/local/bin/lorevpn /usr/local/bin/lorevpn-direct
rm -f -- /etc/systemd/system/lorevpn-broker.service.d/desktop-access.conf /etc/lorevpn/desktop.env /usr/local/libexec/lorevpn-broker-access
rm -f -- /usr/local/share/applications/lorevpn.desktop /usr/local/share/icons/hicolor/{32x32,256x256}/apps/lorevpn.png
rm -rf -- /opt/lorevpn /run/lorevpn
systemctl daemon-reload
