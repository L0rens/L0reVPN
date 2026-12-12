#!/usr/bin/env bash
set -euo pipefail

[[ $(id -u) == 0 ]] || { echo 'Run this script as root.' >&2; exit 1; }
command -v setfacl >/dev/null || { echo 'Install the acl package.' >&2; exit 1; }

runtime=/run/lorevpn
socket=$runtime/broker.sock
installed=/usr/local/libexec/lorevpn-broker-access
dropin=/etc/systemd/system/lorevpn-broker.service.d
settings=/etc/lorevpn/desktop.env

if [[ ${1:-} == --apply ]]; then
    [[ ${LOREVPN_DESKTOP_UID:-} =~ ^[1-9][0-9]*$ ]] || exit 1
    for ((attempt = 0; attempt < 50; attempt++)); do
        [[ -S "$socket" ]] && break
        sleep .1
    done
    [[ -S "$socket" ]] || { echo 'The L0reVPN broker socket did not appear.' >&2; exit 1; }
    # Only the selected UID receives extra access. The runtime files keep their own permissions.
    setfacl --set "u::rwx,u:${LOREVPN_DESKTOP_UID}:--x,g::r-x,m::r-x,o::---" "$runtime"
    setfacl --set "u::rw-,u:${LOREVPN_DESKTOP_UID}:rw-,g::rw-,m::rw-,o::---" "$socket"
    exit
fi

[[ $# -eq 1 ]] || { echo "Usage: $0 <desktop-user>" >&2; exit 2; }
uid=$(id -u -- "$1")
[[ $uid =~ ^[1-9][0-9]*$ ]] || { echo 'Choose a desktop user account.' >&2; exit 2; }
[[ -f /etc/systemd/system/lorevpn-broker.service ]] || { echo 'Install the L0reVPN Linux client first.' >&2; exit 1; }
install -d -m 0755 /usr/local/libexec "$dropin"
if [[ ! -d /etc/lorevpn ]]; then install -d -m 0755 /etc/lorevpn; fi
if [[ ! ${BASH_SOURCE[0]} -ef $installed ]]; then
    install -m 0755 "${BASH_SOURCE[0]}" "$installed"
fi
printf 'LOREVPN_DESKTOP_UID=%s\n' "$uid" | install -m 0600 /dev/stdin "$settings"
install -m 0644 /dev/stdin "$dropin/desktop-access.conf" <<'UNIT'
[Service]
EnvironmentFile=/etc/lorevpn/desktop.env
ExecStartPost=/usr/local/libexec/lorevpn-broker-access --apply
UNIT
systemctl daemon-reload
if systemctl is-active --quiet lorevpn-broker.service; then
    LOREVPN_DESKTOP_UID=$uid "$installed" --apply
fi
printf 'L0reVPN broker access configured for %s.\n' "$1"
