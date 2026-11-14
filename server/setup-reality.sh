#!/usr/bin/env bash
# Run as root on Ubuntu 24.04 amd64. Does not implement subscriptions/billing.
set -euo pipefail
umask 077
[[ $EUID == 0 ]] || { echo 'Run this script as root.'; exit 1; }
[[ $(uname -m) == x86_64 ]] || { echo 'This installer requires x86_64.'; exit 1; }
. /etc/os-release
[[ $ID == ubuntu && $VERSION_ID == 24.04 ]] || { echo 'Requires Ubuntu 24.04.'; exit 1; }
[[ ! -e /etc/l0revpn/config.json && ! -e /root/L0reVPN-profiles && ! -e /etc/systemd/system/l0revpn.service ]] || {
    echo 'Existing L0reVPN installation found. Refusing to replace keys.'; exit 1;
}
SERVER_IP=${1:?Usage: bash setup-reality.sh SERVER_IPV4 [USER_COUNT]}
USER_COUNT=${2:-5}
TARGET=www.microsoft.com
VERSION=v26.11.9
SHA256=b651f7e1d9966ee2c1b1ee1bf8b52c72771824d3065dce96bbc8bcc19ed95f82
export SERVER_IP USER_COUNT TARGET
WORK=$(mktemp -d)
OLD_STOPPED=0
NEW_STARTED=0
cleanup() {
    code=$?
    trap - EXIT
    if ((code != 0 && OLD_STOPPED == 1 && NEW_STARTED == 0)); then
        systemctl stop l0revpn 2>/dev/null || true
        docker start amnezia-xray >/dev/null || true
        echo 'Setup failed: attempted to restore amnezia-xray.' >&2
    fi
    rm -rf "$WORK"
    exit "$code"
}
trap cleanup EXIT
apt-get update
DEBIAN_FRONTEND=noninteractive apt-get install -y curl ca-certificates unzip python3 openssl
python3 - <<'PY'
import os,ipaddress
assert ipaddress.ip_address(os.environ['SERVER_IP']).version == 4, 'IPv4 required'
n=int(os.environ['USER_COUNT'])
assert 1 <= n <= 20, 'User count must be 1..20'
PY
curl -fL --retry 2 --connect-timeout 15 --max-time 180 \
    "https://github.com/XTLS/Xray-core/releases/download/$VERSION/Xray-linux-64.zip" -o "$WORK/xray.zip"
echo "$SHA256  $WORK/xray.zip" | sha256sum -c -
unzip -q "$WORK/xray.zip" xray -d "$WORK"
chmod 700 "$WORK/xray"
# Verify the Reality target supports a trusted TLS 1.3 / X25519 handshake.
timeout 20 openssl s_client -connect "$TARGET:443" -servername "$TARGET" \
    -tls1_3 -groups X25519 -verify_return_error -verify_hostname "$TARGET" \
    </dev/null >"$WORK/target-check.log" 2>&1 || {
    echo 'Reality target TLS check failed. Existing VPN has not been stopped.'; exit 1;
}
export WORK
python3 - <<'PY'
import json,os,pathlib,secrets,subprocess,uuid,urllib.parse
w=pathlib.Path(os.environ['WORK'])
result=subprocess.run([str(w/'xray'),'x25519'],capture_output=True,text=True,check=True)
fields={k.strip():v.strip() for line in result.stdout.splitlines() if ':' in line for k,v in [line.split(':',1)]}
private=fields['PrivateKey']
public=next((v for k,v in fields.items() if 'PublicKey' in k or k=='Password'),None)
assert public, 'Unexpected Xray key output'
target=os.environ['TARGET']; host=os.environ['SERVER_IP']; clients=[]; sids=[]
profiles=w/'profiles'; profiles.mkdir(mode=0o700)
for i in range(1,int(os.environ['USER_COUNT'])+1):
    uid=str(uuid.uuid4()); sid=secrets.token_hex(8); name=f'L0reVPN-{i:02}'
    clients.append({'id':uid,'email':name,'flow':'xtls-rprx-vision'}); sids.append(sid)
    query=urllib.parse.urlencode({'encryption':'none','security':'reality','sni':target,'fp':'chrome','pbk':public,'sid':sid,'type':'tcp','flow':'xtls-rprx-vision'})
    (profiles/f'{name}.txt').write_text(f'vless://{uid}@{host}:443?{query}#{name}\n')
    outbound={'type':'vless','server':host,'server_port':443,'uuid':uid,'flow':'xtls-rprx-vision',
              'tls':{'enabled':True,'server_name':target,'utls':{'enabled':True,'fingerprint':'chrome'},'reality':{'enabled':True,'public_key':public,'short_id':sid}}}
    (profiles/f'{name}.json').write_text(json.dumps(outbound,indent=2)+'\n')
    # Compatible Xray client configuration for an optional local handshake check.
    if i==1:
        client={'log':{'loglevel':'warning'},'inbounds':[{'listen':'127.0.0.1','port':20808,'protocol':'socks','settings':{'udp':False}}],
                'outbounds':[{'protocol':'vless','settings':{'vnext':[{'address':'127.0.0.1','port':443,'users':[{'id':uid,'encryption':'none','flow':'xtls-rprx-vision'}]}]},
                'streamSettings':{'network':'tcp','security':'reality','realitySettings':{'serverName':target,'fingerprint':'chrome','publicKey':public,'shortId':sid}}}]}
        (profiles/'local-check.json').write_text(json.dumps(client,indent=2)+'\n')
