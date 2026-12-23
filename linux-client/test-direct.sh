#!/usr/bin/env bash
# Run only on a disposable test VM. Network routes are scoped to a fresh netns.
set -euo pipefail
[[ $EUID = 0 && $# = 1 ]]
group="lorevpntest$$.slice"
base="/sys/fs/cgroup/$group"
mkdir "$base"
trap 'rmdir "$base/a/b/c" "$base/a/b" "$base/a" "$base"' EXIT
mkdir -p "$base/a/b/c"
export base group
unshare -n bash -eu -o pipefail -s -- "$1" <<'NS'
ip link set lo up
for dev in direct l0revpn; do
    ip link add "$dev" type dummy
    ip link set "$dev" up
done
ip addr add 192.0.2.1/24 dev direct
ip addr add 10.1.0.2/32 dev l0revpn
ip route add default dev direct
ip route add default dev l0revpn table 51820
ip rule add pref 32765 lookup 51820
ip rule add fwmark 0x4c305650 lookup main pref 5209
sed "s|user.slice/user-1000.slice/user@1000.service/lorevpndirect.slice|$group/a/b/c|" "$1" | nft -f -
send() {
    setpriv --reuid=1000 --regid=1000 --clear-groups python3 -c 'import socket; socket.socket(socket.AF_INET,socket.SOCK_DGRAM).sendto(b"test",("198.51.100.35",12345))'
}
check() {
    nft list chain inet lorevpn_bypass postrouting | grep -q "counter packets $1 "
}
send
check 0
( echo "$BASHPID" > "$base/a/b/c/cgroup.procs"; send )
check 1
send
check 1
nft list table inet lorevpn_bypass
NS
