# BUILD-ENGINEER ROUND 3 — ROUND 1: план точной сборки MSI и APK

Статус: **ROUND 1 / PLAN ONLY**. В этом раунде ничего не собиралось и не устанавливалось.
База цикла: **`c5de3fe`** (`stage1: final Codex handoff and clean matrix`).
MSP в этом цикле **не пересобирается и не меняется**; существующий `F5E5B113…` не трогать,
full MSI остаётся путём обновления.
Работа только в `D:\miga-dev`; `master`, сайт, VPS, DNS, сертификаты и физический телефон
не меняются. MSI/APK на хост не устанавливаются — runtime только VM/AVD.

## 1. Что должно быть заморожено

Координатор присылает **freeze SHA**. Сборка начинается только после проверки:

```powershell
git -C D:\miga-dev cat-file -e "$FREEZE_SHA^{commit}"
git -C D:\miga-dev show -s --format='%H %ci %s' $FREEZE_SHA
git -C D:\miga-dev status --short          # в общем дереве могут быть чужие правки — не использовать
```

Clean checkout обязателен: `git worktree add --detach` под `Build\` (gitignored),
никакой сборки из общего рабочего дерева.

Параметры, которые должны быть подтверждены координатором до Round 2:

| Параметр | Значение / решение |
|---|---|
| `FREEZE_SHA` | **ожидается** от координатора |
| `PRODUCT_VERSION` (Windows) | ожидается; в round 2 было `1.3.36` |
| `APK_VERSION_CODE` | ожидается; в round 2 было `26` |
| `APK_VERSION_NAME` | ожидается; в round 2 было `1.3.20` (QA-суффикс `-qa` добавляет Gradle) |
| `MANIFEST_URL` | ожидается: локальный стенд `https://localhost:18443/update/manifest.json` или production URL |
| `APK_QA_RELEASE` | `true` для QA-пакета (как в round 2) |
| подпись APK | QA debug key (доступен) или release key (сейчас **отсутствует**) |

## 2. Входы MSI (проверить до сборки)

| Вход | Путь | Ожидаемый SHA-256 |
|---|---|---|
| Linux ELF `miga_server` 1.3.0.8 | `Build\release-1335\server-extracted\miga_server` | `E426935CFA9BB352BDF65619D9FCE85028956CC144586A40C780F7DAACB99CAF` |
| Linux admin bundle (21 файл) | `Build\release-1335\server-extracted` | `SHA256SUMS` = `DB5629543A512466AE09916ADFAE3BB988D59517CE407A5FA8C9CC02F9F5172B` |
| `ServerVersion.inc` | внутри bundle | содержимое `"1.3.0.8"` |
| WinDivert 2.2.2 | `Build\msi-deps\WinDivert-2.2.2-A.zip` | `63CB41763BB4B20F600B6DE04E991A9C2BE73279E317D4D82F237B150C5F3F15` |
| .NET private runtime | `C:\Program Files\dotnet` (host) | версия **10.0.13**; 10.0.14 на build-хосте нет |

Перед сборкой обязательно:

```powershell
Get-FileHash D:\miga-dev\Build\release-1335\server-extracted\miga_server -Algorithm SHA256
Get-FileHash D:\miga-dev\Build\release-1335\server-extracted\SHA256SUMS -Algorithm SHA256
Get-Content D:\miga-dev\Build\release-1335\server-extracted\ServerVersion.inc
Test-Path 'C:\Program Files\dotnet\host\fxr\10.0.13\hostfxr.dll'
```

Если freeze меняет Linux-комплект, взять согласованный bundle из freeze и зафиксировать
его фактические версию/ELF hash/`SHA256SUMS` вместо значений выше.

## 3. Точные команды MSI

```powershell
$FREEZE_SHA  = '<SHA от координатора>'
$VERSION     = '<PRODUCT_VERSION>'
$worktree    = 'D:\miga-dev\Build\build-round3'
$out         = "D:\miga-dev\pult-artifacts\update-implementation\release-$VERSION"
$server      = 'D:\miga-dev\Build\release-1335\server-extracted\miga_server'
$admin       = 'D:\miga-dev\Build\release-1335\server-extracted'
$adminSha    = 'DB5629543A512466AE09916ADFAE3BB988D59517CE407A5FA8C9CC02F9F5172B'

# путь worktree должен быть новым; при повторной попытке удалить старый:
# git -C D:\miga-dev worktree remove --force $worktree
git -C D:\miga-dev worktree add --detach $worktree $FREEZE_SHA
New-Item -ItemType Directory -Force "$worktree\Build\msi-deps" | Out-Null
Copy-Item D:\miga-dev\Build\msi-deps\WinDivert-2.2.2-A.zip `
  "$worktree\Build\msi-deps\" -Force
New-Item -ItemType Directory -Force $out | Out-Null