config={'log':{'loglevel':'warning'},'inbounds':[{'tag':'reality','listen':'0.0.0.0','port':443,'protocol':'vless',
        'settings':{'clients':clients,'decryption':'none'},'streamSettings':{'network':'tcp','security':'reality',
        'realitySettings':{'show':False,'target':target+':443','xver':0,'serverNames':[target],'privateKey':private,'shortIds':sids}}}],
        'outbounds':[{'tag':'internet','protocol':'freedom'},{'tag':'blocked','protocol':'blackhole'}],
        'routing':{'rules':[{'type':'field','ip':['0.0.0.0/8','10.0.0.0/8','100.64.0.0/10','127.0.0.0/8','169.254.0.0/16','172.16.0.0/12','192.168.0.0/16','::1/128','fc00::/7','fe80::/10'],'outboundTag':'blocked'}]}}
(w/'config.json').write_text(json.dumps(config,indent=2)+'\n')
PY
"$WORK/xray" run -test -config "$WORK/config.json"
"$WORK/xray" run -test -config "$WORK/profiles/local-check.json"
# Refuse to displace anything except the previously identified Amnezia container.
if ss -H -ltn 'sport = :443' | read -r _; then
    command -v docker >/dev/null || { echo 'TCP 443 is occupied.'; exit 1; }
    owners=$(docker ps --filter publish=443 --format '{{.Names}}')
    [[ $owners == amnezia-xray ]] || { echo 'TCP 443 belongs to another service. No service stopped.'; exit 1; }
    docker stop amnezia-xray >/dev/null
    OLD_STOPPED=1
fi
if ss -H -ltn 'sport = :443' | read -r _; then echo 'TCP 443 is still occupied.'; exit 1; fi
id l0revpn >/dev/null 2>&1 || useradd --system --user-group --home-dir /nonexistent --no-create-home --shell /usr/sbin/nologin l0revpn
install -d -m 755 /usr/local/lib/l0revpn
install -m 755 "$WORK/xray" /usr/local/lib/l0revpn/xray
install -d -o root -g l0revpn -m 750 /etc/l0revpn
install -o root -g l0revpn -m 640 "$WORK/config.json" /etc/l0revpn/config.json
cp -a "$WORK/profiles" /root/L0reVPN-profiles
cat >/etc/systemd/system/l0revpn.service <<'UNIT'
[Unit]
Description=L0reVPN Xray Reality
After=network-online.target
Wants=network-online.target
[Service]
User=l0revpn
Group=l0revpn
ExecStart=/usr/local/lib/l0revpn/xray run -config /etc/l0revpn/config.json
Restart=on-failure
RestartSec=3
AmbientCapabilities=CAP_NET_BIND_SERVICE
CapabilityBoundingSet=CAP_NET_BIND_SERVICE
NoNewPrivileges=true
PrivateTmp=true
ProtectSystem=strict
ProtectHome=true
UMask=0077
[Install]
WantedBy=multi-user.target
UNIT
# Only add a port rule if UFW is already enabled; never change SSH/firewall defaults.
if command -v ufw >/dev/null && LC_ALL=C ufw status | grep -q '^Status: active'; then ufw allow 443/tcp; fi
systemctl daemon-reload
systemctl enable --now l0revpn
sleep 2
systemctl is-active --quiet l0revpn
ss -H -ltn 'sport = :443' | grep -q .
if ((OLD_STOPPED == 1)); then docker update --restart=no amnezia-xray >/dev/null; fi
NEW_STARTED=1
echo "L0reVPN started. Created $USER_COUNT individual profiles in /root/L0reVPN-profiles."
echo 'Private key stays in /etc/l0revpn/config.json. Do not share this file.'
echo 'Show your first import link: cat /root/L0reVPN-profiles/L0reVPN-01.txt'
echo 'Server startup does NOT prove reachability from your ISP. Test on your computer.'
