set -euo pipefail
stage=platform
work=
finish() {
    local status=$?
    if [ "$status" -ne 0 ]; then
        printf 'LOREVPN_INSTALL_FAILED %s\n' "$stage"
    fi
    if [ -n "$work" ]; then rm -rf -- "$work"; fi
}
trap finish EXIT
. /etc/os-release
[ "$ID" = ubuntu ]
uplink=$(ip -4 route show default | awk '{for (i=1;i<NF;i++) if ($i=="dev") {print $(i+1); exit}}')
[ -n "$uplink" ]

if [ -f /etc/wireguard/l0revpn.conf ] || [ -f /etc/vipvpn/agent.env ]; then
    stage=existing_config
    [ -s /etc/wireguard/l0revpn.conf ] && [ -s /etc/vipvpn/agent.env ] || exit 1
    stage=pool
    grep -Fxq "VPN_POOL_INDEX=$POOL" /etc/vipvpn/agent.env
    stage=protocol
    installed=$(sed -n 's/^VPN_PROTOCOL=//p' /etc/vipvpn/agent.env)
    [ "${installed:-wireguard}" = "$PROTOCOL" ]
fi

stage=packages
apt-get update -q
DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends wireguard-tools nftables dnsmasq-base openssl python3 socat
stage=bundle
work=$(mktemp -d)
printf '%s' "$NODE_ARCHIVE" | base64 -d | tar -xz -C "$work"
stage=runtime
case "$PROTOCOL" in
    wireguard) tool=wg ;;
    amneziawg) bash "$work/install-awg-tools.sh"; tool=awg ;;
    *) exit 2 ;;
esac
if [ -f /etc/wireguard/l0revpn.conf ]; then
    stage=tunnel
    systemctl start wg-quick@l0revpn.service
    [ "$("$tool" show l0revpn listen-port)" = '51820' ]
    stage=agent
    if ! cmp -s "$work/agent.py" /usr/local/lib/vipvpn/agent.py; then
        install -m 0644 "$work/agent.py" /usr/local/lib/vipvpn/agent.py
        systemctl restart vipvpn-agent.service
    fi
    systemctl start vipvpn-agent.service
    stage=dns
    if ! systemctl is-active --quiet vipvpn-dns.service; then
        install -m 0644 "$work/systemd/vipvpn-dns.service" /etc/systemd/system/
        systemctl daemon-reload
        systemctl reset-failed vipvpn-dns.service
        systemctl start vipvpn-dns.service
    fi
    stage=latency
    install -m 0644 "$work/latency.py" /usr/local/lib/vipvpn/
    install -m 0644 "$work/systemd/vipvpn-latency.service" /etc/systemd/system/
    rules=/etc/vipvpn/network.nft
    if ! nft list chain inet vipvpn input | grep -F 'comment "lorevpn-latency"' >/dev/null; then
        nft insert rule inet vipvpn input iifname l0revpn tcp dport 51820 accept comment lorevpn-latency
    fi
    if ! grep -Fq 'comment "lorevpn-latency"' "$rules"; then
        sed -i '/^[[:space:]]*iifname "l0revpn" drop$/i\    iifname "l0revpn" tcp dport 51820 accept comment "lorevpn-latency"' "$rules"
    fi
    systemctl daemon-reload
    systemctl enable --now vipvpn-latency.service
else
    stage=initial_setup
    VPN_PROTOCOL="$PROTOCOL" bash "$work/setup-ubuntu.sh" "$POOL" 51820 "$uplink"
fi
stage=firewall
if command -v ufw >/dev/null && LC_ALL=C ufw status | grep -q '^Status: active$'; then
    ufw allow 51820/udp
    ufw allow 51820/tcp
    ufw allow in on l0revpn from "10.${POOL}.0.0/16" to "10.${POOL}.0.1" port 53 proto udp
    ufw allow in on l0revpn from "10.${POOL}.0.0/16" to "10.${POOL}.0.1" port 53 proto tcp
    ufw route allow in on l0revpn out on "$uplink" from "10.${POOL}.0.0/16" to any
    if grep -Eq '^IPV6=yes([[:space:]]|$)' /etc/default/ufw; then
        printf -v pool_hex '%x' "$POOL"
        ufw route allow in on l0revpn out on "$uplink" from "fd64:7669:7076:${pool_hex}::/64" to any
    fi
fi
if [ -n "${API_UPSTREAM:-}" ]; then
    # Apps whose provider blocks the API server reach it through this node (deploy/api-endpoints.txt).
    stage=api_relay
    bash "$work/api-relay.sh" "$API_UPSTREAM"
fi
stage=relay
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
for unit in wg-quick@l0revpn vipvpn-agent vipvpn-dns vipvpn-latency; do
    stage=$unit
    systemctl is-active --quiet "$unit"
done
stage=result
printf 'LOREVPN_RESULT %s %s\n' "$("$tool" show l0revpn public-key)" "$(sed -n 's/^VPN_AGENT_SECRET=//p' /etc/vipvpn/agent.env)"
