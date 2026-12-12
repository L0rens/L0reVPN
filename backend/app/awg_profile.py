"""Shared AmneziaWG 1.x profile for both sides of a tunnel."""
import base64
import hashlib


def parameters(public_key):
    digest = hashlib.sha256(base64.b64decode(public_key, validate=True)).digest()
    headers = {
        f'h{i}': (i << 28) | (int.from_bytes(digest[(i - 1) * 4:i * 4], 'big') & 0x0FFFFFFF)
        for i in range(1, 5)
    }
    return {'jc': 4, 'jmin': 20, 'jmax': 60, 's1': 16, 's2': 24, **headers}


if __name__ == '__main__':
    import sys
    names = ('Jc', 'Jmin', 'Jmax', 'S1', 'S2', 'H1', 'H2', 'H3', 'H4')
    profile = parameters(sys.stdin.read().strip())
    for name in names:
        print(f'{name} = {profile[name.lower()]}')
