# Windows updater — приёмка (цикл 3, seq55)

Статус: **CONTROL PASS, C-1602 PASS, C-1618 PASS** на одной паре. **C-3010 BLOCKED**
(MSI не возвращает 3010 из-за `REBOOT=ReallySuppress`, который выставляет `/norestart`, и
`MSIRESTARTMANAGERCONTROL=DisableShutdown`), **C-FORCED BLOCKED** (инсталлятор завис после
ACL-инъекции, guest-сессия не вернула результат). PASS по 3010/forced не заявляется.

## 1. Входы

| Объект | Значение |
|---|---|
| Ветка / коммиты | `update-mechanism-stage1` / `fd1486d`, `b18bf03`, **`67118f2`** |
| Baseline 1.3.36 | 82 465 093 B, `5fd1496d65d5373a56e3cd4d0e5c575010d5f7607a020dc8dc0a00416c89ad40` |
| Target 1.3.37 | 82 465 093 B, `5348e28c99cc6a78472516747605d4fd4cf2bf86ee322dd25572bb6e9a5ed13b` |
| Manifest | seq **55**, `d4cc6d3065fe2a874fd8c8543f833a6a42bc1941d6dd8ab77d35470275813312` (verify OK) |
| Payload | app `d34bd34e…`, service `2633fdd9…`, driver `8da08533…` |
| ProductCode | baseline `{BBA3F7F4-EF32-4089-B5E3-830534F06404}`, target `{33877CF8-8FDE-4136-BEB8-D84A6A738B34}` |
| VerifyPackage | PASS для обоих MSI, 527 файлов, runtime 10.0.13, ServerAdmin |
| VM / снимок | `MIGA-QA-Acceptance-20261208` / **`QA-1.3.36-fixed-5FD1496D-share`** |

Снимок снят только после проверки фактических файлов baseline: app `d34bd34e…`,
service `c8d0475e…`, ProductCode `{BBA3F7F4…}`, служба Running.

## 2. Исправления продукта (этот цикл)

`67118f2` — **busy вместо GUI-timeout**: живой msiexec без CA-handshake дольше
`BusyTimeout` (45 с, тест-шов в `UpdateOptions`) больше не убивается «по таймауту 120 с» с
удалением marker и текстом «MIGA не закрылась вовремя». Вместо этого:
- msiexec останавливается как ожидающий installer-mutex,
- marker сохраняется: `outcome=busy`, `installer_exit_code=null`, package/from/to,
- UI показывает «Windows занята другой установкой. Установка не начата — дождитесь
  завершения и нажмите «Повторить обновление».» и кнопки retry/журнал,
- `OffersRetry` разрешает busy без exit code.
Ранние коды 1602/1618/1603/3010 по-прежнему сохраняют marker (fd1486d).
Дополнительно `67118f2` не харденит ACL в тестовом режиме (`HardenDownloadStaging=false`).

Тест: добавлен busy-кейс (реальный живой процесс, `BusyTimeout=600 ms`) — итог
`InstallLaunchOutcome.Busy`, `UPD_INSTALL_BUSY`, marker `busy`, `OffersRetry=true`; число
кейсов сохранено — **62/62**.

## 3. Тесты

`InvitationTests.exe --updater-only`: **62/62, exit 0** под PS 5.1.26100.10248 и pwsh 7.7.0
с грязным `PSModulePath` (`TESTS/ps51-updater.log`, `TESTS/ps7-updater.log`).

## 4. Матрица (пара 5fd1496d / 5348e28c / seq55)

| ID | Доказательство | Вердикт |
|---|---|---|
| **C-CONTROL** | `returning 0`; ARP 1.3.37; app `d34bd34e…`, service `2633fdd9…`; config `519636…`; служба Running; readiness **3239 ms**; новая GUI pid 7884 session 1 | **PASS** |
| **C-1602** | реальный 1602 (`C-1602/install-1602.log`); marker `installer_exit_code=1602/outcome=cancelled`; `RetryButton`+`OpenLogButton`; retry: cache hit, `returning 0`, 1.3.37, служба Running, `UPD_SEQUENCE` нет, config цел | **PASS** |
| **C-1618** | guard-MSI в InstallExecute → `MainEngineThread is returning 1618` (первичка `msi_return_first`), marker `outcome=busy` + busy-текст + `RetryButton`; после снятия guard повторные retry (транзакция guard освобождалась с задержкой) → `returning 0`, 1.3.37, service Running, cache hit, `UPD_SEQUENCE` нет, config цел | **PASS** |
| **C-3010** | MSI вернул **0**, 3010 нет; `files_in_use=false`; marker без 3010; причина: пакет задаёт `MSIRESTARTMANAGERCONTROL=DisableShutdown`, а `/norestart` выставляет `REBOOT=ReallySuppress` — reboot не планируется; post-reboot проверка: marker `null`, служба Running, 1.3.37 | **BLOCKED** |
| **C-FORCED** | ACL-deny на INSTALLFOLDER; клик install выполнен, инсталлятор завис, guest-сессия перестала отвечать, `result.json` нет; 1603 не получен | **BLOCKED** |

## 5. Точные причины блокеров

- **3010.** Реальный 3010 невозможен на этом пакете в текущей конфигурации: `Package.wxs`
  задаёт `MSIRESTARTMANAGERCONTROL=DisableShutdown`, а `msiexec /norestart` устанавливает
  `REBOOT=ReallySuppress`; при таком сочетании MSI не планирует перезагрузку и возвращает 0.
  Держатель `miga_client.exe` (FileShare.Read) не приводит к FilesInUse. Для 3010 нужно
  решение по продукту: либо не подавлять reboot (управлять перезапуском отдельно), либо
  использовать файл/компонент, который MSI обязан заменить с планированием reboot.
- **FORCED.** После ACL-deny установка зависла, guest-control потерял сессию, результат не
  собран. Это инструментальный блокер, не результат продукта; 1603 не заявляется.

## 6. Первичка

`pult-artifacts/update-implementation/evidence/qa-windows-acceptance-20261210-r4/`

- `CONTROL/` (result PASS, install-control.log, UI/PNG)
- `C-1602/` (result PASS, install-1602.log, install-retry.log, ui-after-1602.txt, PNG)
- `C-1618/` (result PASS: `msi_return_first` = 1618, retry = 0; `result-r6.json` — первая
  фиксация busy; `scenario*.log`)
- `C-3010/` (result, `post-reboot.json`, host/scenario logs)
- `C-FORCED/` (host/scenario logs, результата нет)
- `TESTS/`, `00-inputs/` (hashes seq55, manifest, verification), `HARNESS/*.ps1`,
  `BUILD/build.log`
