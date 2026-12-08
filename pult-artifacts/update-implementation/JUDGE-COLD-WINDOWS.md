# JUDGE — холодный Windows-прогон recovery (evidence `qa-cold-recovery/newvm`)

Статус: **сценарий PASS, допуск к merge/release — BLOCKED**. Публичного релиза
нет; MSP и сайт не меняются; код не менялся. Ветка
`update-mechanism-stage1`, база `9483241`, рабочее дерево содержит
**незакоммиченный diff 30 с** (`MIGA Agent/Updater/UpdateOptions.cs`,
`UpdateRecoveryHost.cs`, `UpdaterTests.cs`; 88 insertions). Evidence:
`Build/qa-cold-recovery/newvm/`.

## 1. Что измерено

| Проверка | Результат | Доказательство |
|---|---|---|
| Baseline | 1.3.36, ARP одна запись, service/driver Running, GUI 1.3.36 | `app-result.json:24-76` |
| Входы | baseline MSI `FA8938…`, target MSI `2B7A…`, manifest seq42 `08372…` | `RESULT.md`, `bridge/app-check.ps1:17` |
| Readiness recovery | **ready_ms=4809**, launch_ms=62, host PowerShell, script hash | `updater.log:15` |
| Old GUI | PID 3160, **session 1**, exits before install | `app-result.json:13,239-245` |
| Handshake | CA handshake 13:39:31, GUI close 13:39:36, MSI pid 4744 | `updater.log:13-16` |
| MSI | **exit 0**, ProductVersion 1.3.37, ProductCode `{59FA12F2-…}` | `install-1.3.37.log:9630-9802`; `app-result.json:78-86` |
| New GUI | PID 3088, **session 1** | `app-result.json:121-128` |
| Files | app `fd63c52c…`, service `c83be3f5…`, driver `8da08533…` | `app-result.json:95-119` |
| Config | hash `842c2f4a…` до/после | `app-result.json:63,117` |
| Service | Running, Automatic | `app-result.json:87-90` |
| Marker | `installer_exit_code=0`, `recovery_complete=true`, `outcome=reboot-required` | `app-result.json:129` |
| Post-reboot | `post-launch outcome=Success`, installed=1.3.37, app/service/driver match | `updater.log:20-22` |

Вывод по сценарию: **PASS**. Readiness 4,809 с < 30 с; GUI закрыт только после
подтверждённой готовности recovery; старый/новый GUI — session 1; MSI 0; версия,
хэши, config и служба совпадают; после перезагрузки — Success.

## 2. Почему допуск всё равно BLOCKED

1. **Код не закоммичен.** 30-секундный diff от `9483241` — рабочее дерево; нельзя
   назвать точный commit, из которого собран baseline `FA8938…`. Для приёмки
   нужен commit + clean tree.
2. **Target MSI `2B7A…` собран до правки.** Это QA-цель 1.3.37; recovery-фикс
   проверен baseline 1.3.36, но конечный 1.3.37-клиент — старый код. Нельзя
   утверждать, что «новый клиент после обновления» содержит фикс.
3. **Baseline MSI `FA8938…` — offline QA-сборка** из рабочего дерева; не
   релизный пакет. Нет точного `git show`/чистой сборки.
4. **Один прогон.** Нет повтора на чистом VM после commit; нет failure-injection
   «recovery process started but exited 1» (P1 из ревью), нет cancel/1618/3010
   на этом target.
5. **Публичный релиз** не рассматривается: нет release MSI/APK, Authenticode,
   MSP, stable-канала.

`RESULT.md` ранее фиксировал первый холодный переход как BLOCKED; `newvm` —
более поздний успешный прогон, но он не отменяет provenance-блокеры выше.

## 3. Матрица PASS/FAIL/BLOCKED

| ID | Проверка | Статус | Условие допуска |
|---|---|---|---|
| C-01 | Readiness < 30 с | **PASS** | 4,809 с; повторить после commit |
| C-02 | GUI закрыт после readiness | **PASS** | handshake 13:39:36; повтор |
| C-03 | Old/new GUI session 1 | **PASS** | PID 3160/3088; повтор |
| C-04 | MSI exit 0 | **PASS** | `install-1.3.37.log`; повтор |
| C-05 | 1.3.37/ARP | **PASS** | ARP 1.3.37; повтор |
| C-06 | Hashes app/service/driver | **PASS** | marker/app-result; повтор |
| C-07 | Config preserved | **PASS** | 842c… до/после; повтор |
| C-08 | Service Running | **PASS** | app-result; повтор |
| C-09 | Post-reboot Success | **PASS** | updater.log 13:47:59; повтор |
| C-10 | Exact commit | **BLOCKED** | diff 30 с не закоммичен |
| C-11 | Target MSI из того же commit | **BLOCKED** | 2B7A… старее фикса |
| C-12 | Baseline MSI воспроизводим | **BLOCKED** | FA8938… offline QA |
| C-13 | Recovery exit≠0 / failure injection | **BLOCKED** | не запускалось |
| C-14 | Cancel/1618/3010 на target | **BLOCKED** | не запускалось |
| C-15 | Public release | **FAIL/NO-GO** | нет release-пакетов/подписи |

## 4. Условия допуска (admission gates)

1. Закоммитить diff 30 с; зафиксировать commit SHA, clean tree, diff stat.
2. Пересобрать baseline 1.3.36 и target 1.3.37 из одного commit; получить
   SHA-256, ProductCode/UpgradeCode, CA; не использовать `FA8938…`/`2B7A…` как
   финальные.
3. Повторить холодный VM-прогон на новых пакетах: readiness < 30 с, GUI
   session 1, MSI 0/3010, hashes/config/service, post-reboot Success.
4. Добавить failure-injection: recovery process завершился с exit≠0 до
   readiness; GUI не должен закрываться, установка не начинается, восстановление
   не ломается. Это P1 из ревью.
5. Повторить cancel/1618/3010 на target; при 3010 — не Success до перезагрузки.
6. Приложить app-result.json, updater.log, MSI log, screenshots, VM snapshot.
7. MSP/сайт не трогать; public release — отдельный NO-GO.

## 5. Итог

- **Сценарий холодного recovery — PASS** на evidence `newvm` (4,809 с,
  session 1, MSI 0, 1.3.37, hashes/config/service, post-reboot Success).
- **Merge/release admission — BLOCKED** из-за незакоммиченного diff, QA-baseline
  и старого target MSI; нужен commit и повтор на пересобранных пакетах.
- **Публичного релиза нет; public release — NO-GO.**
