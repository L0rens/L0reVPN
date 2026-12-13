#!/usr/bin/env bash
set -euo pipefail

usage() {
    printf 'Usage: %s <pool-index-1-to-255> <wireguard-port> <wan-interface>\n' "$0" >&2
    exit 2
}

[[ $# == 3 ]] || usage
pool=$1
port=$2
uplink=$3
protocol=${VPN_PROTOCOL:-wireguard}
case "$protocol" in
    wireguard) tool=wg; control=/usr/bin/wg; quick=/usr/bin/wg-quick ;;
    amneziawg) tool=awg; control=/usr/local/bin/awg; quick=/usr/local/bin/awg-quick ;;
    *) usage ;;
esac
[[ $pool =~ ^[1-9][0-9]{0,2}$ && $pool -le 255 ]] || usage
[[ $port =~ ^[1-9][0-9]{0,4}$ && $port -le 65535 ]] || usage
[[ $uplink =~ ^[A-Za-z0-9_.-]{1,15}$ && $uplink != l0revpn ]] || usage
[[ $(id -u) == 0 ]] || { echo 'Run as root.' >&2; exit 1; }
for utility in "$tool" "$quick" nft dnsmasq openssl python3 systemctl; do
    command -v "$utility" >/dev/null || { printf 'Missing dependency: %s\n' "$utility" >&2; exit 1; }
done
ip link show "$uplink" >/dev/null
script_dir=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
if [[ -e /etc/wireguard/l0revpn.conf || -e /etc/vipvpn/agent.env ]]; then
    echo 'Found an existing configuration. Use the update procedure in docs/deploy.md.' >&2
    exit 1
fi

umask 077
getent group vipvpn-agent >/dev/null || groupadd --system vipvpn-agent
install -d -m 0700 /etc/wireguard /etc/vipvpn
install -d -m 0755 /usr/local/lib/vipvpn /etc/systemd/system/wg-quick@l0revpn.service.d
install -m 0644 "$script_dir/agent.py" /usr/local/lib/vipvpn/agent.py
install -m 0644 "$script_dir/latency.py" /usr/local/lib/vipvpn/latency.py
install -m 0644 "$script_dir"/systemd/*.service /etc/systemd/system/
printf 'VPN_LATENCY_PORT=%s\n' "$port" > /etc/vipvpn/latency.env
private_key=$("$tool" genkey)
printf '%s\n' "$private_key" | "$tool" pubkey > /etc/vipvpn/server-public.txt
printf 'VPN_POOL_INDEX=%s\nVPN_AGENT_SECRET=%s\n' "$pool" "$(openssl rand -hex 32)" > /etc/vipvpn/agent.env
printf 'VPN_PROTOCOL=%s\nVPN_CONTROL_PROGRAM=%s\n' "$protocol" "$control" >> /etc/vipvpn/agent.env
printf -v pool_hex '%x' "$pool"

cat > /etc/wireguard/l0revpn.conf <<CONF
[Interface]
Address = 10.${pool}.0.1/16, fd64:7669:7076:${pool_hex}::1/64
ListenPort = ${port}
PrivateKey = ${private_key}
CONF
unset private_key
if [[ $protocol == amneziawg ]]; then
    python3 "$script_dir/awg_profile.py" < /etc/vipvpn/server-public.txt >> /etc/wireguard/l0revpn.conf
    cat > /etc/systemd/system/wg-quick@l0revpn.service.d/amnezia.conf <<'CONF'
[Service]
Environment=WG_QUICK_USERSPACE_IMPLEMENTATION=/usr/local/bin/amneziawg-go
ExecStart=
ExecStart=/usr/local/bin/awg-quick up /etc/wireguard/l0revpn.conf
ExecStop=
ExecStop=/usr/local/bin/awg-quick down /etc/wireguard/l0revpn.conf
ExecReload=
CONF
fi
cat > /etc/systemd/system/wg-quick@l0revpn.service.d/network.conf <<'CONF'
[Unit]
Requires=vipvpn-network.service
After=vipvpn-network.service
CONF
cat > /etc/sysctl.d/86-vipvpn-forward.conf <<'CONF'
net.ipv4.ip_forward=1
net.ipv6.conf.all.forwarding=1
CONF
cat > /etc/vipvpn/network.nft <<CONF
table inet vipvpn
flush table inet vipvpn
table inet vipvpn {
  chain input {
    type filter hook input priority -5; policy accept;
    iifname "l0revpn" ip daddr 10.${pool}.0.1 udp dport 53 accept
    iifname "l0revpn" ip daddr 10.${pool}.0.1 tcp dport 53 accept
    iifname "l0revpn" tcp dport ${port} accept comment "lorevpn-latency"
    iifname "l0revpn" drop
  }
  chain forward {
    type filter hook forward priority -5; policy accept;
    iifname "l0revpn" oifname != "${uplink}" drop
    iifname "l0revpn" ip daddr { 0.0.0.0/8, 10.0.0.0/8, 100.64.0.0/10, 127.0.0.0/8, 169.254.0.0/16, 172.16.0.0/12, 192.168.0.0/16, 224.0.0.0/4 } drop
    iifname "l0revpn" ip6 daddr { ::/128, ::1/128, fc00::/7, fe80::/10, ff00::/8 } drop
    oifname "l0revpn" ct state != { established, related } drop
  }
  chain postrouting {
    type nat hook postrouting priority srcnat; policy accept;
    oifname "${uplink}" ip saddr 10.${pool}.0.0/16 masquerade
    oifname "${uplink}" ip6 saddr fd64:7669:7076:${pool_hex}::/64 masquerade
  }
}
CONF
cat > /etc/vipvpn/dnsmasq.ini <<CONF
listen-address=10.${pool}.0.1
bind-interfaces
no-hosts
domain-needed
user=nobody
group=nogroup
CONF
nft -c -f /etc/vipvpn/network.nft
sysctl -p /etc/sysctl.d/86-vipvpn-forward.conf
systemctl daemon-reload
systemctl enable --now wg-quick@l0revpn.service vipvpn-agent.service vipvpn-dns.service vipvpn-latency.service
"$tool" show l0revpn public-key
printf 'Agent socket group ID: %s\n' "$(getent group vipvpn-agent | cut -d: -f3)"
