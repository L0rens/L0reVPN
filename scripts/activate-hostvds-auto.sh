#!/usr/bin/env bash
# Deploy HostVDS discovery to Telegram bot. Existing nodes and database are untouched.
set -euo pipefail
[[ $(id -u) -eq 0 ]] || { echo "Run on MAIN VDS as root" >&2; exit 1; }
cd /root/lorevpn-server
test -f .env.telegram
test -f docker-compose.production.yml
test -f docker-compose.telegram.yml
test -f backend/app/hostvds_auto.py
state="$(docker volume inspect vipvpn-production_telegram_state --format '{{.Mountpoint}}')"
test -f "$state/hostvds-bootstrap-key"
chmod 600 "$state/hostvds-bootstrap-key"
chown 10001:10001 "$state/hostvds-bootstrap-key"
# Ensure the fixed regional API implementation is bundled before any restart.
tmp="$(mktemp backend/app/.hostvds.XXXXXX)"
trap 'rm -f "$tmp"' EXIT
curl -fLsS https://raw.githubusercontent.com/L0rens/L0reVPN/072961d131d0e13f1e84056bb9a947fcd53d90e0/backend/app/hostvds_auto.py -o "$tmp"
python3 -m py_compile "$tmp" backend/app/telegram_bot.py backend/app/node_setup.py
install -m 0644 "$tmp" backend/app/hostvds_auto.py
backup="/root/backups/env.telegram-before-enable-$(date -u +%Y%m%dT%H%M%SZ)"
cp -p .env.telegram "$backup"
chmod 600 "$backup"
python3 - <<'PY'
from pathlib import Path
import json
import re
p=Path('.env.telegram')
s=p.read_text()
necessary=('HOSTVDS_AUTH_URL','HOSTVDS_APPLICATION_CREDENTIAL_ID','HOSTVDS_APPLICATION_CREDENTIAL_SECRET','HOSTVDS_SSH_KEY_NAME')
for key in necessary:
    if not re.search(rf'(?m)^{key}=.+$', s):
        raise SystemExit('Missing HostVDS credential setting: '+key)
if not re.search(r'(?m)^TELEGRAM_NODE_SETUP=1$',s):
    raise SystemExit('Set TELEGRAM_NODE_SETUP=1 in .env.telegram; no changes made')
owner = re.search(r'(?m)^TELEGRAM_OWNER_ID=(\d+)
# These two mappings have external geographic evidence: eu-west2 Paris and eu-west1 Amsterdam.
mapping={'eu-west2:nova':['FR','Paris'],'eu-west1:nova':['NL','Amsterdam']}
changes={'HOSTVDS_AUTO':'1','HOSTVDS_LOCATIONS':json.dumps(mapping,separators=(',',':'))}
for key,val in changes.items():
    s=re.sub(rf'(?m)^{key}=.*\n?', '', s)
    s=s.rstrip('\n')+'\n'+key+'='+val+'\n'
p.write_text(s)
p.chmod(0o600)
print('HostVDS enabled for Paris and Amsterdam only; other regions require verified mappings.')
PY
docker compose -p vipvpn-production -f docker-compose.production.yml -f docker-compose.telegram.yml config --quiet
echo 'Building updated Telegram bot. No VPN nodes or DB will be restarted.'
docker compose -p vipvpn-production -f docker-compose.production.yml -f docker-compose.telegram.yml build telegram-bot
echo 'Restarting ONLY the Telegram bot with the updated image.'
docker compose -p vipvpn-production -f docker-compose.production.yml -f docker-compose.telegram.yml up -d --no-deps telegram-bot
echo 'HostVDS auto discovery deployed. It only acts on explicitly tagged lorevpn-* VDS using lorevpn-auto SSH key.'
docker logs --tail 15 vipvpn-production-telegram-bot-1 2>&1 | sed -E 's/[A-Za-z0-9_-]{30,}/[redacted]/g'
,s)
if not owner:
    admins_match = re.search(r'(?m)^TELEGRAM_ADMIN_IDS=(.*)
# These two mappings have external geographic evidence: eu-west2 Paris and eu-west1 Amsterdam.
mapping={'eu-west2:nova':['FR','Paris'],'eu-west1:nova':['NL','Amsterdam']}
changes={'HOSTVDS_AUTO':'1','HOSTVDS_LOCATIONS':json.dumps(mapping,separators=(',',':'))}
for key,val in changes.items():
    s=re.sub(rf'(?m)^{key}=.*\n?', '', s)
    s=s.rstrip('\n')+'\n'+key+'='+val+'\n'
p.write_text(s)
p.chmod(0o600)
print('HostVDS enabled for Paris and Amsterdam only; other regions require verified mappings.')
PY
docker compose -p vipvpn-production -f docker-compose.production.yml -f docker-compose.telegram.yml config --quiet
echo 'Building updated Telegram bot. No VPN nodes or DB will be restarted.'
docker compose -p vipvpn-production -f docker-compose.production.yml -f docker-compose.telegram.yml build telegram-bot
echo 'Restarting ONLY the Telegram bot with the updated image.'
docker compose -p vipvpn-production -f docker-compose.production.yml -f docker-compose.telegram.yml up -d --no-deps telegram-bot
echo 'HostVDS auto discovery deployed. It only acts on explicitly tagged lorevpn-* VDS using lorevpn-auto SSH key.'
docker logs --tail 15 vipvpn-production-telegram-bot-1 2>&1 | sed -E 's/[A-Za-z0-9_-]{30,}/[redacted]/g'
,s)
    admins = [item.strip() for item in admins_match.group(1).split(',')] if admins_match else []
    if len(admins) != 1 or not admins[0].isdigit() or int(admins[0]) <= 0:
        raise SystemExit('Multiple or missing Telegram admins; owner cannot be selected automatically. No changes made.')
    s = s.rstrip('\n') + '\nTELEGRAM_OWNER_ID=' + admins[0] + '\n'
    print('Telegram owner inferred from the single existing admin (ID not printed).')
# These two mappings have external geographic evidence: eu-west2 Paris and eu-west1 Amsterdam.
mapping={'eu-west2:nova':['FR','Paris'],'eu-west1:nova':['NL','Amsterdam']}
changes={'HOSTVDS_AUTO':'1','HOSTVDS_LOCATIONS':json.dumps(mapping,separators=(',',':'))}
for key,val in changes.items():
    s=re.sub(rf'(?m)^{key}=.*\n?', '', s)
    s=s.rstrip('\n')+'\n'+key+'='+val+'\n'
p.write_text(s)
p.chmod(0o600)
print('HostVDS enabled for Paris and Amsterdam only; other regions require verified mappings.')
PY
docker compose -p vipvpn-production -f docker-compose.production.yml -f docker-compose.telegram.yml config --quiet
echo 'Building updated Telegram bot. No VPN nodes or DB will be restarted.'
docker compose -p vipvpn-production -f docker-compose.production.yml -f docker-compose.telegram.yml build telegram-bot
echo 'Restarting ONLY the Telegram bot with the updated image.'
docker compose -p vipvpn-production -f docker-compose.production.yml -f docker-compose.telegram.yml up -d --no-deps telegram-bot
echo 'HostVDS auto discovery deployed. It only acts on explicitly tagged lorevpn-* VDS using lorevpn-auto SSH key.'
docker logs --tail 15 vipvpn-production-telegram-bot-1 2>&1 | sed -E 's/[A-Za-z0-9_-]{30,}/[redacted]/g'
