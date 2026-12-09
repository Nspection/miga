# Windows updater — повторная приёмка (цикл 2, после REJECT)

Статус: **CONTROL PASS и C-1602 PASS на одной паре. C-1618 / C-3010 / C-FORCED — BLOCKED**
с первичным доказательством внешней/инструментальной невозможности (ниже). GO требует
закрытия трёх BLOCKED; PASS по ним в этом цикле не получен и синтетика не применялась.

## 1. Входы

| Объект | Значение |
|---|---|
| Ветка / коммиты | `update-mechanism-stage1` / **`fd1486d`** + **`b18bf03`** |
| Baseline 1.3.36 | 82 460 997 B, `0f22a574bb510f1c99e75d843d09a3b6f6942c5ea3010b93b7bf4886f421d45a` |
| Target 1.3.37 | 82 460 997 B, `1496d40f6e2a1f846049753e7f0ce669220c2dde8f3e77e00b6deffdca7b785c` |
| Manifest | seq **54**, `b03ef77c80d3ba24d43098f7022aa1a351bcd45c50c3b8c9160372eeec359129` (verify OK) |
| Payload | app `ebac2faf…`, service `8ce9bb53…`, driver `8da08533…` |
| ProductCode | baseline `{BFB2F347-917F-4655-8215-F7ED3701D283}`, target `{58F44CCC-0B60-4D51-BF2A-231054C3B515}` |
| VerifyPackage | PASS для обоих MSI, 527 файлов, runtime 10.0.13, ServerAdmin включён |
| VM / снимок | `MIGA-QA-Acceptance-20261208` / **`QA-1.3.36-fixed-0F22A574-r3-share`** |

Снимок создан только после проверки ФАКТИЧЕСКИХ файлов установленного baseline:
`MIGA.exe=ebac2faf…`, `miga_client.exe=02d7cfd3…`, ProductCode `{BFB2F347…}`, версия 1.3.36,
служба Running, config `519636…`. Это устраняет прошлый дефект образа: установка baseline-MSI
возвращала 3010 и заменяла файлы только после перезагрузки, а снимок снимался до неё — в
результате 1602 исполнялся старым updater (пустой marker, нет кнопок).

## 2. Исправления продукта

| Коммит | Исправление |
|---|---|
| `fd1486d` | marker сохраняется на любом раннем выходе msiexec (`installer_exit_code`, `outcome` cancelled/busy/reboot-required, from/to, package_sha256); кнопки **«Повторить обновление»** (тот же проверенный пакет из кэша, без загрузки) и **«Открыть журнал»**, состояние восстанавливается из marker; `3010` → `reboot_required=true` и `outcome=reboot-required` (устранено противоречие). |
| `b18bf03` | карточка ошибки 1602 не стирается до подтверждения новой попытки (`HideErrorActions` только после «Скачать и установить»); retry поддерживает отмену загрузки; для `3010/1641` retry не показывается, выводится сообщение о перезагрузке; добавлены проверки `OffersRetry` для 1603/3010/pending-recovery (62 кейса сохранены). |

## 3. Тесты

`InvitationTests.exe --updater-only`: **62/62, exit 0** под PS 5.1.26100.9818 и pwsh 7.7.0 с
грязным `PSModulePath`; логи с `$PSVersionTable`, hash exe `a4e610b8…`, module path до/после.

## 4. Матрица

