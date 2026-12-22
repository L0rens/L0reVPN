#!/usr/bin/env bash
# Run on the controller with explicit managed node IPv4 addresses.
set -euo pipefail
[ "$#" -gt 0 ] || exit 2
cd /root/lorevpn-server
bot=vipvpn-production-telegram-bot-1
file=vpn-server/api-relay.sh
test -f "$file"
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
curl -fsSL --max-time 30 https://raw.githubusercontent.com/L0rens/L0reVPN/3fdf1600e7d9232737ec2a7ab254d798b10fdca5/vpn-server/api-relay.sh -o "$work/api-relay.sh"
echo "c1b509fb69c0b3e836d6d15a1a5c09ce40464a161a13451a8de7d0d4369b807a  $work/api-relay.sh" | sha256sum -c -
bash -n "$work/api-relay.sh"
backup=$(mktemp -d /root/relay-backup.XXXXXXXX)
cp -p "$file" "$backup/api-relay.sh"
docker cp "$bot:/opt/lorevpn-node/api-relay.sh" "$backup/container.sh"
echo "Backup: $backup"
chmod 755 "$work/api-relay.sh"
docker cp "$work/api-relay.sh" "$bot:/opt/lorevpn-node/api-relay.sh"
install -m 755 "$work/api-relay.sh" "$file"
docker exec -i "$bot" python - "$@" <<'PY'
import os, sys, json, ipaddress, paramiko
from pathlib import Path
from app.node_setup import open_ssh
root = Path('/var/lib/lorevpn-bot')
upstream = ipaddress.IPv4Address(os.environ['VPN_API_UPSTREAM'])
nodes = json.loads((root/'hostvds-auto-state.json').read_text()).values()
key = paramiko.Ed25519Key.from_private_key_file(str(root/'hostvds-bootstrap-key'))
script = Path('/opt/lorevpn-node/api-relay.sh').read_bytes()
failed = False
for ip in dict.fromkeys(sys.argv[1:]):
    print(ip,flush=True)
    matches = [n for n in nodes if n.get('ip') == ip and n.get('node_id') and n.get('fingerprint')]
    if len(matches) != 1:
        print('SKIP: no unique managed node')
        failed = True
        continue
    try:
        with open_ssh(ip,matches[0]['fingerprint'],10) as t:
            t.auth_publickey('root',key)
            with t.open_session(timeout=10) as c:
                c.settimeout(30)
                c.set_combine_stderr(True)
                c.exec_command(f'bash -s -- {upstream} --repair-firewall')
                c.sendall(script)
                c.shutdown_write()
                print(c.makefile().read().decode(errors='replace'),flush=True)
                if c.recv_exit_status():
                    print('FAILED: check relay service and firewall')
                    failed = True
    except Exception as error:
        print('FAILED:', type(error).__name__)
        failed = True
sys.exit(int(failed))
PY
