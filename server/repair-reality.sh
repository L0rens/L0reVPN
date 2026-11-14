#!/usr/bin/env bash
# Migrate the original L0reVPN Xray installation to a compatible Reality server.
# Existing keys, UUIDs, short IDs, SNI and client links are retained.
set -euo pipefail
umask 077
[[ $EUID == 0 ]] || { echo "Run as root."; exit 1; }
[[ $(uname -m) == x86_64 ]] || { echo "This repair requires x86_64."; exit 1; }
[[ -r /etc/l0revpn/config.json && -x /usr/local/lib/l0revpn/xray ]] || {
    echo "Original L0reVPN installation was not found."; exit 1;
}
DROPIN=/etc/systemd/system/l0revpn.service.d/20-sing-box.conf
[[ ! -e $DROPIN ]] || { echo "Migration already applied. Inspect systemctl status l0revpn."; exit 1; }
WORK=$(mktemp -d)
CHANGED=0
DONE=0
CHECK_PID=""
cleanup() {
    code=$?
    trap - EXIT
    if [[ -n $CHECK_PID ]]; then kill "$CHECK_PID" 2>/dev/null || true; wait "$CHECK_PID" 2>/dev/null || true; fi
    if ((CHANGED == 1 && DONE == 0)); then
        rm -f "$DROPIN"
        systemctl daemon-reload
        systemctl restart l0revpn || true
        echo "Check failed. Original Xray service restored." >&2
    fi
    rm -rf "$WORK"
    exit "$code"
}
trap cleanup EXIT
curl -fLsS --retry 2 --connect-timeout 15 --max-time 180 \
    https://github.com/SagerNet/sing-box/releases/download/v1.14.4/sing-box-1.14.4-linux-amd64.tar.gz -o "$WORK/core.tar.gz"
echo "699a1b510aa4396b2176d32d1181920399ebf1e267835da6f3b598d0f7c24968  $WORK/core.tar.gz" | sha256sum -c -
tar -xzf "$WORK/core.tar.gz" -C "$WORK" sing-box-1.14.4-linux-amd64/sing-box
export WORK
python3 - <<"PY"
import json,os,pathlib,socket
w=pathlib.Path(os.environ["WORK"])
old=json.loads(pathlib.Path("/etc/l0revpn/config.json").read_text())
inbound=next(i for i in old["inbounds"] if i.get("protocol")=="vless" and i.get("port")==443)
tls=inbound["streamSettings"]["realitySettings"]
target=tls.get("target",tls.get("dest",""))
host,port=target.rsplit(":",1)
users=[{"name":u.get("email",""),"uuid":u["id"],"flow":u.get("flow","")} for u in inbound["settings"]["clients"]]
assert users and len(users)==len({u["uuid"] for u in users})
config={"log":{"level":"warn","timestamp":True},"dns":{"servers":[{"type":"local","tag":"system"}]},
"inbounds":[{"type":"vless","tag":"reality","listen":"0.0.0.0","listen_port":443,"users":users,
"tls":{"enabled":True,"server_name":tls["serverNames"][0],"reality":{"enabled":True,"handshake":{"server":host,"server_port":int(port)},"private_key":tls["privateKey"],"short_id":tls["shortIds"]}}}],
"outbounds":[{"type":"direct","tag":"internet"}],
"route":{"default_domain_resolver":"system","final":"internet","rules":[{"ip_cidr":["0.0.0.0/8","10.0.0.0/8","100.64.0.0/10","127.0.0.0/8","169.254.0.0/16","172.16.0.0/12","192.168.0.0/16","::1/128","fc00::/7","fe80::/10"],"action":"reject"}]}}
(w/"server.json").write_text(json.dumps(config,indent=2))
client=json.loads(pathlib.Path("/root/L0reVPN-profiles/local-check.json").read_text())
with socket.socket() as s:
 s.bind(("127.0.0.1",0)); check_port=s.getsockname()[1]
client["inbounds"][0]["port"]=check_port
(w/"check.json").write_text(json.dumps(client))
(w/"check-port").write_text(str(check_port))
print("Prepared compatible server; retained",len(users),"client profiles.")
PY
CORE="$WORK/sing-box-1.14.4-linux-amd64/sing-box"
"$CORE" check -c "$WORK/server.json"
/usr/local/lib/l0revpn/xray run -test -config "$WORK/check.json"
install -m 755 "$CORE" /usr/local/lib/l0revpn/sing-box
install -o root -g l0revpn -m 640 "$WORK/server.json" /etc/l0revpn/sing-box.json
mkdir -p /etc/systemd/system/l0revpn.service.d
CHANGED=1
printf "[Service]\nExecStart=\nExecStart=/usr/local/lib/l0revpn/sing-box run -c /etc/l0revpn/sing-box.json\n" >"$DROPIN"
systemctl daemon-reload
systemctl restart l0revpn
sleep 2
systemctl is-active --quiet l0revpn
/usr/local/lib/l0revpn/xray run -config "$WORK/check.json" >"$WORK/client.log" 2>&1 &
CHECK_PID=$!
sleep 1
kill -0 "$CHECK_PID"
CHECK_PORT=$(cat "$WORK/check-port")
echo "Testing a request through the server. Egress IP:"
if ! curl -fsS --noproxy "" --connect-timeout 10 --max-time 25 \
    --proxy "socks5h://127.0.0.1:$CHECK_PORT" https://api.ipify.org; then
    echo
    tail -n 15 "$WORK/client.log"
    journalctl -u l0revpn -n 15 --no-pager
    exit 1
fi
echo
DONE=1
echo "REPAIR OK. Reconnect AmneziaVPN using the same VLESS key."
echo "Server-local traffic passed. Your ISP path still needs a client test."
