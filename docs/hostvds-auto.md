# HostVDS: automatic AmneziaWG node onboarding

This feature is **opt-in**. It discovers *only explicitly tagged* HostVDS OpenStack VPSs, authenticates with a dedicated SSH key, installs AmneziaWG using the existing node installer and adds nodes to the client catalog after agent health-check. It does **not** delete or reconfigure existing nodes or migrate the API server.

**HostVDS uses OpenStack.** Verify that your account permits Keystone v3 application credentials and that its API exposes the Compute service catalog. Each OpenStack region can contain several availability zones (datacenters). Do not guess location mappings.

## Once per HostVDS account

1. Create a dedicated read-only or minimally privileged Keystone application credential that can list Compute servers (HostVDS OpenStack dashboard). Do **not** share it in chat or commit it to GitHub.
2. On the main VDS, generate the bootstrap SSH key in the Telegram-bot persistent volume:

   ```bash
   STATE=$(docker volume inspect vipvpn-production_telegram_state --format '{{.Mountpoint}}')
   test -d "$STATE" || exit 1
   test ! -e "$STATE/hostvds-bootstrap-key" || { echo 'Key exists; do not overwrite'; exit 1; }
   ssh-keygen -q -t ed25519 -N '' -f "$STATE/hostvds-bootstrap-key"
   chown 10001:10001 "$STATE/hostvds-bootstrap-key"
   chmod 600 "$STATE/hostvds-bootstrap-key"
   cat "$STATE/hostvds-bootstrap-key.pub"
   ```

3. Import **only the displayed public key** into HostVDS SSH keys (for example, name it `lorevpn-auto`). When renting a new VPN node, select this key for the server's root account, use Ubuntu, and open TCP 22 and UDP 51820.
4. Configure the following **only in** `/root/lorevpn-server/.env.telegram` on the main VDS. Get the precise Keystone endpoint from the HostVDS cloud dashboard, and obtain actual AZ names from your HostVDS project:

   ```dotenv
   HOSTVDS_AUTO=1
   HOSTVDS_AUTH_URL=https://YOUR-KEYSTONE-ENDPOINT/v3
   HOSTVDS_APPLICATION_CREDENTIAL_ID=YOUR-ID
   HOSTVDS_APPLICATION_CREDENTIAL_SECRET=YOUR-SECRET
   HOSTVDS_SSH_KEY_NAME=lorevpn-auto
   HOSTVDS_LOCATIONS={"eu-west1:YOUR-FRANCE-AZ":["FR","Paris"],"eu-north1:YOUR-FINLAND-AZ":["FI","Helsinki"]}
   ```

   Also keep `TELEGRAM_NODE_SETUP=1` and `TELEGRAM_OWNER_ID` configured. The JSON must be on one line. The France/Finland AZ values above are placeholders; they are *not* asserted HostVDS AZ identifiers.

5. Deploy the changed bot sources and rebuild **only** the Telegram bot, preserving the existing state volume, UID 10001 and database. Do not run two bots using the same token.

## Every new VPN node

In HostVDS create an Ubuntu VPS with:
- Name `lorevpn-paris-02` (or any `lorevpn-*` name).
- Selected SSH key: `lorevpn-auto`.
- OpenStack instance metadata: `lorevpn_auto=1`.
- A valid region and availability zone mapped in `HOSTVDS_LOCATIONS`.
- Public IPv4 and network access to TCP 22 / UDP 51820.

The bot checks approximately every three minutes. It notifies the Telegram owner on install success/failure. A node is published only after successful installation and health check.

## Safety and limitations

- Existing nodes without the explicit marker are ignored; no automatic deletion.
- If the account UI does not expose OpenStack metadata and SSH-key selection, create a properly configured VM using the OpenStack API/CLI. Renting an unmarked VM in the panel alone will **not** auto-add it.
- Initial SSH host key is pinned on first connection only after confirming the instance in OpenStack inventory and authenticating the chosen cloud SSH key. This is trust-on-first-use, not cryptographic cloud attestation.
- Upstream HostVDS networking, cloud credentials, OpenStack permissions and a working SSH key are **required**. Nothing in this PR changes the VPN connection problem already observed on Arch Linux.
- If no `HOSTVDS_AUTO=1` is set, feature is off. Existing Telegram behavior is unchanged.
- For diagnosis, use `docker logs --tail 100 vipvpn-production-telegram-bot-1` and look for `HostVDS` lines. Never paste environment secrets.