powershell -NoProfile -ExecutionPolicy Bypass `
  -File "$worktree\MigaInstaller.Wix\build.ps1" `
  -ProductVersion $VERSION `
  -ServerBinary $server `
  -ServerAdminPackage $admin `
  -ServerAdminManifestSha256 $adminSha `
  -DotNetRuntimeVersion 10.0.13 `
  -OutputDirectory $out
```

Ожидаемо: `Ошибок: 0`, предупреждения `WIX1152` (канонизация `M.I.G.A.`) и, при той же
схеме upgrade, `WIX1076` ICE61. Выход: `$out\MIGA-$VERSION-x64.msi`.

MSP **не запускать**: `MigaInstaller.Wix\patch\*` в этом цикле не менять и не пересобирать.

## 4. Точные команды APK (QA-подпись)

В round 2 финальный APK собирался QA-сборкой и подписывался debug-ключом
(`CN=Android Debug`), потому что release-ключ `%USERPROFILE%\.miga\android-release\release.p12`
на build-хосте отсутствует. Этот путь остаётся доступным; release-подпись — отдельный
блокер (см. §6).

```powershell
$FREEZE_SHA     = '<SHA от координатора>'
$APK_CODE       = '<APK_VERSION_CODE>'
$APK_NAME       = '<APK_VERSION_NAME>'
$MANIFEST_URL   = '<MANIFEST_URL>'
$worktree       = 'D:\miga-dev\Build\build-round3'
$adminAssets    = "$worktree\Build\android-admin-assets"
$gradleCache    = 'D:\miga-dev\Build\round3-gradle-cache'
$apkOut         = 'D:\miga-dev\pult-artifacts\update-implementation\release-android'

# 1. Linux admin assets строго из ELF 1.3.0.8
python "$worktree\miga_server\build-admin-bundle.py" `
  --server D:\miga-dev\Build\release-1335\server-extracted\miga_server `
  --server-sha256 E426935CFA9BB352BDF65619D9FCE85028956CC144586A40C780F7DAACB99CAF `
  --assets-dir $adminAssets

# 2. QA release APK (unsigned; signing — шаг 3)
$env:ANDROID_HOME = "$env:LOCALAPPDATA\Android\Sdk"
$env:MIGA_ANDROID_WORKSPACE = 'D:\miga-dev\Build\round3-android-workspace'
New-Item -ItemType Directory -Force $env:MIGA_ANDROID_WORKSPACE | Out-Null
java -version   # должен быть JDK 17+; $env:JAVA_HOME на build-хосте уже задан
Push-Location "$worktree\miga_android"
.\gradlew.bat --offline --no-daemon `
  --project-cache-dir $gradleCache `
  "-Pkotlin.project.persistent.dir=$gradleCache\kotlin" `
  :app:assembleRelease `
  "-PmigaVersionCode=$APK_CODE" "-PmigaVersionName=$APK_NAME" `
  "-PmigaQaRelease=true" "-PmigaUpdateLocalSource=true" `
  "-PmigaUpdateManifestUrl=$MANIFEST_URL" `
  "-PmigaAdminAssets=$adminAssets" --console=plain
Pop-Location
# build.gradle.kts: layout.buildDirectory = $env:MIGA_ANDROID_WORKSPACE\<module>
$unsigned = "$env:MIGA_ANDROID_WORKSPACE\app\outputs\apk\release\app-release-unsigned.apk"

# 3. QA-подпись (cert как у published 1.3.18-qa)
$apksigner = "$env:LOCALAPPDATA\Android\Sdk\build-tools\36.0.0\apksigner.bat"
New-Item -ItemType Directory -Force $apkOut | Out-Null
& $apksigner sign `
  --ks "$env:USERPROFILE\.android\debug.keystore" --ks-key-alias androiddebugkey `
  --ks-pass pass:android --key-pass pass:android `
  --out "$apkOut\MIGA-$APK_NAME-qa.apk" $unsigned
```

Точный путь `app-release-unsigned.apk` определяется `miga_android/build.gradle.kts`:
`layout.buildDirectory = (MIGA_ANDROID_WORKSPACE ?? Build\.work/android-ide)\<module>`, то есть
при заданном `MIGA_ANDROID_WORKSPACE` — `$env:MIGA_ANDROID_WORKSPACE\app\outputs\apk\release\...`
(так собран round-2 APK в `Build\.work\update-stage1-final26`).

Release-подпись (только если координатор подтвердит наличие ключа):

```powershell
# Требуется %USERPROFILE%\.miga\android-release\release.p12 + password.dpapi.
# Сейчас этих файлов нет; -CreateKey создаёт НОВЫЙ сертификат и не подходит для обновления.
powershell -File "$worktree\miga_android\release.ps1" `
  -ServerBinary D:\miga-dev\Build\release-1335\server-extracted\miga_server `
  -ServerSha256 E426935CFA9BB352BDF65619D9FCE85028956CC144586A40C780F7DAACB99CAF `
  -SkipCoreTests
```

