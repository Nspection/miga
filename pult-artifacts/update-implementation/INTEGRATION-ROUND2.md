# INTEGRATION-ROUND2 РІР‚вЂќ Р С—РЎР‚Р С‘РЎвЂР СР С”Р В° РЎвЂћР С‘Р Р…Р В°Р В»РЎРЉР Р…РЎвЂ№РЎвЂ¦ Р С—Р В°Р С”Р ВµРЎвЂљР С•Р Р† Stage 1

Р вЂќР В°РЎвЂљР В°: 2026-12-07, ~18:35 MSK. Р В Р С•Р В»РЎРЉ: Integration tester. Р вЂ™Р ВµРЎвЂљР С”Р В° `update-mechanism-stage1`.
Р В Р В°Р В±Р С•РЎвЂљР В° РЎвЂљР С•Р В»РЎРЉР С”Р С• Р Р† `D:\miga-dev`; Windows РІР‚вЂќ РЎвЂљР С•Р В»РЎРЉР С”Р С• Р С•Р Т‘Р Р…Р С•РЎР‚Р В°Р В·Р С•Р Р†Р В°РЎРЏ VM `MIGA-Stage0-20261206`, Android РІР‚вЂќ РЎвЂљР С•Р В»РЎРЉР С”Р С• AVD `MigaStage0Updater`. Р СњР В° РЎвЂ¦Р С•РЎРѓРЎвЂљР Вµ MSI/APK Р Р…Р Вµ РЎС“РЎРѓРЎвЂљР В°Р Р…Р В°Р Р†Р В»Р С‘Р Р†Р В°Р В»Р С‘РЎРѓРЎРЉ. Р СџРЎР‚Р С•Р Т‘РЎС“Р С”РЎвЂљР С•Р Р†РЎвЂ№Р в„– Р С”Р С•Р Т‘ Р Р…Р Вµ Р СР ВµР Р…РЎРЏР В»РЎРѓРЎРЏ.

**Р ВРЎвЂљР С•Р С–: HOLD / РЎвЂЎР В°РЎРѓРЎвЂљР С‘РЎвЂЎР Р…Р В°РЎРЏ Р С—РЎР‚Р С‘РЎвЂР СР С”Р В°.** Windows `3010` РІР‚вЂќ **PASS**. Р С›РЎРѓРЎвЂљР В°Р В»РЎРЉР Р…РЎвЂ№Р Вµ runtime-РЎРѓРЎвЂ Р ВµР Р…Р В°РЎР‚Р С‘Р С‘ Windows РІР‚вЂќ **BLOCKED** (Р Р…Р Вµ Р В·Р В°Р Р†Р ВµРЎР‚РЎв‚¬Р ВµР Р…РЎвЂ№ Р Т‘Р С• Р С•РЎРѓРЎвЂљР В°Р Р…Р С•Р Р†Р С”Р С‘ Р С—РЎР‚Р С‘РЎвЂР СР С”Р С‘). Android Р Р…Р В° РЎвЂћР С‘Р Р…Р В°Р В»РЎРЉР Р…Р С•Р С APK РІР‚вЂќ **BLOCKED** Р С‘Р В·-Р В·Р В° `VerifyApps REJECT` / `INSTALL_FAILED_VERIFICATION_FAILURE`. PASS Р С—Р С• Р Р…Р ВµР В·Р В°Р Р†Р ВµРЎР‚РЎв‚¬РЎвЂР Р…Р Р…РЎвЂ№Р С РЎРѓРЎвЂ Р ВµР Р…Р В°РЎР‚Р С‘РЎРЏР С Р Р…Р Вµ Р В·Р В°РЎРЏР Р†Р В»РЎРЏР ВµРЎвЂљРЎРѓРЎРЏ.

## 1. Р СћР С•РЎвЂЎР Р…РЎвЂ№Р Вµ Р С”Р С•Р СР СР С‘РЎвЂљРЎвЂ№ Р С‘ Р С—Р В°Р С”Р ВµРЎвЂљРЎвЂ№

| Р С›Р В±РЎР‰Р ВµР С”РЎвЂљ | Р вЂ”Р Р…Р В°РЎвЂЎР ВµР Р…Р С‘Р Вµ |
|---|---|
| Windows updater commit | `ff9f7023a18303f2ad3382d8fa7021267a3d0f10` |
| Android final commit | `aef27c9a776677c6a7c56b9e7d27da3a1123bd06` |
| MSI | `release-1336/MIGA-1.3.36-x64.msi`, 82 432 325 B, SHA-256 `DD98878A2ADAF4A3DF5333653640E1A2061478B4573956CF4A16CAACDF7C35A1` |
| MSP | `release-1336/MIGA-1.3.36-x64.msp`, 9 703 424 B, SHA-256 `F5E5B11325564822C9A9E53C1E62F374284A42D50E52CED90A121B65E79CBBA1` |
| MSP baseline 1.3.35 | `Build/release-1335/miga-1335/MIGA-1.3.35-x64.msi`, 81 228 002 B, SHA-256 `90646EE76B3E0C91D50A420F8341AF7F334F6528B37F121B63A03D9C95BF4B8C` |
| Android final APK | `final-android/MIGA-1.3.20-qa.apk`, 19 286 747 B, SHA-256 `D5D3D70DB8801CFBAC7F1195DF1A0D199B7B526E084C11A8B834EC9169AF761B` |
| Android baseline 25 | `final-android/MIGA-1.3.19-qa-baseline.apk`, 19 286 747 B, SHA-256 `D95A9FDF76E2CFD07E047E1DB0EFF2E88E628EE111A7C0169A2E59D907B40720` |
| Manifest | `final-site/update/manifest.json`, sequence **23**, SHA-256 `0EBCE71E0C7CE071C6481B9EABE298D0559F635E5F9899FDEB4792036F5ABFB6` |

