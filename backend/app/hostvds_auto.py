"""Opt-in automatic provisioning of explicitly tagged HostVDS OpenStack instances."""
import base64
import hashlib
import ipaddress
import json
import logging
import os
import re
import threading
import time
from uuid import UUID
from pathlib import Path
from urllib.parse import urlparse

import httpx
import paramiko

from .node_setup import SetupFailure

LOG = logging.getLogger(__name__)


def https_url(value):
    parsed = urlparse(value)
    if parsed.scheme != 'https' or not parsed.hostname or parsed.username or parsed.password or parsed.fragment:
        raise ValueError('OpenStack API URLs must use HTTPS and must not embed credentials')
    return value.rstrip('/')


def public_ipv4(server):
    matches = set()
    for addresses in server.get('addresses', {}).values():
        for entry in addresses:
            if entry.get('version') != 4:
                continue
            try:
                address = ipaddress.IPv4Address(entry.get('addr', ''))
            except ipaddress.AddressValueError:
                continue
            if address.is_global:
                matches.add(str(address))
    if len(matches) != 1:
        raise ValueError('Expected exactly one public IPv4')
    return matches.pop()


def fingerprint(key):
    return 'SHA256:' + base64.b64encode(hashlib.sha256(key.asbytes()).digest()).decode().rstrip('=')


