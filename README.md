# VIP VPN

Монорепозиторий VPN-сервиса с контролем доступа по VIP-подписке. Локальный
стенд использует FastAPI, PostgreSQL, Alembic, Caddy и mock VPN-агент.
На одной VDS в Литве API, PostgreSQL и узел WireGuard можно разместить на
одной машине. Клиенты будут получать адреса серверов через API.

## Этап 1. Локальный стенд

Нужны Docker Engine и Docker Compose v2. Конфигурация `.env.development`
и её значения предназначены для разработки. Локальный HTTP слушает
`127.0.0.1:3000`. Для другой среды скопируйте `.env.example` в
`.env` и задайте собственные значения.

```sh
docker compose --env-file .env.development config --quiet
docker compose --env-file .env.development up --build -d --wait
curl --fail http://localhost:3000/healthz
curl --fail http://localhost:3000/api/openapi.json
docker compose --env-file .env.development exec backend alembic current
./tests/smoke-compose.sh
```

Команда `docker compose --env-file .env.development down` останавливает
сервисы, сохраняя данные. Добавление `-v` удаляет локальную БД.

Изменённые файлы этапа включают `docker-compose.yml`, `.env.example`,
`.env.development`, `backend/migrations/`, `infra/caddy/`,
`admin-panel/` и `vpn-server/mock/`.

## Этап 2. Аккаунты, токены и VIP

На работающем development-стенде можно создать тестовые записи.

```sh
docker compose --env-file .env.development exec backend python -m app.cli seed
docker compose --env-file .env.development exec -T backend python -m unittest discover -s tests -v
```

Пользователи `admin@vpn.test`, `vip@vpn.test`, `expired@vpn.test` и
`blocked@vpn.test` используют dev-only пароль `dev-only-vpn-password`.
В production создавайте администратора интерактивно через
`python -m app.cli create-admin <email>`. OpenAPI доступен в `/api/docs`.

Access token действует 15 минут. Refresh token ротируется при обновлении,
а выход отзывает сессию. При вычислении VIP учитываются обе даты и
сохранённый статус. Чтобы доставлять коды восстановления, настройте
`SMTP_HOST`, `SMTP_PORT`, `SMTP_FROM` и при необходимости
`SMTP_USERNAME` с `SMTP_PASSWORD`. SMTP должен поддерживать STARTTLS.

Изменённые файлы этапа включают `backend/app/auth.py`, `security.py`,
`db.py`, `cli.py`, `main.py` и `backend/tests/`.
