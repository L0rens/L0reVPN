# Автообновление клиентов (Windows, Linux, Android)

Все три клиента сами проверяют обновления при запуске и затем каждые 6 часов.
Новая версия ставится после одного подтверждения пользователя.

| Платформа | Откуда берёт | Как ставит |
|---|---|---|
| Windows | релиз `latest` → `windows-update.json` | качает установщик, Windows спрашивает права администратора, клиент перезапускается |
| Linux | релиз `linux-latest` → `linux-update.json` | качает пакет, система спрашивает пароль (pkexec), клиент перезапускается |
| Android | релиз `android-latest` → `android-update.json` | качает APK, Android показывает окно «Установить» |

Каждый манифест подписан ключом ECDSA P-256 (`UPDATE_SIGNING_KEY`), его публичную часть CI вшивает в
приложения. Приложение проверяет подпись, а затем размер и SHA-256 скачанного файла. Без приватного
ключа подделать обновление нельзя. Android дополнительно ставит APK только поверх приложения с той же подписью.

Сборки делает GitHub Actions при пуше в `main`:
- `.github/workflows/windows-installer.yml` — Windows, релиз `vX.Y.Z` (он же latest);
- `.github/workflows/linux-package.yml` — Linux, релиз `linux-latest`;
- `.github/workflows/android-app.yml` — Android, релиз `android-latest`.
Подпись манифестов — `tools/sign-update.sh`.

## Секреты (Settings → Secrets and variables → Actions)

| Имя | Что это |
|---|---|
| `UPDATE_SIGNING_KEY` | приватный ключ подписи обновлений (PEM) |
| `ANDROID_KEYSTORE_BASE64` | хранилище ключа подписи APK (PKCS#12) в base64 |
| `ANDROID_KEYSTORE_PASSWORD` | пароль этого хранилища |

### Как создать (Windows, PowerShell; нужен Git for Windows, в нём есть openssl)

```powershell
cd $env:USERPROFILE\Documents
$openssl = "$env:ProgramFiles\Git\usr\bin\openssl.exe"
# 1. Ключ подписи обновлений -> секрет UPDATE_SIGNING_KEY (весь текст файла)
& $openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256 -out lorevpn-update-key.pem
Get-Content lorevpn-update-key.pem
# 2. Ключ подписи APK. Придумай пароль и подставь вместо ПАРОЛЬ (он же -> ANDROID_KEYSTORE_PASSWORD)
& $openssl req -x509 -newkey rsa:4096 -sha256 -days 10000 -nodes -subj "/CN=L0reVPN" -keyout apk-key.pem -out apk-cert.pem
& $openssl pkcs12 -export -in apk-cert.pem -inkey apk-key.pem -name lorevpn -out lorevpn-release.p12 -passout pass:ПАРОЛЬ
Remove-Item apk-key.pem, apk-cert.pem
# 3. Хранилище в base64 -> секрет ANDROID_KEYSTORE_BASE64 (уже в буфере обмена)
[Convert]::ToBase64String([IO.File]::ReadAllBytes("$PWD\lorevpn-release.p12")) | Set-Clipboard
```

Файлы `lorevpn-update-key.pem` и `lorevpn-release.p12` храни в надёжном месте и никому не передавай.
Если потерять ключ APK, обновления на Android перестанут вставать поверх, и всем придётся переустановить приложение.

## Выпуск новой версии

- Windows и Linux: подними `<Version>` в `windows-client/App/LoreVpn.App.csproj`.
- Android: подними `versionCode` (на 1) и `versionName` в `android-client/app/build.gradle.kts`.

Запушь в `main`, CI соберёт и опубликует. Клиенты предложат обновление в течение 6 часов.

## Переход со старых версий (один раз)

Старые клиенты (Windows 1.1.13 и раньше, Android 0.1.6 и раньше, любой Linux) об этих релизах не знают.
Поставь новую версию вручную один раз:
- Windows — `L0reVPN-Setup.exe` из релиза `v1.1.14`;
- Linux — `L0reVPN-Linux-x64.tar.gz` из `linux-latest`: `tar xzf …`, `cd L0reVPN-Linux-x64`, `sudo ./install.sh "$USER"`;
- Android — `L0reVPN-Android.apk` из `android-latest`. Старое приложение подписано другим ключом,
  поэтому сначала удали его, затем установи новое и войди заново.

## Адрес API

Список адресов API-сервера (`deploy/api-endpoints.txt`) публикуется так же, подписанным, в релизе
`api-endpoints` (`.github/workflows/api-endpoints.yml`, `tools/sign-endpoints.sh`). Подробности и что
делать при смене IP сервера — в `docs/deploy.md`, раздел «Адрес API-сервера и смена его IP».
