#!/usr/bin/env bash
# Safe preparation only: does not restart containers, touch VPN nodes or enable polling.
set -euo pipefail
[[ "$(id -u)" -eq 0 ]] || { echo "Run as root on the MAIN VDS" >&2; exit 1; }
cd /root/lorevpn-server
test -f docker-compose.telegram.yml
test -f backend/app/telegram_bot.py
test -f backend/app/node_setup.py
STATE="$(docker volume inspect vipvpn-production_telegram_state --format '{{.Mountpoint}}')"
test -d "$STATE" || { echo 'Telegram state volume missing; aborting' >&2; exit 1; }
backup="/root/backups/hostvds-auto-$(date -u +%Y%m%dT%H%M%SZ)"
mkdir -p "$backup"
cp -a backend/app/telegram_bot.py backend/app/node_setup.py "$backup/"
for name in hostvds_auto.py telegram_bot.py node_setup.py; do
  tmp="$(mktemp backend/app/.hostvds.XXXXXX)"
  if ! curl --fail --silent --show-error --location \
    "https://raw.githubusercontent.com/L0rens/L0reVPN/0a9c6e934d657f07f3c0d23d83a21a4f5691f80b/backend/app/$name" \
    -o "$tmp"; then
    rm -f "$tmp"
    echo "Download failed for $name; existing bot files were not removed" >&2
    exit 1
  fi
  python3 -m py_compile "$tmp" || { rm -f "$tmp"; echo "Syntax check failed" >&2; exit 1; }
  install -m 0644 "$tmp" "backend/app/$name"
  rm -f "$tmp"
done
if [[ ! -e "$STATE/hostvds-bootstrap-key" ]]; then
  ssh-keygen -q -t ed25519 -N '' -f "$STATE/hostvds-bootstrap-key"
  chown 10001:10001 "$STATE/hostvds-bootstrap-key"
  chmod 0600 "$STATE/hostvds-bootstrap-key"
fi
echo 'PREPARED: no running containers, active VPN nodes or subscriptions were changed.'
echo 'Import the following PUBLIC key as lorevpn-auto in HostVDS:'
cat "$STATE/hostvds-bootstrap-key.pub"
echo "Backups: $backup"
echo 'HostVDS automatic discovery remains OFF until account API settings are configured.'
