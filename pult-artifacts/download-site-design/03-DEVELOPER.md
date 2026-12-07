# 03-DEVELOPER — точки интеграции, общий серверный модуль и влияние на схему

Ветка `update-mechanism-stage1`, база `739f793`; в рабочем дереве есть
незакоммиченные правки updater’а (R1/R2/R3) и чужие изменения — номера строк
могут смещаться. Документ — только предложения; код, сайт, VPS, MSI/APK не
менялись. Пометки: **[П]** — проверено чтением кода; **[?]** — нужно проверить
на стенде/уточнить у Architect A/B или Build engineer.

## 1. Резюме

1. Сейчас **источник обновления нигде не хранится**: Windows берёт
   `DefaultManifestUrl`/env, Android — `BuildConfig.UPDATE_MANIFEST_URL`; у
   пользователя нет ни настройки, ни персистентного источника. **[П]**
2. Оба клиента требуют **абсолютный https-URL** и хост из встроенного
   allowlist; поэтому зеркало на другом хосте (и даже тот же пакет с другого
   origin) не работает без изменения схемы/проверок. **[П]**
3. Минимальный обратносовместимый путь — **v2-манифест с относительными
   путями и тем же origin**, новый endpoint; v1 на официальном пути остаётся
   для старых клиентов. Source descriptor хранится **вне VPN-профиля**.
4. Общий серверный модуль — Python-пакет/CLI `miga-mirror` + операции
   `mirror_*` в существующем admin RPC; Windows Admin публикует через
   SFTP+CLI, Android Admin — через серверный `mirror_sync` (pull URL), без
   нового публичного порта и без остановки VPN. **[П/предложение]**
5. Windows first-run: MSI property → HKLM; Android: кнопка «Источник
   обновлений» после установки + отдельный `.miga-source`.
6. Главные неизвестные: права admin-службы на document root и nginx,
   семантика 404 у клиентов, серверная проверка подписи, лимит загрузки
   Android Admin (16 КиБ). **[?]**

## 2. Что проверено в коде

| Утверждение | Доказательство | Статус |
|---|---|---|
| Windows источник = константа + env | `MIGA Agent/Updater/UpdateOptions.cs:22-27`; `App.xaml.cs:132` (`UpdateOptions.CreateDefault()`) | **[П]** |
| Windows требует absolute https и allowlist | `UpdateVerifier.cs` HEAD `:182,224-230`; `UpdateDownload.cs:50-60,95,160` | **[П]** |
| Android источник = Gradle property | `miga_android/app/build.gradle.kts:17-18,36-38`; `UpdateManifest.kt:277-283` | **[П]** |
| Android URL absolute + allowlist | `UpdateManifest.kt:197-210`; `UpdateNetwork.kt:22-31` | **[П]** |
| `.miga` v1 закрыт, источника нет | `UserPackageCodec.cs:21-35`; `Fields(...)` `:215-222`; `MigaIncomingData.cs:9-22`; Android `UserPackageCodec` — те же поля | **[П]** |
| MSI не имеет свойства источника; есть ассоциация `.miga` | `MigaInstaller.Wix/Package.wxs:33-38,116-119` | **[П]** |
| VPS admin — фиксированный набор операций | `miga_server/admin_rpc.py:60-75`; `admin_host_ops.py:18-28,90-103` | **[П]** |
| Windows Admin умеет SFTP-загрузку | `ISshManager.cs:20-22`; `ManagedServerViewModel.AdminGrant.cs:67-78` | **[П]** |
| Android Admin ограничен RPC 16 КиБ | `AdminClient.kt:115-128`; `admin_https.py` `MAX_HTTP_BODY=24576` | **[П]** |
| Публикатор требует абсолютный `PublicBaseUrl` | `tools/update-publish/publish.ps1:28-29,52-65` | **[П]** |
| Сайт публикуется ad-hoc скриптом | `Build/release-1335/publish-site.ps1:28-32,48,73,101,110`; `verify-site.py:22-24` | **[П]** |
| Nginx не отдаёт Cache-Control для манифеста | проба 2026-12-07: `nginx/1.18.0`, без `Cache-Control` | **[П]** (внешняя проба) |