## 5. Проверки Round 2 (обязательные до ответа)

### MSI

```powershell
$msi = "$out\MIGA-$VERSION-x64.msi"
Get-FileHash $msi -Algorithm SHA256
Get-AuthenticodeSignature $msi | Select-Object Status

# identity + Feature/LaunchCondition без установки
$inst = New-Object -ComObject WindowsInstaller.Installer
$db = $inst.OpenDatabase($msi,0)
# ProductName/ProductVersion/ProductCode/UpgradeCode/ProductLanguage/MSIRESTARTMANAGERCONTROL

# payload, ELF, runtime, encoding; -x только распаковка, не установка
& "$env:USERPROFILE\.nuget\packages\wixtoolset.sdk\7.0.0\tools\net472\x64\wix.exe" `
  msi decompile $msi -o "$out\package.wxs" -x "$out\files" -sui
```

Проверить: `ProductVersion=$VERSION`, ProductCode/UpgradeCode, 527 File-строк и 21
`ServerAdmin` (если freeze не менял payload), `miga_server` в корне и `ServerAdmin` =
`E426935C…`, `ServerVersion.inc = "1.3.0.8"`, runtime 10.0.13, mojibake 0,
`MIGA.exe` FileVersion/ProductVersion, CA `UpdateSignal`/`UpdateWaitForGui`/`UpdateRelaunch`.
MSI на хост не устанавливать.

### APK

```powershell
$apk = "$apkOut\MIGA-$APK_NAME-qa.apk"
Get-FileHash $apk -Algorithm SHA256
$apksigner = "$env:LOCALAPPDATA\Android\Sdk\build-tools\36.0.0\apksigner.bat"
& $apksigner verify --verbose --print-certs $apk
$aapt2 = "$env:LOCALAPPDATA\Android\Sdk\build-tools\36.0.0\aapt2.exe"
& $aapt2 dump badging $apk
```

Зафиксировать: applicationId `org.miga.android`, versionCode/versionName, minSdk/targetSdk,
cert SHA-256 (для debug-ключа ожидается
`d35c82d75ece6f1e69d035934c5603a18d8a78a4a01ef69968005f34aeea1e04`), v2/v3 схемы,
`REQUEST_INSTALL_PACKAGES`, отсутствие debuggable. APK на хост не устанавливать;
runtime — AVD/VM (`integration-tester`).

## 6. Блокеры и условия Round 1

1. **Нет freeze SHA** — Round 2 не начинается; координатор должен прислать SHA.
2. **Не подтверждены версии** — Windows `PRODUCT_VERSION`, APK `versionCode`/`versionName`,
   `MANIFEST_URL`; без них нельзя гарантировать identity пакета.
3. **Release-ключ Android отсутствует.** `%USERPROFILE%\.miga\android-release\release.p12`
   и `password.dpapi` не существуют; доступна только QA-подпись debug-ключом
   (`CN=Android Debug`, SHA-256 `d35c82d7…`). Для публичного stable нужен release-ключ;
   `-CreateKey` создаст новый сертификат и сломает путь обновления.
4. **Play Protect.** В round 2 финальный APK `D5D3D70D…` был отклонён Play Protect на AVD
   (`INSTALL_FAILED_VERIFICATION_FAILURE`); сборка/подпись это не исправляет — нужен
   allowlist/политика тестового AVD или release-подпись, проверка — integration-tester.
5. **MSP не входит в цикл.** Не пересобирать, не менять; существующий MSP round 2 —
   runtime FAIL/no-op, full MSI fallback.
6. **Runtime 10.0.13**, не 10.0.14: на build-хосте 10.0.14 нет. Если нужен 10.0.14 —
   отдельно установить toolchain/runtime, это меняет условие сборки.
7. **Authenticode MSI/MSP** не настроен; подпись MSI — отдельное release-условие.
8. **Host install запрещён**; MSI/APK не устанавливаются на build-хост.

## 7. Что будет в ответе Round 2

| Поле | MSI | APK |
|---|---|---|
| commit | `FREEZE_SHA` | `FREEZE_SHA` |
| path | `release-$VERSION\MIGA-$VERSION-x64.msi` | `release-android\MIGA-$APK_NAME-qa.apk` |
| size/SHA-256 | из `Get-FileHash` | из `Get-FileHash` |
| identity | ProductVersion/ProductCode/UpgradeCode/language | applicationId/versionCode/versionName/minSdk |
| подпись | Authenticode status (сейчас NotSigned) | apksigner + cert SHA-256/SHA-1, схемы v2/v3 |
| Linux/runtime | ELF 1.3.0.8 `E426935C…`, runtime 10.0.13 | — |
| evidence | `release-*` log, `wix msi decompile` summary | `apksigner`/`aapt2` output, APK hash |

MSP в ответ не включается: в этом цикле он не пересобирается.
