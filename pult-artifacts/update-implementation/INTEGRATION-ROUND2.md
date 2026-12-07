# INTEGRATION-ROUND2 вЂ” РїСЂРёС‘РјРєР° С„РёРЅР°Р»СЊРЅС‹С… РїР°РєРµС‚РѕРІ Stage 1

Р”Р°С‚Р°: 2026-12-07, ~18:35 MSK. Р РѕР»СЊ: Integration tester. Р’РµС‚РєР° `update-mechanism-stage1`.
Р Р°Р±РѕС‚Р° С‚РѕР»СЊРєРѕ РІ `D:\miga-dev`; Windows вЂ” С‚РѕР»СЊРєРѕ РѕРґРЅРѕСЂР°Р·РѕРІР°СЏ VM `MIGA-Stage0-20261206`, Android вЂ” С‚РѕР»СЊРєРѕ AVD `MigaStage0Updater`. РќР° С…РѕСЃС‚Рµ MSI/APK РЅРµ СѓСЃС‚Р°РЅР°РІР»РёРІР°Р»РёСЃСЊ. РџСЂРѕРґСѓРєС‚РѕРІС‹Р№ РєРѕРґ РЅРµ РјРµРЅСЏР»СЃСЏ.

**РС‚РѕРі: HOLD / С‡Р°СЃС‚РёС‡РЅР°СЏ РїСЂРёС‘РјРєР°.** Windows `3010` вЂ” **PASS**. РћСЃС‚Р°Р»СЊРЅС‹Рµ runtime-СЃС†РµРЅР°СЂРёРё Windows вЂ” **BLOCKED** (РЅРµ Р·Р°РІРµСЂС€РµРЅС‹ РґРѕ РѕСЃС‚Р°РЅРѕРІРєРё РїСЂРёС‘РјРєРё). Android РЅР° С„РёРЅР°Р»СЊРЅРѕРј APK вЂ” **BLOCKED** РёР·-Р·Р° `VerifyApps REJECT` / `INSTALL_FAILED_VERIFICATION_FAILURE`. PASS РїРѕ РЅРµР·Р°РІРµСЂС€С‘РЅРЅС‹Рј СЃС†РµРЅР°СЂРёСЏРј РЅРµ Р·Р°СЏРІР»СЏРµС‚СЃСЏ.

## 1. РўРѕС‡РЅС‹Рµ РєРѕРјРјРёС‚С‹ Рё РїР°РєРµС‚С‹

| РћР±СЉРµРєС‚ | Р—РЅР°С‡РµРЅРёРµ |
|---|---|
| Windows updater commit | `ff9f7023a18303f2ad3382d8fa7021267a3d0f10` |
| Android final commit | `aef27c9a776677c6a7c56b9e7d27da3a1123bd06` |
| MSI | `release-1336/MIGA-1.3.36-x64.msi`, 82 432 325 B, SHA-256 `DD98878A2ADAF4A3DF5333653640E1A2061478B4573956CF4A16CAACDF7C35A1` |
| MSP | `release-1336/MIGA-1.3.36-x64.msp`, 9 703 424 B, SHA-256 `F5E5B11325564822C9A9E53C1E62F374284A42D50E52CED90A121B65E79CBBA1` |
| MSP baseline 1.3.35 | `Build/release-1335/miga-1335/MIGA-1.3.35-x64.msi`, 81 228 002 B, SHA-256 `90646EE76B3E0C91D50A420F8341AF7F334F6528B37F121B63A03D9C95BF4B8C` |
| Android final APK | `final-android/MIGA-1.3.20-qa.apk`, 19 286 747 B, SHA-256 `D5D3D70DB8801CFBAC7F1195DF1A0D199B7B526E084C11A8B834EC9169AF761B` |
| Android baseline 25 | `final-android/MIGA-1.3.19-qa-baseline.apk`, 19 286 747 B, SHA-256 `D95A9FDF76E2CFD07E047E1DB0EFF2E88E628EE111A7C0169A2E59D907B40720` |
| Manifest | `final-site/update/manifest.json`, sequence **23**, SHA-256 `0EBCE71E0C7CE071C6481B9EABE298D0559F635E5F9899FDEB4792036F5ABFB6` |