`miga-update verify` Р Т‘Р В»РЎРЏ seq23: **OK windows/msi**, **OK windows/msp** (base 1.3.35), **OK android/apk**. Р СџР С•Р В»Р Р…РЎвЂ№Р в„– Р Р†РЎвЂ№Р Р†Р С•Р Т‘: [baseline/verify-seq23-full.txt](evidence/integration-round2/baseline/verify-seq23-full.txt). Р ТђР ВµРЎв‚¬Р С‘ Р С—Р В°Р С”Р ВµРЎвЂљР С•Р Р†: [baseline/final-packages.sha256](evidence/integration-round2/baseline/final-packages.sha256).

> MSI/MSP/APK РІР‚вЂќ РЎвЂљР С•РЎвЂЎР Р…РЎвЂ№Р Вµ РЎвЂћР В°Р в„–Р В»РЎвЂ№, Р С—Р ВµРЎР‚Р ВµР Т‘Р В°Р Р…Р Р…РЎвЂ№Р Вµ Р С”РЎС“РЎР‚Р В°РЎвЂљР С•РЎР‚Р С•Р С. Р РЋРЎвЂљР В°РЎР‚РЎвЂ№Р Вµ `99B96FBAРІР‚В¦` (MSI) Р С‘ `6EEC6680РІР‚В¦` (APK) Р С”Р В°Р С” РЎвЂћР С‘Р Р…Р В°Р В»РЎРЉР Р…РЎвЂ№Р Вµ **Р Р…Р Вµ Р С‘РЎРѓР С—Р С•Р В»РЎРЉР В·Р С•Р Р†Р В°Р В»Р С‘РЎРѓРЎРЉ**; Р С•Р Р…Р С‘ Р С•РЎРѓРЎвЂљР В°РЎР‹РЎвЂљРЎРѓРЎРЏ РЎвЂљР С•Р В»РЎРЉР С”Р С• Р Р† Р С‘РЎРѓРЎвЂљР С•РЎР‚Р С‘РЎвЂЎР ВµРЎРѓР С”Р С‘РЎвЂ¦ Р В°РЎР‚РЎвЂљР ВµРЎвЂћР В°Р С”РЎвЂљР В°РЎвЂ¦.

## 2. Р СљР В°РЎвЂљРЎР‚Р С‘РЎвЂ Р В°

