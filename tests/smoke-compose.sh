#!/bin/sh
set -eu

env_file=${VIPVPN_ENV_FILE:-.env.development}
origin=${VIPVPN_TEST_ORIGIN:-http://127.0.0.1:3000}
compose() {
    docker compose --env-file "$env_file" "$@"
}

compose config --quiet
curl --fail --silent --show-error "$origin/healthz" | python3 -c '
import json, sys
assert json.load(sys.stdin) == {"status": "ok"}
'
curl --fail --silent --show-error "$origin/api/openapi.json" | python3 -c '
import json, sys
assert json.load(sys.stdin)["info"]["title"] == "VIP VPN Control Plane"
'
curl --fail --silent --show-error "$origin/" >/dev/null
compose exec -T backend alembic current | tr -d '\r' | grep -q '^0005 (head)$'
compose exec -T mock-vpn python -c "import urllib.request; assert urllib.request.urlopen('http://127.0.0.1:9090/healthz').status == 204"
echo "API, panel, PostgreSQL migration and mock agent: OK"