## 3. Точки интеграции

### 3.1. Windows-клиент

| Файл/функция | Что добавить (предложение) |
|---|---|
| `Updater/UpdateOptions.cs` | чтение persisted source (HKLM/ProgramData) вместо только константы/env; поля `SourceId`, `ManifestUri`, `AllowedHosts`; precedence: persisted → env (только Debug/стенд) → official |
| `Updater/UpdateDownload.cs` `UpdateHttp.Validate` | разрешение относительного artifact URL от origin манифеста; allowlist из source descriptor, а не только константа |
| `Updater/UpdateVerifier.cs` `ValidateArtifactUrl`, `VerifyPolicy` | v2-схема, `source.id`, relative path resolver, state namespace `(source_id, channel)` |
| `Updater/UpdateCoordinator.cs` `CheckAsync` | передавать source в fetcher; 404/410 манифеста → «нет данных/нет обновлений», не ошибка |
| `App.xaml.cs:132` | `UpdateOptions.CreateDefault()` заменить на `UpdateSourceStore.Load()` |
| `MainWindow.xaml:521-522` | карточка «Версия и обновления»: показать источник/канал и кнопку «Настроить источник» |
| `Views/UpdateWindow.xaml.cs:50,141-148,188-215,263-266` | перед check — источник; существующий late pre-close guard сохранить |
| `Services/ClientFileActivation.cs`, `Services/UserPackageCodec.cs` | не трогать `.miga` v1; отдельный импорт `.miga-source` |
| `MigaInstaller.Wix/Package.wxs` + CA | property `MIGA_UPDATE_SOURCE` → HKLM (зона Build engineer; только предложение) |

### 3.2. Android-клиент

| Файл/функция | Что добавить |
|---|---|
| `app/build.gradle.kts:17-18,36-38` | build-time default остаётся official; runtime source — DataStore |
| `update/UpdateManifest.kt:197-210,277-283` | v2 relative URL, `source.id`, allowlist из descriptor |
| `update/UpdateNetwork.kt:22-31` | резолв URL от manifest origin; 404 → no-update |
| `update/UpdateCoordinator.kt:134-170,179-231` | источник в check; state namespace; уже есть `verifyAuthentic→recordRevocation→verifyPolicy` в рабочем дереве |
| `MigaApp.kt:499-514` | кнопка «Источник обновлений» и текущий source id |
| `MainActivity.kt` intent filters | отдельный MIME `application/vnd.miga.update-source` для `.miga-source`, чтобы не смешать с `.miga` |
| `UserPackage.kt`, `MigaIncomingData` | `.miga` v1 не расширять; source — отдельный парсер |

### 3.3. VPS Admin (Windows и Android)

| Место | Предложение |
|---|---|
| `miga_server/admin_rpc.py:60-75` | добавить dispatch `admin_mirror_ops` по аналогии `host_operations` |
| новый `miga_server/admin_mirror_ops.py` | `FIELDS`, фиксированные пути, вызов `/usr/local/lib/miga-mirror` под lock, JSON-ответы |
| `admin_host_ops.py:18-28` | не смешивать с `server_*`; mirror не трогает `miga_server.service` |
| `admin_https.py:130-150` | тот же сервис, новые операции; без нового порта |
| `install-admin.sh:14-16,224-250` | пакет/`SHA256SUMS`/ExecStart; добавить mirror-модуль в versioned package |
| `MIGA Admin/ManagedServerViewModel.*` + `AdminGrantClient.cs:185-189` | карточка «Зеркало обновлений»; `IsOperation` дополнить `mirror_*` |
| `miga_android/.../AdminManagement.kt:573-610`, `AdminClient.kt:115-128` | те же операции; большие файлы не грузить, только `mirror_sync`/`mirror_publish` |

