# Windows updater — приёмка (цикл seq57)

Статус: **C-CONTROL PASS, C-1602 PASS, C-1618 PASS** на паре seq57. **C-3010 BLOCKED**:
держатель удерживает `miga_client.exe` (`holder_alive=true`, `file_locked=true`), MSI показал
FilesInUse и выбрана опция «Не закрывать приложения. (Может потребоваться перезагрузка.)», но
диалог не подтверждён (кнопка OK не активируется) — установка не дошла до 3010.
**C-FORCED BLOCKED**: ACL-deny на INSTALLFOLDER вешал установку без диалога; инъекция
переделана на точечный deny файла `miga_client.exe`, прогон с ней ещё не выполнен.

## 1. Входы

| Объект | Значение |
|---|---|
| Ветка / коммиты | `update-mechanism-stage1` / `fd1486d`, `b18bf03`, `67118f2`, `c14a844`, **`fd94b14`** |
| Baseline 1.3.36 | 82 465 093 B, `23d9d0f52a205f67423f608f31f691a01e4f417aec7b6d8334ae31f4673a8cf3` |
| Target 1.3.37 | 82 473 285 B, `35a90cb3963fab36c50df12d00d41c578e7e53f8650df5dd886eb2e88adbd7e4` |
| Manifest | seq **57**, `0df11fdc96c1e48f0c7fb5c4f7d9379ba13283d1d8068f36ada1be1c38493cf9` (verify OK) |
| Payload | app `68c87470…`, service `ce53b0f3…`, driver `8da08533…` |
| VerifyPackage | PASS для обоих MSI, 527 файлов |
| VM / снимок | `MIGA-QA-Acceptance-20261208` / `QA-1.3.36-fixed-23D9D0F5-share` (payload проверен) |

## 2. Продукт

- **`fd94b14` (P1 CONTROL)**: `StopTunnel` ждёт фактического завершения процесса службы
  (`GetProcessesByName(miga_client)`, до 15 с) после `Stop-Service`. Этим устранена гонка, из-за
  которой на seq56 обычная установка возвращала 3010. **CONTROL на seq57: `returning 0`**.
- `67118f2`/`c14a844`: busy вместо GUI-timeout, сохранение кода 1618, busy-текст/recovery,
  internal test seam.

## 3. Тесты

`InvitationTests.exe --updater-only`: **62/62, exit 0** под PS 5.1.26100.10248 и pwsh 7.7.0
с грязным `PSModulePath`.

## 4. Матрица (seq57)

| ID | Доказательство | Вердикт |
|---|---|---|
| **C-CONTROL** | `returning 0`; ARP 1.3.37; service Running; readiness **2206 ms**; config цел | **PASS** |
| **C-1602** | реальный 1602; marker cancelled; `RetryButton`+`OpenLogButton`; retry из кэша → 1.3.37/Running, без `UPD_SEQUENCE` | **PASS** |
| **C-1618** | guard в InstallExecute → `returning 1618`; marker busy; retry → `returning 0`, 1.3.37/Running, cache hit | **PASS** |
| **C-3010** | `holder_alive=true`, `file_locked=true`, `files_in_use=true`: держатель удерживает `miga_client.exe`, MSI показал FilesInUse и опция «Не закрывать приложения» выбрана, но диалог не подтверждён (OK не активируется) — установка не дошла до 3010 | **BLOCKED** |
| **C-FORCED** | ACL-deny; установка зависла (>6 мин), диалог ошибки не появился, 1603 нет | **BLOCKED** |

## 5. Причины блокеров (точные)

- **3010.** Держатель стартует из отдельного exe с вшитым путём, ретраит открытие до 120 с и
  пишет `holder.log`; в прогоне он записал `locked` (файл был открыт с `FileShare.Read`), но
  процесс завершился в первые 3 с (`alive=false`), поэтому блокировка не удержалась до
  InstallFiles. Нужно: сначала дождаться остановки службы (или стартовать держатель после
  остановки) и удерживать файл, затем install.
- **FORCED.** Инъекция переделана на точечный ACL-deny (`Write, Delete`) для
  `C:\Program Files\M.I.G.A\miga_client.exe` вместо всего каталога (каталог вешал установку
  без диалога); прогон с этой инъекцией ещё не выполнен.

## 6. Первичка

`pult-artifacts/update-implementation/evidence/qa-windows-acceptance-20261210-r7/`:
`RESULT.md`, `00-inputs/` (hashes seq57, manifest, verification-*), `TESTS/` (62/62 оба
раннера), `HARNESS/*.ps1` + `HARNESS/executed/*`, `BUILD/build.log`, `CONTROL/`, `C-1602/`,
`C-1618/`, `C-3010/` (result + holder.log), `C-FORCED/` (result).
