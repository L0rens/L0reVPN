# L0reVPN для Windows

Целевая среда — Windows 10/11 x64. AmneziaWG использует файлы из
`publish/service/awg-runtime`. Для узлов WireGuard нужен официальный
WireGuard для Windows. Клиент использует .NET 8 и Avalonia.
Системная служба проверяет
схему конфигурации, шифрует её DPAPI от имени LocalSystem и отзывает
интерфейс по окончании аренды. Пользователь работает в GUI под своим
обычным аккаунтом. Локальный именованный канал принимает запросы от
SID, указанного при установке, а клиент сверяет PID сервера канала
со службой в диспетчере служб Windows.

## Сборка

```powershell
dotnet test LoreVpn.sln
dotnet publish App/LoreVpn.App.csproj -c Release -r win-x64 --self-contained true -o publish/app
dotnet publish Service/LoreVpn.Service.csproj -c Release -r win-x64 --self-contained true -o publish/service
```

Для AmneziaWG соберите вложенную службу в Bash на Linux или WSL.

```bash
bash awg/build-runtime.sh publish/service/awg-runtime
```

Для обновления из клиента укажите следующую версию в `App/LoreVpn.App.csproj`
и соберите установщик из `setup/main.go` с архивом `payload.zip` рядом с
исходником. В корне архива должны лежать `install.ps1`, `uninstall.ps1`,
а также каталоги `publish/app` и `publish/service`. На сайте скачивания положите его части и
`manifest.json` в `setup`. Подпишите манифест для клиента ключом P-256,
который соответствует публичному ключу в `App/WindowsUpdater.cs`.

```bash
python3 sign-update.py 1.1.1 /secure/windows-update-key.pem /path/to/dist/setup
```

Публикуйте `windows-update.json` вместе с частями установщика. Приватный
ключ храните отдельно от исходников и сайта.

При желании добавьте к первой команде publish
`-p:VpnApiUrl=https://<имя-api>/api`. При сборке без параметра адрес
вводится один раз в форме входа. Приложение получает список узлов и
конфигурацию через HTTPS API.

## Установка

1. Проверьте, что в сборке есть `publish/service/awg-runtime` для AmneziaWG.
2. Запустите обычный PowerShell под аккаунтом будущего пользователя
   и получите SID командой `[Security.Principal.WindowsIdentity]::GetCurrent().User.Value`.
3. Из повышенного PowerShell выполните установку с этим SID.

   ```powershell
   .\install.ps1 -AppSource .\publish\app -ServiceSource .\publish\service -UserSid '<SID>'
   ```

4. Запустите `C:\Program Files\L0reVPN\App\LoreVpn.exe` обычным
   пользователем. Войдите, выберите узел и подключитесь. В настройках
   можно включить запуск при входе и восстановление последнего VPN.
   Закрытие окна сворачивает клиент в системный трей.

Для удаления сначала выйдите из приложения через трей, затем запустите
`uninstall.ps1` из повышенного PowerShell. Чтобы удалить связанные
с пользователем данные, выйдите из аккаунта в GUI до удаления и
очистите папку `%LOCALAPPDATA%\L0reVPN` при необходимости.
Для диагностики проверьте состояние `Get-Service L0reVPNBroker`,
журнал Application и `wg show l0revpn latest-handshakes` из повышенного
терминала. Журналы службы не содержат ключей и токенов.

### Журнал сбоев Windows с версии 1.1.9

Откройте «Настройки → Журнал сбоев» или введите в Win + R
`%LOCALAPPDATA%\L0reVPN\failures.log`. Файл появляется при первой
записанной ошибке. Записи хранятся локально. При достижении 512 КиБ
предыдущий файл перемещается в `failures.log.1`, заменяя старую копию.

Время указано в UTC. Для диагностики подключения найдите строки с
`stage=TunnelStart` (служба), `stage=Validate` (проверка сеанса),
`stage=Heartbeat` (продление) или `stage=TunnelStop` (отключение).
Поле route указывает способ обращения к API. Direct означает адрес API
внутри туннеля, Relay — ретранслятор внутри туннеля, Dns — адрес из DNS.
None означает, что для этой записи маршрут не указан. Нулевая попытка
означает, что счётчик на этом этапе не ведётся.

С версии 1.1.10 этап Resolve указывает на ошибку разрешения имени, Tcp — на
ошибку при подготовке адаптера или открытии соединения. ADAPTER_NOT_READY
означает, что адрес не стал доступен, DUPLICATE_ADDRESS — конфликт адресов,
WRONG_SOURCE — несовпадение адреса или смену интерфейса при подключении.
