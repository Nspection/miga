# FINAL-RULES-PS7 — граница доверия recovery-хоста (Windows PowerShell 5.1)

Цикл от `b033f31`. Только правила и ревью: код, MSP, сайт не менялись;
`master`, VPS, DNS, сертификаты, телефон — вне работ. Verdict по финальному
коммиту — §8 (PENDING). Все ссылки — на `b033f31`; в рабочем дереве уже есть
незакоммиченная правка `UpdateRecoveryHost.cs` (+27 строк, только
`PSModulePath`), она учтена как частичная.

## 1. Что именно пересекает границу доверия

```
MIGA.exe (elevated, сессия пользователя, наследует env пользователя)
   │ CreateProcess: powershell.exe (System32) + аргументы
   ▼
[ГРАНИЦА 1: токен] дочерний процесс = elevated, но пользовательский env
   ▼
powershell.exe 5.1 (System32, подпись Microsoft)
   │ -NoProfile -ExecutionPolicy Bypass -File <ProgramData>\MIGA\recovery\<rel>\recover.ps1
   ▼
[ГРАНИЦА 2: env/модули] PSModulePath, COR_*, TEMP, ProgramData, policy
   ▼
recover.ps1 (ProgramData, ACL; hash в маркере)
   │ Add-Type → csc/CodeDom → temp; OpenProcess(msiexec); files ready/error/marker
   ▼
[ГРАНИЦА 3: файлы состояния] marker, recovery.ready, recovery.error
   ▼
msiexec (SYSTEM-транзакция)   →   MigaClient / GUI / reboot
```

Границы, которые нужно защищать: (1) наследуемое окружение elevated-процесса;
(2) загрузка модулей/компиляция кода внутри elevated PowerShell; (3) файлы
`recover.ps1`/`marker`/`ready`/`error` и их ACL; (4) канал readiness (файл →
решение закрыть GUI); (5) выбор самого хоста (путь/подпись/версия).

## 2. Состояние на `b033f31` (факты)

- **Хост:** фиксированный путь
  `%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe`
  (`UpdateOptions.cs:40-41`), не `PATH`, не `pwsh`, не `MIGA.exe`. Это
  правильный выбор: 5.1 есть на Windows 10/11, каталог System32 защищён, файл
  подписан Microsoft.
- **Аргументы:** `-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File "..."`
  (`UpdateRecoveryHost.cs:94-101`). Нет `-NonInteractive` и `-NoLogo`.
  `-ExecutionPolicy Bypass` не является границей безопасности (обходит только
  политику скриптов; WDAC/ConstrainedLanguage он не обходит).
- **Окружение:** `Start` создаёт `ProcessStartInfo` без `Environment`
  (`UpdateRecoveryHost.cs:164-171`), т.е. **дочерний процесс наследует всё
  окружение** elevated `MIGA.exe`, включая пользовательские переменные из
  `HKCU\Environment`. В рабочем дереве добавлен только `PSModulePath`
  (`CreateStartInfo`, +27 строк, не закоммичено).
- **Скрипт:** пишется в `%ProgramData%\MIGA\recovery\<release>\recover.ps1`,
  каталог проходит `TrustedDirectory.Ensure` (`:52-54`); SHA-256 скрипта и хоста
  пиннятся в маркере и сверяются после записи (`:64-92`); скрипт сверяет свой
  `$PSCommandPath` с маркером (`:514-517`).
- **Readiness:** `RecoveryReadyTimeout = 30 s` (`UpdateOptions.cs:48`); готовность
  — JSON `{recovery_pid, installer_pid, wait_ok, already_exited}` в
  `recovery-<guid>.ready` (`:568-579`); родитель проверяет совпадение PID
  (`:190-198`), живость через 250 мс (`:199-209`), таймаут → kill tree +
  cleanup + `UPD_RECOVERY_READY_TIMEOUT` (`:231-237`).