### 3.4. Публикатор/updater

`tools/update-manifest` (v1 envelope/canonical) и `tools/update-publish/publish.ps1`
(`PublicBaseUrl`, absolute URLs) — база для v2; `payload.example.json` —
шаблон. Серверный модуль принимает уже подписанный manifest; приватный ключ
на сервер не попадает. **[П]**

### 3.5. Сайт/nginx

`publish-site.ps1` — ad-hoc: статический список `:48`, root-пароль `:28-32`,
бэкап только `index` `:73,110`, атомарная подмена `:101`, проверка хэшей
`:105,113`. Общий модуль должен заменить эту логику для mirror-каталога, но
не ломать official v1 и `index.html`. **[П/предложение]**

## 4. Общий серверный модуль `miga-mirror`

**Размещение (предложение):** `/usr/local/lib/miga-mirror/` (Python 3, stdlib +
`openssl`), состояние `/var/lib/miga-mirror/state.json`, контент — каталог
nginx (`/var/www/<site>/update/`), конфиг `/etc/miga/mirror.json`. Отдельного
демона и порта нет: CLI вызывается admin-службой (root) под
`/run/miga-mirror.lock`; VPN-служба не затрагивается. **[?]** — нужен
подтверждённый document root и права admin-службы.

**Состояние (JSON, атомарно):**

```json
{"schema":1,"channel":"qa","current":"1.3.36","previous":"1.3.35",
 "disabled":false,"manifest_sha256":"…","sequence":42,"key_id":"miga-upd-2026a",
 "published_at":"…","artifacts":[{"name":"MIGA-…msi","size":81228002,"sha256":"…"}]}
```

**CLI (JSON-вывод, exit code 0/1):**

| Команда | Смысл |
|---|---|
| `status` | состояние, текущий/предыдущий релиз, disabled, свободное место, проверка `SHA256SUMS` |
| `stage --id <release> --dir <path>` | staging уже загруженных файлов; проверка имён/размера/хэша |
| `stage-from-url --id <release> --url <https> --sha256 --size` | pull с allowlisted upstream (для Android Admin) |
| `verify --manifest <file>` | envelope/base64/подпись/схема/sequence/TTL/hashes без публикации |
| `publish --manifest <file>` | атомарная публикация staged release + manifest |
| `rollback --to <release>` | вернуть previous **до** первой публикации; после — только forward-манифест |
| `disable` / `enable` | убрать/вернуть manifest; VPN не трогать |
| `gc --keep N` | удалить старые release, сохраняя previous |

**Admin RPC (те же имена для обеих админок):** `mirror_status`,
`mirror_stage_from_url`, `mirror_publish`, `mirror_rollback`, `mirror_disable`,
`mirror_enable`, `mirror_gc`. Body — `{"actor": grant, ...}`; сервер проверяет
grant и фиксированные пути. Windows Admin может сначала загрузить файлы по
SFTP в `/var/lib/miga-mirror/staging/<id>/`, затем вызвать `mirror_publish`;
Android Admin — только `mirror_sync`/`mirror_stage_from_url` (16 КиБ body).

**Атомарная публикация:** staging на том же filesystem → проверка подписи
(envelope: base64 payload + DER; `openssl pkeyutl -verify` по decoded payload,
без canonicalizer) → `fsync` файлов и каталога → `rename` в
`releases/<release-id>/` (immutable) → `manifest.json.tmp` + `rename` →
запись state. Ошибка на любом шаге — state и текущий manifest не меняются.

**Previous release:** хранить байты предыдущего manifest и release-каталог.
До публикации rollback безопасен; **после** публикации вернуть старый
manifest нельзя — у клиентов уже больший `sequence`, поэтому откат только
новым подписанным manifest с бо́льшим sequence (release-forward). Это надо
явно написать в UI. **[П]** — следует из правила sequence.

