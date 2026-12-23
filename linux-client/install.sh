#!/usr/bin/env bash
set -euo pipefail

[[ $# -eq 1 && -n "$1" && "$1" != root ]] || { echo "Usage: $0 <desktop-user>" >&2; exit 2; }
[[ $(id -u) == 0 ]] || { echo "Run the installer as root." >&2; exit 1; }
id "$1" >/dev/null
for dependency in systemctl wg setfacl; do
    command -v "$dependency" >/dev/null || { echo "Missing dependency: $dependency" >&2; exit 1; }
done
if ! { command -v wg-quick >/dev/null && command -v resolvectl >/dev/null; } && ! command -v nmcli >/dev/null; then
    echo 'Install wg-quick with systemd-resolved or NetworkManager.' >&2
    exit 1
fi
root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
[[ -x "$root/publish/lorevpn-broker" && -x "$root/publish/app/LoreVpn" ]] || {
    echo 'Build the broker and publish the desktop app before installing.' >&2
    exit 1
}
getent group lorevpn >/dev/null || groupadd --system lorevpn
usermod -aG lorevpn "$1"
install -d -m 0755 /usr/local/libexec /opt/lorevpn
install -m 0755 "$root/publish/lorevpn-broker" /usr/local/libexec/lorevpn-broker
install -m 0755 "$root/lorevpn-run" /usr/local/bin/lorevpn-run
install -m 0644 "$root/systemd/lorevpn-broker.service" /etc/systemd/system/
if [[ -d "$root/publish/awg" ]]; then
    install -d -m 0755 /opt/lorevpn/awg
    install -m 0755 "$root/publish/awg/"{awg,awg-quick,amneziawg-go} /opt/lorevpn/awg/
fi
# --remove-destination: the running client (self-update) keeps its old files, no "Text file busy".
cp -r --preserve=mode --remove-destination "$root/publish/app/." /opt/lorevpn/
# A build can inherit a private umask. The desktop user needs to read and run it.
chmod -R a+rX,go-w /opt/lorevpn
ln -sfn /opt/lorevpn/LoreVpn /usr/local/bin/lorevpn
install -d -m 0755 /usr/local/share/applications /usr/local/share/icons/hicolor/{32x32,256x256}/apps
install -m 0644 "$root/publish/app/icon-32.png" /usr/local/share/icons/hicolor/32x32/apps/lorevpn.png
install -m 0644 "$root/publish/app/icon.png" /usr/local/share/icons/hicolor/256x256/apps/lorevpn.png
install -m 0644 /dev/stdin /usr/local/share/applications/lorevpn.desktop <<'ENTRY'
[Desktop Entry]
Type=Application
Name=L0reVPN
Comment=VPN client
Exec=/usr/local/bin/lorevpn
Icon=/opt/lorevpn/icon.png
Terminal=false
Categories=Network;
StartupWMClass=LoreVpn
ENTRY
bash "$root/fix-broker-access.sh" "$1"
systemctl enable lorevpn-broker.service
systemctl restart lorevpn-broker.service
printf 'Installed. Run lorevpn as %s.\n' "$1"
