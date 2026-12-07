# INTEGRATION-ROUND2 — приёмка финальных пакетов Stage 1

Дата: 2026-12-07, ~18:35 MSK. Роль: Integration tester. Ветка `update-mechanism-stage1`.
Работа только в `D:\miga-dev`; Windows — только одноразовая VM `MIGA-Stage0-20261206`, Android — только AVD `MigaStage0Updater`. На хосте MSI/APK не устанавливались. Продуктовый код не менялся.

**Итог: HOLD / частичная приёмка.** Windows `3010` — **PASS**. Остальные runtime-сценарии Windows — **BLOCKED** (не завершены до остановки приёмки). Android на финальном APK — **BLOCKED** из-за `VerifyApps REJECT` / `INSTALL_FAILED_VERIFICATION_FAILURE`. PASS по незавершённым сценариям не заявляется.

## 1. Точные коммиты и пакеты

| Объект | Значение |
|---|---|
| Windows updater commit | `ff9f7023a18303f2ad3382d8fa7021267a3d0f10` |
| Android final commit | `aef27c9a776677c6a7c56b9e7d27da3a1123bd06` |
| MSI | `release-1336/MIGA-1.3.36-x64.msi`, 82 432 325 B, SHA-256 `DD98878A2ADAF4A3DF5333653640E1A2061478B4573956CF4A16CAACDF7C35A1` |
| MSP | `release-1336/MIGA-1.3.36-x64.msp`, 9 703 424 B, SHA-256 `F5E5B11325564822C9A9E53C1E62F374284A42D50E52CED90A121B65E79CBBA1` |
| MSP baseline 1.3.35 | `Build/release-1335/miga-1335/MIGA-1.3.35-x64.msi`, 81 228 002 B, SHA-256 `90646EE76B3E0C91D50A420F8341AF7F334F6528B37F121B63A03D9C95BF4B8C` |
| Android final APK | `final-android/MIGA-1.3.20-qa.apk`, 19 286 747 B, SHA-256 `D5D3D70DB8801CFBAC7F1195DF1A0D199B7B526E084C11A8B834EC9169AF761B` |
| Android baseline 25 | `final-android/MIGA-1.3.19-qa-baseline.apk`, 19 286 747 B, SHA-256 `D95A9FDF76E2CFD07E047E1DB0EFF2E88E628EE111A7C0169A2E59D907B40720` |
| Manifest | `final-site/update/manifest.json`, sequence **23**, SHA-256 `0EBCE71E0C7CE071C6481B9EABE298D0559F635E5F9899FDEB4792036F5ABFB6` |

`miga-update verify` для seq23: **OK windows/msi**, **OK windows/msp** (base 1.3.35), **OK android/apk**. Полный вывод: [baseline/verify-seq23-full.txt](evidence/integration-round2/baseline/verify-seq23-full.txt). Хеши пакетов: [baseline/final-packages.sha256](evidence/integration-round2/baseline/final-packages.sha256).

> MSI/MSP/APK — точные файлы, переданные куратором. Старые `99B96FBA…` (MSI) и `6EEC6680…` (APK) как финальные **не использовались**; они остаются только в исторических артефактах.

## 2. Матрица

