# BUILD-ENGINEER ROUND 3 — ROUND 2 РЕЗУЛЬТАТ

Статус: **собрано, на хост не устанавливалось, MSP не пересобирался**.
Финальный freeze: **`3c6efc7`** (`stage1: require recovery host readiness before closing GUI`).
Windows-код: `3c6efc7`. Android-код: `7bc5ea8` (в `3c6efc7`); `git diff 7bc5ea8..3c6efc7 -- miga_android` **пуст**, поэтому APK собран из `7bc5ea8` и соответствует Android-коду freeze. MSI собран из `3c6efc7`.

Сборка — из чистых detached worktree:
- MSI: `D:\miga-dev\Build\build-round3-3c6efc7` (HEAD `3c6efc7`, clean);
- APK: `D:\miga-dev\Build\build-round3-7bc5ea8` (HEAD `7bc5ea8`, clean; line endings native-inputs приведены к LF, чтобы совпасть с `libmiga-v2.sha256`).

## 1. MSI

| Поле | Значение |
|---|---|
| Файл | `pult-artifacts/update-implementation/release-1336-round3-final/MIGA-1.3.36-x64.msi` |
| Размер | **82 432 325** байт |
| SHA-256 | `F5C61F0A3BFC95B88C567FA0D265FAE3AD5B5035D2E9198030D29DC4BD9BA5D4` |
| ProductName | `M.I.G.A.` |
| ProductVersion | **1.3.36** |
| ProductCode | `{AE5D6837-37F6-4205-A753-24F3D547D266}` |
| UpgradeCode | `{2654C1FC-1389-4A26-8E91-7BC1FEF638DC}` |
| ProductLanguage | `1049` |
| MSIRESTARTMANAGERCONTROL | `DisableShutdown` |
| Authenticode | **NotSigned** |
| Состав | 527 File/Component, 21 `ServerAdmin`, Feature `Common`/`Client` |
| Linux ELF | `miga_server` 10 948 096 B, `E426935CFA9BB352BDF65619D9FCE85028956CC144586A40C780F7DAACB99CAF`; `ServerVersion.inc="1.3.0.8"`; корневая и `ServerAdmin`-копии совпадают |
| Runtime | **10.0.13** (`host\fxr`, `Microsoft.NETCore.App`, `Microsoft.WindowsDesktop.App`) |
| `MIGA.exe` | 21 754 140 B, `29726555EE659D417B6261D61C8E84BCFD0BA1B865A58BC3FCBBD8A5A14B75BB`, FileVersion `1.3.5.0`, ProductVersion `1.3.5+3c6efc782a07e81053c756bb7b901799dfb63088` |
| `miga_client.exe` | 1 112 576 B, `5080643BD6A1637E860CD35E426C601566AB05E6914FC49BCFEF065EE0451969` |
| `miga_diagnostics.exe` | 275 552 B, `FBC3525D980D82A86D7FB47326525A1CAC692D4B3CFB608894C10F97DF4E3015` |
| Русские строки | mojibake 0, Cyrillic 129; Feature/LaunchCondition/ProgId/Verb корректны |
| CA | `UpdateSignal` 1397, `UpdateWaitForGui` 1398, `UpdateRelaunch` 6601; `MigaServiceState` 1399; `RemoveExistingProducts` 6501 |

Лог: `pult-artifacts/update-implementation/release-1336-round3-final-build.log`
(exit 0, errors 0, warnings `WIX1152`/`WIX1076`).
Проверка payload: `wix msi decompile -x` в `pult-artifacts/update-implementation/_round3-final-msi-extract` (распаковка, не установка).

## 2. APK

| Поле | Значение |
|---|---|
| Файл | `pult-artifacts/update-implementation/release-android-round3/MIGA-1.3.20-qa.apk` |
| Размер | **19 262 171** байт |
| SHA-256 | `6C1D5381058CC148C376A0F0EEF5B60DD34A5736F0765C8A9F88CE85C4BF9586` |
| Application id | `org.miga.android` |
| versionCode / versionName | **26 / 1.3.20-qa** |
| minSdk / targetSdk / compileSdk | 29 / 37 / 37 |
| Подпись | **v3 only** (`APK Signature Scheme v3`), 1 signer; v1/v2/v4 — false |
| Сертификат | `CN=Android Debug, O=Android, C=US`; SHA-256 `d35c82d75ece6f1e69d035934c5603a18d8a78a4a01ef69968005f34aeea1e04`; SHA-1 `962e4d46bff08ba618af334e6deb84d41ff55ec8` |
| Permissions | `REQUEST_INSTALL_PACKAGES` присутствует, receiver `org.miga.android.update.UpdateInstallReceiver`; debuggable отсутствует |
| Build config | `UPDATE_LOCAL_SOURCE=true`; URL `https://localhost:18443/update/manifest.json` найден в dex |
| Linux admin assets | `assets/admin-server/server-bundle.dat` 4 324 645 B, SHA-256 `B2A4C1CF330A7F51F9C54759FE3DE319D2F98BB6F74B63BB6860DDCF64B5D394` |

