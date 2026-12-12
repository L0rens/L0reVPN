# Telegram-бот L0reVPN для JustHost

Архив содержит бота и настройки Docker Compose. Для работы нужен запущенный API L0reVPN на этой же VPS. Используй версию проекта `8f27406` или новее. Токен BotFather и пароль задаются на VPS.

## Установка

Загрузи `L0reVPN-Telegram-bot.tar.gz` в корень проекта L0reVPN на VPS, где лежат `.env.production` и `docker-compose.production.yml`. Выполни в этом каталоге:

```bash
tar -xzf L0reVPN-Telegram-bot.tar.gz
umask 077
cp -n telegram-bot/telegram.env.example .env.telegram
chmod 600 .env.telegram
```

Создай служебный аккаунт бота и задай для него отдельный пароль. Если аккаунт `lorevpn-bot` уже создан, используй его существующий пароль.

```bash
docker compose --env-file .env.production -f docker-compose.production.yml \
  exec backend python -m app.cli create-admin lorevpn-bot
```

Создай бота через [@BotFather](https://t.me/BotFather). Открой `.env.telegram` в редакторе и заполни `TELEGRAM_BOT_TOKEN` и `TELEGRAM_API_PASSWORD`. Укажи свой числовой Telegram ID в `TELEGRAM_ADMIN_IDS`.

```bash
docker compose --env-file .env.production \
  -f docker-compose.production.yml -f telegram-bot/compose.yml \
  up -d --build telegram-bot
```

Если ID пока неизвестен, запусти бота с пустым `TELEGRAM_ADMIN_IDS` и отправь ему `/whoami` в личном чате. Впиши полученный ID и повтори запуск. При пустом списке команды управления закрыты. Затем отправь `/start`, чтобы увидеть команды.

## Аккаунты и VIP

- `/create nick` создаёт аккаунт и выдаёт новый пароль.
- `/vip nick 2027-01-15` выдаёт VIP по указанную дату включительно.
- `/password nick` меняет пароль и завершает старые сессии аккаунта.
- `/users` показывает аккаунты и сроки подписок.

Бот использует внутренний адрес `http://backend:8000` в сети Docker Compose. Telegram работает через исходящий HTTPS. Публиковать порт бота не требуется.

```bash
docker compose --env-file .env.production \
  -f docker-compose.production.yml -f telegram-bot/compose.yml \
  logs --tail 40 telegram-bot
```
