# FINAL-RULES-PS7-P1-VERDICT — три P1 по границе доверия recovery

Основание: `01e4d96` (после `b033f31`), ветка `update-mechanism-stage1`. Код не
менялся. Проверка — по исходникам, юнит-тесту, VM-артефактам и локальным
экспериментам с `powershell.exe` 5.1 (Windows 11, 5.1.26100.9818). Правило
цикла: код можно менять только при подтверждённом P1.

## 1. Итог

| P1 | Тема | Статус | Приоритет сейчас |
|---|---|---|---|
| 1 | env `COR_*`/`COMPLUS_*`/`DOTNET_*` | **ЗАКРЫТ** для заявленного вектора (код + тест + VM) | P2-остаток: `TEMP`/`APPDATA` не санированы |
| 2 | `Add-Type` под ConstrainedLanguage | **НЕ подтверждён** как P1: VM в FullLanguage, при CL — fail-closed | **P2** |
| 3 | ready TOCTOU (nonce) | **НЕ подтверждён** как P1: ACL + unique path + PID binding | **P2** |

**Вывод по правилу цикла: подтверждённых P1 нет → код менять не требуется.**
Ниже — доказательства, условия понижения и что повысит пункт обратно до P1.

## 2. P1-1: очистка CLR-окружения

**Что сделано.** `UpdateRecoveryHost.CreateStartInfo` (`UpdateRecoveryHost.cs:277-305`)
удаляет из дочернего окружения ключи с префиксами `COR_`, `COMPLUS_`, `DOTNET_`,
а также `PSExecutionPolicyPreference` и `__PSLockDownPolicy` (`:294-302`); затем
пиннит `PSModulePath` на системные каталоги 5.1 (`:303`). Это ровно тот вектор,
что был открыт в `FINAL-HANDOFF-VM-P1.md:38-40`.

**Доказательства.**
1. Код: `UpdateRecoveryHost.cs:294-303` — удаление префиксов и установка
   `PSModulePath`.
2. Тест: `MIGA Agent/tests/UpdaterTests.cs:383-427` — выставляет
   `COR_ENABLE_PROFILING=1`, `COMPLUS_ReadyToRun=0`, `DOTNET_EnableDiagnostics=1`,
   подкладывает PS7 `PSModulePath`, вызывает `CreateStartInfo`, проверяет
   отсутствие опасных ключей и системный `PSModulePath`, затем **реальный**
   readiness-handshake с «загрязнённым» окружением (проверяются `Get-FileHash`,
   self-hash, завершение маркера).
3. VM: CONTROL PASS на финальных пакетах (`FINAL-HANDOFF-VM-P1.md:81-92`):
   readiness 5624 мс, MSI exit 0, пост-проверка Success — recovery-ребёнок
   запускался и работал.

**Остаток (P2, не P1).** Окружение не является whitelist: `TEMP`/`TMP`,
`APPDATA`, `LOCALAPPDATA`, `ProgramData`, `PATH` наследуются. Локально
подтверждено, что даже `powershell.exe -NoProfile -NonInteractive
-ExecutionPolicy Bypass` создаёт в **пользовательском `TEMP`** файлы
`__PSScriptPolicyTest_*.ps1/.psm1` (эксперимент: подмена `TEMP` на свой каталог,
FileSystemWatcher — файлы создаются и меняются). Попытка заменить содержимое
файла на маркер (6 прогонов) **не привела к выполнению** (маркер не создан), т.е.
факт исполнения подменённого файла не доказан; гонка не исключает окно, но и не
подтверждает P1.
`Add-Type` (см. P1-2) использует CodeDom/csc; в экспериментах временных файлов
csc в `TEMP` не наблюдалось (CodeDom удаляет их после компиляции), поэтому
отдельного доказанного вектора нет.

**Условие, при котором остаток становится P1:** доказанное исполнение
подменённого файла из `TEMP` (или vendor-совет по `__PSScriptPolicyTest`), либо
политика, гарантирующая запись в `TEMP` непривилегированным пользователем при
elevated-ребёнке. Рекомендация на следующий цикл (P2, не блокирует по правилу
P1): `Environment.Clear()` + whitelist (`SystemRoot`, `windir`, `SystemDrive`,
`ProgramFiles`, `ProgramData` из `GetFolderPath`, `TEMP`/`TMP` =
`%ProgramData%\MIGA\recovery\tmp` с ACL, `PATH` = `System32;SystemRoot`,
`PSModulePath` — системный); очищать `APPDATA`/`LOCALAPPDATA`/`USERPROFILE`;
дополнительно удалять `CORECLR_*` (для будущего `pwsh`, сейчас игнорируются
.NET Framework).

## 3. P1-2: `Add-Type` под ConstrainedLanguage

**Факты.**
1. `Add-Type` в скрипте остаётся: `UpdateRecoveryHost.cs:548-586` (компиляция
   `MigaRecoveryNative` через CodeDom/csc).
2. Фактическая политика VM: **FullLanguage** — CONTROL PASS
   (`FINAL-HANDOFF-VM-P1.md:81-92`) означает, что recovery-скрипт дошёл до
   readiness (5624 мс): `Add-Type` выполнился, иначе скрипт завершился бы
   `Fail 'prepare'` и readiness не появился бы.
3. Признаков WDAC/AppLocker/DeviceGuard в артефактах нет (`grep` по
   `pult-artifacts/update-implementation/**/*.md` — только упоминания в правилах
   и ревью, не в VM-логах).