| ID | Р РЋРЎвЂ Р ВµР Р…Р В°РЎР‚Р С‘Р в„– | Р РЋРЎвЂљР В°РЎвЂљРЎС“РЎРѓ | Р СџР ВµРЎР‚Р Р†Р С‘РЎвЂЎР Р…Р С•Р Вµ Р Т‘Р С•Р С”Р В°Р В·Р В°РЎвЂљР ВµР В»РЎРЉРЎРѓРЎвЂљР Р†Р С• | Р С™Р С•Р СР СР ВµР Р…РЎвЂљР В°РЎР‚Р С‘Р в„– |
|---|---|---|---|---|
| W-3010 | 1.3.35 РІвЂ вЂ™ Р С—Р С•Р В»Р Р…РЎвЂ№Р в„– MSI 1.3.36, `3010`/reboot, Р Р†Р ВµРЎР‚РЎРѓР С‘РЎРЏ/РЎвЂ¦Р ВµРЎв‚¬Р С‘/РЎРѓР В»РЎС“Р В¶Р В±Р В° | **PASS** | [result.json](evidence/integration-round2/runs/win-final-3010-01/windows/upgrade3010/result.json), [msi.log](evidence/integration-round2/runs/win-final-3010-01/windows/upgrade3010/msi.log), [after-upgrade3010.png](evidence/integration-round2/runs/win-final-3010-01/windows/upgrade3010/screens/after-upgrade3010.png), [postreboot-manual.txt](evidence/integration-round2/runs/win-final-3010-01/windows/upgrade3010/postreboot-manual.txt) | `msiexec` exit **3010**, 70 s. Р СџР С•РЎРѓР В»Р Вµ reboot: ARP **1.3.36**, app `8009ec09РІР‚В¦`, service `eaf520РІР‚В¦`, driver `8da08533РІР‚В¦`, config `51963602РІР‚В¦` Р В±Р ВµР В· Р С‘Р В·Р СР ВµР Р…Р ВµР Р…Р С‘Р в„–, `MigaClient` **Running**. |
| W-CANCEL | Р С›РЎвЂљР СР ВµР Р…Р В° MSI, Р С•Р В¶Р С‘Р Т‘Р В°Р В»РЎРѓРЎРЏ `1602`, Р С—Р С•Р Р†РЎвЂљР С•РЎР‚ | **BLOCKED** | [result.json](evidence/integration-round2/runs/win-final-cancel-03/windows/cancel1602/result.json), [msi.log](evidence/integration-round2/runs/win-final-cancel-03/windows/cancel1602/msi.log), [cancel-before.png](evidence/integration-round2/runs/win-final-cancel-03/windows/cancel1602/screens/cancel-before.png) | Р С›Р С”Р Р…Р С• Р’В«Windows Installer / Р ВР Т‘РЎвЂРЎвЂљ Р С—Р С•Р Т‘Р С–Р С•РЎвЂљР С•Р Р†Р С”Р В° Р С” РЎС“РЎРѓРЎвЂљР В°Р Р…Р С•Р Р†Р С”Р ВµРІР‚В¦Р’В» РЎРѓ Р С”Р Р…Р С•Р С—Р С”Р С•Р в„– Р’В«Р С›РЎвЂљР СР ВµР Р…Р В°Р’В» Р Р…Р В°Р в„–Р Т‘Р ВµР Р…Р С•, Р Р…Р С• UIAutomation Р Р†Р ВµРЎР‚Р Р…РЎС“Р В» Р С—РЎС“РЎРѓРЎвЂљР С•Р в„– РЎРѓР С—Р С‘РЎРѓР С•Р С” Р С”Р Р…Р С•Р С—Р С•Р С”; Р С”Р В»Р С‘Р С” Р Р…Р Вµ Р Р†РЎвЂ№Р С—Р С•Р В»Р Р…Р ВµР Р…, `1602` Р Р…Р Вµ Р С—Р С•Р В»РЎС“РЎвЂЎР ВµР Р…. Р вЂ™Р ВµРЎР‚РЎРѓР С‘РЎРЏ Р С•РЎРѓРЎвЂљР В°Р В»Р В°РЎРѓРЎРЉ 1.3.35. Р В­РЎвЂљР С• Р С•Р С–РЎР‚Р В°Р Р…Р С‘РЎвЂЎР ВµР Р…Р С‘Р Вµ harness, Р Р…Р Вµ PASS/FAIL Р С—РЎР‚Р С•Р Т‘РЎС“Р С”РЎвЂљР В°. |
| W-1618 | Р вЂ™РЎвЂљР С•РЎР‚Р В°РЎРЏ РЎС“РЎРѓРЎвЂљР В°Р Р…Р С•Р Р†Р С”Р В° / `1618` / retry same manifest | **BLOCKED** | РІР‚вЂќ | Р СњР Вµ Р Р†РЎвЂ№Р С—Р С•Р В»Р Р…Р ВµР Р… Р Т‘Р С• Р С•РЎРѓРЎвЂљР В°Р Р…Р С•Р Р†Р С”Р С‘ Р С—РЎР‚Р С‘РЎвЂР СР С”Р С‘; Р С—Р ВµРЎР‚Р Р†Р С‘РЎвЂЎР Р…Р С•Р С–Р С• Р В»Р С•Р С–Р В° Р Р…Р ВµРЎвЂљ. |
| W-FAIL-SERVICE | Р РЋР В±Р С•Р в„– MSI `1603` + Р Р†Р С•РЎРѓРЎРѓРЎвЂљР В°Р Р…Р С•Р Р†Р В»Р ВµР Р…Р С‘Р Вµ РЎРѓР В»РЎС“Р В¶Р В±РЎвЂ№/РЎвЂљРЎС“Р Р…Р Р…Р ВµР В»РЎРЏ | **BLOCKED** | РІР‚вЂќ | Р СњР Вµ Р Р†РЎвЂ№Р С—Р С•Р В»Р Р…Р ВµР Р…; Р С—Р ВµРЎР‚Р Р†Р С‘РЎвЂЎР Р…Р С•Р С–Р С• Р В»Р С•Р С–Р В° Р Р…Р ВµРЎвЂљ. |
| W-SESSION | Р вЂ™Р С•Р В·Р Р†РЎР‚Р В°РЎвЂљ GUI Р Р† РЎРѓР ВµРЎРѓРЎРѓР С‘РЎР‹ Р С‘Р Р…Р С‘РЎвЂ Р С‘Р В°РЎвЂљР С•РЎР‚Р В°, wait/relaunch | **BLOCKED** | РІР‚вЂќ | Р СњР Вµ Р Р†РЎвЂ№Р С—Р С•Р В»Р Р…Р ВµР Р…; Р Р† W-3010 CA-wait/relaunch Р Р…Р Вµ Р С‘РЎРѓР С—Р С•Р В»РЎРЉР В·Р С•Р Р†Р В°Р В»РЎРѓРЎРЏ. |
| W-MSP | 1.3.35 РІвЂ вЂ™ MSP РІвЂ вЂ™ full 1.3.36; ProductVersion/ProductCode/РЎРѓР В»РЎС“Р В¶Р В±Р В°/Р Т‘Р В°Р Р…Р Р…РЎвЂ№Р Вµ | **BLOCKED** | [verify-seq23-full.txt](evidence/integration-round2/baseline/verify-seq23-full.txt) (РЎвЂљР С•Р В»РЎРЉР С”Р С• metadata) | Runtime-РЎвЂ Р ВµР С—Р С•РЎвЂЎР С”Р В° Р Р…Р Вµ Р В·Р В°Р С—РЎС“РЎРѓР С”Р В°Р В»Р В°РЎРѓРЎРЉ; MSP/base РЎвЂ¦Р ВµРЎв‚¬Р С‘ Р В·Р В°РЎвЂћР С‘Р С”РЎРѓР С‘РЎР‚Р С•Р Р†Р В°Р Р…РЎвЂ№. `WIX1099`/Р Р…Р ВµРЎС“Р Т‘Р В°Р В»РЎРЏР ВµР СР С•РЎРѓРЎвЂљРЎРЉ Р Р…Р Вµ Р С—РЎР‚Р С•Р Р†Р ВµРЎР‚РЎРЏР В»Р С‘РЎРѓРЎРЉ, Р С—Р С•РЎРЊРЎвЂљР С•Р СРЎС“ Р Р…Р Вµ Р В·Р В°РЎРЏР Р†Р В»Р ВµР Р…РЎвЂ№. |
| A-FINAL | Р В¤Р С‘Р Р…Р В°Р В»РЎРЉР Р…РЎвЂ№Р в„– APK `d5d3РІР‚В¦` РЎвЂЎР ВµРЎР‚Р ВµР В· Р Р†РЎРѓРЎвЂљРЎР‚Р С•Р ВµР Р…Р Р…РЎвЂ№Р в„– updater, permission/cancel/retry/success/data | **BLOCKED** | [android-final-result.txt](evidence/integration-round2/android-final-result.txt), [android-final-playprotect.log](evidence/integration-round2/android-final-playprotect.log), [android-final-update.xml](evidence/integration-round2/android-final-update.xml), [android-final-v26-main.xml](evidence/integration-round2/android-final-v26-main.xml) | Р РЋР С‘РЎРѓРЎвЂљР ВµР СР Р…РЎвЂ№Р в„– Р Т‘Р С‘Р В°Р В»Р С•Р С– Р С•Р В±Р Р…Р С•Р Р†Р В»Р ВµР Р…Р С‘РЎРЏ Р С—Р С•РЎРЏР Р†Р С‘Р В»РЎРѓРЎРЏ, Р Р…Р С• Play Protect/VerifyApps Р Р†Р ВµРЎР‚Р Р…РЎС“Р В» **REJECT**: `INSTALL_FAILED_VERIFICATION_FAILURE`. Р Р€РЎРѓРЎвЂљР В°Р Р…Р С•Р Р†Р С”Р В° Р Р…Р Вµ Р Р†РЎвЂ№Р С—Р С•Р В»Р Р…Р ВµР Р…Р В°, Р С•РЎРѓРЎвЂљР В°Р В»Р В°РЎРѓРЎРЉ Р Р†Р ВµРЎР‚РЎРѓР С‘РЎРЏ 25/1.3.19-qa. |
| A-OLD | A1/A2 Р Р…Р В° РЎРѓРЎвЂљР В°РЎР‚Р С•Р С APK (v25РІвЂ вЂ™v26) | **reference only** | [result.txt](evidence/android-packageinstaller/result.txt), [cancel-result.txt](evidence/android-packageinstaller/cancel-result.txt) | Р ВРЎРѓРЎвЂљР С•РЎР‚Р С‘РЎвЂЎР ВµРЎРѓР С”Р С‘Р в„– Р С—РЎР‚Р С•Р С–Р С•Р Р… Stage 1 Р Р…Р В° РЎРѓРЎвЂљР В°РЎР‚Р С•Р С Р В°РЎР‚РЎвЂљР ВµРЎвЂћР В°Р С”РЎвЂљР Вµ `6EECРІР‚В¦`; Р С” РЎвЂћР С‘Р Р…Р В°Р В»РЎРЉР Р…Р С•Р СРЎС“ APK Р Р…Р Вµ Р С•РЎвЂљР Р…Р С•РЎРѓР С‘РЎвЂљРЎРѓРЎРЏ Р С‘ Р Р† Р В·Р В°РЎвЂЎРЎвЂРЎвЂљ round2 Р Р…Р Вµ Р С‘Р Т‘РЎвЂРЎвЂљ. |
| M-SEQ23 | Р СџР С•Р Т‘Р С—Р С‘РЎРѓРЎРЉ/sequence/Р В°РЎР‚РЎвЂљР ВµРЎвЂћР В°Р С”РЎвЂљРЎвЂ№ РЎвЂћР С‘Р Р…Р В°Р В»РЎРЉР Р…Р С•Р С–Р С• manifest | **PASS** | [verify-seq23-full.txt](evidence/integration-round2/baseline/verify-seq23-full.txt) | `OK` Р Т‘Р В»РЎРЏ windows/msi, windows/msp, android/apk; sequence 23, key `miga-upd-2026a`. |
| ENV | VM/AVD Р Т‘Р С•РЎРѓРЎвЂљРЎС“Р С—Р Р…РЎвЂ№ | **PASS** | [baseline/environment.txt](evidence/integration-round2/baseline/environment.txt) | VM available (Р С—Р С•РЎРѓР В»Р Вµ Р С—РЎР‚Р С•Р С–Р С•Р Р…Р С•Р Р† poweroff), snapshot `S0-1.3.35-installed`; AVD `MigaStage0Updater`, emulator-5554, API 34. |

