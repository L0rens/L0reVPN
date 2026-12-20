# Выпуск новых версий клиентов (Windows, Linux, Android)

Автообновления в приложениях нет: новую версию пользователи ставят вручную поверх старой.
Настройки, вход и список раздельного туннеля сохраняются.

Сборки делает GitHub Actions при пуше в `main`:
- `.github/workflows/windows-installer.yml` — Windows, релиз `vX.Y.Z` (он же latest), файл `L0reVPN-Setup.exe`;
- `.github/workflows/linux-package.yml` — Linux, релиз `linux-latest`, файл `L0reVPN-Linux-x64.tar.gz`;
- `.github/workflows/android-app.yml` — Android, релиз `android-latest`, файл `L0reVPN-Android.apk`.

Репозиторий приватный, поэтому скачивает файлы из релизов только владелец (или соавтор).
Пользователям их пересылают напрямую, например в Telegram.

## Выпуск

- Windows и Linux: подними `<Version>` в `windows-client/App/LoreVpn.App.csproj`.
- Android: подними `versionCode` (на 1) и `versionName` в `android-client/app/build.gradle.kts`.

Запушь в `main`, дождись сборок и разошли файлы.

## Установка поверх

- Windows — запустить `L0reVPN-Setup.exe`, он сам закроет старую версию;
- Linux — `tar xzf L0reVPN-Linux-x64.tar.gz`, `cd L0reVPN-Linux-x64`, `sudo ./install.sh "$USER"`;
- Android — открыть `L0reVPN-Android.apk` и нажать «Обновить».

## Секреты (Settings → Secrets and variables → Actions)

| Имя | Что это |
|---|---|
| `ANDROID_KEYSTORE_BASE64` | хранилище ключа подписи APK (PKCS#12) в base64 |
| `ANDROID_KEYSTORE_PASSWORD` | пароль этого хранилища |

`UPDATE_SIGNING_KEY` больше не нужен, его можно удалить.

Файл `lorevpn-release.p12` храни в надёжном месте и никому не передавай. Если потерять ключ APK,
новые версии на Android перестанут вставать поверх, и всем придётся удалить приложение и поставить заново.

## Адрес API

Известные адреса API-сервера (`deploy/api-endpoints.txt`) CI вшивает в сборки. Что делать при смене IP
сервера — в `docs/deploy.md`, раздел «Адрес API-сервера и смена его IP».
