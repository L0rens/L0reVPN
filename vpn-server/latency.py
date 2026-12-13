"""Accept TCP connections for node latency checks without processing requests."""
import socket
import sys


def main(port):
    dual_stack = socket.has_dualstack_ipv6()
    family = socket.AF_INET6 if dual_stack else socket.AF_INET
    with socket.create_server(("", port), family=family, dualstack_ipv6=dual_stack) as listener:
        while True:
            connection, _ = listener.accept()
            connection.close()


if __name__ == "__main__":
    main(int(sys.argv[1]))