`miga-update verify` РґР»СЏ seq23: **OK windows/msi**, **OK windows/msp** (base 1.3.35), **OK android/apk**. РџРѕР»РЅС‹Р№ РІС‹РІРѕРґ: [baseline/verify-seq23-full.txt](evidence/integration-round2/baseline/verify-seq23-full.txt). РҐРµС€Рё РїР°РєРµС‚РѕРІ: [baseline/final-packages.sha256](evidence/integration-round2/baseline/final-packages.sha256).

> MSI/MSP/APK вЂ” С‚РѕС‡РЅС‹Рµ С„Р°Р№Р»С‹, РїРµСЂРµРґР°РЅРЅС‹Рµ РєСѓСЂР°С‚РѕСЂРѕРј. РЎС‚Р°СЂС‹Рµ `99B96FBAвЂ¦` (MSI) Рё `6EEC6680вЂ¦` (APK) РєР°Рє С„РёРЅР°Р»СЊРЅС‹Рµ **РЅРµ РёСЃРїРѕР»СЊР·РѕРІР°Р»РёСЃСЊ**; РѕРЅРё РѕСЃС‚Р°СЋС‚СЃСЏ С‚РѕР»СЊРєРѕ РІ РёСЃС‚РѕСЂРёС‡РµСЃРєРёС… Р°СЂС‚РµС„Р°РєС‚Р°С….

## 2. РњР°С‚СЂРёС†Р°

