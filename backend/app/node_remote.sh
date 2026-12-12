set -euo pipefail
. /etc/os-release
[ "$ID" = ubuntu ]
uplink=$(ip -4 route show default | awk '{for (i=1;i<NF;i++) if ($i=="dev") {print $(i+1); exit}}')
[ -n "$uplink" ]
apt-get update -q
DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends wireguard-tools nftables dnsmasq-base openssl python3 socat
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
printf '%s' "$NODE_ARCHIVE" | base64 -d | tar -xz -C "$work"
case "$PROTOCOL" in
    wireguard) tool=wg ;;
    amneziawg) bash "$work/install-awg-tools.sh"; tool=awg ;;
    *) exit 2 ;;
esac
if [ -f /etc/wireguard/l0revpn.conf ]; then
    grep -Fxq "VPN_POOL_INDEX=$POOL" /etc/vipvpn/agent.env
    installed=$(sed -n 's/^VPN_PROTOCOL=//p' /etc/vipvpn/agent.env)
    [ "${installed:-wireguard}" = "$PROTOCOL" ]
    [ "$("$tool" show l0revpn listen-port)" = '51820' ]
    if ! cmp -s "$work/agent.py" /usr/local/lib/vipvpn/agent.py; then
        install -m 0644 "$work/agent.py" /usr/local/lib/vipvpn/agent.py
        systemctl restart vipvpn-agent.service
    fi
    if ! systemctl is-active --quiet vipvpn-dns.service; then
        install -m 0644 "$work/systemd/vipvpn-dns.service" /etc/systemd/system/
        systemctl daemon-reload
        systemctl reset-failed vipvpn-dns.service
        systemctl start vipvpn-dns.service
    fi
else
    VPN_PROTOCOL="$PROTOCOL" bash "$work/setup-ubuntu.sh" "$POOL" 51820 "$uplink"
fi
if command -v ufw >/dev/null && LC_ALL=C ufw status | grep -q '^Status: active$'; then
    ufw allow 51820/udp
fi
if ! id lorevpn-link >/dev/null 2>&1; then
    useradd --system --user-group --home-dir /var/lib/lorevpn-link --shell /bin/sh \
        --groups vipvpn-agent lorevpn-link
fi
getent passwd lorevpn-link | cut -d: -f6 | grep -Fxq /var/lib/lorevpn-link
id -Gn lorevpn-link | grep -qw vipvpn-agent
install -d -m 0750 -o lorevpn-link -g lorevpn-link /var/lib/lorevpn-link
install -d -m 0700 -o lorevpn-link -g lorevpn-link /var/lib/lorevpn-link/.ssh
file=/var/lib/lorevpn-link/.ssh/authorized_keys
line="restrict,command=\"/usr/bin/socat STDIO UNIX-CONNECT:/run/vipvpn/agent.sock\" $RELAY_KEY"
umask 077
touch "$file"
grep -Fxq "$line" "$file" || printf '%s\n' "$line" >> "$file"
chown lorevpn-link:lorevpn-link "$file"
chmod 600 "$file"
for unit in wg-quick@l0revpn vipvpn-agent vipvpn-dns; do
    systemctl is-active --quiet "$unit"
done
printf 'LOREVPN_RESULT %s %s\n' "$("$tool" show l0revpn public-key)" "$(sed -n 's/^VPN_AGENT_SECRET=//p' /etc/vipvpn/agent.env)"
