# Управление L0reVPN через Telegram

Бот запускается на основной VPS с API L0reVPN. Он использует существующие
аккаунты, подписки и журнал административных действий через внутренний API
Docker. Команды управления выполняются только для числовых Telegram ID из
`TELEGRAM_ADMIN_IDS` в личном чате с ботом.

## Запуск на основной VPS

1. Создайте бота через [@BotFather](https://t.me/BotFather).
2. В корне L0reVPN создайте отдельный служебный аккаунт бота. Для
   production-развёртывания выполните:

   ```sh
   docker compose --env-file .env.production -f docker-compose.production.yml \
     exec backend python -m app.cli create-admin lorevpn-bot
   ```

3. Создайте конфигурацию с доступом только для владельца:

   ```sh
   umask 077
   cp -n .env.telegram.example .env.telegram
   chmod 600 .env.telegram
   ```

   Укажите `TELEGRAM_BOT_TOKEN` от BotFather и
   `TELEGRAM_API_PASSWORD` для учётной записи `lorevpn-bot`. Укажите свой
   числовой Telegram ID в `TELEGRAM_ADMIN_IDS`. Если ID неизвестен, запустите
   бота с пустым списком, отправьте ему `/whoami`, внесите полученный ID
   в файл и повторите команду запуска. Часовой пояс дат VIP задаётся в
   `TELEGRAM_TIMEZONE`, по умолчанию используется `Europe/Moscow`.

4. Запустите сервис:

   ```sh
   docker compose --env-file .env.production \
     -f docker-compose.production.yml -f docker-compose.telegram.yml \
     up --build -d telegram-bot
   ```

5. Откройте личный чат с ботом и отправьте `/start`.

## Команды

| Команда | Действие |
| --- | --- |
| `/create nick` | Создать аккаунт `nick` и получить сгенерированный пароль |
| `/users` или `/users nick` | Посмотреть аккаунты и сроки VIP |
| `/password nick` | Задать новый пароль и отозвать старые сессии |
| `/vip nick 2027-01-15` | Выдать или продлить VIP по указанную дату включительно |
| `/unvip nick` | Отозвать VIP |
| `/block nick` и `/unblock nick` | Управлять блокировкой аккаунта |
| `/disconnect nick` | Завершить активные VPN-сессии |
| `/servers` | Посмотреть состояние и нагрузку узлов |

После `/create` подписка ожидает активации. Когда выдадите VIP, передайте
пользователю логин и пароль. Пароль приходит только в личный чат
вызвавшего команду администратора. Если ответ потерялся, проверьте
аккаунт через `/users nick` и при необходимости выдайте новый пароль
через `/password nick`.

Бот получает обновления через исходящий HTTPS к `api.telegram.org`.
Публичный порт для него не требуется. Журнал можно посмотреть командой:

```sh
docker compose --env-file .env.production \
  -f docker-compose.production.yml -f docker-compose.telegram.yml \
  logs --tail 40 telegram-bot
```