| ID | РЎС†РµРЅР°СЂРёР№ | РЎС‚Р°С‚СѓСЃ | РџРµСЂРІРёС‡РЅРѕРµ РґРѕРєР°Р·Р°С‚РµР»СЊСЃС‚РІРѕ | РљРѕРјРјРµРЅС‚Р°СЂРёР№ |
|---|---|---|---|---|
| W-3010 | 1.3.35 в†’ РїРѕР»РЅС‹Р№ MSI 1.3.36, `3010`/reboot, РІРµСЂСЃРёСЏ/С…РµС€Рё/СЃР»СѓР¶Р±Р° | **PASS** | [result.json](evidence/integration-round2/runs/win-final-3010-01/windows/upgrade3010/result.json), [msi.log](evidence/integration-round2/runs/win-final-3010-01/windows/upgrade3010/msi.log), [after-upgrade3010.png](evidence/integration-round2/runs/win-final-3010-01/windows/upgrade3010/screens/after-upgrade3010.png), [postreboot-manual.txt](evidence/integration-round2/runs/win-final-3010-01/windows/upgrade3010/postreboot-manual.txt) | `msiexec` exit **3010**, 70 s. РџРѕСЃР»Рµ reboot: ARP **1.3.36**, app `8009ec09вЂ¦`, service `eaf520вЂ¦`, driver `8da08533вЂ¦`, config `51963602вЂ¦` Р±РµР· РёР·РјРµРЅРµРЅРёР№, `MigaClient` **Running**. |
| W-CANCEL | РћС‚РјРµРЅР° MSI, РѕР¶РёРґР°Р»СЃСЏ `1602`, РїРѕРІС‚РѕСЂ | **BLOCKED** | [result.json](evidence/integration-round2/runs/win-final-cancel-03/windows/cancel1602/result.json), [msi.log](evidence/integration-round2/runs/win-final-cancel-03/windows/cancel1602/msi.log), [cancel-before.png](evidence/integration-round2/runs/win-final-cancel-03/windows/cancel1602/screens/cancel-before.png) | РћРєРЅРѕ В«Windows Installer / РРґС‘С‚ РїРѕРґРіРѕС‚РѕРІРєР° Рє СѓСЃС‚Р°РЅРѕРІРєРµвЂ¦В» СЃ РєРЅРѕРїРєРѕР№ В«РћС‚РјРµРЅР°В» РЅР°Р№РґРµРЅРѕ, РЅРѕ UIAutomation РІРµСЂРЅСѓР» РїСѓСЃС‚РѕР№ СЃРїРёСЃРѕРє РєРЅРѕРїРѕРє; РєР»РёРє РЅРµ РІС‹РїРѕР»РЅРµРЅ, `1602` РЅРµ РїРѕР»СѓС‡РµРЅ. Р’РµСЂСЃРёСЏ РѕСЃС‚Р°Р»Р°СЃСЊ 1.3.35. Р­С‚Рѕ РѕРіСЂР°РЅРёС‡РµРЅРёРµ harness, РЅРµ PASS/FAIL РїСЂРѕРґСѓРєС‚Р°. |
| W-1618 | Р’С‚РѕСЂР°СЏ СѓСЃС‚Р°РЅРѕРІРєР° / `1618` / retry same manifest | **BLOCKED** | вЂ” | РќРµ РІС‹РїРѕР»РЅРµРЅ РґРѕ РѕСЃС‚Р°РЅРѕРІРєРё РїСЂРёС‘РјРєРё; РїРµСЂРІРёС‡РЅРѕРіРѕ Р»РѕРіР° РЅРµС‚. |
| W-FAIL-SERVICE | РЎР±РѕР№ MSI `1603` + РІРѕСЃСЃС‚Р°РЅРѕРІР»РµРЅРёРµ СЃР»СѓР¶Р±С‹/С‚СѓРЅРЅРµР»СЏ | **BLOCKED** | вЂ” | РќРµ РІС‹РїРѕР»РЅРµРЅ; РїРµСЂРІРёС‡РЅРѕРіРѕ Р»РѕРіР° РЅРµС‚. |
| W-SESSION | Р’РѕР·РІСЂР°С‚ GUI РІ СЃРµСЃСЃРёСЋ РёРЅРёС†РёР°С‚РѕСЂР°, wait/relaunch | **BLOCKED** | вЂ” | РќРµ РІС‹РїРѕР»РЅРµРЅ; РІ W-3010 CA-wait/relaunch РЅРµ РёСЃРїРѕР»СЊР·РѕРІР°Р»СЃСЏ. |
| W-MSP | 1.3.35 в†’ MSP в†’ full 1.3.36; ProductVersion/ProductCode/СЃР»СѓР¶Р±Р°/РґР°РЅРЅС‹Рµ | **BLOCKED** | [verify-seq23-full.txt](evidence/integration-round2/baseline/verify-seq23-full.txt) (С‚РѕР»СЊРєРѕ metadata) | Runtime-С†РµРїРѕС‡РєР° РЅРµ Р·Р°РїСѓСЃРєР°Р»Р°СЃСЊ; MSP/base С…РµС€Рё Р·Р°С„РёРєСЃРёСЂРѕРІР°РЅС‹. `WIX1099`/РЅРµСѓРґР°Р»СЏРµРјРѕСЃС‚СЊ РЅРµ РїСЂРѕРІРµСЂСЏР»РёСЃСЊ, РїРѕСЌС‚РѕРјСѓ РЅРµ Р·Р°СЏРІР»РµРЅС‹. |
| A-FINAL | Р¤РёРЅР°Р»СЊРЅС‹Р№ APK `d5d3вЂ¦` С‡РµСЂРµР· РІСЃС‚СЂРѕРµРЅРЅС‹Р№ updater, permission/cancel/retry/success/data | **BLOCKED** | [android-final-result.txt](evidence/integration-round2/android-final-result.txt), [android-final-playprotect.log](evidence/integration-round2/android-final-playprotect.log), [android-final-update.xml](evidence/integration-round2/android-final-update.xml), [android-final-v26-main.xml](evidence/integration-round2/android-final-v26-main.xml) | РЎРёСЃС‚РµРјРЅС‹Р№ РґРёР°Р»РѕРі РѕР±РЅРѕРІР»РµРЅРёСЏ РїРѕСЏРІРёР»СЃСЏ, РЅРѕ Play Protect/VerifyApps РІРµСЂРЅСѓР» **REJECT**: `INSTALL_FAILED_VERIFICATION_FAILURE`. РЈСЃС‚Р°РЅРѕРІРєР° РЅРµ РІС‹РїРѕР»РЅРµРЅР°, РѕСЃС‚Р°Р»Р°СЃСЊ РІРµСЂСЃРёСЏ 25/1.3.19-qa. |
| A-OLD | A1/A2 РЅР° СЃС‚Р°СЂРѕРј APK (v25в†’v26) | **reference only** | [result.txt](evidence/android-packageinstaller/result.txt), [cancel-result.txt](evidence/android-packageinstaller/cancel-result.txt) | РСЃС‚РѕСЂРёС‡РµСЃРєРёР№ РїСЂРѕРіРѕРЅ Stage 1 РЅР° СЃС‚Р°СЂРѕРј Р°СЂС‚РµС„Р°РєС‚Рµ `6EECвЂ¦`; Рє С„РёРЅР°Р»СЊРЅРѕРјСѓ APK РЅРµ РѕС‚РЅРѕСЃРёС‚СЃСЏ Рё РІ Р·Р°С‡С‘С‚ round2 РЅРµ РёРґС‘С‚. |
| M-SEQ23 | РџРѕРґРїРёСЃСЊ/sequence/Р°СЂС‚РµС„Р°РєС‚С‹ С„РёРЅР°Р»СЊРЅРѕРіРѕ manifest | **PASS** | [verify-seq23-full.txt](evidence/integration-round2/baseline/verify-seq23-full.txt) | `OK` РґР»СЏ windows/msi, windows/msp, android/apk; sequence 23, key `miga-upd-2026a`. |
| ENV | VM/AVD РґРѕСЃС‚СѓРїРЅС‹ | **PASS** | [baseline/environment.txt](evidence/integration-round2/baseline/environment.txt) | VM available (РїРѕСЃР»Рµ РїСЂРѕРіРѕРЅРѕРІ poweroff), snapshot `S0-1.3.35-installed`; AVD `MigaStage0Updater`, emulator-5554, API 34. |

