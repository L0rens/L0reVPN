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

FROM app AS telegram
COPY --from=wireguard --chown=10001:10001 setup-ubuntu.sh agent.py /opt/lorevpn-node/
COPY --from=wireguard --chown=10001:10001 systemd/ /opt/lorevpn-node/systemd/

FROM app AS api
