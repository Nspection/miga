# Windows updater — приёмка (цикл 4, seq56)

Статус: **C-1602 PASS, C-1618 PASS** на паре seq56. **C-CONTROL FAIL** — обычная установка
вернула **3010** (файл службы был занят в момент InstallFiles), служба осталась Stopped; это
подтверждённая гонка остановки службы (P1 продукту). **C-3010 BLOCKED** — держатель файла
починен (путь вшит в exe, FileShare.Read), но в последнем прогоне guest-сессия перестала
отвечать, валидного FilesInUse/3010 нет. **C-FORCED BLOCKED** — ошибка обвязки
(`-LiteralPath` null), результата нет.

## 1. Входы

| Объект | Значение |
|---|---|
| Ветка / коммиты | `update-mechanism-stage1` / `fd1486d`, `b18bf03`, `67118f2`, **`c14a844`** |
| Baseline 1.3.36 | 82 473 285 B, `6fef01ed473dd54f9e69f65aed2123c2ce883c5596215712ac920466b968017a` |
| Target 1.3.37 | 82 469 189 B, `03412900ee0dde28d057603aecb30f96991808509f0c46eda6b865637a3d50dd` |
| Manifest | seq **56**, `246bedab8456a3b19d8d0229801be5a1d311da246e0e14e533cab0d4cfbd3b28` (verify OK) |
| Payload | app `7a90d494…`, service `f5d670f7…`, driver `8da08533…` |
| ProductCode | baseline `{E9EAA868-BD99-4F2B-B78B-9F6E8E95203F}`, target `{476E1BC9-9E40-4746-A9AA-348BEC12ACE6}` |
| VerifyPackage | PASS для обоих MSI, 527 файлов, runtime 10.0.13, ServerAdmin |
| VM / снимок | `MIGA-QA-Acceptance-20261208` / `QA-1.3.36-fixed-6FEF01ED-share` (проверенный payload: app `7a90d494…`, service `daaaf51b…`) |

## 2. Продукт (коммиты цикла)

- `67118f2`: busy вместо GUI-timeout (живой msiexec без CA-handshake дольше `BusyTimeout`
  не убивается по 120-с таймауту с удалением marker; marker `outcome=busy`, UI «Windows
  занята другой установкой…», retry; `OffersRetry` для busy).
- `c14a844` (P2 ревью): busy сохраняет реальный код 1618, если процесс успел выйти
  (`WaitForExit` + `SafeExitCode`); `RetryText` и `UpdateRecovery` знают busy без кода
  (`PostLaunchOutcome.Busy`, Warning в UI); `ProcessStartOverride` сделан `internal`;
  тест расширен проверками RetryText/recovery busy.

## 3. Тесты

`InvitationTests.exe --updater-only`: **62/62, exit 0** под PS 5.1.26100.10248 и pwsh 7.7.0
с грязным `PSModulePath`.

## 4. Матрица (seq56)

| ID | Доказательство | Вердикт |
|---|---|---|
| **C-1602** | реальный 1602; marker `installer_exit_code=1602/outcome=cancelled`; `RetryButton`+`OpenLogButton`; retry: cache hit → `returning 0`, 1.3.37, Running, без `UPD_SEQUENCE`, config цел | **PASS** |
| **C-1618** | guard в InstallExecute → `returning 1618` (`msi_return_first`), marker `outcome=busy`, busy-текст, `RetryButton`; после снятия guard retry → `returning 0`, 1.3.37, Running, cache hit, без `UPD_SEQUENCE`, config цел | **PASS** |
| **C-CONTROL** | `MSI … returning 3010` (не 0) на обычной установке; service Stopped; readiness 3895 ms | **FAIL** |
| **C-3010** | держатель `miga_client.exe` теперь запускается (путь вшит в exe, FileShare.Read), но guest-сессия упала до сбора результата; валидного FilesInUse/3010 нет | **BLOCKED** |
| **C-FORCED** | ошибка обвязки `Cannot bind argument to parameter 'LiteralPath' because it is null`; 1603 нет | **BLOCKED** |

## 5. Выводы по блокерам

- **CONTROL FAIL — подтверждённая гонка (P1).** При обычной установке msiexec вернул 3010:
  файл `miga_client.exe` был ещё занят останавливаемой службой в момент InstallFiles.
  Продукт корректно обработал 3010 (marker reboot-required, сообщение, без retry), но
  CONTROL требует `returning 0` и Running. Нужно: дождаться фактического освобождения файлов
  службы (процесс и handle) до запуска msiexec.
- **C-3010.** Держатель файла исправлен (встроенный путь, FileShare.Read, проверка
  `holder_alive`/`file_locked`); последний прогон оборван падением guest-сессии
  (`Error starting guest session`), поэтому FilesInUse/3010 не зафиксированы. Независимо:
  CONTROL-прогон показал, что MSI **умеет** возвращать 3010 при занятом файле службы — это
  рабочая точка для детерминированного 3010-сценария.
- **C-FORCED.** Ошибка `-LiteralPath` null в обвязке (нужно локализовать и исправить),
  результата 1603 нет.

## 6. Первичка

`pult-artifacts/update-implementation/evidence/qa-windows-acceptance-20261210-r5/`
(`RESULT.md`, `00-inputs/` seq56, `TESTS/`, `HARNESS/`, `BUILD/build.log`,
`CONTROL/`, `C-1602/`, `C-1618/`, `C-3010/`, `C-FORCED/`).