## 3. Windows `3010` вЂ” РґРµС‚Р°Р»Рё PASS

- Р‘Р°Р·Р°: 1.3.35, ProductCode `{CCED2678-4A6D-4987-A335-55DE9C6FF523}`, `MigaClient` Running, `WinDivert` Running.
- РЈСЃС‚Р°РЅРѕРІРєР°: `msiexec /i "C:\Users\pultqa\AppData\Local\Temp\MigaRound2\win-final-3010-01\MIGA-1.3.36-x64.msi" /qn /norestart /l*v "...\msi.log"`.
- `msiexec` exit **3010**; MSI log `MainEngineThread is returning 3010`, `Installation success or error status: 0`, `Restart required` вЂ” СЃРј. [msi.log](evidence/integration-round2/runs/win-final-3010-01/windows/upgrade3010/msi.log). Р”Р»РёС‚РµР»СЊРЅРѕСЃС‚СЊ 70 s.
- РџРѕСЃР»Рµ СѓСЃС‚Р°РЅРѕРІРєРё: ARP `1.3.36`, ProductCode `{9EEC1A5F-20A8-4140-B814-1D0349D15C69}`; app `8009ec09b776вЂ¦`, service `eaf520cda5abвЂ¦`, driver `8da08533вЂ¦`, config `51963602вЂ¦` (С…РµС€ config РЅРµ РёР·РјРµРЅРёР»СЃСЏ РѕС‚РЅРѕСЃРёС‚РµР»СЊРЅРѕ before).
- `MigaClient` Running, `WinDivert` Running.
- РџРµСЂРµР·Р°РіСЂСѓР·РєР° VM РІС‹РїРѕР»РЅРµРЅР°; РїРѕСЃР»Рµ reboot РїРѕРІС‚РѕСЂРЅРѕ: ARP 1.3.36, app/service hashes С‚Рµ Р¶Рµ, `MigaClient` Running. РџРµСЂРІРёС‡РЅС‹Р№ РІС‹РІРѕРґ: [postreboot-manual.txt](evidence/integration-round2/runs/win-final-3010-01/windows/upgrade3010/postreboot-manual.txt), СЌРєСЂР°РЅ: [postreboot-screen.png](evidence/integration-round2/runs/win-final-3010-01/windows/upgrade3010/postreboot-screen.png).
- **Provenance note:** `expected.json` СЌС‚РѕРіРѕ РїСЂРѕРіРѕРЅР° Р±С‹Р» СЃРєРѕРїРёСЂРѕРІР°РЅ РґРѕ РѕР±РЅРѕРІР»РµРЅРёСЏ manifest РґРѕ seq23 Рё СЃРѕРґРµСЂР¶РёС‚ СЃС‚Р°СЂС‹Рµ `D4626FE2/2E6E3B14` + sequence 21. Р¤Р°РєС‚РёС‡РµСЃРєРёРµ С…РµС€Рё РїРѕСЃР»Рµ СѓСЃС‚Р°РЅРѕРІРєРё вЂ” `8009EC09/EAF520CD`, С‡С‚Рѕ СЃРѕРІРїР°РґР°РµС‚ СЃ seq23. РџСЂРѕРІРµСЂРєР° seq23 РІС‹РїРѕР»РЅРµРЅР° РѕС‚РґРµР»СЊРЅРѕ ([verify-seq23-full.txt](evidence/integration-round2/baseline/verify-seq23-full.txt)); РґР»СЏ 3010-РїРѕРІРµРґРµРЅРёСЏ РёСЃРїРѕР»СЊР·РѕРІР°РЅ С‚РѕС‡РЅС‹Р№ MSI `DD988вЂ¦`, РґР»СЏ С…РµС€РµР№ вЂ” seq23. Р­С‚Рѕ СЂР°СЃС…РѕР¶РґРµРЅРёРµ Р·Р°С„РёРєСЃРёСЂРѕРІР°РЅРѕ, Р° РЅРµ СЃРєСЂС‹С‚Рѕ.