## 3. Windows `3010` РІР‚вЂќ Р Т‘Р ВµРЎвЂљР В°Р В»Р С‘ PASS

- Р вЂР В°Р В·Р В°: 1.3.35, ProductCode `{CCED2678-4A6D-4987-A335-55DE9C6FF523}`, `MigaClient` Running, `WinDivert` Running.
- Р Р€РЎРѓРЎвЂљР В°Р Р…Р С•Р Р†Р С”Р В°: `msiexec /i "C:\Users\pultqa\AppData\Local\Temp\MigaRound2\win-final-3010-01\MIGA-1.3.36-x64.msi" /qn /norestart /l*v "...\msi.log"`.
- `msiexec` exit **3010**; MSI log `MainEngineThread is returning 3010`, `Installation success or error status: 0`, `Restart required` РІР‚вЂќ РЎРѓР С. [msi.log](evidence/integration-round2/runs/win-final-3010-01/windows/upgrade3010/msi.log). Р вЂќР В»Р С‘РЎвЂљР ВµР В»РЎРЉР Р…Р С•РЎРѓРЎвЂљРЎРЉ 70 s.
- Р СџР С•РЎРѓР В»Р Вµ РЎС“РЎРѓРЎвЂљР В°Р Р…Р С•Р Р†Р С”Р С‘: ARP `1.3.36`, ProductCode `{9EEC1A5F-20A8-4140-B814-1D0349D15C69}`; app `8009ec09b776РІР‚В¦`, service `eaf520cda5abРІР‚В¦`, driver `8da08533РІР‚В¦`, config `51963602РІР‚В¦` (РЎвЂ¦Р ВµРЎв‚¬ config Р Р…Р Вµ Р С‘Р В·Р СР ВµР Р…Р С‘Р В»РЎРѓРЎРЏ Р С•РЎвЂљР Р…Р С•РЎРѓР С‘РЎвЂљР ВµР В»РЎРЉР Р…Р С• before).
- `MigaClient` Running, `WinDivert` Running.
- Р СџР ВµРЎР‚Р ВµР В·Р В°Р С–РЎР‚РЎС“Р В·Р С”Р В° VM Р Р†РЎвЂ№Р С—Р С•Р В»Р Р…Р ВµР Р…Р В°; Р С—Р С•РЎРѓР В»Р Вµ reboot Р С—Р С•Р Р†РЎвЂљР С•РЎР‚Р Р…Р С•: ARP 1.3.36, app/service hashes РЎвЂљР Вµ Р В¶Р Вµ, `MigaClient` Running. Р СџР ВµРЎР‚Р Р†Р С‘РЎвЂЎР Р…РЎвЂ№Р в„– Р Р†РЎвЂ№Р Р†Р С•Р Т‘: [postreboot-manual.txt](evidence/integration-round2/runs/win-final-3010-01/windows/upgrade3010/postreboot-manual.txt), РЎРЊР С”РЎР‚Р В°Р Р…: [postreboot-screen.png](evidence/integration-round2/runs/win-final-3010-01/windows/upgrade3010/postreboot-screen.png).
- **Provenance note:** `expected.json` РЎРЊРЎвЂљР С•Р С–Р С• Р С—РЎР‚Р С•Р С–Р С•Р Р…Р В° Р В±РЎвЂ№Р В» РЎРѓР С”Р С•Р С—Р С‘РЎР‚Р С•Р Р†Р В°Р Р… Р Т‘Р С• Р С•Р В±Р Р…Р С•Р Р†Р В»Р ВµР Р…Р С‘РЎРЏ manifest Р Т‘Р С• seq23 Р С‘ РЎРѓР С•Р Т‘Р ВµРЎР‚Р В¶Р С‘РЎвЂљ РЎРѓРЎвЂљР В°РЎР‚РЎвЂ№Р Вµ `D4626FE2/2E6E3B14` + sequence 21. Р В¤Р В°Р С”РЎвЂљР С‘РЎвЂЎР ВµРЎРѓР С”Р С‘Р Вµ РЎвЂ¦Р ВµРЎв‚¬Р С‘ Р С—Р С•РЎРѓР В»Р Вµ РЎС“РЎРѓРЎвЂљР В°Р Р…Р С•Р Р†Р С”Р С‘ РІР‚вЂќ `8009EC09/EAF520CD`, РЎвЂЎРЎвЂљР С• РЎРѓР С•Р Р†Р С—Р В°Р Т‘Р В°Р ВµРЎвЂљ РЎРѓ seq23. Р СџРЎР‚Р С•Р Р†Р ВµРЎР‚Р С”Р В° seq23 Р Р†РЎвЂ№Р С—Р С•Р В»Р Р…Р ВµР Р…Р В° Р С•РЎвЂљР Т‘Р ВµР В»РЎРЉР Р…Р С• ([verify-seq23-full.txt](evidence/integration-round2/baseline/verify-seq23-full.txt)); Р Т‘Р В»РЎРЏ 3010-Р С—Р С•Р Р†Р ВµР Т‘Р ВµР Р…Р С‘РЎРЏ Р С‘РЎРѓР С—Р С•Р В»РЎРЉР В·Р С•Р Р†Р В°Р Р… РЎвЂљР С•РЎвЂЎР Р…РЎвЂ№Р в„– MSI `DD988РІР‚В¦`, Р Т‘Р В»РЎРЏ РЎвЂ¦Р ВµРЎв‚¬Р ВµР в„– РІР‚вЂќ seq23. Р В­РЎвЂљР С• РЎР‚Р В°РЎРѓРЎвЂ¦Р С•Р В¶Р Т‘Р ВµР Р…Р С‘Р Вµ Р В·Р В°РЎвЂћР С‘Р С”РЎРѓР С‘РЎР‚Р С•Р Р†Р В°Р Р…Р С•, Р В° Р Р…Р Вµ РЎРѓР С”РЎР‚РЎвЂ№РЎвЂљР С•.