| ID | Сценарий | Статус | Первичное доказательство | Комментарий |
|---|---|---|---|---|
| W-3010 | 1.3.35 → полный MSI 1.3.36, `3010`/reboot, версия/хеши/служба | **PASS** | [result.json](evidence/integration-round2/runs/win-final-3010-01/windows/upgrade3010/result.json), [msi.log](evidence/integration-round2/runs/win-final-3010-01/windows/upgrade3010/msi.log), [after-upgrade3010.png](evidence/integration-round2/runs/win-final-3010-01/windows/upgrade3010/screens/after-upgrade3010.png), [postreboot-manual.txt](evidence/integration-round2/runs/win-final-3010-01/windows/upgrade3010/postreboot-manual.txt) | `msiexec` exit **3010**, 70 s. После reboot: ARP **1.3.36**, app `8009ec09…`, service `eaf520…`, driver `8da08533…`, config `51963602…` без изменений, `MigaClient` **Running**. |
| W-CANCEL | Отмена MSI, ожидался `1602`, повтор | **BLOCKED** | [result.json](evidence/integration-round2/runs/win-final-cancel-03/windows/cancel1602/result.json), [msi.log](evidence/integration-round2/runs/win-final-cancel-03/windows/cancel1602/msi.log), [cancel-before.png](evidence/integration-round2/runs/win-final-cancel-03/windows/cancel1602/screens/cancel-before.png) | Окно «Windows Installer / Идёт подготовка к установке…» с кнопкой «Отмена» найдено, но UIAutomation вернул пустой список кнопок; клик не выполнен, `1602` не получен. Версия осталась 1.3.35. Это ограничение harness, не PASS/FAIL продукта. |
| W-1618 | Вторая установка / `1618` / retry same manifest | **BLOCKED** | — | Не выполнен до остановки приёмки; первичного лога нет. |
| W-FAIL-SERVICE | Сбой MSI `1603` + восстановление службы/туннеля | **BLOCKED** | — | Не выполнен; первичного лога нет. |
| W-SESSION | Возврат GUI в сессию инициатора, wait/relaunch | **BLOCKED** | — | Не выполнен; в W-3010 CA-wait/relaunch не использовался. |
| W-MSP | 1.3.35 → MSP → full 1.3.36; ProductVersion/ProductCode/служба/данные | **BLOCKED** | [verify-seq23-full.txt](evidence/integration-round2/baseline/verify-seq23-full.txt) (только metadata) | Runtime-цепочка не запускалась; MSP/base хеши зафиксированы. `WIX1099`/неудаляемость не проверялись, поэтому не заявлены. |
| A-FINAL | Финальный APK `d5d3…` через встроенный updater, permission/cancel/retry/success/data | **BLOCKED** | [android-final-result.txt](evidence/integration-round2/android-final-result.txt), [android-final-playprotect.log](evidence/integration-round2/android-final-playprotect.log), [android-final-update.xml](evidence/integration-round2/android-final-update.xml), [android-final-v26-main.xml](evidence/integration-round2/android-final-v26-main.xml) | Системный диалог обновления появился, но Play Protect/VerifyApps вернул **REJECT**: `INSTALL_FAILED_VERIFICATION_FAILURE`. Установка не выполнена, осталась версия 25/1.3.19-qa. |
| A-OLD | A1/A2 на старом APK (v25→v26) | **reference only** | [result.txt](evidence/android-packageinstaller/result.txt), [cancel-result.txt](evidence/android-packageinstaller/cancel-result.txt) | Исторический прогон Stage 1 на старом артефакте `6EEC…`; к финальному APK не относится и в зачёт round2 не идёт. |
| M-SEQ23 | Подпись/sequence/артефакты финального manifest | **PASS** | [verify-seq23-full.txt](evidence/integration-round2/baseline/verify-seq23-full.txt) | `OK` для windows/msi, windows/msp, android/apk; sequence 23, key `miga-upd-2026a`. |
| ENV | VM/AVD доступны | **PASS** | [baseline/environment.txt](evidence/integration-round2/baseline/environment.txt) | VM available (после прогонов poweroff), snapshot `S0-1.3.35-installed`; AVD `MigaStage0Updater`, emulator-5554, API 34. |

## 3. Windows `3010` — детали PASS