- **Закрытие GUI:** только после handshake **и** `RecoveryStartResult.Ok`
  (`UpdateInstaller.cs:317-334`); при ошибке `msiexec` снимается, маркер
  удаляется, GUI остаётся. Дополнительно — late pre-close guard в
  `UpdateWindow.xaml.cs` (сессии/несохранённые изменения).
- **Add-Type:** `UpdateRecoveryHost.cs:519-552` компилирует C# (P/Invoke
  `OpenProcess`/`WaitForSingleObject`) через CodeDom/csc в elevated PowerShell.
- **Лог:** `$env:ProgramData` (`:451`).
- **Boot time:** `Get-BootTickMs` использует `[Environment]::TickCount`
  (`:489-493`) — 5.1-safe; пост-проверка использует `BootTickMs`
  (`UpdateRecovery.cs:50-80`), `boot_time_utc` — вторичный.
- **ACL-проверка каталогов:** `FindUntrustedWriter` доверяет только
  SYSTEM/Administrators/TrustedInstaller и считает writer-биты у остальных
  (`UpdateStateStore.cs:418-444`) — прежняя дыра с `INTERACTIVE` закрыта.

## 3. Находки

| ID | Находка | Риск |
|---|---|---|
| F1 | Наследуемое окружение: `COR_ENABLE_PROFILING`/`COR_PROFILER(_PATH)` из `HKCU\Environment` загрузят профилировщик CLR в elevated PowerShell 5.1 (.NET Framework) → код от имени администратора | **High (LPE)** |
| F2 | `PSModulePath` пиннится только в незакоммиченной правке; `TEMP`/`TMP`, `ProgramData`, `PSExecutionPolicyPreference`, `__PSLockDownPolicy` не чистятся | High/Medium |
| F3 | `Add-Type` в elevated PowerShell: csc/CodeDom, запись во временный каталог, падение под ConstrainedLanguage/WDAC, лишняя поверхность исполнения кода | Medium-High |
| F4 | TOCTOU скрипта: родитель хэширует путь, интерпретатор открывает файл позже; защита — только ACL + self-hash (self-hash не граница, скрипт можно отредактировать) | Medium |
| F5 | Readiness без nonce: файл содержит только PID; при ослабленном ACL возможна подделка; нет проверки типа/размера файла | Medium |
| F6 | `already_exited` не используется родителем: если `msiexec` уже завершился, готовность всё равно считается успешной | Medium |
| F7 | Лог через `$env:ProgramData` — переменную можно переопределить в `HKCU` | Low |
| F8 | Нет `-NonInteractive`/`-NoLogo`; профиль отключён, но интерактивность не запрещена | Low |

## 4. Инварианты

**P1. Хост.** Абсолютный путь из
`Environment.GetFolderPath(SpecialFolder.System)` + `WindowsPowerShell\v1.0\powershell.exe`;
никакого поиска по `PATH`, никакого `pwsh`, никакого `MIGA.exe`. Компоненты пути
(включая сам файл) не являются reparse point; файл существует; ACL System32 не
переопределён. Опционально — проверка Authenticode-подписи Microsoft; SHA-256
хоста **не** пиннится между запусками (Windows Update меняет файл), допускается
только внутрипопыточная сверка «хэш до/после запуска».

**P2. Окружение дочернего процесса.** `ProcessStartInfo.Environment.Clear()` и
явный whitelist: `SystemRoot`, `windir`, `SystemDrive`, `ProgramFiles`,
`ProgramData` (из `GetFolderPath`, не из env), `TEMP`/`TMP` (защищённый каталог
`%ProgramData%\MIGA\recovery\tmp`), `PATH` =
`%SystemRoot%\System32;%SystemRoot%`, `PSModulePath` =
`%SystemRoot%\System32\WindowsPowerShell\v1.0\Modules;%ProgramFiles%\WindowsPowerShell\Modules`.
Обязательно **отсутствуют**: `COR_ENABLE_PROFILING`, `COR_PROFILER`,
`COR_PROFILER_PATH`, `COR_PROFILER_PATH_32/64`, `COMPLUS_*`, `DOTNET_*`,
`PSExecutionPolicyPreference`, `__PSLockDownPolicy`, пользовательский
`PSModulePath`, `PSDefaultParameterValues`. Причина: env пользователя попадает в
elevated-процесс; перечисленные переменные — известные точки инъекции кода/модулей.