## 4. Windows cancel РІР‚вЂќ Р С—Р С•РЎвЂЎР ВµР СРЎС“ BLOCKED

Р вЂ”Р В°Р С—РЎС“РЎРѓР С”: `win-final-cancel-03`, MSI `DD988РІР‚В¦`, Р В±Р В°Р В·Р В° 1.3.35, `msiexec /i ... /qb /norestart /l*v`.
- `result.json`: `exit_code=null`, `duration_seconds=306`, `ui.buttons` Р С—РЎС“РЎРѓРЎвЂљ, `clicked=null`.
- Р СњР В°Р в„–Р Т‘Р ВµР Р… top-level window `M.I.G.A.` Р С‘ РЎРѓР Р…РЎРЏРЎвЂљ РЎРЊР С”РЎР‚Р В°Р Р… [cancel-before.png](evidence/integration-round2/runs/win-final-cancel-03/windows/cancel1602/screens/cancel-before.png): Р’В«Windows InstallerР’В», Р’В«Р ВР Т‘РЎвЂРЎвЂљ Р С—Р С•Р Т‘Р С–Р С•РЎвЂљР С•Р Р†Р С”Р В° Р С” РЎС“РЎРѓРЎвЂљР В°Р Р…Р С•Р Р†Р С”Р ВµРІР‚В¦Р’В», Р С”Р Р…Р С•Р С—Р С”Р В° Р’В«Р С›РЎвЂљР СР ВµР Р…Р В°Р’В».
- UIAutomation Р Р…Р Вµ Р С•РЎвЂљР Т‘Р В°Р В» Р С”Р Р…Р С•Р С—Р С”РЎС“, Р С”Р В»Р С‘Р С” Р Р…Р Вµ Р Р†РЎвЂ№Р С—Р С•Р В»Р Р…Р ВµР Р…; `1602` Р Р…Р Вµ Р С—Р С•Р В»РЎС“РЎвЂЎР ВµР Р…. MSI log Р С•Р В±РЎР‚РЎвЂ№Р Р†Р В°Р ВµРЎвЂљРЎРѓРЎРЏ Р Р…Р В° `RESTART MANAGER: Detected that the service MigaClient will be stopped...`.
- Р СџР С•РЎРѓР В»Р Вµ Р С•Р В¶Р С‘Р Т‘Р В°Р Р…Р С‘РЎРЏ: ARP/РЎвЂћР В°Р в„–Р В»РЎвЂ№ 1.3.35 Р В±Р ВµР В· Р С‘Р В·Р СР ВµР Р…Р ВµР Р…Р С‘Р в„–, `MigaClient` Running.
- Р вЂќР С•Р С—Р С•Р В»Р Р…Р С‘РЎвЂљР ВµР В»РЎРЉР Р…РЎвЂ№Р в„– Р С—РЎР‚Р С•Р С–Р С•Р Р… `win-final-cancel-02` Р Т‘Р В°Р В» `MSI UI window not found` ([result.json](evidence/integration-round2/runs/win-final-cancel-02/windows/cancel1602/result.json)); РЎвЂљР В°Р С”Р В¶Р Вµ Р В±Р ВµР В· `1602`.

