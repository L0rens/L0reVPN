#!/usr/bin/env bash
# Prints the API server addresses from deploy/api-endpoints.txt joined with "|" (for -p:VpnApiAddresses).
set -euo pipefail
root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
addresses=$(sed -e 's/#.*//' -e 's/[[:space:]]//g' "$root/deploy/api-endpoints.txt" | grep -v '^$' || true)
[[ -n $addresses ]] || { echo "deploy/api-endpoints.txt has no addresses" >&2; exit 1; }
while read -r address; do
    python3 -c 'import ipaddress,sys; ipaddress.ip_address(sys.argv[1])' "$address" 2>/dev/null ||
        { echo "Not an IP address: $address" >&2; exit 1; }
done <<< "$addresses"
paste -sd'|' <<< "$addresses"
