# Развёртывание на одной Ubuntu VDS

Поддерживаемые цели установки узла — Ubuntu 22.04 и 24.04 с systemd.
Понадобятся публичный IPv4, доступные TCP 80/443, UDP-порт WireGuard
и DNS для API и VPN. Оба имени могут указывать на одну VDS.
Для входа используют URL API вида `https://<имя-api>/api`.

## Подготовка и первый запуск

1. На VDS определите WAN-интерфейс через `ip route show default`.
   Установите Docker Engine с Compose и зависимости сервера.

   ```sh
   sudo apt update
   sudo apt install wireguard-tools nftables dnsmasq-base openssl python3
   ```

2. Проверьте текущее распределение пулов. В пустой production-БД первый
   создаваемый узел получит `pool_index=1`. Запустите скрипт с индексом,
   UDP-портом и вашим WAN-интерфейсом. Скопируйте публичный ключ из вывода.

   ```sh
   sudo ./vpn-server/setup-ubuntu.sh 1 51820 <wan-интерфейс>
   sudo ./vpn-server/check.sh
   ```

3. В существующих правилах хоста и провайдера разрешите TCP 80/443
   и выбранный UDP-порт. Если уже используется firewall с политикой drop,
   разрешите установленный трафик из uplink в `l0revpn`, исходящий из
   `l0revpn` через uplink и DNS из `l0revpn` к его адресу. Скрипт
   добавляет собственную таблицу nftables и фильтрует доступ VPN-клиентов
   к сети VDS. Для IPv6 нужен рабочий маршрут по умолчанию у VDS.
   Для WAN, получающего маршрут из RA, проверьте `accept_ra=2` отдельно.

4. Создайте `/etc/vipvpn/agents.json`. Ключ верхнего уровня — публичный
   ключ интерфейса, `secret` — значение `VPN_AGENT_SECRET` из
   `/etc/vipvpn/agent.env`. Разрешите UID контейнера 10001 чтение этого
   файла. Для обычного Docker можно установить группу файла 10001 и
   режим 0640. Остальные файлы с секретами оставьте доступными владельцу.

   ```json
   {
     "<публичный-ключ>": {
       "socket": "/run/vipvpn/agent.sock",
       "secret": "<значение из agent.env>"
     }
   }
   ```

5. С режимом 0600 создайте `.env.production`, установите
   `VPN_API_HOST` и `VPN_AGENT_GID` из вывода скрипта. В
   `.env.production.db` задайте `POSTGRES_DB`, `POSTGRES_USER` и
   `POSTGRES_PASSWORD`. В `.env.production.backend` задайте
   соответствующие `PGDATABASE`, `PGUSER`, `PGPASSWORD` и отдельный
   `APP_SECRET` (например, значение из `openssl rand -hex 32`).

   ```sh
   docker compose --env-file .env.production -f docker-compose.production.yml config --quiet
   docker compose --env-file .env.production -f docker-compose.production.yml up --build -d --wait
   docker compose --env-file .env.production -f docker-compose.production.yml exec backend python -m app.cli create-admin <логин>
   ```

6. В панели создайте VPN-сервер с DNS-именем, портом и публичным ключом
   интерфейса. Запустите проверку, убедитесь, что статус «В сети».
   В разделе «Пользователи» создайте аккаунт с логином и паролем,
   затем назначьте VIP с датой начала и окончания.

## Смена адреса и диагностика

Обновите A/AAAA VPN-имени и IP записи в панели. Если меняется само имя,
измените hostname там же. Для изменения порта нужно согласованно поменять
`ListenPort`, правила провайдера и запись в панели. При смене ключа также
обновите индекс ключа в `agents.json` и перезапустите интерфейс и агент.
Предыдущие пиры будут отозваны, устройства запросят новую сессию.

Следите за `journalctl -u vipvpn-agent -u vipvpn-dns -u wg-quick@l0revpn`.
Для диагностики используйте `wg show l0revpn latest-handshakes`,
`ip route`, `ip -6 route`, `resolvectl status` и `./vpn-server/check.sh`.
Панель показывает задержку API ↔ агент, CPU load, состояние и время проверки.
Диск и память доступны в ответах API.

Для нового узла создайте отдельную запись и свой пул. Backend также
поддерживает адрес агента `https://…` в deployment-конфигурации вместо
UNIX-сокета. Для удалённого агента потребуется TLS-прокси с защищённым
доступом к его сокету и доверенным сертификатом.

## Данные и резервная копия

Используйте `pg_dump -Fc` из контейнера БД. Храните зашифрованные резервные
копии за пределами VDS, отдельно сохраните конфигурацию и ключи в
защищённом хранилище. Проверьте восстановление БД на тестовом стенде.
Содержимое трафика WireGuard не записывается приложением. В журнале
подключений остаются идентификаторы, типы событий, время и коды ошибок.