**P3. Язык и модули.** Хост — Windows PowerShell 5.1; скрипт обязан быть
совместим с 5.1 (без `??`, `?.`, тернарного `? :`, `-Parallel`,
`Get-CimInstance` как обязательной зависимости). `$PSModuleAutoLoadingPreference
= 'None'`; используемые модули импортируются только по полному пути из
`PSModulePath` (или используются встроенные команды). Никаких `Import-Module` из
пользовательских каталогов.

**P4. Никакого Add-Type.** Ожидание процесса — через
`[System.Diagnostics.Process]::GetProcessById(...)`, `WaitForExit(ms)`,
`HasExited`, `ExitCode`; ошибки открытия — `Win32Exception.NativeErrorCode`
(5 = access denied, 87 = нет процесса). Если P/Invoke действительно нужен — только
отдельный подписанный helper вне `INSTALLFOLDER`, но не компиляция кода в
рантайме.

**P5. Аргументы.** `-NoProfile -NonInteractive -NoLogo -ExecutionPolicy Bypass
-WindowStyle Hidden -File "<script>"` + `--install-dir/--marker/--ready/--error/
--installer-pid/--session`. Пути канонизируются (`GetFullPath`, TrimEnd `\`),
запрещены кавычки и завершающий `\`; `--install-dir` должен совпадать с
`marker.install_dir`; `--installer-pid > 0`; `--session` — только для поиска GUI.

**P6. Скрипт и его хэш.** Скрипт пишется UTF-8 без BOM; родитель хэширует его,
пишет маркер, повторно сверяет и **держит read-хэндл с `FileShare.Read`** до
получения readiness (запрет записи/удаления на окно запуска). Скрипт сверяет
собственный `$PSCommandPath` с `marker.recovery_sha256`; несовпадение → `Fail
'prepare'` без единого действия. Self-hash — defense-in-depth, не граница: ACL
каталога (`SYSTEM/Administrators/TrustedInstaller`) — граница.

**P7. Каталоги и файлы.** `recovery`, `updates` и tmp-каталог проходят
`TrustedDirectory.Ensure` (owner + отсутствие writer-ACE у прочих SID + проба
записи + reparse-проверка). `ready`/`error` — обычные файлы (не reparse, размер
≤ 8 КиБ), пишутся атомарно (tmp + Move). `ready` уникален для попытки; stale
`recovery-*.ready/error` удаляются до запуска.

**P8. Readiness.** Файл создаётся только после: валидных аргументов, читаемого
маркера, совпадения `install_dir`, reparse-проверки, self-hash, успешного
`OpenProcess` и probe `WaitForSingleObject(handle, 0)`. Содержимое:
`recovery_pid`, `installer_pid`, `wait_ok=true`, `already_exited`, `attempt`
(nonce из аргументов/маркера), `at`. Родитель проверяет все поля, включая nonce,
тип файла и совпадение PID; затем 150–300 мс живости; падение без
`recovery_complete=true` → отказ.

**P9. Условие закрытия GUI.** GUI закрывается только при одновременном:
handshake получен; `RecoveryStartResult.Ok`; late pre-close guard пройден.
Любой отказ → `msiexec` снимается до `InstallValidate`, recovery-файлы и маркер
очищаются, туннель восстанавливается, GUI остаётся открытым. Закрытие «по
handshake» без readiness запрещено.

**P10. Таймаут готовности.** 30 с от старта процесса; по истечении — kill
дерева, cleanup, `UPD_RECOVERY_READY_TIMEOUT`; никакого частичного закрытия.
Ошибки подготовки — `UPD_RECOVERY_PREPARE`; отказ доступа — `UPD_RECOVERY_ACCESS`;
нет процесса — `UPD_RECOVERY_PID`; сломанный wait — `UPD_RECOVERY_WAIT`. Коды не
смешиваются.

**P11. `already_exited`.** Если `msiexec` уже завершился к моменту readiness,
родитель не должен считать это обычным успехом: recovery обязан сразу прочитать
exit code и записать `installer_exit_code` до возврата Ok, либо родитель
возвращает отдельный код (`UPD_RECOVERY_ALREADY_EXITED`) и решает по
пост-проверке. Молчаливое «Ok» при мёртвом msiexec запрещено.

**P12. Маркер.** Пишет только родитель и скрипт (tmp + Move); скрипт доверяет
только `install_dir`, хэшам, `was_service_running`, `recovery_pid`; имя службы
`MigaClient` и имя `MIGA.exe` захардкожены; никаких команд/путей из маркера не
исполняется. `recovery_complete=true` — только в самом конце.

**P13. Boot/reboot.** Признак перезагрузки — `boot_tick_ms` (32-битный
`[Environment]::TickCount`, с переполнением), `boot_time_utc` — вторичный.
`3010`/`1641` — pending reboot, не успех; туннель не поднимается.

**P14. Лог.** Путь передаётся явным `--log` или берётся из
`[Environment]::GetFolderPath('CommonApplicationData')`; `$env:ProgramData` не
используется. Лог ограничен по размеру, без секретов.

**P15. Одноразовость.** Скрипт удаляет себя после `recovery_complete=true`;
ошибка удаления логируется; старые каталоги чистятся по TTL 7 дней; никаких
служб/задач/автозапуска.

**P16. Совместимость.** Работа под Windows PowerShell 5.1 обязательна; `pwsh` не
требуется; под ConstrainedLanguage/WDAC скрипт либо работает (после P4), либо
падает fail-closed с отдельным кодом.

## 5. Ожидаемые PASS/FAIL

| ID | Проверка | Ожидание |
|---|---|---|
| S1 | `HKCU\Environment`: `COR_ENABLE_PROFILING=1`, `COR_PROFILER={guid}`/путь к тестовой DLL | профилировщик не загружен; тест-DLL не создала файл; recovery работает |
| S2 | `PSModulePath` пользователя с подложенным модулем `Get-FileHash`/`Microsoft.PowerShell.Utility` | модуль не загружен; команда берётся из System32-пути |
| S3 | `TEMP`/`TMP` указывают на пользовательский каталог | Add-Type отсутствует; csc не вызывается; временных файлов нет |
| S4 | ConstrainedLanguage / WDAC | recovery либо PASS без Add-Type, либо fail-closed с кодом, не «зависание» |
| S5 | Подмена `recover.ps1` после хэширования (тест с ослабленным ACL) | установка не начинается; hash/self-hash отказ |
| S6 | Подделка `recovery-*.ready` непривилегированным пользователем | GUI не закрывается; `UPD_RECOVERY_*` |
| S7 | Хост не пишет readiness 30 с | kill, cleanup, `UPD_RECOVERY_READY_TIMEOUT`, GUI открыт |
| S8 | Хост умирает сразу после ready | отказ (A1.5), установка не начата |
| S9 | Инъекция «закрыть GUI без readiness» | невозможно: закрытие только по Ok |
| S10 | `--install-dir` с пробелами/кавычками/хвостовым `\` | корректный разбор или отказ `prepare` |
| S11 | reparse point в `install_dir`/recovery | отказ `prepare`, без действий |
| S12 | Хост отсутствует/подменён (подмену в System32 выполнить нельзя) | `UPD_RECOVERY_PREPARE` |
| S13 | `msiexec` вернул `3010`/`1641` | `reboot_required=true`, туннель не поднят |
| S14 | Self-hash скрипта не совпал с маркером | `Fail 'prepare'`, ни одного действия |
| S15 | `$env:ProgramData` переопределён пользователем | лог в защищённом каталоге |
| S16 | Windows Update заменил `powershell.exe` между релизами | recovery работает (кросс-запускового пина хоста нет) |
| S17 | `already_exited=true` | отдельный код/немедленная запись exit code, не «Ok» |
| S18 | Пользовательский `PSExecutionPolicyPreference`/`__PSLockDownPolicy` | игнорируются |

## 6. Чек-лист реализации (Developer)

1. **Env whitelist** в `CreateStartInfo`: `Environment.Clear()` + P2; отдельный
   тест S1/S2/S3/S18. Нельзя ограничиваться `PSModulePath`.
2. **Убрать Add-Type**: `Process.GetProcessById` + `WaitForExit` + `ExitCode`,
   `Win32Exception.NativeErrorCode`; тест S4.
3. **Аргументы**: добавить `-NonInteractive -NoLogo`; канонизация путей, запрет
   кавычек/хвостового `\`; тест S10.
4. **Скрипт**: self-hash + `$PSModuleAutoLoadingPreference='None'` + импорт
   модулей по полному пути; родитель держит read-хэндл до readiness; тест S5.
5. **Readiness**: nonce в маркере/аргументах/ready; проверка типа/размера файла;
   `already_exited` → S17; тест S6/S8.
6. **Закрытие GUI**: условие P9, откат при любом отказе; тест S9.
7. **Лог**: `--log` или `GetFolderPath`, не `$env:ProgramData`; тест S15.
8. **Тесты** S1–S18 на `powershell.exe` 5.1 и (для совместимости) на `pwsh`;
   ConstrainedLanguage-прогон.
9. **Документация**: `-ExecutionPolicy Bypass` — не граница; граница — ACL +
   хэш + env whitelist; host hash не пиннится между запусками.

## 7. Регрессии (обязаны остаться PASS)

1. Recovery вне `INSTALLFOLDER`, не `MIGA.exe`, MSI не получает lock.
2. Readiness 30 с и закрытие GUI только после неё; откат `msiexec`/туннеля.
3. `3010`/`1641` — pending reboot, туннель не поднят; boot по `boot_tick_ms`.
4. `service_missing` vs `start_failed` vs `access_denied`; `UPD_*` коды.
5. Windows-тесты 23+ и Android 281+ зелёные; новые S1–S18.
6. UI: ошибка recovery оставляет GUI и восстанавливает туннель.

## 8. Verdict по финальному коммиту — PENDING

Проверить после коммита (diff от `b033f31`):
- `UpdateRecoveryHost.CreateStartInfo`: `Environment.Clear()` + whitelist P2
  (не только `PSModulePath`), отсутствие `COR_*`/`COMPLUS_*`/`DOTNET_*`;
- аргументы: `-NonInteractive -NoLogo`; отсутствие Add-Type в `Script`;
- readiness: nonce + тип/размер файла + `already_exited`;
- закрытие GUI: handshake + Ok + late guard; откат;
- лог: без `$env:ProgramData`;
- тесты S1–S18 присутствуют и проходят.
При FAIL — указать файл/строку, без коммита.

## 9. Открытые вопросы

1. Достаточно ли whitelist-env, или нужен запуск recovery из отдельной
   службы/защищённого процесса (новый привилегированный компонент)?
2. Допустима ли зависимость от `System.Diagnostics.Process.WaitForExit` вместо
   P/Invoke (потеря точного различия 258/timeout)? Предлагается: timeout
   считать по `WaitForExit(ms)` + `HasExited`.
3. Нужен ли nonce, если ACL каталога уже гарантирует отсутствие writer-ов?
   (Рекомендация: да, defense-in-depth.)
4. Требовать ли Authenticode-проверку `powershell.exe` (подпись Microsoft) или
   достаточно пути System32 + ACL?
5. Что делать при `already_exited=true`: отдельный код и пост-проверка или
   немедленное чтение кода и продолжение?
