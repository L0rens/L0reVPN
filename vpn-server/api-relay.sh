#!/usr/bin/env bash
# Forwards TCP 443 on this VPN node to the main API server, so apps whose provider blocks the
# API server's IP still reach it through the node. TLS stays end to end: the node only passes
# encrypted bytes and never sees credentials. The node's IP must be in deploy/api-endpoints.txt.
# Usage (as root): bash api-relay.sh <api-server-ip>      e.g. 104.143.207.93
#   Remotely:      ssh root@NODE 'bash -s' -- 104.143.207.93 < vpn-server/api-relay.sh
# Run it again after the API server's IP changes.
set -euo pipefail
upstream=${1:?Usage: api-relay.sh <api-server-ip>}
python3 -c 'import ipaddress, sys; ipaddress.ip_address(sys.argv[1])' "$upstream" 2>/dev/null ||
    { echo "Not an IP address: $upstream" >&2; exit 2; }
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
