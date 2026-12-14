# Автообновление Windows-клиента

Клиент проверяет обновления при запуске и затем каждые 6 часов, пока работает в трее.
Источник — последний релиз этого репозитория на GitHub:
`https://github.com/L0rens/L0reVPN/releases/latest/download/windows-update.json`.

## Как это работает

1. GitHub Actions (`.github/workflows/windows-installer.yml`) собирает `L0reVPN-Setup.exe`,
   режет его на части по 32 МБ (`setup-part-NN.bin`) и пишет манифест: версию, размер,
   SHA-256 и список частей.
2. Манифест подписывается ключом ECDSA P-256 из секрета `UPDATE_SIGNING_KEY`. Публичный
   ключ CI сам вычисляет из секрета и вшивает в приложение при сборке.
3. Приложение скачивает `windows-update.json`, проверяет подпись, сравнивает версию со своей
   и предлагает обновиться. Части склеиваются, SHA-256 сверяется с подписанным, затем
   запускается `L0reVPN-Setup.exe --update` (Windows спросит права администратора),
   после установки клиент запускается заново.

Подделать обновление без приватного ключа нельзя: неверная подпись или хэш — установка отменяется.

## Настройка (один раз)

1. Создай ключ.
   - Windows (PowerShell, нужен установленный Git for Windows — в нём есть openssl):
     ```
     & "$env:ProgramFiles\Git\usr\bin\openssl.exe" genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256 -out lorevpn-update-key.pem
     Get-Content lorevpn-update-key.pem
     ```
   - Linux (bash или fish):
     ```
     openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256 -out lorevpn-update-key.pem
     cat lorevpn-update-key.pem
     ```
2. GitHub → репозиторий → Settings → Secrets and variables → Actions → New repository secret:
   имя `UPDATE_SIGNING_KEY`, значение — весь текст файла вместе со строками `-----BEGIN/END PRIVATE KEY-----`.
3. Сохрани `lorevpn-update-key.pem` в надёжном месте и никому не передавай. Если ключ
   потерять, придётся создать новый, и все пользователи один раз обновятся вручную.

Без секрета сборка проходит, но приложение собирается без ключа и само не обновляется.

## Выпуск новой версии

Подними `<Version>` в `windows-client/App/LoreVpn.App.csproj` и запушь в `main`.
CI выпустит релиз `vX.Y.Z` с установщиком и манифестом, клиенты увидят его в течение 6 часов.
Версия должна расти: клиент обновляется только на более новую.