Р В­РЎвЂљР С• **BLOCKED** Р С—Р С• Р С‘Р Р…РЎРѓРЎвЂљРЎР‚РЎС“Р СР ВµР Р…РЎвЂљРЎС“: Р Р…Р ВµР В»РЎРЉР В·РЎРЏ РЎС“РЎвЂљР Р†Р ВµРЎР‚Р В¶Р Т‘Р В°РЎвЂљРЎРЉ Р Р…Р С‘ PASS, Р Р…Р С‘ FAIL Р С•РЎвЂљР СР ВµР Р…РЎвЂ№. Р вЂќР В»РЎРЏ Р В·Р В°Р Р†Р ВµРЎР‚РЎв‚¬Р ВµР Р…Р С‘РЎРЏ Р Р…РЎС“Р В¶Р ВµР Р… UI-Р С”Р В»Р С‘Р С” Р С—Р С• Р С”Р Р…Р С•Р С—Р С”Р Вµ (SendInput/Enter) Р В»Р С‘Р В±Р С• Stage 0-Р С—Р С•Р Т‘РЎвЂ¦Р С•Р Т‘ РЎРѓ `/qb` + Р Р†Р Р…Р ВµРЎв‚¬Р Р…Р С‘Р С watcher.

## 5. Android final APK РІР‚вЂќ BLOCKED (Play Protect)

