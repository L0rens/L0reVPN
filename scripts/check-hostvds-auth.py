#!/usr/bin/env python3
"""Read-only HostVDS Keystone connectivity check; never writes credentials."""
import getpass
import json
import sys
import urllib.error
import urllib.request

AUTH = "https://os-api.hostvds.com/eu-west2/identity/v3/auth/tokens"

def main():
    credential_id = input("HostVDS Application Credential ID: ").strip()
    if not credential_id:
        sys.exit("ID is empty")
    secret = getpass.getpass("HostVDS Secret (hidden, not saved): ")
    if not secret:
        sys.exit("Secret is empty")
    body = json.dumps({"auth": {"identity": {"methods": ["application_credential"], "application_credential": {
        "id": credential_id, "secret": secret
    }}}}).encode()
    secret = None
    request = urllib.request.Request(
        AUTH, data=body, headers={"Content-Type": "application/json"}, method="POST")
    try:
        with urllib.request.urlopen(request, timeout=12) as response:
            token = response.headers.get("X-Subject-Token")
            content_type = response.headers.get("Content-Type", "")
            if "json" not in content_type:
                print(f"AUTH FAILED: unexpected content type {content_type.split(';')[0]}")
                return 1
            try:
                catalog = json.load(response)["token"].get("catalog", [])
            except (ValueError, KeyError, TypeError):
                print("AUTH FAILED: invalid OpenStack JSON response")
                return 1
    except urllib.error.HTTPError as error:
        print(f"AUTH FAILED: HTTP {error.code} (no secrets printed)")
        return 1
    except Exception as error:
        print(f"CONNECTION FAILED: {type(error).__name__} (no secrets printed)")
        return 1
    finally:
        body = None
    if not token:
        print("AUTH FAILED: missing token")
        return 1
    print("AUTH OK. Public Compute endpoints:")
    found = False
    for service in catalog:
        if service.get("type") == "compute":
            for endpoint in service.get("endpoints", []):
                if endpoint.get("interface") == "public":
                    print(f"  region={endpoint.get('region', '?')} url={endpoint.get('url', '')}")
                    found = True
    if not found:
        print("WARNING: no public compute endpoints in catalog")
    print("No credentials, tokens or configuration files saved.")
    return 0

if __name__ == "__main__":
    sys.exit(main())
