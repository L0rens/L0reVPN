"""Watches that every address DNS gives for the API host really reaches this server.

When the server's IP changed and the DNS record did not follow, the apps could not reach the API
while everything looked healthy from the inside. The Telegram bot runs this check and tells the
administrators which address is wrong.
"""
import errno
import socket
import ssl

TIMEOUT = 8
# The bot's container may have no IPv6 route: such an address cannot be checked from here.
UNCHECKABLE = {errno.ENETUNREACH, errno.EAFNOSUPPORT, errno.EADDRNOTAVAIL}


def resolve(host, port=443):
    """Unique addresses for the host, IPv4 first."""
    addresses = []
    for family, _type, _proto, _name, sockaddr in socket.getaddrinfo(host, port, type=socket.SOCK_STREAM):
        if sockaddr[0] not in addresses:
            addresses.append(sockaddr[0])
    return sorted(addresses, key=lambda address: ":" in address)


def probe(host, address, port=443, timeout=TIMEOUT, context=None):
    """True when /healthz answers 200 at this address with a valid certificate for host.
    None when the address family cannot be reached from here at all."""
    context = context or ssl.create_default_context()
    try:
        with socket.create_connection((address, port), timeout=timeout) as raw:
            with context.wrap_socket(raw, server_hostname=host) as stream:
                stream.settimeout(timeout)
                stream.sendall(f"GET /healthz HTTP/1.1\r\nHost: {host}\r\nConnection: close\r\n\r\n".encode("ascii"))
                status = stream.recv(64).split(b"\r\n", 1)[0].split()
                return len(status) >= 2 and status[1] == b"200"
    except OSError as error:
        if ":" in address and error.errno in UNCHECKABLE:
            return None
        return False


def check(host, port=443, resolver=resolve, prober=probe):
    """Returns (failing addresses, checked addresses). A DNS failure counts as one failing entry."""
    try:
        addresses = resolver(host, port)
    except OSError:
        return ["DNS: имя не разрешается"], []
    if not addresses:
        return ["DNS: нет адресов"], []
    failing, checked = [], []
    for address in addresses:
        result = prober(host, address, port)
        if result is None:
            continue
        checked.append(address)
        if not result:
            failing.append(address)
    return failing, checked