**HTTPS/веб-сервер:** модуль не терминирует TLS и не меняет nginx; пишет в
существующий root. Один раз в nginx: `location = /update/qa/manifest.json`
→ `Cache-Control: no-store`; `/update/releases/` → `immutable`. Перезагрузка
nginx на публикацию не нужна. Проверка после публикации — локальный HTTPS
`curl`/`status`.

**Disable без остановки VPN:** `disable` переименовывает manifest в
`disabled/` (или удаляет), state `disabled=true`; `miga_server`/туннель не
затрагиваются. Клиенты должны трактовать 404/410 как «нет данных/нет
обновлений», а не как ошибку сети. **[?]** — сейчас 404 у клиентов идёт в
`UPD_FETCH`; нужно решение Architect A.

## 5. Схема manifest и проверка URL

Сейчас v1: `windows.url`, `android.url`, `msp.url` — абсолютные https;
`ValidateArtifactUrl` требует `UriKind.Absolute`, хост из allowlist
(`UpdateVerifier.cs` HEAD `:224-230`; Android `UpdateManifest.kt:197-210`).
Любой mirror-хост или относительный путь ломает старых клиентов. **[П]**

**Минимальный обратносовместимый вариант (рекомендация):**

1. **v2 только на новом пути** `/update/qa/v2/manifest.json`; v1
   `/update/qa/manifest.json` не меняется и остаётся для старых клиентов.
2. В v2 `schema:2`, `purpose:"miga-update-manifest-v2"`; `windows.url`,
   `android.url`, `msp.url` могут быть **относительными** (`miga-1336/…`).
   Резолв — от каталога manifest URL; обязательны тот же scheme/host/port,
   запрещены `..`, `//`, backslash, userinfo, fragment; query не нужен.
3. Опциональный `source: {"id":"mirror-x","hosts":["mirror.example"]}` в
   payload — **только для cross-origin CDN**; в MVP не нужен, same-origin
   достаточно. `source.id` должен совпадать с локальным descriptor.
4. Allowlist policy: official hosts вшиты; хосты из импортированного source
   descriptor добавляются только явным действием пользователя/админа. Никакой
   автоматической подстановки хоста из манифеста без descriptor.
5. Sequence/state — ключ `(source_id, channel)`; `official` — старый ключ.
   Смена source начинает новую последовательность (предупреждение), иначе
   mirror может «откатить» sequence официального канала.

**Влияние:**

| Изменение | v1-клиенты (старые) | Новые клиенты | Сервер/публикация |
|---|---|---|---|
| relative URL | отклонят (`UPD_URL`/URI) | принимают | v2 endpoint |
| `schema:2`/`purpose` | отклонят (`UPD_SCHEMA`/envelope) | принимают | v2 |
| `source` field | отклонят (закрытая схема) | принимают | v2 |
| allowlist из descriptor | не знают | принимают | source import |
| state `(source,channel)` | — | миграция official | state schema |
| `.miga-source` | не понимают | импорт | отдельный файл |

**Отклонено:** отдельный signed manifest на каждое зеркало (N подписей и
N sequence), правка URL на сервере без переподписи (ломает подпись),
глобальное расширение allowlist (любой хост с валидным TLS).

## 6. Источник отдельно от VPN-профиля

**Windows:** `HKLM\SOFTWARE\MIGA\Client\Update` — `SourceId`, `ManifestUrl`,
`AllowedHosts`; дублирующий `%ProgramData%\MIGA\update-source.json` с ACL
Administrators/SYSTEM и checksum. Не `config.json` рядом со службой
(`ClientConfigService.cs:40-51`): там VPN-профили, приглашения и секреты.
Чтение — новым `UpdateSourceStore` при старте; env `MIGA_UPDATE_*` — только
Debug/стенд. **[П/предложение]**