## 4. Windows cancel вЂ” РїРѕС‡РµРјСѓ BLOCKED

Р—Р°РїСѓСЃРє: `win-final-cancel-03`, MSI `DD988вЂ¦`, Р±Р°Р·Р° 1.3.35, `msiexec /i ... /qb /norestart /l*v`.
- `result.json`: `exit_code=null`, `duration_seconds=306`, `ui.buttons` РїСѓСЃС‚, `clicked=null`.
- РќР°Р№РґРµРЅ top-level window `M.I.G.A.` Рё СЃРЅСЏС‚ СЌРєСЂР°РЅ [cancel-before.png](evidence/integration-round2/runs/win-final-cancel-03/windows/cancel1602/screens/cancel-before.png): В«Windows InstallerВ», В«РРґС‘С‚ РїРѕРґРіРѕС‚РѕРІРєР° Рє СѓСЃС‚Р°РЅРѕРІРєРµвЂ¦В», РєРЅРѕРїРєР° В«РћС‚РјРµРЅР°В».
- UIAutomation РЅРµ РѕС‚РґР°Р» РєРЅРѕРїРєСѓ, РєР»РёРє РЅРµ РІС‹РїРѕР»РЅРµРЅ; `1602` РЅРµ РїРѕР»СѓС‡РµРЅ. MSI log РѕР±СЂС‹РІР°РµС‚СЃСЏ РЅР° `RESTART MANAGER: Detected that the service MigaClient will be stopped...`.
- РџРѕСЃР»Рµ РѕР¶РёРґР°РЅРёСЏ: ARP/С„Р°Р№Р»С‹ 1.3.35 Р±РµР· РёР·РјРµРЅРµРЅРёР№, `MigaClient` Running.
- Р”РѕРїРѕР»РЅРёС‚РµР»СЊРЅС‹Р№ РїСЂРѕРіРѕРЅ `win-final-cancel-02` РґР°Р» `MSI UI window not found` ([result.json](evidence/integration-round2/runs/win-final-cancel-02/windows/cancel1602/result.json)); С‚Р°РєР¶Рµ Р±РµР· `1602`.

Р­С‚Рѕ **BLOCKED** РїРѕ РёРЅСЃС‚СЂСѓРјРµРЅС‚Сѓ: РЅРµР»СЊР·СЏ СѓС‚РІРµСЂР¶РґР°С‚СЊ РЅРё PASS, РЅРё FAIL РѕС‚РјРµРЅС‹. Р”Р»СЏ Р·Р°РІРµСЂС€РµРЅРёСЏ РЅСѓР¶РµРЅ UI-РєР»РёРє РїРѕ РєРЅРѕРїРєРµ (SendInput/Enter) Р»РёР±Рѕ Stage 0-РїРѕРґС…РѕРґ СЃ `/qb` + РІРЅРµС€РЅРёРј watcher.

## 5. Android final APK вЂ” BLOCKED (Play Protect)