- База: 1.3.35, ProductCode `{CCED2678-4A6D-4987-A335-55DE9C6FF523}`, `MigaClient` Running, `WinDivert` Running.
- Установка: `msiexec /i "C:\Users\pultqa\AppData\Local\Temp\MigaRound2\win-final-3010-01\MIGA-1.3.36-x64.msi" /qn /norestart /l*v "...\msi.log"`.
- `msiexec` exit **3010**; MSI log `MainEngineThread is returning 3010`, `Installation success or error status: 0`, `Restart required` — см. [msi.log](evidence/integration-round2/runs/win-final-3010-01/windows/upgrade3010/msi.log). Длительность 70 s.
- После установки: ARP `1.3.36`, ProductCode `{9EEC1A5F-20A8-4140-B814-1D0349D15C69}`; app `8009ec09b776…`, service `eaf520cda5ab…`, driver `8da08533…`, config `51963602…` (хеш config не изменился относительно before).
- `MigaClient` Running, `WinDivert` Running.
- Перезагрузка VM выполнена; после reboot повторно: ARP 1.3.36, app/service hashes те же, `MigaClient` Running. Первичный вывод: [postreboot-manual.txt](evidence/integration-round2/runs/win-final-3010-01/windows/upgrade3010/postreboot-manual.txt), экран: [postreboot-screen.png](evidence/integration-round2/runs/win-final-3010-01/windows/upgrade3010/postreboot-screen.png).
- **Provenance note:** `expected.json` этого прогона был скопирован до обновления manifest до seq23 и содержит старые `D4626FE2/2E6E3B14` + sequence 21. Фактические хеши после установки — `8009EC09/EAF520CD`, что совпадает с seq23. Проверка seq23 выполнена отдельно ([verify-seq23-full.txt](evidence/integration-round2/baseline/verify-seq23-full.txt)); для 3010-поведения использован точный MSI `DD988…`, для хешей — seq23. Это расхождение зафиксировано, а не скрыто.

## 4. Windows cancel — почему BLOCKED

Запуск: `win-final-cancel-03`, MSI `DD988…`, база 1.3.35, `msiexec /i ... /qb /norestart /l*v`.
- `result.json`: `exit_code=null`, `duration_seconds=306`, `ui.buttons` пуст, `clicked=null`.
- Найден top-level window `M.I.G.A.` и снят экран [cancel-before.png](evidence/integration-round2/runs/win-final-cancel-03/windows/cancel1602/screens/cancel-before.png): «Windows Installer», «Идёт подготовка к установке…», кнопка «Отмена».
- UIAutomation не отдал кнопку, клик не выполнен; `1602` не получен. MSI log обрывается на `RESTART MANAGER: Detected that the service MigaClient will be stopped...`.
- После ожидания: ARP/файлы 1.3.35 без изменений, `MigaClient` Running.
- Дополнительный прогон `win-final-cancel-02` дал `MSI UI window not found` ([result.json](evidence/integration-round2/runs/win-final-cancel-02/windows/cancel1602/result.json)); также без `1602`.

Это **BLOCKED** по инструменту: нельзя утверждать ни PASS, ни FAIL отмены. Для завершения нужен UI-клик по кнопке (SendInput/Enter) либо Stage 0-подход с `/qb` + внешним watcher.

## 5. Android final APK — BLOCKED (Play Protect)

- Финальный APK: `d5d3d70d…`, versionCode 26 / 1.3.20-qa, signer `d35c82d7…`; baseline 25 `d95a9fdf…`, versionCode 25.
- Manifest seq23, `miga-update verify` для android — OK.
- AVD: `MigaStage0Updater`, emulator-5554, API 34, baseline 25 установлена. Встроенный updater выбрал local manifest + APK, показал «Доступна версия 1.3.20-qa» ([android-final-ready.xml](evidence/integration-round2/android-final-ready.xml)), затем системный диалог `Do you want to update this app?` ([android-final-update.xml](evidence/integration-round2/android-final-update.xml)).
- Установка отклонена: [android-final-result.txt](evidence/integration-round2/android-final-result.txt) — `version=25`, `PackageInstaller: INSTALL_FAILED_VERIFICATION_FAILURE / VerifyApps REJECT`.
- В [android-final-playprotect.log](evidence/integration-round2/android-final-playprotect.log): `VerifyApps: Returning package verification result id=5, result=REJECT`; `PackageInstallerSession: Marking session ... as failed: INSTALL_FAILED_VERIFICATION_FAILURE`.
- UI после отказа: [android-final-v26-main.xml](evidence/integration-round2/android-final-v26-main.xml) — всё ещё «Версия 1.3.19-qa», сообщение «Установка отменена. MIGA работает в прежней версии».
- Итог: **BLOCKED** на уровне Play Protect/VerifyApps. Permission/cancel/retry/success/data/VPN на финальном APK не выполнены и не заявлены.