4. Локальная попытка форсировать CL через `__PSLockDownPolicy=4/1/0` в
   `powershell.exe` 5.1 **не сработала** (mode=FullLanguage, `Add-Type=ok`) —
   значит, env-переменная не является способом включить CL в 5.1 на этой сборке;
   CL включается политикой WDAC/AppLocker, которой на VM нет.

**Поведение при CL (по коду и модели).** `Add-Type` в ConstrainedLanguage
запрещён; скрипт ловит ошибку (`try/catch` вокруг `Add-Type`) и вызывает
`Fail 'prepare' 'native helper unavailable: …'` (`:552`), пишет `recovery.error`;
`Start` читает error-файл и возвращает `UPD_RECOVERY_PREPARE`
(`UpdateRecoveryHost.cs:185-189,249-256`); `UpdateInstaller` снимает msiexec до
`InstallValidate` и оставляет GUI (`UpdateInstaller.cs:323-332`). То есть это
**fail-closed по доступности, а не обход безопасности**.

**Вердикт: P2.** Условия понижения: (a) в матрице поддержки явно указать, что
машины с WDAC/AppLocker (CL) не поддерживаются для recovery, с текстом
`UPD_RECOVERY_PREPARE`; (b) добавить прогон на машине с CL (WDAC-политика или
`$ExecutionContext.SessionState.LanguageMode` в тестовой VM) и зафиксировать
fail-closed; (c) желательно убрать `Add-Type` (замена на
`Process.GetProcessById` + `WaitForExit` + `ExitCode`, ошибки —
`Win32Exception.NativeErrorCode`) — это снимает и csc/CodeDom-поверхность, и
зависимость от CL. До (c) `Add-Type` остаётся P2-риском, не P1.

**Что повысит до P1:** доказанный обход CL (выполнение кода при CL) или
подтверждённая гонка csc/temp с исполнением подменённой сборки в elevated-
процессе.

## 4. P1-3: ready TOCTOU и nonce

**Факты.**
1. Путь readiness уникален для попытки: `recovery-<guid>.ready`
   (`UpdateRecoveryHost.cs:57-60`), путь передаётся аргументом `--ready`
   (`:94-101`).
2. Stale-файлы удаляются до запуска (`DeleteStaleReadiness`, `:346-355`).
3. Каталог recovery создаётся и проверяется `TrustedDirectory.Ensure`
   (`:52-54`): owner SYSTEM/Administrators, protected DACL, запрет любого
   writer-ACE кроме SYSTEM/Administrators/TrustedInstaller
   (`UpdateStateStore.cs:375-395,418-444`), проба записи.
4. Родитель проверяет `recovery_pid == процесса`, `installer_pid`, `wait_ok`
   (`UpdateRecoveryHost.cs:190-198`), затем 250 мс живости (`:199-216`).
   Nonce в документе readiness отсутствует; тип/размер файла не проверяются
   (`ReadReady` читает `File.ReadAllBytes`).

**Анализ.** Модель угроз: атакующий — непривилегированный пользователь той же
машины; администратор вне модели. При исправном ACL он **не может создать**
ready-файл в защищённом каталоге, поэтому ни unique path, ни nonce не нужны для
границы; nonce не добавляет границы и в случае сломанного ACL (атакующий с
записью может прочитать аргументы/подделать PID). Unique path закрывает stale-
файлы, ACL — подделку, PID-binding — переиспользование чужого readiness. Значит,
**ACL + unique path достаточно**; nonce — defense-in-depth.

**Вердикт: P2.** Условия: (a) ACL-проверка остаётся обязательной и fail-closed
(при отказе — `UPD_RECOVERY_PREPARE`, установка не начинается); (b) добавить
проверку, что ready/error — обычные файлы (не reparse point), с лимитом размера
(≤ 8 КиБ), и отклонять иное; (c) nonce — опционально (в маркер/аргументы/ready),
как дешёвое усиление, не как граница.

**Что повысит до P1:** подтверждённая запись в recovery-каталог
непривилегированным пользователем (регресс ACL) или воспроизводимая подделка
ready при исправном ACL.

## 5. Приоритеты и решение

| Пункт | P1 подтверждён? | Код менять? | Что делать |
|---|---|---|---|
| env `COR_*`/`COMPLUS_*`/`DOTNET_*` | Нет (закрыт) | Нет | P2: whitelist + `TEMP`/`APPDATA`, `CORECLR_*` — следующий цикл |
| `Add-Type` / CL | Нет | Нет | P2: документировать CL как неподдерживаемый; тест на CL; опционально убрать `Add-Type` |
| ready TOCTOU / nonce | Нет | Нет | P2: проверка типа/размера файла; nonce опционально |

Дополнительно (мелочь, не влияет на P1): в `UpdaterTests.cs:425-427` блок
`finally` не очищает, а повторно выставляет `COR_ENABLE_PROFILING=1` и др. —
тест оставляет загрязнённым окружение тестового процесса; лучше
`SetEnvironmentVariable(name, null)`.

**Итог:** по правилу «код можно менять только при подтверждённом P1» —
**изменения кода не требуются**. Рекомендуется отдельный P2-пакет
(env whitelist, тип/размер ready, опционально nonce и удаление `Add-Type`) и
прогон на машине с WDAC/CL; до этого release остаётся NO-GO по другим причинам
(VM-сценарии 1602/1618/3010/FORCED — BLOCKED).
