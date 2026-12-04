#!/usr/bin/env bash
set -euo pipefail

systemctl is-active wg-quick@l0revpn vipvpn-agent vipvpn-dns vipvpn-network
wg show l0revpn public-key
wg show l0revpn latest-handshakes
ip -br address show l0revpn
nft list table inet vipvpn
df -h /
free -h
uptime
