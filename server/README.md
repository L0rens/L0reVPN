# Ubuntu 24.04 server setup

## Compatibility repair for existing installs

Xray 26.11.9 Reality rejects the TLS handshake sent by sing-box 1.14.4: the latter removes X25519MLKEM768 from its Reality ClientHello, whereas the former requires it. Correct keys can therefore still produce `reality verification failed`. Re-importing the same URI does not fix this mismatch.

For the original installation, copy or stream `repair-reality.sh` to the VDS and run it as root. From the extracted project folder on your computer:

```sh
ssh root@YOUR_SERVER_IPV4 'bash -s' < server/repair-reality.sh
```

It verifies the pinned official sing-box 1.14.4 archive and migrates the server to sing-box while retaining all five profiles, UUIDs, private key, short IDs and target. Original Xray binary/configuration remain intact. A systemd drop-in selects the new binary. On a failed startup or server-local proxy request the drop-in is removed and the old service is restarted. A passing local check is not proof that the client's ISP permits the connection. Reconnect AmneziaVPN with the existing VLESS URI and test browsing/voice separately.

The new file `/etc/l0revpn/sing-box.json` also contains the private server key; never distribute it. After migration `local-check.json` is still an Xray loopback test client, not a user profile. The original installer below requires this repair for sing-box 1.14.4 clients.

`setup-reality.sh` installs the official Xray v26.11.9 amd64 binary with a pinned SHA-256, checks the TLS target, generates separate UUIDs/short IDs, validates the configuration and creates a restricted systemd service. No WireGuard/AmneziaWG or management panel is installed.

Copy the installer to your own VDS and run as root:

```sh
bash /root/l0revpn-setup.sh YOUR_SERVER_IPV4 5
```

It requires working Ubuntu apt repositories, GitHub release downloads and a trusted TLS 1.3/X25519 connection to `www.microsoft.com`. This target is a starting choice, not a promise of availability through your ISP. The installer refuses to overwrite existing L0reVPN keys. If 443 is occupied, it only stops the previously identified `amnezia-xray` container; another service causes setup to stop. The container is retained and its automatic restart is disabled after successful startup. On setup failure after stopping it, the script attempts to restart the old container. Existing new files may need inspection before a retry.

The service listens on IPv4 TCP 443. If UFW is enabled it adds a TCP 443 rule, otherwise it leaves UFW disabled. Provider-level firewall rules must also allow TCP 443. SSH settings are not changed.

## Results

- `/root/L0reVPN-profiles/L0reVPN-01.txt` through `05.txt`: individual secret VLESS import links. Share only the intended person's link.
- Matching `.json` files: sing-box outbound objects for the L0reVPN profile editor.
- `/etc/l0revpn/config.json`: private server configuration. Never distribute.
- `local-check.json`: Xray loopback test client, not a profile for other devices. Keep private.
- Service: `systemctl status l0revpn --no-pager`.
- Diagnostics: `journalctl -u l0revpn -n 40 --no-pager`.

Import one link into L0reVPN on your computer and select a trusted sing-box executable. Configure your browser/app to use HTTP/SOCKS5 `127.0.0.1:2080` (remote DNS for SOCKS). To test the actual computer-to-server path:

```sh
curl --proxy socks5h://127.0.0.1:2080 https://api.ipify.org
```

Compare with the expected VDS egress address. Server process startup alone is not an end-to-end connectivity test. Filtering of the VDS IP/subnet, TLS fingerprints or SNI can still prevent connections. There is no CDN fallback, subscription billing, traffic limit or device-limit enforcement in this installer.

If reverting, first stop/disable the new service, then restore the old container's former restart policy if known and start it. The installer retains its original files and data.