- Р¤РёРЅР°Р»СЊРЅС‹Р№ APK: `d5d3d70dвЂ¦`, versionCode 26 / 1.3.20-qa, signer `d35c82d7вЂ¦`; baseline 25 `d95a9fdfвЂ¦`, versionCode 25.
- Manifest seq23, `miga-update verify` РґР»СЏ android вЂ” OK.
- AVD: `MigaStage0Updater`, emulator-5554, API 34, baseline 25 СѓСЃС‚Р°РЅРѕРІР»РµРЅР°. Р’СЃС‚СЂРѕРµРЅРЅС‹Р№ updater РІС‹Р±СЂР°Р» local manifest + APK, РїРѕРєР°Р·Р°Р» В«Р”РѕСЃС‚СѓРїРЅР° РІРµСЂСЃРёСЏ 1.3.20-qaВ» ([android-final-ready.xml](evidence/integration-round2/android-final-ready.xml)), Р·Р°С‚РµРј СЃРёСЃС‚РµРјРЅС‹Р№ РґРёР°Р»РѕРі `Do you want to update this app?` ([android-final-update.xml](evidence/integration-round2/android-final-update.xml)).
- РЈСЃС‚Р°РЅРѕРІРєР° РѕС‚РєР»РѕРЅРµРЅР°: [android-final-result.txt](evidence/integration-round2/android-final-result.txt) вЂ” `version=25`, `PackageInstaller: INSTALL_FAILED_VERIFICATION_FAILURE / VerifyApps REJECT`.
- Р’ [android-final-playprotect.log](evidence/integration-round2/android-final-playprotect.log): `VerifyApps: Returning package verification result id=5, result=REJECT`; `PackageInstallerSession: Marking session ... as failed: INSTALL_FAILED_VERIFICATION_FAILURE`.
- UI РїРѕСЃР»Рµ РѕС‚РєР°Р·Р°: [android-final-v26-main.xml](evidence/integration-round2/android-final-v26-main.xml) вЂ” РІСЃС‘ РµС‰С‘ В«Р’РµСЂСЃРёСЏ 1.3.19-qaВ», СЃРѕРѕР±С‰РµРЅРёРµ В«РЈСЃС‚Р°РЅРѕРІРєР° РѕС‚РјРµРЅРµРЅР°. MIGA СЂР°Р±РѕС‚Р°РµС‚ РІ РїСЂРµР¶РЅРµР№ РІРµСЂСЃРёРёВ».
- РС‚РѕРі: **BLOCKED** РЅР° СѓСЂРѕРІРЅРµ Play Protect/VerifyApps. Permission/cancel/retry/success/data/VPN РЅР° С„РёРЅР°Р»СЊРЅРѕРј APK РЅРµ РІС‹РїРѕР»РЅРµРЅС‹ Рё РЅРµ Р·Р°СЏРІР»РµРЅС‹.

## 6. MSP вЂ” metadata OK, runtime BLOCKED

- MSP `F5E5B113вЂ¦`, base 1.3.35 `90646EE7вЂ¦`; `miga-update verify` РІС‹Р±СЂР°Р» `windows/msp` Рё РІРµСЂРЅСѓР» `OK` ([verify-seq23-full.txt](evidence/integration-round2/baseline/verify-seq23-full.txt)).
- Runtime-С†РµРїРѕС‡РєР° В«1.3.35 в†’ MSP в†’ full 1.3.36В» РЅРµ Р·Р°РїСѓСЃРєР°Р»Р°СЃСЊ РґРѕ РѕСЃС‚Р°РЅРѕРІРєРё РїСЂРёС‘РјРєРё. РќРµС‚ Р»РѕРіРѕРІ `msiexec`, ProductVersion/ProductCode РїРѕСЃР»Рµ MSP, СЃРѕСЃС‚РѕСЏРЅРёСЏ СЃР»СѓР¶Р±С‹/РґР°РЅРЅС‹С…. РџРѕСЌС‚РѕРјСѓ **BLOCKED**, РЅРµ PASS.
- `WIX1099`/РЅРµСѓРґР°Р»СЏРµРјРѕСЃС‚СЊ MSP РЅРµ РїСЂРѕРІРµСЂСЏР»РёСЃСЊ Рё РЅРµ Р·Р°СЏРІР»РµРЅС‹.

## 7. Р§С‚Рѕ РѕСЃС‚Р°Р»РѕСЃСЊ РґР»СЏ РїРѕР»РЅРѕРіРѕ verdict

