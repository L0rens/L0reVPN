#!/usr/bin/env python3
"""Secure first-time HostVDS API setup: verifies credentials and inventories zones.
Does not start polling, modify Docker containers, or install any VPN nodes.
"""
import getpass
import json
import os
from pathlib import Path
import re
import shutil
import stat
import tempfile
from datetime import datetime, timezone

import urllib.error
import urllib.request

AUTH_URL = 'https://os-api.hostvds.com/eu-west2/identity/v3'
ENV_PATH = Path('/root/lorevpn-server/.env.telegram')

def http_json(url, *, token=None, body=None):
    if not url.startswith('https://os-api.hostvds.com/'):
        raise ValueError('Refusing unexpected API origin')
    headers = {'Accept': 'application/json'}
    if token:
        headers['X-Auth-Token'] = token
    if body is not None:
        headers['Content-Type'] = 'application/json'
    request = urllib.request.Request(url, data=json.dumps(body).encode() if body is not None else None,
                                     headers=headers, method='POST' if body is not None else 'GET')
    try:
        with urllib.request.urlopen(request, timeout=15) as result:
            if 'json' not in result.headers.get('Content-Type', ''):
                raise ValueError('HostVDS returned non-JSON content')
            return json.load(result), result.headers.get('X-Subject-Token')
    except urllib.error.HTTPError as error:
        raise ValueError(f'HostVDS returned HTTP {error.code}') from None

def update_env(values):
    original = ENV_PATH.read_text()
    if not ENV_PATH.is_file() or ENV_PATH.is_symlink():
        raise ValueError('Unsafe Telegram environment path')
    for key in values:
        original = re.sub(rf'(?m)^{re.escape(key)}=.*\n?', '', original)
    added = ''.join(f'{key}={value}\n' for key, value in values.items())
    updated = original.rstrip('\n') + '\n' + added
    backup = Path('/root/backups') / f'env.telegram-before-hostvds-{datetime.now(timezone.utc):%Y%m%dT%H%M%SZ}'
    backup.parent.mkdir(parents=True, exist_ok=True)
    shutil.copy2(ENV_PATH, backup)
    backup.chmod(0o600)
    fd, temp = tempfile.mkstemp(prefix='.env.telegram.hostvds.', dir=str(ENV_PATH.parent))
    try:
        os.fchmod(fd, 0o600)
        with os.fdopen(fd, 'w') as stream:
            stream.write(updated)
        os.replace(temp, ENV_PATH)
    finally:
        if os.path.exists(temp):
            os.unlink(temp)
    print(f'Credentials saved locally in {ENV_PATH} (permissions 0600).')
    print(f'Original settings backed up in {backup}.')
    print('HostVDS polling is OFF until locations and a test node are verified.')

def main():
    if os.geteuid() != 0:
        raise ValueError('Run as root on the main VDS')
    if not ENV_PATH.exists():
        raise ValueError('Missing .env.telegram, no changes made')
    application_id = input('HostVDS Application Credential ID [874c4ac50ad04bd19a5d6b80baa9be77]: ').strip() or '874c4ac50ad04bd19a5d6b80baa9be77'
    if not re.fullmatch(r'[0-9a-f]{32}', application_id):
        raise ValueError('Invalid application ID')
    secret = getpass.getpass('HostVDS Secret (hidden): ')
    if not secret or '\n' in secret or '\r' in secret:
        raise ValueError('Invalid secret')
    login = {'auth': {'identity': {'methods': ['application_credential'],
        'application_credential': {'id': application_id, 'secret': secret}}}}
    identity, token = http_json(AUTH_URL + '/auth/tokens', body=login)
    if not token:
        raise ValueError('HostVDS returned no auth token')
    print('AUTH OK. Discovering region / availability-zone combinations:')
    compute = {}
    for service in identity.get('token', {}).get('catalog', []):
        if service.get('type') == 'compute':
            for endpoint in service.get('endpoints', []):
                if endpoint.get('interface') == 'public':
                    region = endpoint.get('region', '')
                    url = endpoint.get('url', '')
                    if region and url.startswith('https://os-api.hostvds.com/'):
                        compute[region] = url.rstrip('/')
    if not compute:
        raise ValueError('No public Compute endpoints')
    for region, url in sorted(compute.items()):
        try:
            inventory, _ = http_json(url + '/servers/detail?limit=100', token=token)
            machines = inventory.get('servers', [])
            zones = {str(s.get('OS-EXT-AZ:availability_zone', 'unknown')) for s in machines}
            try:
                az_payload, _ = http_json(url + '/os-availability-zone', token=token)
                zones.update(str(z.get('zoneName')) for z in az_payload.get('availabilityZoneInfo', [])
                             if z.get('zoneName') and z.get('zoneName') != 'internal')
            except Exception:
                pass
            print(f'{region}: zones={",".join(sorted(zones)) if zones else "not listed"} instances={len(machines)}')
            for s in machines:
                print(f'  {s.get("name", "unknown")} key={s.get("key_name") or "-"} zone={s.get("OS-EXT-AZ:availability_zone", "?")}')
        except Exception as error:
            print(f'{region}: could not read instance list ({type(error).__name__})')
    update_env({
        'HOSTVDS_AUTO': '0',
        'HOSTVDS_AUTH_URL': AUTH_URL,
        'HOSTVDS_APPLICATION_CREDENTIAL_ID': application_id,
        'HOSTVDS_APPLICATION_CREDENTIAL_SECRET': secret,
        'HOSTVDS_SSH_KEY_NAME': 'lorevpn-auto',
    })
    print('Done. Nothing was restarted.')
if __name__ == '__main__':
    try:
        main()
    except Exception as error:
        print(f'ERROR: {error}')
        raise SystemExit(1)