**Android:** отдельный DataStore `miga_update_source` (не `SettingsRepository`
schema 6), поля `source_id`, `manifest_url`, `hosts`, `imported_at`; без
Keystore (не секрет). DataStore переживает PackageInstaller-обновление, т.к.
данные приложения сохраняются. **[П/предложение]**

**Приглашение не меняет источник:** `MigaIncomingData.Decode` и
`UserPackageCodec` отвечают только за VPN-профили/правила; source-парсер —
отдельный тип и отдельный MIME. `.miga` v1 не расширять (закрытые поля,
старые клиенты упадут). Предлагаемый формат `.miga-source` (JSON, v1):
`{"format":"miga-update-source","version":1,"id":"…","manifest_url":"https://…","hosts":["…"]}`.
Windows — ассоциация/файл-пикер; Android — `ACTION_VIEW` с MIME
`application/vnd.miga.update-source`.

## 7. Windows first-run

Сейчас источник реально задаётся только в `App.xaml.cs:132` через
`UpdateOptions.CreateDefault()` (константа/env); MSI property и registry
отсутствуют. **[П]**

Предложение:
1. MSI property `MIGA_UPDATE_SOURCE` (публичный, не секрет) и
   `MIGA_UPDATE_SOURCE_ID`; CA проверяет https/allowlist и пишет HKLM
   (`SOFTWARE\MIGA\Client\Update`), default — official.
2. Bootstrap: `msiexec /i MIGA.msi /qn MIGA_UPDATE_SOURCE="https://…"`;
   property видна в командной строке — это нормально, источник не секрет.
3. `.miga-source` — опционально после установки (GUI/ассоциация), не
   обязательный bootstrap.
4. GUI «Версия и обновления» показывает source id и позволяет сменить
   (elevated, с подтверждением).
5. Где задаётся «на самом деле» после fix: HKLM/ProgramData, читается
   `UpdateOptions`; MSI только seed. **[?]** — состав CA/registry — зона
   Build engineer, `MigaInstaller.Wix/**` не менять без него.

## 8. Android post-install

- После успешного `PackageInstaller` процесс убит; source должен быть в
  DataStore **до** первого check. При чистой установке source отсутствует →
  official fallback. **[П]**
- Кнопка «Источник обновлений» в ABOUT (`MigaApp.kt:499-514`), файл-пикер
  `.miga-source`; после импорта — проверка URL/allowlist, сохранение, показ
  source id. Это единственная точка настройки в финальном APK.
- Build-time `migaUpdateManifestUrl`/`UPDATE_LOCAL_SOURCE`
  (`build.gradle.kts:17-18,36-38`) — только стенд/enterprise-сборка, не
  публичный APK.
- `MainActivity` уже принимает `content`/`SEND` для `.miga`
  (`AndroidManifest.xml:27-43`); нужен отдельный MIME, иначе source-файл
  попадёт в `UserPackageCodec` и будет отвергнут. **[П]**

## 9. Старые клиенты и official fallback

- Старые Stage 1-клиенты жёстко ходят на official host и не знают source;
  поэтому official v1 manifest по старому пути **не трогать** и не заменять
  на v2. **[П]**
- Клиенты без updater’а (опубликованные 1.3.35/1.3.18 и раньше) обновляются
  только вручную; mirror им недоступен.
- Новый клиент: нет source → official; source настроен, но недоступен/битый →
  ошибка с кнопкой «Проверить официальный», без молчаливого fallback; 404
  official → «обновлений нет/нет данных».
- Официальный канал можно оставить v1 навсегда; v2 — только для source-aware
  клиентов.

## 10. Что проверить до реализации

1. **[?]** Где document root nginx и права admin-службы (`install-admin.sh`
   запускается root; ExecStart без `User=`) — сможет ли модуль писать в
   `/var/www`; кто владеет nginx-конфигом.
2. **[?]** 404/410 манифеста: решение Architect A, чтобы `disable` не
   выглядел ошибкой; сейчас клиенты дают `UPD_FETCH`.