- Р В¤Р С‘Р Р…Р В°Р В»РЎРЉР Р…РЎвЂ№Р в„– APK: `d5d3d70dРІР‚В¦`, versionCode 26 / 1.3.20-qa, signer `d35c82d7РІР‚В¦`; baseline 25 `d95a9fdfРІР‚В¦`, versionCode 25.
- Manifest seq23, `miga-update verify` Р Т‘Р В»РЎРЏ android РІР‚вЂќ OK.
- AVD: `MigaStage0Updater`, emulator-5554, API 34, baseline 25 РЎС“РЎРѓРЎвЂљР В°Р Р…Р С•Р Р†Р В»Р ВµР Р…Р В°. Р вЂ™РЎРѓРЎвЂљРЎР‚Р С•Р ВµР Р…Р Р…РЎвЂ№Р в„– updater Р Р†РЎвЂ№Р В±РЎР‚Р В°Р В» local manifest + APK, Р С—Р С•Р С”Р В°Р В·Р В°Р В» Р’В«Р вЂќР С•РЎРѓРЎвЂљРЎС“Р С—Р Р…Р В° Р Р†Р ВµРЎР‚РЎРѓР С‘РЎРЏ 1.3.20-qaР’В» ([android-final-ready.xml](evidence/integration-round2/android-final-ready.xml)), Р В·Р В°РЎвЂљР ВµР С РЎРѓР С‘РЎРѓРЎвЂљР ВµР СР Р…РЎвЂ№Р в„– Р Т‘Р С‘Р В°Р В»Р С•Р С– `Do you want to update this app?` ([android-final-update.xml](evidence/integration-round2/android-final-update.xml)).
- Р Р€РЎРѓРЎвЂљР В°Р Р…Р С•Р Р†Р С”Р В° Р С•РЎвЂљР С”Р В»Р С•Р Р…Р ВµР Р…Р В°: [android-final-result.txt](evidence/integration-round2/android-final-result.txt) РІР‚вЂќ `version=25`, `PackageInstaller: INSTALL_FAILED_VERIFICATION_FAILURE / VerifyApps REJECT`.
- Р вЂ™ [android-final-playprotect.log](evidence/integration-round2/android-final-playprotect.log): `VerifyApps: Returning package verification result id=5, result=REJECT`; `PackageInstallerSession: Marking session ... as failed: INSTALL_FAILED_VERIFICATION_FAILURE`.
- UI Р С—Р С•РЎРѓР В»Р Вµ Р С•РЎвЂљР С”Р В°Р В·Р В°: [android-final-v26-main.xml](evidence/integration-round2/android-final-v26-main.xml) РІР‚вЂќ Р Р†РЎРѓРЎвЂ Р ВµРЎвЂ°РЎвЂ Р’В«Р вЂ™Р ВµРЎР‚РЎРѓР С‘РЎРЏ 1.3.19-qaР’В», РЎРѓР С•Р С•Р В±РЎвЂ°Р ВµР Р…Р С‘Р Вµ Р’В«Р Р€РЎРѓРЎвЂљР В°Р Р…Р С•Р Р†Р С”Р В° Р С•РЎвЂљР СР ВµР Р…Р ВµР Р…Р В°. MIGA РЎР‚Р В°Р В±Р С•РЎвЂљР В°Р ВµРЎвЂљ Р Р† Р С—РЎР‚Р ВµР В¶Р Р…Р ВµР в„– Р Р†Р ВµРЎР‚РЎРѓР С‘Р С‘Р’В».
- Р ВРЎвЂљР С•Р С–: **BLOCKED** Р Р…Р В° РЎС“РЎР‚Р С•Р Р†Р Р…Р Вµ Play Protect/VerifyApps. Permission/cancel/retry/success/data/VPN Р Р…Р В° РЎвЂћР С‘Р Р…Р В°Р В»РЎРЉР Р…Р С•Р С APK Р Р…Р Вµ Р Р†РЎвЂ№Р С—Р С•Р В»Р Р…Р ВµР Р…РЎвЂ№ Р С‘ Р Р…Р Вµ Р В·Р В°РЎРЏР Р†Р В»Р ВµР Р…РЎвЂ№.

## 6. MSP РІР‚вЂќ metadata OK, runtime BLOCKED

- MSP `F5E5B113РІР‚В¦`, base 1.3.35 `90646EE7РІР‚В¦`; `miga-update verify` Р Р†РЎвЂ№Р В±РЎР‚Р В°Р В» `windows/msp` Р С‘ Р Р†Р ВµРЎР‚Р Р…РЎС“Р В» `OK` ([verify-seq23-full.txt](evidence/integration-round2/baseline/verify-seq23-full.txt)).
- Runtime-РЎвЂ Р ВµР С—Р С•РЎвЂЎР С”Р В° Р’В«1.3.35 РІвЂ вЂ™ MSP РІвЂ вЂ™ full 1.3.36Р’В» Р Р…Р Вµ Р В·Р В°Р С—РЎС“РЎРѓР С”Р В°Р В»Р В°РЎРѓРЎРЉ Р Т‘Р С• Р С•РЎРѓРЎвЂљР В°Р Р…Р С•Р Р†Р С”Р С‘ Р С—РЎР‚Р С‘РЎвЂР СР С”Р С‘. Р СњР ВµРЎвЂљ Р В»Р С•Р С–Р С•Р Р† `msiexec`, ProductVersion/ProductCode Р С—Р С•РЎРѓР В»Р Вµ MSP, РЎРѓР С•РЎРѓРЎвЂљР С•РЎРЏР Р…Р С‘РЎРЏ РЎРѓР В»РЎС“Р В¶Р В±РЎвЂ№/Р Т‘Р В°Р Р…Р Р…РЎвЂ№РЎвЂ¦. Р СџР С•РЎРЊРЎвЂљР С•Р СРЎС“ **BLOCKED**, Р Р…Р Вµ PASS.
- `WIX1099`/Р Р…Р ВµРЎС“Р Т‘Р В°Р В»РЎРЏР ВµР СР С•РЎРѓРЎвЂљРЎРЉ MSP Р Р…Р Вµ Р С—РЎР‚Р С•Р Р†Р ВµРЎР‚РЎРЏР В»Р С‘РЎРѓРЎРЉ Р С‘ Р Р…Р Вµ Р В·Р В°РЎРЏР Р†Р В»Р ВµР Р…РЎвЂ№.

## 7. Р В§РЎвЂљР С• Р С•РЎРѓРЎвЂљР В°Р В»Р С•РЎРѓРЎРЉ Р Т‘Р В»РЎРЏ Р С—Р С•Р В»Р Р…Р С•Р С–Р С• verdict

