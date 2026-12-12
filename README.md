# VIP VPN

Монорепозиторий VPN-сервиса с контролем доступа по VIP-подписке. Локальный
стенд использует FastAPI, PostgreSQL, Alembic, Caddy и mock VPN-агент.
На одной VDS в Литве API, PostgreSQL и узел WireGuard можно разместить на
одной машине. Клиенты будут получать адреса серверов через API.

[Тестовые сборки Android, Windows и Linux](https://github.com/L0rens/L0reVPN/tree/downloads/v0.1.0-preview)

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
`python -m app.cli create-admin <логин>`. OpenAPI доступен в `/api/docs`.

Access token действует 15 минут. Refresh token ротируется при обновлении,
а выход отзывает сессию. При вычислении VIP учитываются обе даты и
сохранённый статус. В админке откройте «Пользователи → Пользователь», задайте логин и пароль
и сохраните аккаунт. VIP назначается отдельно. При необходимости
администратор задаёт новый пароль через «Изменить», при этом старые сессии
и активные подключения отзываются. Клиенты используют логин и пароль.
После обновления существующие аккаунты продолжают входить по прежнему
логину, в том числе если он выглядит как адрес почты.

Изменённые файлы этапа включают `backend/app/auth.py`, `security.py`,
`db.py`, `cli.py`, `main.py` и `backend/tests/`.

## Этап 3. Каталог узлов и сессия устройства

Повторите сборку Compose и команду seed после обновления. Команда
добавляет два mock-узла, устройство и тестовое событие. Для проверки API
выполните `python -m unittest discover -s tests -v` внутри контейнера
`backend`. Mock-записи используют имена `.test` и адреса RFC 5737.

Приложение получает каталог через `GET /api/servers`, регистрирует
публичный ключ в `POST /api/devices/register`, затем запрашивает
`POST /api/devices/{id}/provision`. Полученный токен передаётся
заголовком `X-Client-Session` при `GET /api/config/client-session`.
Токен одноразовый и действует до 35 секунд. Для активного туннеля
предусмотрен heartbeat каждые 25 секунд. Аренда действует до 90 секунд
и ограничивается датой окончания VIP.

Показатель ping соответствует задержке между API и агентом.
В development агент имитирует применение peer. Каталог, адреса и
одноразовые параметры можно проверить без привилегий на хосте.

Изменённые файлы этапа включают `backend/app/vpn.py`, `peers.py`,
`cli.py`, `vpn-server/mock/server.py` и тесты `backend/tests/test_vpn.py`.

## Этап 4. Админ-панель

Пересоберите Compose. Выполните seed для development-среды и
откройте `http://localhost:3000`. Войдите с тестовым администратором
из этапа 2. Проверьте разделы пользователей, VIP, серверов, устройств,
пиров, истории подключений и журнала административных действий.
Токены панели хранятся в памяти вкладки.

Изменённые файлы этапа включают `admin-panel/`, `backend/app/admin.py`
и миграцию `0003_peer_block.py`. Тесты API запускаются той же командой,
что и в этапе 2.

## Администрирование через Telegram

На основной VPS можно запустить Telegram-бота. Он создаёт аккаунты,
выдаёт пароли, управляет VIP и показывает состояние узлов. См.
[настройку бота](docs/telegram.md).

## Этап 5. Агент WireGuard и production

См. [развёртывание на Ubuntu VDS](docs/deploy.md). Реальный агент
применяет разрешённые пары ключей и адресов через `wg` и сам
отзывает просроченные пиры. Запуск его тестов из корня проекта:

```sh
python3 -m unittest discover -s vpn-server/tests -v
bash -n vpn-server/setup-ubuntu.sh vpn-server/check.sh
```

Изменены `vpn-server/`, `backend/app/peers.py`, `maintenance.py`,
`docker-compose.production.yml` и `infra/caddy/Caddyfile.prod`.

## Этап 6. Android

Клиент использует Jetpack Compose, Android Keystore и официальный
WireGuard GoBackend. Команды сборки APK, запуска тестов и задания URL
указаны в [android-client/README.md](android-client/README.md).
Изменённые файлы этапа расположены в `android-client/`.

## Этап 7. Windows

Windows-приложение на Avalonia использует отдельную службу и официальный
WireGuard для Windows. Инструкция сборки, установки, запуска и диагностики
находится в [windows-client/README.md](windows-client/README.md).
Изменённые файлы этапа расположены в `windows-client/`.

## Этап 8. Linux

GUI работает с отдельной службой Go и поддерживает systemd-resolved
и NetworkManager. Установка Ubuntu, Debian, Arch, тесты VPN-брокера,
маршрутов и DNS описаны в [linux-client/README.md](linux-client/README.md).
Изменены `linux-client/` и общий desktop-клиент в `windows-client/App/`.

## Этап 9. Проверка и выпуск

Приложения используют один каталог узлов и один аккаунт. Выбран стек
PostgreSQL с собственной JWT-авторизацией. Для локальной разработки
применяется Compose с mock-агентом, для VDS — [production Compose и
инструкция Ubuntu](docs/deploy.md). Проверьте DNS и доступность HTTPS
перед входом в приложения. Правила доступны в API на `/legal/terms`
и `/legal/privacy`, логирование трафика отключено в реализации сервиса.

Если база размещена в Supabase, используйте её как PostgreSQL.
Настройте `PGHOST`, `PGPORT`, `PGDATABASE`, `PGUSER`, `PGPASSWORD`
и TLS-режим `PGSSLMODE=verify-full` с доверенным CA (`PGSSLROOTCERT`).
Для production Compose переопределите `PGHOST` и зависимость локального
`db` отдельным override-файлом. Alembic применяет те же миграции,
а работу с токенами по-прежнему выполняет API. Supabase Auth сервису
не требуется.

| Проверка | Как повторить |
| --- | --- |
| Compose, PostgreSQL, OpenAPI и mock-узлы | `./tests/smoke-compose.sh` после запуска development Compose |
| Авторизация, VIP, доступ устройств и Admin API | `docker compose --env-file .env.development exec -T backend python -m unittest discover -s tests -v` |
| Серверный агент, отзыв, истечение аренды | `python3 -m unittest discover -s vpn-server/tests -v` |
| Android APK и JVM-тесты | `gradle :app:testDebugUnitTest :app:assembleDebug` в `android-client` |
| Desktop API, состояние, IPC и окно входа | `dotnet test windows-client/Tests/LoreVpn.Tests.csproj` |
| Брокер Linux, маршруты, DNS и истечение аренды | `go test ./...` в `linux-client/broker` |
| Реальный WireGuard | На VDS и целевых системах проверить подключение, внешний IP, DNS, смену адреса и отключение при отзыве VIP |

Тесты агента и брокера используют имитацию системных сетевых команд.
Сборка приложений и API-тесты могут выполняться без реального VPN.
Перед выдачей VIP выполните последнюю строку на целевых системах.