## 6. MSP — metadata OK, runtime BLOCKED

- MSP `F5E5B113…`, base 1.3.35 `90646EE7…`; `miga-update verify` выбрал `windows/msp` и вернул `OK` ([verify-seq23-full.txt](evidence/integration-round2/baseline/verify-seq23-full.txt)).
- Runtime-цепочка «1.3.35 → MSP → full 1.3.36» не запускалась до остановки приёмки. Нет логов `msiexec`, ProductVersion/ProductCode после MSP, состояния службы/данных. Поэтому **BLOCKED**, не PASS.
- `WIX1099`/неудаляемость MSP не проверялись и не заявлены.

## 7. Что осталось для полного verdict

1. Windows: cancel `1602` + retry same manifest; 1618; forced `1603`/rollback + service recovery; session/relaunch (C-11…C-18).
2. Windows MSP runtime-цепочка с точным MSP `F5E5…` и базой `90646E…`; зафиксировать `WIX1099`, если возникнет.
3. Android: снять Play Protect-блокировку (или решение заказчика) и повторить A1/A2 на `d5d3…`: permission UI, cancel, retry после restart, success, data, VPN; до этого — BLOCKED.
4. Android A1/A2 на старом APK — только историческая справка, не финальная приёмка.

## 8. Evidence index

Корень: `pult-artifacts/update-implementation/evidence/integration-round2/`

- `baseline/final-packages.sha256` — SHA-256 MSI/MSP/APK/baseline/manifest.
- `baseline/verify-seq23-full.txt` — `miga-update verify` (msi/msp/apk) + manifest SHA.
- `baseline/environment.txt`, `baseline/git.txt` — VM/AVD и commit.
- `runs/win-final-3010-01/windows/upgrade3010/` — result.json, msi.log, screenshots, postreboot.
- `runs/win-final-cancel-02/…`, `runs/win-final-cancel-03/…` — cancel attempts, result.json, msi.log, screenshots.
- `android-final-ready.xml`, `android-final-update.xml`, `android-final-v26-main.xml` — UI XML.
- `android-final-playprotect.log`, `android-final-result.txt` — Play Protect reject.
- `harness/windows/`, `harness/android/`, `harness/common/` — воспроизводимые harness-скрипты.

## 9. Команды (сокращённо)

```powershell
# Хеши
Get-FileHash release-1336\MIGA-1.3.36-x64.msi -Algorithm SHA256
Get-FileHash release-1336\MIGA-1.3.36-x64.msp -Algorithm SHA256
Get-FileHash final-android\MIGA-1.3.20-qa.apk -Algorithm SHA256

# Проверка manifest
miga-update verify --manifest final-site\update\manifest.json `
  --keyring Build\stage1-codex-review\pinned-public-keyring.json `
  --context <context-windows-1.3.34 | context-windows-1.3.35 | context-android> `
  --now <UTC> --allowed-host localhost --artifact <file>

# Windows 3010 (в VM, elevated interactive)
msiexec /i "C:\Users\pultqa\AppData\Local\Temp\MigaRound2\win-final-3010-01\MIGA-1.3.36-x64.msi" `
  /qn /norestart /l*v "C:\...\upgrade3010\msi.log"
```

Ограничения: результаты сняты на одноразовой VM/AVD; продукты не публиковались, master/сайт/VPS/телефон не затрагивались.