Лог: `pult-artifacts/update-implementation/release-android-round3-build.log` (`BUILD SUCCESSFUL in 3m 31s`).
Проверка: `apksigner verify --verbose --print-certs` и `aapt2 dump badging` —
`release-android-round3/verify-apk.txt`.

## 3. Точные команды

### MSI (clean worktree `3c6efc7`)

```powershell
git -C D:\miga-dev worktree add --detach D:\miga-dev\Build\build-round3-3c6efc7 3c6efc782a07e81053c756bb7b901799dfb63088
New-Item -ItemType Directory -Force D:\miga-dev\Build\build-round3-3c6efc7\Build\msi-deps | Out-Null
Copy-Item D:\miga-dev\Build\msi-deps\WinDivert-2.2.2-A.zip `
  D:\miga-dev\Build\build-round3-3c6efc7\Build\msi-deps\ -Force
powershell -NoProfile -ExecutionPolicy Bypass `
  -File D:\miga-dev\Build\build-round3-3c6efc7\MigaInstaller.Wix\build.ps1 `
  -ProductVersion 1.3.36 `
  -ServerBinary D:\miga-dev\Build\release-1335\server-extracted\miga_server `
  -ServerAdminPackage D:\miga-dev\Build\release-1335\server-extracted `
  -ServerAdminManifestSha256 DB5629543A512466AE09916ADFAE3BB988D59517CE407A5FA8C9CC02F9F5172B `
  -DotNetRuntimeVersion 10.0.13 `
  -OutputDirectory D:\miga-dev\pult-artifacts\update-implementation\release-1336-round3-final
```

### APK (clean worktree `7bc5ea8`, Android-код = `3c6efc7`)

```powershell
$assets = 'D:\miga-dev\Build\round3-apk-assets'
python D:\miga-dev\Build\build-round3-7bc5ea8\miga_server\build-admin-bundle.py `
  --server D:\miga-dev\Build\release-1335\server-extracted\miga_server `
  --server-sha256 E426935CFA9BB352BDF65619D9FCE85028956CC144586A40C780F7DAACB99CAF `
  --assets-dir $assets

$env:ANDROID_HOME = "$env:LOCALAPPDATA\Android\Sdk"
$env:MIGA_ANDROID_WORKSPACE = 'D:\miga-dev\Build\round3-android-workspace'
Push-Location D:\miga-dev\Build\build-round3-7bc5ea8\miga_android
.\gradlew.bat --offline --no-daemon `
  --project-cache-dir D:\miga-dev\Build\round3-gradle-cache `
  "-Pkotlin.project.persistent.dir=D:\miga-dev\Build\round3-gradle-cache\kotlin" `
  :app:assembleRelease `
  "-PmigaVersionCode=26" "-PmigaVersionName=1.3.20" `
  "-PmigaQaRelease=true" "-PmigaUpdateLocalSource=true" `
  "-PmigaUpdateManifestUrl=https://localhost:18443/update/manifest.json" `
  "-PmigaAdminAssets=$assets" --console=plain
Pop-Location

$apksigner = "$env:LOCALAPPDATA\Android\Sdk\build-tools\36.0.0\apksigner.bat"
& $apksigner sign `
  --ks "$env:USERPROFILE\.android\debug.keystore" --ks-key-alias androiddebugkey `
  --ks-pass pass:android --key-pass pass:android `
  --out D:\miga-dev\pult-artifacts\update-implementation\release-android-round3\MIGA-1.3.20-qa.apk `
  D:\miga-dev\Build\round3-android-workspace\app\outputs\apk\release\app-release-unsigned.apk
```

## 4. Ограничения и условия

1. **MSP не пересобирался** и в этот цикл не входит; существующий `F5E5B113…` не тронут, full MSI fallback.
2. **APK v3-only**; так же подписан и предыдущий final APK. Для minSdk 29 этого достаточно; v1/v2 не включены.
3. **Release-ключ Android отсутствует** (`%USERPROFILE%\.miga\android-release\release.p12` и `password.dpapi` нет); использован QA debug-сертификат. Для публичного stable нужен release key.
4. **Play Protect** может отклонить установку QA APK на AVD (как в round 2); это runtime-вопрос тестировщиков, не сборки.
5. **Runtime 10.0.13**, не 10.0.14: на build-хосте 10.0.14 нет.
6. **Authenticode MSI** не настроен; MSI NotSigned.
7. **Host install не выполнялся**; MSI/APK только собраны и проверены чтением/распаковкой. Runtime — VM/AVD тестировщиков.
8. APK собран из `7bc5ea8`; `git diff 7bc5ea8..3c6efc7 -- miga_android` пуст, Android-код идентичен freeze; MSI — из `3c6efc7`.

## 5. Provenance

- Final freeze: `3c6efc782a07e81053c756bb7b901799dfb63088`.
- Windows/installer build commit: `3c6efc7` (включает `22de2d8` recovery readiness fix).
- Android build commit: `7bc5ea8`; Android diff to freeze empty.
- Installer build plan: `BUILD-ENGINEER-ROUND3.md` (commit `9e6af82`).