1. Windows: cancel `1602` + retry same manifest; 1618; forced `1603`/rollback + service recovery; session/relaunch (C-11вЂ¦C-18).
2. Windows MSP runtime-С†РµРїРѕС‡РєР° СЃ С‚РѕС‡РЅС‹Рј MSP `F5E5вЂ¦` Рё Р±Р°Р·РѕР№ `90646EвЂ¦`; Р·Р°С„РёРєСЃРёСЂРѕРІР°С‚СЊ `WIX1099`, РµСЃР»Рё РІРѕР·РЅРёРєРЅРµС‚.
3. Android: СЃРЅСЏС‚СЊ Play Protect-Р±Р»РѕРєРёСЂРѕРІРєСѓ (РёР»Рё СЂРµС€РµРЅРёРµ Р·Р°РєР°Р·С‡РёРєР°) Рё РїРѕРІС‚РѕСЂРёС‚СЊ A1/A2 РЅР° `d5d3вЂ¦`: permission UI, cancel, retry РїРѕСЃР»Рµ restart, success, data, VPN; РґРѕ СЌС‚РѕРіРѕ вЂ” BLOCKED.
4. Android A1/A2 РЅР° СЃС‚Р°СЂРѕРј APK вЂ” С‚РѕР»СЊРєРѕ РёСЃС‚РѕСЂРёС‡РµСЃРєР°СЏ СЃРїСЂР°РІРєР°, РЅРµ С„РёРЅР°Р»СЊРЅР°СЏ РїСЂРёС‘РјРєР°.

## 8. Evidence index

РљРѕСЂРµРЅСЊ: `pult-artifacts/update-implementation/evidence/integration-round2/`

- `baseline/final-packages.sha256` вЂ” SHA-256 MSI/MSP/APK/baseline/manifest.
- `baseline/verify-seq23-full.txt` вЂ” `miga-update verify` (msi/msp/apk) + manifest SHA.
- `baseline/environment.txt`, `baseline/git.txt` вЂ” VM/AVD Рё commit.
- `runs/win-final-3010-01/windows/upgrade3010/` вЂ” result.json, msi.log, screenshots, postreboot.
- `runs/win-final-cancel-02/вЂ¦`, `runs/win-final-cancel-03/вЂ¦` вЂ” cancel attempts, result.json, msi.log, screenshots.
- `android-final-ready.xml`, `android-final-update.xml`, `android-final-v26-main.xml` вЂ” UI XML.
- `android-final-playprotect.log`, `android-final-result.txt` вЂ” Play Protect reject.
- `harness/windows/`, `harness/android/`, `harness/common/` вЂ” РІРѕСЃРїСЂРѕРёР·РІРѕРґРёРјС‹Рµ harness-СЃРєСЂРёРїС‚С‹.

## 9. РљРѕРјР°РЅРґС‹ (СЃРѕРєСЂР°С‰С‘РЅРЅРѕ)

```powershell
# РҐРµС€Рё
Get-FileHash release-1336\MIGA-1.3.36-x64.msi -Algorithm SHA256
Get-FileHash release-1336\MIGA-1.3.36-x64.msp -Algorithm SHA256
Get-FileHash final-android\MIGA-1.3.20-qa.apk -Algorithm SHA256

# РџСЂРѕРІРµСЂРєР° manifest
miga-update verify --manifest final-site\update\manifest.json `
  --keyring Build\stage1-codex-review\pinned-public-keyring.json `
  --context <context-windows-1.3.34 | context-windows-1.3.35 | context-android> `
  --now <UTC> --allowed-host localhost --artifact <file>

# Windows 3010 (РІ VM, elevated interactive)
msiexec /i "C:\Users\pultqa\AppData\Local\Temp\MigaRound2\win-final-3010-01\MIGA-1.3.36-x64.msi" `
  /qn /norestart /l*v "C:\...\upgrade3010\msi.log"
```

РћРіСЂР°РЅРёС‡РµРЅРёСЏ: СЂРµР·СѓР»СЊС‚Р°С‚С‹ СЃРЅСЏС‚С‹ РЅР° РѕРґРЅРѕСЂР°Р·РѕРІРѕР№ VM/AVD; РїСЂРѕРґСѓРєС‚С‹ РЅРµ РїСѓР±Р»РёРєРѕРІР°Р»РёСЃСЊ, master/СЃР°Р№С‚/VPS/С‚РµР»РµС„РѕРЅ РЅРµ Р·Р°С‚СЂР°РіРёРІР°Р»РёСЃСЊ.
