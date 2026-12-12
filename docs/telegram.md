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
| `/checkserver LoreVPN-01` | Запустить проверку указанного узла |
| `/delserver LoreVPN-01` | Запросить удаление узла из каталога |

Проверка и удаление принимают название, IP или ID узла. В ответ на
`/delserver` бот выдаёт одноразовую команду `/confirmdelete`. Код действует
две минуты. Подтверждение удаляет запись из каталога и завершает VPN-сеансы
на узле. WireGuard и сама VPS остаются у провайдера.

## Установка VPN-узла из бота

Включите `TELEGRAM_NODE_SETUP=1` в `.env.telegram` и обновите оба сервиса.

```sh
docker compose --env-file .env.production \
  -f docker-compose.production.yml -f docker-compose.telegram.yml \
  up -d --build backend telegram-bot
```

Для нового узла отправьте `/addserver` в личном чате с ботом. Понадобятся
публичный IPv4 Ubuntu-сервера, SSH-логин (root или аккаунт с беспарольным
sudo), SSH-отпечаток ED25519 и пароль. Отпечаток можно получить в уже
проверенном SSH-сеансе на узле командой
`ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub`.

Добавлять узлы может только владелец. Укажите его Telegram ID в
`TELEGRAM_OWNER_ID`; он должен входить в `TELEGRAM_ADMIN_IDS`. Если
`TELEGRAM_OWNER_ID` пуст и в списке администраторов один ID, бот использует
его как ID владельца. С несколькими администраторами ID владельца обязателен.

Бот сверяет отпечаток перед SSH-аутентификацией, пытается сразу удалить
сообщение с паролем и держит пароль в памяти до подключения к узлу.
Обычные чаты Telegram используют облачное хранение. Для этой операции
используйте временный SSH-пароль и смените его после установки.

Далее бот спросит название, код страны и город. Для клиентов он использует
DNS-имя на `sslip.io`, соответствующее IPv4, и WireGuard на UDP 51820.
Откройте этот порт в панели провайдера узла и убедитесь, что основной VPS
доступен SSH узла по TCP 22. После установки API поддерживает связь с
агентом по SSH с отдельным ключом и доступом только к сокету агента.

## Выдача аккаунтов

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
