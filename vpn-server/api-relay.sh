#!/usr/bin/env bash
# Forwards TCP 443 on this VPN node to the main API server, so apps whose provider blocks the
# API server's IP still reach it through the node. TLS stays end to end: the node only passes
# encrypted bytes and never sees credentials. The node's IP must be in deploy/api-endpoints.txt.
# Usage (as root): bash api-relay.sh <api-server-ip>      e.g. 104.143.207.93
#   Remotely:      ssh root@NODE 'bash -s' -- 104.143.207.93 < vpn-server/api-relay.sh
# Run it again after the API server's IP changes.
set -euo pipefail
# Permit the node's own HTTPS relay before the tunnel input deny.
# Do not reload the table: it contains live counters and other local changes.
relay_firewall() {
    systemctl is-active --quiet lorevpn-api-relay
    python3 - "$1" <<'PY'
import fcntl, ipaddress, json, re, shutil, subprocess, sys, tempfile
from pathlib import Path

def output(*args):
    return subprocess.check_output(args, text=True)

rules = Path('/etc/vipvpn/network.nft')
lock = open('/run/lorevpn-relay-firewall.lock', 'a')
fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
pool = re.search(r'^VPN_POOL_INDEX=(\d+)$', Path('/etc/vipvpn/agent.env').read_text(), re.M)
if not pool or not 1 <= int(pool[1]) <= 255:
    sys.exit('Missing VPN pool')
network = ipaddress.IPv4Network(f'10.{pool[1]}.0.0/16')
route = json.loads(output('ip','-j','-4','route','get',sys.argv[1]))[0]
address = ipaddress.IPv4Address(route['prefsrc'])
if not address.is_global or route['dev'] == 'l0revpn':
    sys.exit('Expected a public local IPv4 on the uplink')
tag = 'lorevpn-api-https'
rule = f'iifname "l0revpn" ip saddr {network} ip daddr {address} tcp dport 443 counter accept comment "{tag}"'
original = rules.read_text()
deny = re.search(r'(?m)^([ \t]*)iifname "l0revpn" drop[ \t]*$', original)
if not deny:
    sys.exit('Unrecognized VPN input rules')
updated = original
if tag not in original:
    updated = original[:deny.start()] + deny[1] + rule + '\n' + original[deny.start():]
elif rule not in original[:deny.start()]:
    sys.exit('Existing relay rule differs, review manually')
live = output('nft','list','chain','inet','vipvpn','input')
if 'iifname "l0revpn" drop' not in live:
    sys.exit('Missing live tunnel deny')
if tag in live:
    line = next(line.strip() for line in live.splitlines() if tag in line)
    if (re.sub(r'counter packets \d+ bytes \d+', 'counter', line) != rule or
            live.index(tag) > live.index('iifname "l0revpn" drop')):
        sys.exit('Unexpected live relay rule')
with tempfile.NamedTemporaryFile(dir=rules.parent, delete=False, mode='w') as f:
    f.write(updated)
tmp = Path(f.name)
try:
    shutil.copymode(rules,tmp)
    subprocess.run(['nft','-c','-f',str(tmp)],check=True)
    if updated != original:
        backup = rules.with_suffix('.nft.before-relay')
        if not backup.exists():
            shutil.copy2(rules,backup)
    if tag not in live:
        subprocess.run(['nft','-f','-'],input='insert rule inet vipvpn input '+rule+'\n',text=True,check=True)
    if updated != original:
        tmp.replace(rules)
finally:
    tmp.unlink(missing_ok=True)
print('Relay firewall OK:', network, '->', address, 'TCP 443')
PY
}

upstream=${1:?Usage: api-relay.sh <api-server-ip>}
python3 -c 'import ipaddress, sys; ipaddress.ip_address(sys.argv[1])' "$upstream" 2>/dev/null ||
    { echo "Not an IP address: $upstream" >&2; exit 2; }
if [[ ${2:-} == --repair-firewall ]]; then
    relay_firewall "$upstream"
    exit 0
fi
case $upstream in *:*) target="[$upstream]" ;; *) target=$upstream ;; esac
command -v socat >/dev/null || DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends socat
cat > /etc/systemd/system/lorevpn-api-relay.service <<UNIT
[Unit]
Description=L0reVPN API relay (TCP 443 -> $upstream)
After=network-online.target
Wants=network-online.target

[Service]
ExecStart=/usr/bin/socat -T 120 TCP-LISTEN:443,fork,reuseaddr,backlog=128 TCP:$target:443,connect-timeout=10
Restart=always
RestartSec=2
DynamicUser=yes
AmbientCapabilities=CAP_NET_BIND_SERVICE
CapabilityBoundingSet=CAP_NET_BIND_SERVICE
NoNewPrivileges=yes

[Install]
WantedBy=multi-user.target
UNIT
if command -v ufw >/dev/null && ufw status 2>/dev/null | grep -q '^Status: active'; then ufw allow 443/tcp >/dev/null; fi
systemctl daemon-reload
systemctl enable lorevpn-api-relay >/dev/null
systemctl restart lorevpn-api-relay
systemctl is-active --quiet lorevpn-api-relay
echo "API relay: 443 -> $upstream"
if [[ -f /etc/vipvpn/network.nft && "$upstream" != *:* ]]; then
    relay_firewall "$upstream"
fi