3. **[?]** Серверная проверка подписи: `openssl` на VPS и точный формат
   payload; иначе модуль проверяет только хэши/размер, а подпись — клиент.
4. **[?]** Android Admin не умеет SFTP и body 16 КиБ — подтвердить pull-модель
   `mirror_sync` и allowlist upstream.
5. **[?]** Нужен ли `.miga-source` как файл или достаточно QR/текста; решение
   Designer/Architect B.
6. **[?]** MSI property/CA/registry — состав и имя свойства согласовать с
   Build engineer; `MigaInstaller.Wix/**` не менять без него.
7. **[?]** Нужен ли один модуль на VPN-хосте или отдельный mirror-хост; от
   этого зависит, идёт ли управление через admin RPC или только SSH.
8. **[?]** Кто владеет приватным ключом подписи и как публикуется
   forward-манифест при rollback.

## 11. Integration points — краткий список

**Windows:** `UpdateOptions.cs` (source), `UpdateDownload.cs`
(`UpdateHttp.Validate`), `UpdateVerifier.cs` (`ValidateArtifactUrl`,
`VerifyPolicy`), `UpdateCoordinator.cs` (404/no-update), `App.xaml.cs:132`,
`MainWindow.xaml:521`, `UpdateWindow.xaml.cs`, `ClientFileActivation.cs` /
`UserPackageCodec.cs` (не расширять `.miga`), `Package.wxs` + CA (property),
`MIGA Admin/ManagedServerViewModel*`, `AdminGrantClient.cs:185-189`.

**Android:** `build.gradle.kts:17-18,36-38`, `UpdateManifest.kt:197-210,277-283`,
`UpdateNetwork.kt:22-31`, `UpdateCoordinator.kt`, `MigaApp.kt:499-514`,
`MainActivity`/`AndroidManifest.xml:27-43`, `UserPackage.kt`,
`AdminManagement.kt:573-610`, `AdminClient.kt:115-128`.

**VPS:** `admin_rpc.py`, новый `admin_mirror_ops.py`, `admin_host_ops.py`
(не смешивать), `admin_https.py`, `install-admin.sh`, `install-v2.py`/
`update-v2.py` (не трогать VPN-обновление), nginx site config.

**Updater/publish:** `tools/update-manifest` (v2 schema/verify),
`tools/update-publish/publish.ps1` (relative base URL), v2 payload template,
`tools/update-publish/serve.py` (стенд).

**Site:** `publish-site.ps1` (official v1), `verify-site.py`, nginx headers,
`index.next.html` — только после решения о домене/канале.

## 12. Schema impacts — сводка

| Объект | Сейчас | Предложение | Совместимость |
|---|---|---|---|
| manifest payload | v1, absolute URLs, host allowlist | v2, relative URLs, optional `source`, same-origin | v1 official не меняется; v2 новый путь |
| artifact URL | `https://45.90.16.221/...` | relative `miga-…/file` | старые клиенты v2 не видят |
| allowlist | константа official | official + source descriptor | descriptor только явный импорт |
| sequence state | `channel` | `(source_id, channel)` | official мигрирует как `official` |
| `.miga` | v1 profiles/rules | v1 не менять; `.miga-source` отдельно | старые клиенты не ломаются |
| Windows source | env/const | HKLM/ProgramData + MSI property | старые MSI игнорируют property |
| Android source | BuildConfig | DataStore + About | старый APK без source |
| server publish | ad-hoc publish-site.ps1 | `miga-mirror` CLI/RPC | official publish продолжает работать |
| rollback | index backup | previous release + forward manifest | sequence не откатывается |

**Итог:** для mirror нужен не «ещё один URL в конфиге», а версионный manifest
v2 + отдельный source descriptor + общий серверный модуль; official v1
остаётся нетронутым fallback’ом для старых клиентов.