class HostVdsAuto:
    """Manage explicitly enrolled HostVDS instances; retire only verified deleted instances."""

    def __init__(self, installer, telegram, owner_id, state_dir, config):
        self.installer, self.telegram, self.owner_id = installer, telegram, owner_id
        self.auth_url = https_url(config['HOSTVDS_AUTH_URL'])
        if not self.auth_url.endswith('/v3'):
            raise ValueError('HOSTVDS_AUTH_URL must end in /v3')
        self.credential_id = config['HOSTVDS_APPLICATION_CREDENTIAL_ID']
        self.credential_secret = config['HOSTVDS_APPLICATION_CREDENTIAL_SECRET']
        self.ssh_key_name = config['HOSTVDS_SSH_KEY_NAME']
        self.all_regions = config.get('HOSTVDS_ALL_REGIONS') == '1'
        self.auto_delete = config.get('HOSTVDS_AUTO_DELETE') == '1'
        self.locations = json.loads(config['HOSTVDS_LOCATIONS'])
        if not isinstance(self.locations, dict) or not self.locations:
            raise ValueError('HOSTVDS_LOCATIONS must map region:zone to [country, city]')
        for location in self.locations.values():
            if (not isinstance(location, list) or len(location) != 2 or
                not re.fullmatch('[A-Z]{2}', location[0]) or not location[1]):
                raise ValueError('Invalid HOSTVDS_LOCATIONS entry')
        self.private_key = paramiko.Ed25519Key.from_private_key_file(str(Path(state_dir) / 'hostvds-bootstrap-key'))
        self.state_path = Path(state_dir) / 'hostvds-auto-state.json'
        self.stop_event = threading.Event()
        self.thread = None

    def inventory(self):
        # Keystone v3 application credentials do not expose the HostVDS account password.
        auth = {'auth': {'identity': {'methods': ['application_credential'],
                   'application_credential': {'id': self.credential_id, 'secret': self.credential_secret}}}}
        with httpx.Client(timeout=15, trust_env=False, follow_redirects=False) as client:
            response = client.post(self.auth_url + '/auth/tokens', json=auth)
            response.raise_for_status()
            token = response.headers['x-subject-token']
            catalog = response.json()['token']['catalog']
            allowed_regions = {key.split(':', 1)[0] for key in self.locations}
            result = []
            self.complete_regions = {}
            self.catalog_token = token
            for service in catalog:
                if service.get('type') != 'compute':
                    continue
                for endpoint in service.get('endpoints', []):
                    region = endpoint.get('region')
                    if endpoint.get('interface') != 'public' or (not self.all_regions and region not in allowed_regions):
                        continue
                    base = https_url(endpoint['url'])
                    marker = None
                    regional_servers = []
                    try:
                        for _ in range(20):
                            params = {'limit': 100}
                            if marker:
                                params['marker'] = marker
                            reply = client.get(base + '/servers/detail', params=params,
                                               headers={'X-Auth-Token': token})
                            reply.raise_for_status()
                            if 'json' not in reply.headers.get('content-type', ''):
                                raise ValueError('Non-JSON Compute API response')
                            servers = reply.json()['servers']
                            regional_servers.extend(servers)
                            if len(servers) < 100:
                                break
                            marker = servers[-1]['id']
                        else:
                            raise ValueError('Too many HostVDS servers; inventory incomplete')
                        result.extend((region, server) for server in regional_servers)
                        self.complete_regions[region] = base
                    except (httpx.HTTPError, ValueError, KeyError, TypeError) as error:
                        LOG.warning('HostVDS region %s unavailable (%s)', region, type(error).__name__)
                        continue
            return result

    def known_ips(self):
        known = {node['address'] for node in self.installer.nodes.values()}
        with self.installer.admin_factory() as api:
            for offset in range(0, 1000, 100):
                page = api.call('GET', '/servers', params={'limit': 100, 'offset': offset})
                known.update(item['current_ip'] for item in page
                             if item.get('is_active') and not item.get('deleted_at'))
                if len(page) < 100:
                    break
        return known

    def read_state(self):
        return json.loads(self.state_path.read_text()) if self.state_path.exists() else {}

    def save_state(self, state):
        temp = self.state_path.with_suffix('.tmp')
        temp.write_text(json.dumps(state, sort_keys=True))
        temp.chmod(0o600)
        temp.replace(self.state_path)

    def install_candidate(self, server_id, ip, name, location):
        # Trust on first use: a matching OpenStack instance, named SSH key, and
        # successful key authentication are required; later host-key changes fail closed.
        state = self.read_state()
        pinned = state.get(server_id)
        if pinned and pinned['ip'] != ip:
            raise SetupFailure('Cloud instance IP changed; refusing automatic SSH trust reset')
        with self.installer.open_hostvds_ssh(ip, pinned['fingerprint'] if pinned else None) as transport:
            observed = fingerprint(transport.get_remote_server_key())
            transport.auth_publickey('root', self.private_key)
            if not transport.is_authenticated():
                raise SetupFailure('HostVDS instance rejected the configured bootstrap key')
            if not pinned:
                state[server_id] = {'ip': ip, 'fingerprint': observed}
                self.save_state(state)
            self.installer.install_authenticated(
                ['amneziawg', ip, 'root', observed, '', name, ' '.join(location)], transport)

    def record_owned_nodes(self, inventory):
        """Bind cloud UUID to managed catalog UUID while the instance still exists."""
        state = self.read_state()
        changed = False
        for region, server in inventory:
            cloud_id = server.get('id')
            entry = state.get(cloud_id)
            if not entry or server.get('key_name') != self.ssh_key_name:
                continue
            try:
                ip = public_ipv4(server)
            except ValueError:
                continue
            if entry.get('ip') != ip:
                continue
            matches = [(key, node) for key, node in self.installer.nodes.items()
                       if node.get('address') == ip and node.get('fingerprint') == entry.get('fingerprint')]
            if len(matches) != 1:
                continue
            key, node = matches[0]
            filename = Path(node['socket']).name
            try:
                node_id = str(UUID(filename.removeprefix('node-').removesuffix('.sock')))
            except ValueError:
                continue
            if entry.get('node_id') and entry['node_id'] != node_id:
                continue
            with self.installer.admin_factory() as api:
                current = api.call('GET', f'/servers/{node_id}')
            if (current.get('current_ip') != ip or current.get('public_key') != key or
                    current.get('name') != server.get('name')):
                continue
            new = dict(entry, region=region, node_id=node_id, public_key=key,
                       name=current['name'], missing_since=0, missing_count=0)
            if new != entry:
                state[cloud_id] = new
                changed = True
        if changed:
            self.save_state(state)

    def retire_missing(self, inventory):
        """Require complete regional inventory AND repeated direct 404 confirmations."""
        state = self.read_state()
        present = {server.get('id') for _, server in inventory}
        regions = getattr(self, 'complete_regions', {})
        now = time.time()
        for cloud_id, entry in list(state.items()):
            if not entry.get('node_id') or not entry.get('public_key'):
                continue
            base = regions.get(entry.get('region'))
            if cloud_id in present or not base:
                if entry.get('missing_count'):
                    entry.update(missing_count=0, missing_since=0)
                    self.save_state(state)
                continue
            try:
                cloud_id = str(UUID(cloud_id))
                if not base.startswith('https://os-api.hostvds.com/'):
                    continue
                with httpx.Client(timeout=15, trust_env=False, follow_redirects=False) as client:
                    reply = client.get(base + '/servers/' + cloud_id,
                                       headers={'X-Auth-Token': self.catalog_token})
                missing = reply.status_code == 404 and 'json' in reply.headers.get('content-type', '')
                if missing:
                    payload = reply.json()
                    missing = isinstance(payload.get('itemNotFound'), dict)
            except (httpx.HTTPError, ValueError, TypeError, KeyError):
                missing = False
            if not missing:
                entry.update(missing_count=0, missing_since=0)
                self.save_state(state)
                continue
            entry['missing_count'] = entry.get('missing_count', 0) + 1
            if not entry.get('missing_since'):
                entry['missing_since'] = now
            self.save_state(state)
            if entry['missing_count'] < 3 or now - entry['missing_since'] < 360:
                continue
            node_id = str(UUID(entry['node_id']))
            node = self.installer.nodes.get(entry['public_key'])
            if not node or node.get('address') != entry['ip'] or node.get('fingerprint') != entry['fingerprint']:
                continue
            if Path(node['socket']).name != f'node-{node_id}.sock':
                continue
            with self.installer.admin_factory() as api:
                path = f'/servers/{node_id}'
                current = api.call('GET', path)
                if (current.get('current_ip') != entry['ip'] or
                        current.get('public_key') != entry['public_key'] or
                        current.get('name') != entry['name']):
                    continue
                api.call('DELETE', path)
            self.installer.forget(node_id)
            del state[cloud_id]
            self.save_state(state)
            LOG.info('HostVDS retired deleted cloud instance %s', cloud_id)
            try:
                self.telegram.send(self.owner_id, f'HostVDS: удалён из VPN-каталога {entry["name"]}.')
            except Exception:
                LOG.warning('HostVDS retirement notification failed')

    def sync(self):
        if not self.installer.busy.acquire(blocking=False):
            return
        try:
            known = self.known_ips()
            inventory = self.inventory()
            if getattr(self, 'auto_delete', False):
                self.record_owned_nodes(inventory)
                self.retire_missing(inventory)
            for region, server in inventory:
                if self.stop_event.is_set():
                    break
                metadata = server.get('metadata') or {}
                zone = server.get('OS-EXT-AZ:availability_zone', '')
                location = self.locations.get(f'{region}:{zone}')
                name = server.get('name', '')
                # An explicit country/city/number name plus the dedicated SSH key
                # is an opt-in even when the hosting panel has no metadata editor.
                named = re.fullmatch(r'lorevpn-([A-Za-z]{2})-([A-Za-z]+(?:-[A-Za-z]+)*)-([0-9]{1,6})', name)
                explicit_name = bool(getattr(self, 'all_regions', False) and named and len(name) <= 68)
                if explicit_name:
                    declared = [named.group(1).upper(), named.group(2).replace('-', ' ').title()]
                    if location and declared[0] != location[0]:
                        LOG.warning('HostVDS named country conflicts with configured region %s', region)
                        continue
                    if not location:
                        location = declared
                if (server.get('status') != 'ACTIVE' or
                    (metadata.get('lorevpn_auto') != '1' and not explicit_name) or
                    server.get('key_name') != self.ssh_key_name or not location or
                    not re.fullmatch(r'lorevpn-[a-zA-Z0-9-]{1,60}', name)):
                    continue
                try:
                    ip = public_ipv4(server)
                    if ip in known:
                        continue
                    self.install_candidate(server['id'], ip, server['name'], location)
                    known.add(ip)
                    if getattr(self, 'auto_delete', False):
                        self.record_owned_nodes([(region, server)])
                    self.telegram.send(self.owner_id, f'HostVDS: установлен {server["name"]} ({ip}), AmneziaWG.')
                except Exception as error:
                    # Do not log untrusted server responses or anything containing credentials.
                    LOG.warning('HostVDS auto-install failed for %s (%s)', server.get('id'), type(error).__name__)
                    self.telegram.send(self.owner_id, f'HostVDS: узел {server.get("name", "новый")} не установлен. Проверь журнал.')
        finally:
            self.installer.busy.release()

    def loop(self):
        if self.stop_event.wait(30):
            return
        while not self.stop_event.is_set():
            try:
                self.sync()
            except Exception as error:
                LOG.warning('HostVDS inventory sync failed (%s)', type(error).__name__)
            self.stop_event.wait(180)

    def start(self):
        self.thread = threading.Thread(target=self.loop, name='hostvds-auto', daemon=True)
        self.thread.start()

    def close(self):
        self.stop_event.set()
        if self.thread:
            self.thread.join(timeout=3)
