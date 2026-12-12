# L0reVPN для Linux

GUI на Avalonia запускается от обычного пользователя. Отдельная служба на
Go работает через systemd, получает типизированные запросы по UNIX-сокету
и создаёт интерфейс и маршруты. AmneziaWG из архива x64 использует
`systemd-resolved`. WireGuard поддерживает также NetworkManager.
Установщик даёт выбранному пользователю доступ к сокету службы через ACL.
Служба восстанавливает этот доступ при перезапуске.

Для замера задержки клиент использует системную команду `ping`.

## Ubuntu 22.04 и 24.04

```sh
sudo apt update
sudo apt install acl wireguard-tools iproute2 iputils-ping nftables libsecret-tools
```

В Ubuntu 22.04 `systemd-resolved` обычно установлен вместе с systemd.
В 24.04 его можно установить явно через
`sudo apt install systemd-resolved`. Проверьте `resolvectl status`.
Если предпочитаете NetworkManager, поставьте `network-manager` и
проверьте `nmcli general status`.

## Debian 12+

```sh
sudo apt update
sudo apt install acl wireguard-tools iproute2 iputils-ping nftables libsecret-tools
```

Настройте один активный менеджер DNS. Для resolved установите
`systemd-resolved` и проверьте `resolvectl status`. Для NetworkManager
установите `network-manager` и проверьте, что он управляет сетью.

## Arch Linux

```sh
sudo pacman -Syu --needed acl wireguard-tools iproute2 iputils nftables libsecret
```

Для NetworkManager установите `networkmanager` через pacman.
Включайте его только если выбрали его как менеджер сети.
Для systemd-resolved проверьте `systemctl status systemd-resolved` и
`resolvectl status`. Если выбираете resolved, включите службу и
настройте `/etc/resolv.conf` согласно выбранной конфигурации Arch.
Cлужба VPN использует `resolvectl`. Пакет `systemd-resolvconf` может
понадобиться другим приложениям, которые вызывают `resolvconf`.

Проверка платформы в Arch:

```sh
uname -r
systemctl --version
wg --version
modinfo wireguard
resolvectl status
ip route
ip -6 route
```

Для модульного WireGuard `modinfo` уловит отсутствующий модуль. Если
WireGuard встроен в ядро, сверяйте конфигурацию ядра и проверяйте работу
через `wg show` после запуска клиента. При обновлении ядра перезагрузитесь
перед проверкой наличия модулей.

## Сборка и установка для всех трёх систем

В корне репозитория выполните:

```sh
mkdir -p linux-client/publish
(cd linux-client/broker && CGO_ENABLED=0 go build -trimpath -o ../publish/lorevpn-broker .)
dotnet publish windows-client/App/LoreVpn.App.csproj -c Release -r linux-x64 --self-contained true -o linux-client/publish/app
sudo ./linux-client/install.sh "$(id -un)"
```

Запустите `lorevpn` обычным пользователем. Укажите адрес HTTPS API
один раз либо задайте `-p:VpnApiUrl=https://<имя-api>/api` при сборке.
Затем войдите в аккаунт, выберите сервер и нажмите «Подключиться».
GUI позволяет включить автозапуск и восстановление последнего VPN.

Чтобы восстановить доступ на уже установленном клиенте, выполните
`sudo ./linux-client/fix-broker-access.sh "$(id -un)"`.

При выборе драйвера `auto` служба сначала проверяет работающий
systemd-resolved. Для явного выбора создайте `/etc/lorevpn/broker.env`
с `LOREVPN_DRIVER=resolved` или `LOREVPN_DRIVER=networkmanager` и
перезапустите `lorevpn-broker`. Имена и маршруты из каталога
передаются через ограниченный канал. Временная конфигурация
создаётся службой в `/run/lorevpn` с правами 0600, удаляется с
интерфейсом и не требует действий пользователя.
Секреты GUI хранятся через Secret Service, если он доступен.
При отсутствии keyring токен и ключ остаются в памяти процесса.

## Диагностика, тесты и удаление

```sh
(cd linux-client/broker && go test ./...)
dotnet test windows-client/Tests/LoreVpn.Tests.csproj
journalctl -u lorevpn-broker -b
ip -br address show l0revpn
ip rule
ip -6 rule
resolvectl status l0revpn
nmcli device show l0revpn
sudo wg show l0revpn latest-handshakes
```

Выберите команды DNS для своего менеджера сети. После отключения
`l0revpn` и его маршруты должны исчезнуть. Для удаления, в том числе
на Arch, отключитесь в GUI и запустите `sudo ./linux-client/uninstall.sh`.
Затем при необходимости уберите пользователя из группы `lorevpn` и
отключите пользовательский автозапуск через настройки приложения.
