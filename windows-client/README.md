# L0reVPN для Windows

Целевая среда — Windows 10/11 x64 и официальный WireGuard для Windows.
Клиент использует .NET 8 и Avalonia. Системная служба запускает
официальную команду WireGuard `/installtunnelservice`. Она проверяет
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

При желании добавьте к первой команде publish
`-p:VpnApiUrl=https://<имя-api>/api`. При сборке без параметра адрес
вводится один раз в форме входа. Приложение получает список узлов и
конфигурацию через HTTPS API.

## Установка

1. Установите официальный WireGuard для Windows.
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