| ID | Сценарий | Доказательство | Вердикт |
|---|---|---|---|
| **C-CONTROL** | app-driven check → install на паре 0f22a/1496d/seq54 | `MainEngineThread is returning 0`; ARP 1.3.37; app `ebac2faf…`, service `8ce9bb53…`, driver `8da08533…`; config `519636…` без изменений; служба Running; readiness **5220 ms** (< 30000); новая GUI pid 6048 в session 1; `post-launch outcome=Success` | **PASS** |
| **C-1602** | реальный клик «Отмена» (+подтверждение) → «Повторить обновление» | `returning 1602`; marker `installer_exit_code=1602`, `outcome=cancelled`, from/to/package_sha256, `reboot_required=false`; UI: `RetryButton`+`OpenLogButton`; retry: `package cache hit (no download)`, `returning 0`, 1.3.37, служба Running, `UPD_SEQUENCE` нет, config до=после | **PASS** |
| **C-1618** | guard-MSI с 150-секундным CA внутри InstallExecute (реальная вторая транзакция) | guard дошёл до InstallExecute (`guard-in-transaction`), но из-за упавшего HTTPS-стенда проверка обновления в GUI не дала InstallButton, а в повторе UIA потерял окно (`ElementNotAvailableException`); код 1618 не получен | **BLOCKED** |
| **C-3010** | MIGA.exe удерживается отдельным `MigaFileHolder.exe` (FileShare.Read), ожидается FilesInUse → «не закрывать» → 3010 | MSI вернул **0**, 3010 нет; `files_in_use=false` (Restart Manager не сработал); marker без 3010; `RebootRequired` не выставлен; установка прошла штатно | **BLOCKED** |
| **C-FORCED** | ACL-deny (`CreateFiles, DeleteSubdirectoriesAndFiles`) на INSTALLFOLDER | клик install выполнен, диалог ошибки не получен: VM перешла в `aborted` во время установки, `result.json` нет; 1603 не получен | **BLOCKED** |

## 5. Точные внешние причины блокеров

- **1618.** Реальный второй InstallExecute был создан (guard-MSI, лог `guard-in-transaction`),
  но прогон ломается раньше кода 1618: (а) HTTPS-стенд 18443 умер в 06:07 — проверка
  обновления в GUI не получила манифест (нет InstallButton); (б) после перезапуска стенда
  UIA-энумерация окна MIGA упала с `ElementNotAvailableException`. Код 1618 не наблюдался;
  синтетический код не применялся.
- **3010.** Target не планирует перезагрузку: при удержании `MIGA.exe` (FileShare.Read)
  msiexec завершился с 0 и не показал FilesInUse; `RebootRequired` в HKLM не появился,
  marker `installer_exit_code=3010` отсутствует. Это подтверждает, что 3010 нельзя получить
  этим способом на данном пакете; нужен другой триггер (замена файла, которую MSI обязан
  отложить до reboot).
- **FORCED.** Инъекция ACL привела к аварийному завершению VM (`VMState=aborted`) во время
  установки; результата 1603 нет. Авария среды, не код продукта.

## 6. Первичка

`pult-artifacts/update-implementation/evidence/qa-windows-acceptance-20261209-r3/`

- `CONTROL/` — `result.json` (PASS), `host.log`, `scenario.log`, `install-control.log`,
  `ui-*.txt`, `*.png`
- `C-1602/` — `result.json` (PASS), `install-1602.log`, `install-retry.log`,
  `ui-after-1602.txt`, `retry-clicked.png`, `after-1602.png`
- `C-1618/` — `result-r5.json`, `scenario-r3-guard-in-transaction.log`,
  `HARNESS-executed-r3-Guest-Scenario.ps1`, guard-проект `HARNESS/Guard.wxs`
- `C-3010/` — `result.json`, `install-3010.log`, `ui-after-3010.txt`, `MigaFileHolder.exe`
- `C-FORCED/` — `host.log`, `guest-scenario.log` (обрыв VM)
- `TESTS/ps51-updater.log`, `ps7-updater.log`; `00-inputs/hashes.json`, `manifest-seq54.json`,
  `verification-*.json`; `HARNESS/*.ps1` + `HARNESS/executed/*-Guest-Scenario.ps1`
  (исполнявшиеся версии скриптов)

## 7. Что нужно для GO

1. 1618: прогнать guard-сценарий при живом стенде и без потери UIA-окна (проверка до старта
   guard), получить `returning 1618`, marker busy/1618, затем retry.
2. 3010: инъекция, при которой MSI сам откладывает замену файла до reboot (например, занятый
   файл, который MSI обязан заменить), с обработкой FilesInUse «не закрывать» и проверкой
   `reboot_required=true`/сообщения о перезагрузке.
3. FORCED: повторить ACL-инъекцию на здоровой VM, обработать диалог «Повтор/Отмена» и получить
   `returning 1603` с rollback, service/config/lists и успешным retry.