1. Windows: cancel `1602` + retry same manifest; 1618; forced `1603`/rollback + service recovery; session/relaunch (C-11РІР‚В¦C-18).
2. Windows MSP runtime-РЎвЂ Р ВµР С—Р С•РЎвЂЎР С”Р В° РЎРѓ РЎвЂљР С•РЎвЂЎР Р…РЎвЂ№Р С MSP `F5E5РІР‚В¦` Р С‘ Р В±Р В°Р В·Р С•Р в„– `90646EРІР‚В¦`; Р В·Р В°РЎвЂћР С‘Р С”РЎРѓР С‘РЎР‚Р С•Р Р†Р В°РЎвЂљРЎРЉ `WIX1099`, Р ВµРЎРѓР В»Р С‘ Р Р†Р С•Р В·Р Р…Р С‘Р С”Р Р…Р ВµРЎвЂљ.
3. Android: РЎРѓР Р…РЎРЏРЎвЂљРЎРЉ Play Protect-Р В±Р В»Р С•Р С”Р С‘РЎР‚Р С•Р Р†Р С”РЎС“ (Р С‘Р В»Р С‘ РЎР‚Р ВµРЎв‚¬Р ВµР Р…Р С‘Р Вµ Р В·Р В°Р С”Р В°Р В·РЎвЂЎР С‘Р С”Р В°) Р С‘ Р С—Р С•Р Р†РЎвЂљР С•РЎР‚Р С‘РЎвЂљРЎРЉ A1/A2 Р Р…Р В° `d5d3РІР‚В¦`: permission UI, cancel, retry Р С—Р С•РЎРѓР В»Р Вµ restart, success, data, VPN; Р Т‘Р С• РЎРЊРЎвЂљР С•Р С–Р С• РІР‚вЂќ BLOCKED.
4. Android A1/A2 Р Р…Р В° РЎРѓРЎвЂљР В°РЎР‚Р С•Р С APK РІР‚вЂќ РЎвЂљР С•Р В»РЎРЉР С”Р С• Р С‘РЎРѓРЎвЂљР С•РЎР‚Р С‘РЎвЂЎР ВµРЎРѓР С”Р В°РЎРЏ РЎРѓР С—РЎР‚Р В°Р Р†Р С”Р В°, Р Р…Р Вµ РЎвЂћР С‘Р Р…Р В°Р В»РЎРЉР Р…Р В°РЎРЏ Р С—РЎР‚Р С‘РЎвЂР СР С”Р В°.

## 8. Evidence index

Р С™Р С•РЎР‚Р ВµР Р…РЎРЉ: `pult-artifacts/update-implementation/evidence/integration-round2/`

- `baseline/final-packages.sha256` РІР‚вЂќ SHA-256 MSI/MSP/APK/baseline/manifest.
- `baseline/verify-seq23-full.txt` РІР‚вЂќ `miga-update verify` (msi/msp/apk) + manifest SHA.
- `baseline/environment.txt`, `baseline/git.txt` РІР‚вЂќ VM/AVD Р С‘ commit.
- `runs/win-final-3010-01/windows/upgrade3010/` РІР‚вЂќ result.json, msi.log, screenshots, postreboot.
- `runs/win-final-cancel-02/РІР‚В¦`, `runs/win-final-cancel-03/РІР‚В¦` РІР‚вЂќ cancel attempts, result.json, msi.log, screenshots.
- `android-final-ready.xml`, `android-final-update.xml`, `android-final-v26-main.xml` РІР‚вЂќ UI XML.
- `android-final-playprotect.log`, `android-final-result.txt` РІР‚вЂќ Play Protect reject.
- `harness/windows/`, `harness/android/`, `harness/common/` РІР‚вЂќ Р Р†Р С•РЎРѓР С—РЎР‚Р С•Р С‘Р В·Р Р†Р С•Р Т‘Р С‘Р СРЎвЂ№Р Вµ harness-РЎРѓР С”РЎР‚Р С‘Р С—РЎвЂљРЎвЂ№.

## 9. Р С™Р С•Р СР В°Р Р…Р Т‘РЎвЂ№ (РЎРѓР С•Р С”РЎР‚Р В°РЎвЂ°РЎвЂР Р…Р Р…Р С•)

```powershell
# Р ТђР ВµРЎв‚¬Р С‘
Get-FileHash release-1336\MIGA-1.3.36-x64.msi -Algorithm SHA256
Get-FileHash release-1336\MIGA-1.3.36-x64.msp -Algorithm SHA256
Get-FileHash final-android\MIGA-1.3.20-qa.apk -Algorithm SHA256

# Р СџРЎР‚Р С•Р Р†Р ВµРЎР‚Р С”Р В° manifest
miga-update verify --manifest final-site\update\manifest.json `
  --keyring Build\stage1-codex-review\pinned-public-keyring.json `
  --context <context-windows-1.3.34 | context-windows-1.3.35 | context-android> `
  --now <UTC> --allowed-host localhost --artifact <file>

# Windows 3010 (Р Р† VM, elevated interactive)
msiexec /i "C:\Users\pultqa\AppData\Local\Temp\MigaRound2\win-final-3010-01\MIGA-1.3.36-x64.msi" `
  /qn /norestart /l*v "C:\...\upgrade3010\msi.log"
```

Р С›Р С–РЎР‚Р В°Р Р…Р С‘РЎвЂЎР ВµР Р…Р С‘РЎРЏ: РЎР‚Р ВµР В·РЎС“Р В»РЎРЉРЎвЂљР В°РЎвЂљРЎвЂ№ РЎРѓР Р…РЎРЏРЎвЂљРЎвЂ№ Р Р…Р В° Р С•Р Т‘Р Р…Р С•РЎР‚Р В°Р В·Р С•Р Р†Р С•Р в„– VM/AVD; Р С—РЎР‚Р С•Р Т‘РЎС“Р С”РЎвЂљРЎвЂ№ Р Р…Р Вµ Р С—РЎС“Р В±Р В»Р С‘Р С”Р С•Р Р†Р В°Р В»Р С‘РЎРѓРЎРЉ, master/РЎРѓР В°Р в„–РЎвЂљ/VPS/РЎвЂљР ВµР В»Р ВµРЎвЂћР С•Р Р… Р Р…Р Вµ Р В·Р В°РЎвЂљРЎР‚Р В°Р С–Р С‘Р Р†Р В°Р В»Р С‘РЎРѓРЎРЉ.