## Поддержка и опубликованные правила

Укажите `SUPPORT_EMAIL` в env-файле API. Условия и политика
конфиденциальности доступны по `/api/legal/terms` и `/api/legal/privacy`.
Уточните правила и сроки хранения применительно к своей установке перед
выдачей доступа пользователям.

Пример резервного копирования из корня репозитория:

```sh
umask 077
docker compose --env-file .env.production -f docker-compose.production.yml exec -T db \
  sh -c 'pg_dump -Fc -U "$POSTGRES_USER" "$POSTGRES_DB"' > lorevpn.dump
```

## Зеркало обновлений

GitHub заблокирован в России, поэтому API-сервер сам копирует последние релизы
(Windows, Linux, Android) с GitHub каждые 10 минут и раздаёт их по адресу
`https://<VPN_API_HOST>/api/updates/<windows|linux|android>/<файл>`. Клиенты
сначала берут обновления оттуда (напрямую или через relay), GitHub — запасной
источник. Сервер не обязан быть доверенным: клиент проверяет ECDSA-подпись
манифеста и SHA-256 частей. Файлы лежат в томе `updates`. Переменные
(необязательные): `UPDATE_MIRROR=0` — выключить, `UPDATE_MIRROR_INTERVAL` —
период в секундах, `UPDATE_SOURCE` — адрес релизов. Проверка:

```sh
curl -fsS https://<VPN_API_HOST>/api/updates/windows/windows-update.json | head -c 200
docker compose --env-file .env.production -f docker-compose.production.yml logs backend | grep -i mirror
```

## Адрес API-сервера и смена его IP

Клиенты (Windows и Linux с 1.1.18, Android с 0.1.11) обращаются к API не только
по DNS-имени `VPN_API_HOST`, но и параллельно по известным адресам сервера.
Отвечает первый, который ответил. TLS-сертификат всё равно проверяется по имени,
поэтому адрес решает только, куда идёт соединение. Устаревшая или ошибочная
A/AAAA-запись больше не отключает всех пользователей.

Известные адреса берутся из двух мест:

- `deploy/api-endpoints.txt` в репозитории: CI вшивает их в сборки;
- подписанный список `api-endpoints.json` (релиз `api-endpoints`, тот же ключ
  `UPDATE_SIGNING_KEY`, что у обновлений). Приложения забирают его при запуске и
  раз в 6 часов с зеркала `/api/updates/endpoints/` и с GitHub, так что новый IP
  доходит до уже установленных клиентов без новой версии.

Если у сервера сменился IP:

1. Добавь новый адрес в `deploy/api-endpoints.txt` (старый оставь, пока DNS не
   исправлен) и запушь в `main`. CI опубликует подписанный список и пересоберёт
   приложения.
2. Исправь A/AAAA-запись `VPN_API_HOST` у хостера на новый IP.
3. Проверь с любого компьютера:
   `curl -sS -o /dev/null -w '%{http_code}\n' https://<VPN_API_HOST>/healthz` → `200`.

### Обход блокировки IP сервера через VPN-узлы

Некоторые российские провайдеры режут весь трафик к IP главного сервера. Тогда клиенты
идут к API через VPN-узлы: на узле работает `lorevpn-api-relay` (TCP 443 → IP API-сервера),
а IP узла записан в `deploy/api-endpoints.txt`. TLS при этом сквозной до главного сервера,
узел пропускает только зашифрованные байты.

- Новые узлы бот настраивает сам, если в `.env.production` задан `VPN_API_UPSTREAM=<IPv4 API-сервера>`
  (сейчас `104.143.207.93`). После установки узла добавь его IP в `deploy/api-endpoints.txt`.
- На уже установленном узле (или после смены IP главного сервера) запусти со своего компьютера:

  ```sh
  ssh root@IP_УЗЛА 'bash -s' -- 104.143.207.93 < vpn-server/api-relay.sh
  ```

- Проверка с узла: `curl -sS -o /dev/null -w '%{http_code}\n' --resolve <VPN_API_HOST>:443:127.0.0.1 https://<VPN_API_HOST>/healthz` → `200`.

Telegram-бот раз в 10 минут проверяет каждый адрес, который DNS отдаёт для
`VPN_API_HOST`, и пишет администраторам, если какой-то из них не отвечает
(и ещё раз, когда всё починилось). Бот берёт `VPN_API_HOST` из `.env.production`,
поэтому запускай compose с обоими файлами:

```sh
docker compose --env-file .env.production -f docker-compose.production.yml -f docker-compose.telegram.yml up --build -d --wait
```
