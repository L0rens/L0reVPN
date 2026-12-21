"""No-network tests for the opt-in HostVDS discovery adapter."""
import unittest
from unittest.mock import Mock, patch

from app.hostvds_auto import HostVdsAuto, https_url, public_ipv4


class HostVdsAutoTests(unittest.TestCase):
    def test_https_url_rejects_bad_urls(self):
        for url in ('http://host.example/v3', 'https://user:pass@host.example/v3',
                    'https://host.example/v3#fragment', 'not-an-url'):
            with self.subTest(url=url), self.assertRaises(ValueError):
                https_url(url)
        self.assertEqual(https_url('https://host.example/v3/'), 'https://host.example/v3')

    def test_public_ipv4_requires_single_global_address(self):
        self.assertEqual(public_ipv4({'addresses': {'public': [
            {'version': 4, 'addr': '185.190.238.79'},
            {'version': 6, 'addr': '2001:4860:4860::8888'},
        ]}}), '185.190.238.79')
        for ips in ([], [{'version': 4, 'addr': '10.0.0.1'}],
                    [{'version': 4, 'addr': '185.190.238.79'},
                     {'version': 4, 'addr': '185.190.238.249'}]):
            with self.subTest(ips=ips), self.assertRaises(ValueError):
                public_ipv4({'addresses': {'public': ips}})

    def test_sync_ignores_untagged_and_wrong_key(self):
        obj = HostVdsAuto.__new__(HostVdsAuto)
        obj.installer = Mock()
        lock = obj.installer.busy
        lock.acquire.return_value = True
        obj.installer.nodes = {}
        obj.locations = {'eu-west1:fr1': ['FR', 'Paris']}
        obj.stop_event = Mock()
        obj.stop_event.is_set.return_value = False
        obj.telegram = Mock()
        obj.owner_id = 123
        obj.known_ips = Mock(return_value=set())
        obj.install_candidate = Mock()
        addr = {'public': [{'version': 4, 'addr': '185.190.238.249'}]}
        base = {'status': 'ACTIVE', 'name': 'lorevpn-paris-02',
                'OS-EXT-AZ:availability_zone': 'fr1', 'addresses': addr}
        obj.ssh_key_name = 'lorevpn-auto'
        obj.inventory = Mock(return_value=[
            ('eu-west1', dict(base, metadata={})),
            ('eu-west1', dict(base, metadata={'lorevpn_auto': '1'}, key_name='other')),
            ('eu-west1', dict(base, metadata={'lorevpn_auto': '1'}, key_name='lorevpn-auto', id='s-1')),
        ])
        obj.sync()
        obj.install_candidate.assert_called_once_with('s-1', '185.190.238.249',
                                                      'lorevpn-paris-02', ['FR', 'Paris'])
        lock.release.assert_called_once()


if __name__ == '__main__':
    unittest.main()
