# Windows updater — цикл seq57 (исправление CONTROL-гонки и обвязки)

Статус: **продукт и обвязка исправлены, пара seq57 собрана и проверена (VerifyPackage PASS,
62/62 PS5.1+PS7), но прогон пяти сценариев на seq57 не выполнен**: после установки baseline и
перезагрузки перестал отвечать VBox guest-control (`guest did not become ready`), снимок
`QA-1.3.36-fixed-23D9D0F5-share` не создан. PASS по seq57 не заявляется.

## 1. Входы

| Объект | Значение |
|---|---|
| Ветка / коммиты | `update-mechanism-stage1` / `fd1486d`, `b18bf03`, `67118f2`, `c14a844`, **`fd94b14`** |
| Baseline 1.3.36 | 82 465 093 B, `23d9d0f52a205f67423f608f31f691a01e4f417aec7b6d8334ae31f4673a8cf3` |
| Target 1.3.37 | 82 473 285 B, `35a90cb3963fab36c50df12d00d41c578e7e53f8650df5dd886eb2e88adbd7e4` |
| Manifest | seq **57**, `0df11fdc96c1e48f0c7fb5c4f7d9379ba13283d1d8068f36ada1be1c38493cf9` (verify OK) |
| Payload | app `68c87470…`, service `ce53b0f3…`, driver `8da08533…` |
| VerifyPackage | PASS для обоих MSI, 527 файлов, runtime 10.0.13, ServerAdmin |

## 2. Исправления

- **`fd94b14` (P1 CONTROL).** `UpdateInstaller.StopTunnel` после `Stop-Service` ждёт фактического
  завершения процесса службы (`Process.GetProcessesByName(miga_client)`, до 15 с), а не только
  состояния SCM Stopped. Это устраняет гонку, из-за которой на seq56 обычная установка
  возвращала **3010** (файл `miga_client.exe` ещё держался службой).
- **Обвязка (без изменения продукта):**
  - `Start-FileHolder`: путь и длительность вшиты в компилируемый exe, сам держатель ретраит
    открытие файла до 120 с (служба отпускает файл только после остановки) и пишет каждую
    попытку/исключение в `holder.log`; сценарий больше не считает `alive` без `locked`,
    а после установки читает `holder.log` и фиксирует `file_locked`.
  - FORCED: `$forcedPath` инициализируется до ACL, проверяется `Test-Path`; ошибки сценария
    логируются с позицией (`InvocationInfo.PositionMessage`), `result.json` пишется всегда.
  - `Guest-RebootAndCheck` для 3010 (post-reboot marker/service).

## 3. Тесты

`InvitationTests.exe --updater-only`: **62/62, exit 0** под PS 5.1.26100.10248 и pwsh 7.7.0
с грязным `PSModulePath` (логи `TESTS/ps51-updater.log`, `ps7-updater.log`).

## 4. Почему прогон на seq57 не выполнен

1. Baseline-MSI seq57 установлен на VM (`baseline install exit=0`), перезагрузка выполнена.
2. После перезагрузки `VBoxManage guestcontrol` перестал отвечать:
   `guest did not become ready` (ожидание 8 мин), затем `guestcontrol … exit=1`.
3. Поэтому проверка фактического payload и снимок `QA-1.3.36-fixed-23D9D0F5-share` не
   созданы, и пять сценариев на seq57 не запускались. Это инфраструктурный блокер VM
   (guest agent), не результат продукта.

## 5. Последние подтверждённые результаты (seq56, пара 6fef01ed/03412900/seq56)

| ID | Результат |
|---|---|
| C-1602 | **PASS** (реальный 1602, marker cancelled, retry из кэша → 1.3.37/Running, без UPD_SEQUENCE) |
| C-1618 | **PASS** (реальный `returning 1618` в InstallExecute, marker busy, retry → 0, 1.3.37/Running, cache hit) |
| C-CONTROL | **FAIL** — `returning 3010` на обычной установке (гонка остановки службы); исправлено `fd94b14`, требует повторного прогона |
| C-3010 | BLOCKED (держатель не запускался из-за ошибки аргументов; исправлено в обвязке) |
| C-FORCED | BLOCKED (`-LiteralPath` null; исправлено защитой пути в обвязке) |

## 6. Что осталось для GO

1. Поднять guest agent VM (power-cycle/restore), установить seq57 baseline, получить снимок с
   проверкой payload.
2. Прогнать CONTROL (ожидается `returning 0` благодаря `fd94b14`), 1602, 1618 без изменения
   продукта, затем 3010 (валидный holder, FilesInUse «не закрывать», 3010, reboot, marker
   очищен) и FORCED (ACL-deny + «Отмена» → 1603, rollback, retry).

## 7. Первичка

`pult-artifacts/update-implementation/evidence/qa-windows-acceptance-20261210-r6/`:
`00-inputs/` (hashes seq57, manifest, verification-*), `TESTS/`, `HARNESS/*.ps1`,
`BUILD/build.log`, `VM/prepare-console.log(.err)` — журнал установки baseline и отказа
guest-control.
