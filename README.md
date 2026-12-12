# API, база и Telegram-бот L0reVPN на JustHost

Пакет для Ubuntu 24.04 на `132.243.254.202`. Для API используется домен `dac3bd1e7d9350b4.c30.vm.mydomain.zone` и HTTPS на TCP 443. Для получения сертификата пропустите входящий TCP 80/443 в панели JustHost. Amnezia использует UDP 35736, её контейнер может работать параллельно.

## API

```sh
cd /root/lorevpn-server
./prepare-justhost.sh
docker compose --env-file .env.production -f docker-compose.production.yml up -d --build --wait
curl -fSs https://dac3bd1e7d9350b4.c30.vm.mydomain.zone/healthz
```

Скрипт добавит CLI-плагины Compose и Buildx, если они ещё отсутствуют, и создаст локальные пароли базы и API. После успешного запуска проверка вернёт `{"status":"ok"}`. `state/agents.json` изначально пустой. API принимает логины и хранит аккаунты. Для VPN-подключений добавьте настроенный узел WireGuard по `docs/deploy.md`. Для узла на этом же сервере используйте пути к карте агентов и сокету из инструкции и обновите `VPN_AGENTS_FILE` и `VPN_AGENT_RUN_DIR` в `.env.production`.

## Бот

Перейдите к `docs/telegram.md`. В этом пакете бот уже входит в `backend/app/telegram_bot.py`, а его конфигурация находится в `docker-compose.telegram.yml`.
