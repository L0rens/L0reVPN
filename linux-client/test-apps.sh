#!/usr/bin/env bash
# Run only on a disposable VM. Routes, firewall and test endpoints live in
# separate network namespaces. No external servers or live VPN account.
set -euo pipefail
[[ $EUID = 0 && $# = 1 ]]
group="lorevpntest$$.slice"
base="/sys/fs/cgroup/$group"
mkdir "$base"
trap 'rmdir "$base/a/b/c" "$base/a/b" "$base/a" "$base"' EXIT
mkdir -p "$base/a/b/c"
export base group
unshare -n bash -eu -o pipefail -s -- "$1" <<'NS'
cleanup() {
    nft list table inet lorevpn_apps || :
    for name in direct l0revpn; do
        peer="$group-$name"
        ip netns pids "$peer" | xargs -r kill || :
        ip netns del "$peer" || :
    done
}
trap cleanup EXIT
ip link set lo up
for dev in direct l0revpn; do
    peer="$group-$dev"
    addr=192.0.2
    [[ $dev == direct ]] || addr=10.1.0
    ip netns add "$peer"
    ip link add "$dev" type veth peer name eth0 netns "$peer"
    ip link set "$dev" up
    ip addr add "$addr.2/24" dev "$dev"
    ip -n "$peer" link set eth0 up
    ip -n "$peer" addr add "$addr.1/24" dev eth0
    ip -n "$peer" link set lo up
    ip -n "$peer" addr add 198.51.100.35/32 dev lo
    ip netns exec "$peer" python3 -c '
import socket, select
udp = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
tcp = socket.socket()
for s in (udp, tcp):
    s.bind(("198.51.100.35",12345))
tcp.listen()
while True:
    for s in select.select([tcp,udp],[],[])[0]:
        if s == tcp:
            c, peer = s.accept()
            c.sendall(peer[0].encode())
            c.close()
        else:
            _, peer = udp.recvfrom(1024)
            udp.sendto(peer[0].encode(),peer)
' &
done
ip route add default via 192.0.2.1 dev direct
ip route add default via 10.1.0.1 dev l0revpn table 51909
sysctl -qw net.ipv4.conf.all.rp_filter=1 net.ipv4.conf.all.src_valid_mark=1
ip rule add fwmark 0x4c305650 lookup 51909 pref 5209
sed "s|user.slice/user-1000.slice/user@1000.service/lorevpnapps.slice|$group/a/b/c|" "$1" | nft -f -
send() {
    setpriv --reuid=1000 --regid=1000 --clear-groups python3 -c '
import socket,sys
for kind in (socket.SOCK_DGRAM, socket.SOCK_STREAM):
    with socket.socket(socket.AF_INET,kind) as s:
        s.settimeout(3)
        s.connect(("198.51.100.35",12345))
        if kind == socket.SOCK_DGRAM: s.send(b"test")
        address=s.recv(64).decode()
        print(kind.name, address, flush=True)
        assert address == sys.argv[1]
' "$1"
}
sleep .3
send 192.0.2.2
( echo "$BASHPID" > "$base/a/b/c/cgroup.procs"; send 10.1.0.2 )
send 192.0.2.2
nft list table inet lorevpn_apps
NS
