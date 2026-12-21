FROM python:3.12-slim-bookworm AS app
ENV PYTHONDONTWRITEBYTECODE=1 PYTHONUNBUFFERED=1
WORKDIR /app
COPY requirements.txt .
RUN --mount=type=secret,id=proxy_ca \
    if [ -f /run/secrets/proxy_ca ]; then export PIP_CERT=/run/secrets/proxy_ca; fi \
    && pip install --no-cache-dir -r requirements.txt
COPY --chown=10001:10001 . .
RUN install -d -o 10001 -g 10001 -m 0700 /var/lib/lorevpn-bot
USER 10001:10001
CMD ["sh", "-ec", "alembic upgrade head && exec uvicorn app.main:app --host 0.0.0.0 --port 8000 --no-proxy-headers --no-access-log"]

FROM golang:1.25.0-bookworm AS awg
RUN --mount=type=secret,id=proxy_ca \
    if [ -f /run/secrets/proxy_ca ]; then export SSL_CERT_FILE=/run/secrets/proxy_ca; fi \
    && GOMAXPROCS=2 CGO_ENABLED=0 go install -trimpath github.com/amnezia-vpn/amneziawg-go/v3@v3.1.20261116

FROM postgres:16-bookworm AS pgclient

FROM app AS telegram
USER root
RUN apt-get update && apt-get install -y --no-install-recommends libpq5 liblz4-1 libzstd1 \
    && rm -rf /var/lib/apt/lists/*
COPY --from=pgclient /usr/lib/postgresql/16/bin/pg_dump /usr/local/bin/pg_dump
USER 10001:10001
COPY --from=awg --chown=10001:10001 /go/bin/amneziawg-go /opt/lorevpn-node/
COPY --from=wireguard --chown=10001:10001 setup-ubuntu.sh install-awg-tools.sh agent.py latency.py api-relay.sh /opt/lorevpn-node/
COPY --from=wireguard --chown=10001:10001 systemd/ /opt/lorevpn-node/systemd/

FROM app AS api
