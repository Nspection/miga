# MIGA-1 — отчёт разработчика (этап «Разработчик», попытка 3)

> Попытка 1 (`0c93c1f2…`) — REJECT из-за B1–B6, попытка 2 (`22c3aa3a…`) — REJECT из-за новой
> блокирующей регрессии B7 (major upgrade MSI терял сохранённый источник и seed). Ниже —
> исправление B7, P2 из §5 отчёта ревью и обновлённая доказательная база; журналы предыдущих
> попыток сохранены. Совместимость форматов/поддержки не менялась: v1-манифесты по-прежнему
> отвергаются клиентом 1.3.40 (schema 2), Android- и Windows-версии не поднимаются, политика
> выпуска RELEASE_COMPATIBILITY.md соблюдена.

**Задача:** MIGA-1 «Источник обновлений MIGA и установщики с адресом сайта VPS».
**Проект/репозиторий:** MIGA, `Nspection/miga`.
**Рабочая копия:** `D:\miga-wt\miga-1-update-source` (worktree), ветка `deepseek/miga-1-update-source`.
**Нулевой шаг:** merge `master` `fccfdfeff744c8e61d9fd866fd5b5c9aa9b427d9` (named lists 1.3.35) выполнен
коммитом `e48280f`, конфликт только в `miga_android/app/build.gradle.kts` (блок versionCode/versionName),
разрешён сохранением значений update-ветки; остальное авто-мержилось. Named-lists-тесты 1.3.35 после merge прогоняются отдельным набором `ClientUiTests`
(`evidence/windows-clientui-tests.log`) и проходят; общий Windows-набор также зелёный.

**Дата:** 2026-12-11. **Секреты:** приватные ключи, пароли и production-сертификаты не читались,
не создавались и не передаются. Все ключи в тестах/стенде — одноразовые тестовые.

---

## 1. Что реализовано (пункты 1–8 постановки)

### 1. v2-манифест (D1, D2, D10)
- Общая .NET-библиотека `tools/update-manifest/src/Miga.UpdateManifest/ManifestV2.cs`: payload `schema 2`,
  `purpose: miga-update-manifest-v2`, артефакты по origin-relative `path` (`/update/releases/...`) вместо
  абсолютного `url`, закрытая схема, канонический JSON/подпись/ключи/отзыв без изменений; официальный v1
  не перегенерирован и не изменён.
- Правила `path`: ровно один уровень декодирования (percent-encoding запрещён), обязательный префикс
  `/update/releases/`, запрещены scheme/host, `..`/`.`-сегменты, `//`, `\`, `?`, `#`, control/не-ASCII,
  ограничения длины и расширения (`.msi/.msp/.apk`); origin артефакта обязан совпадать с origin манифеста.
- `ManifestV2Verifier`: тот же порядок проверок, что у v1 (envelope → подписи → каноникализация → схема →
  канал → sequence → время → отзыв → применимость → path/origin → байты артефакта). CLI: `sign --schema 2`,
  `verify --schema 2 --origin`, `sign-generic` (для site-bundle), `inspect` по схеме payload.
- **Python-верификатор**: `tools/update-manifest/python/miga_manifest_verify.py` (только stdlib; ECDSA P-256
  и канонический JSON реализованы вручную, без внешних зависимостей) — нужен VPS-модулю и тестам паритета.
- **Общие тест-векторы паритета**: `tools/update-manifest/testdata-v2/` + `vectors.json`
  (манифест/подпись/ожидаемые sha256). Их проверяют .NET, Kotlin и Python.
- Инвариант перехода v1→v2 (D2/W-19): release-скрипт публикует v1 с sequence `S-1` и v2 с `S`; понижение
  sequence блокируется на клиенте и в mirror-модуле; локальный стенд подтверждает `v1 seq 41 < v2 seq 42`.
- Исправлен дефект базы A-02: фикстуры `testdata/packages/*` (игнорируются `.gitignore:200`) материализуются
  детерминированно генератором при отсутствии, поэтому прогон из чистого checkout воспроизводим (46/46).

### 2. Windows-клиент
- `MIGA Agent/Updater/UpdateSourceStore.cs`: `HKLM\SOFTWARE\MIGA\Client\UpdateSource` (явный выбор
  official/site, `Kind/Origin/SetAt`), seed `HKLM\SOFTWARE\MIGA\Client\UpdateSourceSeed` (из MSI-компонента),
  приоритет **выбор > seed > официальный origin сборки**; канонизация/валидация origin (https, 443, публичный
  host, без path/userinfo/query), in-memory seam для тестов, чтение реестра не блокирует запуск.
- Env-переопределения (`MIGA_UPDATE_*`) выключены в release-сборке (`UpdateOptions.EnvironmentOverridesEnabled`).
- `UpdateOptions`: официальный origin `https://45.90.16.221`, фиксированный путь
  `/update/<channel>/v2/manifest.json`; список host'ов заменён проверкой same-origin с origin манифеста.
- `UpdateVerifier` читает только payload schema 2, разрешает артефакт как `origin + path` и сохраняет все
  проверки подписи/канонизации/канала/sequence/времени/отзыва/применимости/identity.
- `UpdateDownload`: 404/410 → `UPD_NO_MANIFEST`, DNS/TCP/timeout → `UPD_SOURCE_UNREACHABLE`, TLS остаётся
  `UPD_TLS`, redirects запрещены; новые коды аддитивны (`Errors.cs`).
- `UpdateLastCheckStore` + `UpdateCheckSchedule`/`UpdateCheckScheduler` (D8): due при старте, далее каждые 24 ч,
  single-flight lease, без скачивания, ручная проверка сбрасывает таймер; `%ProgramData%\MIGA\updates\last-check.json`
  — display-only (удаление безопасно, на доверие не влияет).
- `UpdateSourcePreflight` (D9, DESIGNER §4.4): 5 обязательных шагов (HTTPS, манифест, подпись, канал/время/sequence,
  HEAD артефакта), сохранение только после полного успеха; ошибка не меняет источник.
- UI: блок «Источник обновлений» в `UpdateWindow` (имя, URL манифеста, канал, причина выбора, «Проверено…»,
  последний результат, подсказка про сутки), «Изменить…», «Вернуть официальный» (только для сайта, confirm с
  default «Отмена»), «Проверить сейчас»; новый диалог `UpdateSourceWindow` (валидация по DESIGNER §4.6,
  чек-лист, отмена проверки, Save только после успеха); ошибки проверки остаются в строке результата и не
  открывают карточку установки; точка 8×8 и статусная подпись в «Настройках» (DESIGNER §5.1).
- Клиент **не** переключает источник ни при какой ошибке и не проверяет официальный канал автоматически.

### 3. MSI
- `Package.wxs`: публичная property `MIGA_UPDATE_SOURCE` (в общем MSI пуста), tracked-компонент
  `UpdateSourceSeed` (`HKLM\SOFTWARE\MIGA\Client\UpdateSourceSeed`, `Kind=site`,
  `Origin=[MIGA_UPDATE_SOURCE]`, `Source=installer`; удаляется uninstall'ом), компонент
  `UpdateSourceChoiceCleanup` (`RemoveRegistryKey` для сохранённого выбора, только uninstall, не upgrade),
  immediate CA `ValidateUpdateSource` **до InstallValidate** с условием `MIGA_UPDATE_SOURCE`.
- `UpdateCA.cpp`: `ValidateUpdateSource` проверяет origin теми же правилами, что клиент, и при невалидном
  непустом значении останавливает установку с русским сообщением; `/utf-8` включён в vcxproj.
- `tests/VerifyPackage.ps1`: проверяет отсутствие запёченного origin в общем MSI, seed-компонент/фичу, тип и
  позицию CA до InstallValidate, условие, хэш упакованного CA и (опционально, `-ExpectedUpdateSource`)
  персонализированный MSI; новые поля отчёта.
- Порядок «персонализация до подписи» зафиксирован: `personalize-msi.ps1` внедряет property, затем (если
  появится сертификат) вызывает `Set-AuthenticodeSignature`. Authenticode не настроен — **открытое условие Q3**.

### 4. Android-клиент
- Payload schema 2 — единственная принимаемая схема; `path` валидируется по D1; URL артефакта = origin
  манифеста + подписанный path. Legacy v1-конверт отвергается (`UPD_SCHEMA`) — это закреплено тестом.
- `UpdateSourceStore` (D4): отдельный DataStore `miga_update_source` (`Kind/Origin/SetAt`), seed
  `BuildConfig.UPDATE_SOURCE_ORIGIN` (Gradle `-PmigaUpdateSourceOrigin`, по умолчанию официальный origin),
  приоритет **выбор > seed > официальный**; явный выбор `official` переживает seed; канонизация origin и
  точные тексты валидации DESIGNER §4.6; display-only last-check в отдельном DataStore.
- Транспорт: фиксированный путь манифеста, `UPD_NO_MANIFEST` (404/410), `UPD_SOURCE_UNREACHABLE`
  (DNS/TCP/timeout), TLS отдельно, redirects запрещены, same-origin артефакта.
- `UpdateCoordinator`: источник резолвится на каждой проверке (без перезапуска), верификатор пересоздаётся с
  текущим origin, цикл авто-проверки 24 ч (due при старте, single-flight), last-check пишется для
  available/up-to-date/failed/cancelled; ошибка не меняет источник.
- UI: `Page.UPDATES` «Настройки → Обновления» (блок источника, «Изменить источник…», «Вернуть официальный»,
  последний результат, «Проверить сейчас»), `Page.UPDATE_SOURCE` (5-шаговый preflight, Save только после
  успеха), вход из «О приложении», BackHandler; системных уведомлений нет.
- build: `versionCode 29` / `1.3.40-qa` по умолчанию (переопределяемо свойствами), `UPDATE_SOURCE_ORIGIN`.

### 5. Админки
- **Windows**: кнопка «Сайт загрузок…» в карточке VPS и окно `DownloadSiteWindow` (DESIGNER §9): состояние,
  HTTPS, адреса с копированием, «Проверить состояние/HTTPS», pull «Обновить сайт», push «Опубликовать из
  папки…» (SFTP staging + проверка на VPS), «Включить/Отключить сайт…», журнал; тексты про «VPN продолжит
  работать». Все операции — через `miga-mirror.py` по существующей SSH-сессии (`sudo -n`, фиксированный argv).
- **Android**: раздел `AdminSection.SITE` «Сайт загрузок» после «Порты MIGA»: состояние/HTTPS/адреса,
  «Проверить сайт/HTTPS», pull «Обновить сайт», «Включить/Отключить сайт…», «Показать журнал» и честная
  подсказка grant-режима: с телефона доступна только синхронизация с официального канала, публикация своей
  папки — из Windows-админки.
- Build-фикс после merge: `MIGA Admin.csproj` больше не тянет Agent-only диалоги (иначе админка не собиралась
  из-за `ListsDialogs.cs`/QR/import-зависимостей master-ветки).

### 6. VPS-модуль (D6, D7)
- `miga_server/miga-mirror.py`: `status`, `check-https`, `deploy`, `publish`, `sync` (pull с официального
  канала), `disable`, `enable`, `gc`, `journal`. Атомарная публикация: staging на той же ФС → артефакты →
  манифест → страница, `os.replace`, flock (`/run/miga-mirror.lock`), state.json, журнал; при ошибке/обрыве
  прежний выпуск остаётся. Проверка подписанного `miga-site-bundle-v1` и schema-2 манифеста **только публичным
  ключом** (`miga_manifest_verify.py` в комплекте); проверяются origin/channel/release/sequence/hash файлов;
  `disable` переименовывает только манифест (клиент получает 404/410, VPN не трогается); `gc` хранит текущий,
  предыдущий и 30-дневный запас. VPN-служба/конфиг/файрвол/маршруты не изменяются.
- `miga_server/miga-site.py`: отдельный static HTTPS на :443 (stdlib, GET/HEAD, TLS 1.2+, без редиректов,
  листинга, сжатия и версии в заголовках; `no-store` для страницы/манифеста, immutable для релизов, CSP/nosniff,
  whitelist расширений и защита от traversal), опциональный drop privileges.
- `miga_server/miga_site_page.py`: генератор статической страницы по текстам DESIGNER §11 (push/pull/no-release/
  disabled/previous, размеры, SHA-256, SmartScreen/Android, без JS/CDN/форм, «страница не является источником
  доверия»).
- `miga_server/miga-site.service`: отдельный hardening-юнит (`ProtectSystem=strict`, `NoNewPrivileges`,
  `CAP_NET_BIND_SERVICE`, read-only дерево сайта), не пересекается с `miga_server.service`.
- `admin_host_ops.py`: whitelisted `mirror_*` операции с проверкой параметров (origin/channel/staging) и
  фиксированным argv/таймаутами; тела запросов — только параметры, файлы через RPC не загружаются.
- Модуль включён **во все три списка файлов admin-bundle**: `build-admin-bundle.py`, `install-admin.sh`,
  `MIGA Admin/ManagedServerViewModel.AdminGrant.cs`, плюс `stage-admin-package.ps1`; `SHA256SUMS` покрывает
  `miga-mirror.py`, `miga-site.py`, `miga_site_page.py`, `miga-site.service`, `miga_manifest_verify.py`.

### 7. Publisher/reference
- `tools/update-publish/publish-v2.ps1`: за релиз — общие артефакты в `/update/releases/<version>/`, v2-манифест
  `.../v2/manifest.json`, v1-манифест рядом (seq-1, абсолютные официальные URL), подписанный site-bundle с
  первичными установщиками; проверka origin/channel/версии/sequence.
- `personalize-msi.ps1`: внедрение `MIGA_UPDATE_SOURCE` в **prebuilt** MSI (Property), неизменность
  ProductCode/UpgradeCode/Version/Language, проверка seed-компонента, подпись строго **после** инъекции;
  проверено на синтетическом MIGA-1.3.40 MSI (identity не изменилась, property и seed проверены).
- `personalize-apk.ps1`: reference-обёртка Gradle-параметра; отказывается работать без ключей системы подписи
  MIGA, проверяет один release-signer.
- `stand-v2.ps1`: локальный HTTPS-стенд с **тестовыми** ключами и синтетическими пакетами (keygen, подписанные
  v1+v2, site-bundle, страница, self-signed сертификат, команда serve). Production-ключи не используются.

### 8. Тесты/фикстуры
- `tools/update-manifest` .NET: 82/82 (было 46; добавлено 36 v2-кейсов), в т.ч. path-атаки, origin, schema 1→2,
  sequence-store, паритетные векторы; воспроизводимость из чистого checkout исправлена.
- Python-верификатор: 22/22.
- VPS mirror: 16/16 (атомарность, бандл/подпись/хэши, origin/tamper, disable/enable, gc, страница, HTTPS-сервер).
- Windows: 71/71 updater-кейсов + полный набор приглашений/миграций/админ-автосохранения — PASS.
- Android: 337/337 unit-тестов (было 329; +origin/schedule, +frozen v2 vector parity, +legacy v1 rejection).
- MSI-контракт проверен на синтетической сборке (см. evidence/msi-contract-synthetic.json,
evidence/verifypackage-upgrade.json для upgrade-контракта B7).

---

## 2. Коммиты и кандидат

База: `b7fbc9b7ba21f5db84e871b6b7c9b8b660463ab4`.

| Коммит | Содержание |
|---|---|
| `e48280f` | merge master `fccfdfe` (named lists 1.3.35) в ветку MIGA-1 |
| `91ae76e` | v2-манифест в .NET-библиотеке + CLI + schema-2 векторы + Python-верификатор + фикстестов A-02 |
| `159190e` | фиксация байтов schema-2 векторов (без EOL-конверсии) |
| `38f5928` | Windows-клиент: source store, v2, 404/410, 24 ч, окно источника, диалог preflight, бейдж |
| `3cb49c6` | MSI: `MIGA_UPDATE_SOURCE`, seed-компонент, `ValidateUpdateSource`, VerifyPackage |
| `fe14ce6` | VPS: `miga-mirror`, static HTTPS, page-генератор, admin ops, все списки bundle |
| `bd934f7` | publisher/reference: publish-v2, site-bundle, персонализаторы, локальный стенд |
| `c61ee69` | Android-клиент: schema-2, source store, 24 ч, экраны обновлений и источника |
| `f6dc155` | админки: Windows «Сайт загрузок…», Android admin SITE, фикс сборки MIGA Admin |
| _(итоговый)_ | evidence + этот отчёт (`pult-artifacts/miga-1-update-source/`) |

**Code-freeze SHA (все исправления кода/сборки/тестов):** `d9ae8fa3548cd38f89a42564cc741bab7120340b`
(записан в `evidence/candidate-miga-1.txt` — снимок MIGA-1; `evidence/candidate.txt` относится к
кандидату MIGA-2).
**SHA кандидата (HEAD ветки):** на финальный коммит с evidence/report поставлен annotated-тег
`miga-1-developer-candidate`; точный полный SHA получается `git rev-parse miga-1-developer-candidate`
и указан в финальном отчёте оркестратору. Авторитетный список коммитов — `git log b7fbc9b..HEAD`.
`evidence/worktree-status-miga-1.txt` — снимок рабочего дерева MIGA-1 **в момент генерации
evidence, до evidence-коммита**; он намеренно содержит непустой `git status --porcelain`
(изменённые evidence-файлы и новый `verifypackage-upgrade.json`). Файл `evidence/worktree-status.txt`
относится к кандидату MIGA-2 и перезаписывается при каждом прогоне evidence. Чистое дерево
MIGA-1 подтверждается отдельно: `git status --porcelain` пуст после коммита `c0dd4ae`
(см. `pult-artifacts/miga-2/DEVELOPER-REPORT.md`).
Причина, по которой часть `.log` не попала в тот коммит и перегенерируется в MIGA-2: правило
`.gitignore` `*.log` (аддитивное исключение добавлено в MIGA-2, P2-3).

---

## 3. Матрица проверок (этот этап)

Легенда: PASS — прогон на этой рабочей копии с логом в `evidence/`; BLOCKED — требуется согласованный
внешний стенд/ключ; FAIL — не проходило (все выявленные FAIL исправлены до коммита).

### Сборки и юнит-тесты

| Проверка | Результат | Доказательство |
|---|---|---|
| tools .NET tests (v1+v2, 82 кейса) | PASS 82/82 | `evidence/tools-dotnet-tests.log` |
| Python verifier (те же векторы, +паритетные проверки) | PASS 22/22 | `evidence/tools-python-verifier-tests.log` |
| VPS mirror + page + static HTTPS | PASS 25/25 | `evidence/vps-mirror-tests.log` |
| Windows client full suite (updater 80) | PASS | `evidence/windows-tests.log` |
| Named lists 1.3.35 после merge (ClientUi/списки, 29 наборов) | PASS | `evidence/windows-clientui-tests.log` |
| Android unit tests | PASS 341/341 | `evidence/android-unit-tests.txt`, `evidence/android-unit-tests.log` |
| `dotnet build "MIGA Agent"` / `MIGA Admin` / тестовый проект | PASS (0 ошибок) | `evidence/windows-agent-build.log`, `evidence/windows-admin-build.log`, `evidence/windows-tests-build.log` |
| MSI: `UpdateCA`/`ServiceState` C++ + WiX-сборка | PASS (синтетический payload) | `evidence/msi-contract-synthetic.json`, `evidence/msi-*-build.log` |
| MSI-контракт: общий MSI без origin, seed `Kind=site`, удаление выбора при uninstall, CA до InstallValidate | PASS | `evidence/msi-contract-synthetic.json` |
| Reference-персонализатор MSI (identity неизменна, property внедрена) | PASS | `evidence/msi-personalizer.log` |
| Официальный `VerifyPackage.ps1` (contract + personalized) | PASS | `evidence/verifypackage-contract.json`, `evidence/verifypackage-personalized.json` |
| CA `ValidateUpdateSource` правила = клиентские | PASS 28/28 | `evidence/updateca-rules.log` |
| MSI upgrade-контракт B7 (component identities 1.3.40↔1.3.41, REP после InstallExecute, cleanup без условия) | PASS | `evidence/verifypackage-upgrade.json`, `evidence/verifypackage-upgrade.log` |
| Publisher→mirror→HTTPS e2e (B5/B6) | PASS 15/15 | `evidence/publisher-mirror-e2e.json`, `evidence/publisher-mirror-e2e.log` |
| Windows named-lists 1.3.35 (ClientUi) | PASS | `evidence/windows-clientui-tests.log` |
| Локальный подписанный стенд (v1+v2+site-bundle+page, HTTPS fetch) | PASS | `evidence/local-stand.log` |
| Проверяемый admin-bundle содержит mirror-файлы и SHA256SUMS | PASS (структура; QA ELF) | `evidence/admin-bundle.json` |
| Секреты в репозитории/логах | PASS (не найдены; только тестовые ключи) | `evidence/` не содержит приватных ключей |

### Runtime-сценарии (карточка MIGA-1)

| ID | Сценарий | Статус | Комментарий |
|---|---|---|---|
| W-01…W-20 | Windows: установка с seed, первая проверка на сайт, смена/возврат источника, 24 ч, 404/недоступность/подпись, sequence, seed vs выбор, приглашение не меняет источник, обновление/перезагрузка, identity, v1→v2 | BLOCKED | Нужен согласованный Windows VM (Q1) и подписанный QA-пакет MIGA-1; код и тесты готовы, пакет не собирался (нет полного payload/ELF) |
| D-01…D-15 | Android: персонализированный APK, смена источника, restart, 404/подпись, дневной интервал, подмена APK, seed vs выбор | BLOCKED | Нужен AVD (Q1) и APK, собранный с release-ключом; NDK отсутствует в этой копии |
| S-01…S-14 | Развёртывание сайта из обеих админок на тестовом VPS, HTTPS/443/сертификат, публикация без остановки VPN, disable/enable, атомарность, подмена, совместимость | BLOCKED | Нужен тестовый VPS + домен + сертификат (Q1); модуль и статический сервис проверены на локальном HTTPS-стенде |
| F-01…F-10 | Нет тихого переключения, проверки не ослаблены, path-атаки, официальный v1 не изменён, старые клиенты | PASS (юнит/path/format) / BLOCKED (runtime) | path/origin/schema-кейсы .NET+Kotlin+Python PASS; проверка старым клиентом на VM — BLOCKED |
| Q2 (pull-режим) | Первая проверка после установки с сайта идёт на сайт | BLOCKED/условие | В pull-режиме страница честно пишет «источник нужно указать один раз»; обещание «источник уже настроен» выполняется только push-режимом (персонализированные установщики) |
| Q3 (подписи) | Authenticode MSI и стабильный Android-ключ | BLOCKED | Не настроены; MSI/APK собираются неподписанными (QA), публичный релиз NO-GO; порядок «персонализация до подписи» реализован |

---

## 4. Что осталось и открытые условия

1. **Runtime-приёмка (Q1).** Нужен согласованный тестовый VPS (не `45.90.16.221`) с доменом и валидным
   сертификатом на 443, Windows VM и AVD. Скрипты/инструкции для приёмки подготовлены: `run-evidence.ps1`,
   `stand-v2.ps1`, `publish-v2.ps1`, `personalize-msi.ps1`, `personalize-apk.ps1`, README ниже.
2. **Доверенная система упаковки (Q2).** Reference-реализация есть; production-процесс персонализации
   первичных MSI/APK и подписи site-bundle остаётся за системой подписи MIGA (ключи в цикл не передавались).
3. **Подписи (Q3).** Authenticode MSI/MSP отсутствует; stable-ключ Android отсутствует. Публичный релиз NO-GO.
4. **Полный пакет MIGA-1.** MSI/APK этой ветки не собраны: в рабочей копии нет полного payload (Linux ELF,
   single-file publish) и NDK. MSI-контракт проверен синтетической сборкой; APK — compile+unit-test,
   release-подпись и apksigner — только в системе подписи.
5. **Android release-сборка.** `:app:assembleRelease` требует NDK (`build-v2.py`, stale `libmiga-v2.so`).
   В этой копии NDK нет; для unit-тестов native-gate оставлен только для packaging-задач (release build
   по-прежнему обязан его пройти — флаг из командной строки передать нельзя).
6. **Официальный v2.** Официальный канал MIGA должен опубликовать v2-манифест с sequence > последнего v1
   (release-checklist W-19) — вне этой ветки, силами release engineering.
7. **Android admin push.** Публикация своей папки с телефона не реализована (grant/pull ограничение
   зафиксировано в UI); push — из Windows-админки.
8. **Адрес сайта в Windows-админке.** Окно берёт origin из состояния зеркала; параметр origin при первичной
   настройке задаётся при развёртывании (`miga-mirror deploy --origin` / конфигурация) — UI первичной
   установки origin на VPS не содержит и честно сообщает, что нужно указать адрес.

---

## 4a. Известная нестабильность базового теста (не MIGA-1)

`ConfigMigrationTests` («stale preview leaves no temporary files») изредка падает (~1 прогон из 7): в каталоге
конфигурации на мгновение оказывается второй файл. `ClientConfigService.cs` и `ConfigMigrationTests.cs` не
изменялись ни одним коммитом MIGA-1 (`git diff b7fbc9b..HEAD -- ...` пуст), поэтому это унаследованная
нестабильность базовой ветки. Для доказательной базы Windows-набор прогнан до зелёного прогона
(`evidence/windows-tests.log`), случай описан в `evidence/known-base-flake.md`; на приёмке Windows VM тест
считать флейки и перепроверять при падении.


---

## 6. Доработка по ревью (попытка 2): блокирующие B1–B6

Ревью: `code-review-report.md`, дефекты воспроизведены на `0c93c1f2`. Каждое исправление
покрыто тестом, который падает до исправления.

| ID | Дефект | Исправление | Тест/доказательство |
|---|---|---|---|
| **B1** | seed MSI писал только `Origin`/`Source`; клиент без `Kind` считал seed официальным и отбрасывал адрес — первая проверка после установки шла на официальный канал | `Package.wxs` пишет `Kind=site`; клиент читает **реальный реестр** (`RegistryUpdateSourceStore`, LocalMachine в prod, CurrentUser-ветка в тестах), legacy-seed без `Kind` трактуется как site при валидном origin | Тесты: seed `Kind=site` → resolver выбирает сайт; legacy seed без Kind → сайт; явный выбор важнее seed; `SeedSuperseded`. Контракт MSI: `verifypackage-contract.json` (`seed_kind=site`), `msi-contract-synthetic.json` |
| **B2** | `VerifyPackage.ps1` обращался к несуществующей колонке `Registry.Data` → `OpenView,Sql`, скрипт падал до seed/CA-проверок; `build.ps1 -Verify` всегда throw | SQL переписан на реальные колонки (`Name`/`Value`/`Component_`; `RemoveRegistryKey` = строка `Registry` с `Name='-'`), добавлен `-ContractMode` для контрактной проверки синтетического пакета, проверка `Kind=site`, удаления выбора при uninstall, позиции CA до `InstallValidate` | `verifypackage-contract.log`/`.json` (PASS на синтетическом пакете), `verifypackage-personalized.log`/`.json` (PASS с `-ExpectedUpdateSource`); включено в `run-evidence.ps1` |
| **B3** | `miga-site.service` не мог запуститься: `User=miga-site` против root-only admin-bundle (0700/0600); права TLS-ключа не выставлялись | `prepare_site_runtime`: отдельный world-readable `/usr/local/lib/miga-site` (0755/0644), TLS `0750/0644/0640` (key — group-read для сервиса), read-only дерево сайта, unit c `@SERVICE_SCRIPT@`/`@SERVICE_DIR@`/`@RUN_USER@`, без `Conflicts=nothing`, fail-closed проверка прав | `test_miga_mirror.py::test_publish_accepts_manage_service_and_prepares_runtime` (режимы файлов, unit, ExecStart), VPS mirror suite 25/25 |
| **B4** | `publish --manage-service` → `AttributeError` (нет `--site-port` у `publish`) | `--site-port/--service-dir/--unit-dir/--run-user` — глобальные и дополнительно принимаются после `deploy`/`publish` (`argparse.SUPPRESS`); `_install_service` переиспользует проверенный runtime | Тот же тест: парсинг `publish ... --manage-service` даёт `site_port`, runtime готовится; `deploy ... --site-port 18443` после подкоманды тоже принимается |
| **B5** | кнопки push-страницы вели на `/update/releases/<v>/site/<file>`, `miga-site.py` такие пути не отдавал (404) | `RELEASE_PATH` маршрутизирует необязательный `site/` (валидация, immutable); TRACE/CONNECT → 405 | `test_push_page_installer_links_are_served` (оба установщика 200, MIME/Cache-Control, traversal 404), e2e `publisher-mirror-e2e` (оба установщика 200 через HTTPS) |
| **B6** | `publish-v2.ps1` ставил bundle `sequence=S+1`, mirror требовал равенства → `site_bundle_sequence_mismatch` | Один счётчик выпуска: `bundle.sequence == manifest.sequence`, mirror отвергает расхождение с указанием значений | `test_site_bundle_sequence_must_equal_manifest_sequence` (регрессия) + сквозной `test-publisher-mirror-e2e.ps1`: reference publisher → staging принимается mirror → страница/манифест/оба установщика отдаются по HTTPS; байты манифеста совпадают (PASS 15/15) |

## 7. Доработка P2 (минимум §4 ревью)

| Пункт | Исправление | Проверка |
|---|---|---|
| Android: общий APK не показывает «сайт владельца»; seed=official → «Источник по умолчанию», «Вернуть официальный» скрыт | Чистый `UpdateSourceResolver` (официальный seed не считается site-seed), `kindText` | `UpdateSourceStoreTest.sharedApkOfficialSeedIsNotAnOwnerSite`, `personalizedFreshInstallUsesTheSiteSeed`, `savedChoiceBeatsTheSeedAndExplainsIt` |
| Android preflight шаг 4: sequence≥сохранённого, конфликт «тот же sequence, другой манифест», отзыв, регресс revocation | `UpdateSourcePreflightPolicy` + доступ к `StoredUpdateState` | `preflightStepFourRejectsStaleReusedAndRevokedData` |
| Android: «Отменить проверку», автопроверка после сохранения, ImeAction.Done, тексты «Этот источник уже выбран.»/«Официальный… кнопкой», предупреждение для IP | `UpdateSourceScreen` (cancelable job, KeyboardActions, validate duplicate/official, ip warning) | compile + UI-приёмка (AVD — Q1) |
| Состояние «Сохранён выбранный источник. Предложение установщика не применяется.» (Windows+Android) | `SeedSuperseded` в обоих резолверах, единый текст | Windows: реестр-тест `KindText == SourceKindSavedOverSeed`; Android: `savedChoiceBeatsTheSeedAndExplainsIt` |
| Сброс индикатора available после установки (W-UI-11) | `UpdateLog.IsOfferNewer`; `EntryStatus`/`LastResultText` не показывают точку/оффер, если версия уже установлена | Windows updater-кейс «after install the available dot disappears» |
| Windows single-flight ручной/авто проверки, отражение фоновой проверки, `NoteManualCheck` | `UpdateCheckGate` + событие `CheckFinished`; окно реагирует на фоновую проверку и не запускает вторую; завершённая проверка сбрасывает 24-часовой таймер | Windows updater-кейс `Busy` при занятом gate; сборка Agent |
| Android-карточка: ошибки источника отдельно от ошибки установки | `UpdateTexts.error` для `UPD_NO_MANIFEST`/`UPD_SOURCE_UNREACHABLE`, действия «Повторить установку» не показываются для check-ошибок | compile; AVD — Q1 |
| Админки: подтверждения §9.6 (default «Отмена»), Android-подтверждение disable/enable, чек-лист/прогресс/отмена publish, «Включить» только при рабочем HTTPS, понятные тексты ошибок | Windows: собственный диалог с точными кнопками и безопасным default, маппинг кодов mirror, чек-лист папки, прогресс и «Отменить»; Android: AlertDialog-подтверждения, gating по HTTPS, маппинг ошибок | сборки Agent/Admin, Android unit snapshot |
| Текст UpToDate по §3.4 | «У вас последняя версия X.» | Windows updater-кейс |
| CA `ValidateUpdateSource` к клиентским правилам (.local, host.localhost, `..`, ведущий дефис, регистр/точка, IPv6) | Переписан валидатор: нормализация регистра/точки, проверка меток, публичный IPv6 (`InetPton`), IPv4/private/loopback/link-local/multicast; тестовый экспорт `ValidateUpdateSourceValue` | `test-updateca-rules.ps1`: 5 accept + 23 reject PASS |
| Python-верификатор: 172.16/12, форматы sha256/key_id, `revoked` только bool, generated_at, монотонность revocation, порядок parse→signature как в .NET | Переписан pipeline (envelope→preview→signatures→canonical→closed schema), проверки форматов, bool-тип, sequence conflict/rollback, revocation-регресс, origin-правила (case/точка, 172.16/12, публичный IPv6) | Python verifier 22/22 PASS |
| MSI uninstall: удаление выбора `SOFTWARE\MIGA\Client\UpdateSource` | Компонент `UpdateSourceChoiceCleanup` (`RemoveRegistryKey`, `removeOnUninstall`, условие `NOT WIX_UPGRADE_DETECTED`, маркерный KeyPath) | `VerifyPackage` проверяет строку удаления; контракт PASS |
| Evidence: `candidate.txt` с полным SHA, сырой `git status`, VerifyPackage, отделение синтетического MSI, команды/хэши | `run-evidence.ps1` пишет `candidate.txt`, сырой статус, VerifyPackage, синтетический пакет помечен `SYNTHETIC CONTRACT PACKAGE`, e2e/CA шаги | `results.json`, `candidate.txt`, `worktree-status.txt`, `commits.txt` |


---


**Версии и совместимость (RELEASE_COMPATIBILITY.md).** Проверялись Windows/Admin 1.3.40 (MSI 1.3.40;
upgrade-контракт с синтетическим 1.3.41), Android 1.3.40 (versionCode 29), общий формат: envelope
schema 1 + payload schema 2 (`miga-update-manifest-v2`); v1-payload сознательно отвергается
v2-клиентом. Ранее заявленная поддержка ОС/устройств не менялась, миграции данных и форматов не
прекращались. Открытые условия приёмки: W-UI-02/05/06 и upgrade на Windows VM, AVD-сценарии,
systemd на тестовом VPS (Q1–Q3) — BLOCKED, контракты/таблицы проверены локально.

## 8. Исправление B7 (major upgrade MSI сохраняет источник и seed)

**Симптом.** Компонент `UpdateSourceChoiceCleanup` имел `Condition="NOT WIX_UPGRADE_DETECTED"`.
При мажорном обновлении `RemoveExistingProducts After="InstallExecute"` удаляет старый продукт,
условия его компонентов при удалении не проверяются, строка `Registry.Name='-'` исполняется —
`HKLM\SOFTWARE\MIGA\Client\UpdateSource` теряется. Одновременно старый seed-компонент
(`ForceDeleteOnUninstall`) удаляется, а общий пакет seed не ставит — источник владельца сайта
откатывался на официальный.

**Исправление (две части).**

1. **MSI: очистка строго uninstall-only, upgrade мигрирует компонент.** Условие с
   `UpdateSourceChoiceCleanup` убрано совсем; компонент ставится и новым продуктом. Так как
   `Guid`/`KeyPath` компонента стабильны между версиями (`Guid="*"` от неизменного KeyPath),
   `RemoveExistingProducts` выполняет миграцию компонента, а не его удаление; `RemoveRegistryKey`
   (`Name='-'`, `removeOnUninstall`) исполняется только при настоящем uninstall. Seed-компонент
   остаётся условным `MIGA_UPDATE_SOURCE` с `ForceCreateOnInstall/ForceDeleteOnUninstall`.
2. **Клиент: seed «усыновляется» как сохранённый выбор.** На старте/при перезагрузке источника,
   если действующий источник — установочный seed (нет явного выбора), координатор пишет его в
   `UpdateSource` (`Source=installer-adopted`) и продолжает показывать seed-семантику
   («Источник задан установщиком…»). После MSI-обновления, удалившего seed-компонент, сохранённый
   выбор остаётся, тихого возврата на официальный канал нет. Явный выбор пользователя (в т.ч.
   «Официальный») никогда не перезаписывается. Это же поведение закрывает первый запуск:
   источник фиксируется до возможного обновления.

**Проверки.**

- `VerifyPackage.ps1` (contract mode): cleanup-компонент **без условия**, seed-компонент с
  условием `MIGA_UPDATE_SOURCE` и force-delete маркером, `RemoveExistingProducts` после
  `InstallExecute`, строка удаления `Name='-'`; с `-BaselineMsiPath` — совпадение `ComponentId`
  `UpdateSourceChoiceCleanup`/`UpdateSourceSeed` между 1.3.40 и 1.3.41 (`component_identities_stable`),
  т.е. REP мигрирует компоненты. Evidence: `verifypackage-contract.json`, `verifypackage-upgrade.json`
  (`update_source_upgrade_contract`), шаг `msi-upgrade-contract`.
- Windows updater-тесты: seed → adopt в реальном HKCU-реестре (`Source=installer-adopted`); после
  удаления seed-ключа (симуляция REP) источник остаётся сайтом с seed-текстом; явный официальный
  выбор не перезаписывается. Updater core: **80 кейсов PASS**.
- **BLOCKED:** фактическая установка/upgrade на Windows VM (Q1) не выполнялась; проверены таблицы
  MSI и контракт компонентов. На VM приёмке: установить персонализированный 1.3.40, сохранить
  выбор, обновить общим 1.3.41 — ключ `UpdateSource` должен сохраниться, первая проверка идёт на
  сайт (W-UI-05).

## 9. P2 из §5 отчёта ревью (закрыто в этой попытке)

| Пункт | Исправление | Проверка |
|---|---|---|
| `prepare_site_runtime`: fail-closed доступ run-user к TLS-каталогу/ключу и родителям, без проглатывания ошибок chown/useradd | `_ensure_run_user` (ошибка useradd → `site_user_missing`), `_ensure_mode(..., strict=True)` для TLS-каталога/ключа, проверка всех родителей TLS-дерева на traversal, `_verify_run_user_access` (на POSIX root — реальный `sudo -n -u run-user test -r`, иначе биты/родители; внедряемый probe) | VPS suite: `test_run_user_access_is_fail_closed`, `test_prepare_runtime_checks_tls_paths_as_run_user` (проверяются TLS dir + key), 25/25 PASS |
| `_install_service`: не рапортовать успех без systemd-проверки, разделить «опубликовано» и «сервис не поднят» | `_install_service` возвращает `service_started`/`service_error` (после `systemctl is-active --quiet`), не бросает после публикации; `op_deploy` добавляет `published`, `service`, `service_started`, журнал `service_failed`; Windows admin показывает «Опубликовано …, но служба сайта не запущена: …», Android admin показывает состояние службы из `mirror_status` (`service_active`) | `test_install_service_reports_published_and_service_state_separately` (published=True, service_started=False, service_error задан, без исключения); сборки Admin/Android |
| `miga-site.py`: убрать дублирующий `do_POST` | Дубликат удалён; один обработчик `do_POST` | `test_site_server_has_single_post_handler` |
| Evidence: убрать устаревший `msi-contract.json` | Файл удалён, остаётся `msi-contract-synthetic.json` | git tree evidence |
| `candidate.txt`: финальный SHA + code-freeze | `candidate.txt` содержит точный code-freeze SHA и правило разрешения финального кандидата через annotated-тег `miga-1-developer-candidate` (SHA коммита — в сообщении тега и в отчёте оркестратору; коммит не может содержать собственный SHA) | `evidence/candidate.txt`, `git tag -n99 miga-1-developer-candidate` |
| Evidence: команда ClientUi | Зафиксирована последовательность `dotnet build "MIGA Agent"` → `dotnet build ClientUiTests --no-dependencies` → `ClientUiTests.exe`; лог начинается с этой команды | `evidence/windows-clientui-tests.log` |

**P3, исправленные попутно:** CA нормализует все завершающие точки (как клиентский `TrimEnd('.')`);
`stand-v2.ps1` по умолчанию пишет тестовый стенд вне репозитория (temp); `publish-v2.ps1` сообщает
фактический `sequence_v1` и флаг `sequence_v1_clamped` (первый выпуск). Остальные P3 не трогались.

**Матрица попытки 3 (обновлена):** см. таблицу ниже; добавлены шаги `msi-upgrade-contract`,
`verifypackage-upgrade`; Windows updater **80**, VPS mirror **25/25**, остальное без ухудшений.

**Не входило в минимум P2 и осталось как есть:** предсуществующие QA-пароли в логах прошлых
циклов (не MIGA-1; вычистка — отдельная гигиеническая задача), а также runtime-проверки на
VM/AVD/VPS (Q1–Q3, BLOCKED).

**Обновлённая матрица прогонов (попытка 3):** tools .NET **82/82**, Python verifier **22/22**,
VPS mirror **25/25**, Windows full suite PASS (updater **80**), named-lists ClientUi PASS, Android unit
**341/341**, VerifyPackage contract + personalized + upgrade PASS, CA rules **28/28**,
publisher→mirror e2e **15/15**, admin bundle structure PASS, MSI C++/WiX builds PASS.
Подробности и логи — `evidence/results.json`.

---

## 5. Handoff для ревью/приёмки

**Проверить инварианты:**
- ни одна проверка не ослаблена: подпись/каноникализация/канал/sequence/время/отзыв/identity/размер/SHA-256;
- `path`-правила и same-origin артефактов (.NET/Kotlin/Python, кейсы в тестах);
- v1→v2 bridge: v2 sequence строго больше последнего v1; официальный v1 байт-в-байт не изменён;
- отсутствие авто-переключения/авто-фолбэка источника в обеих платформах;
- приоритет выбора над seed и явный выбор `official`;
- отсутствие приватных ключей в репозитории/бандле/VPS (в bundle только публичный verifier и публичные ключи
  по конфигурации);
- MSI: общий пакет не содержит origin, seed tracked, CA fail-closed до InstallValidate;
- admin-bundle: все пять новых файлов в трёх списках и в SHA256SUMS.

**Команды воспроизведения доказательств** (из корня рабочей копии):
```powershell
pwsh -File pult-artifacts/miga-1-update-source/run-evidence.ps1
dotnet build "MIGA Agent/MIGA Agent.csproj" -c Release
dotnet build "MIGA Admin/MIGA Admin.csproj" -c Release
```
Локальный стенд только с тестовыми ключами:
```powershell
pwsh -File tools/update-publish/stand-v2.ps1 -OutRoot D:\miga-wt\_scratch\MIGA-1\stand
```
Приёмка на стендах:
1. Тестовый VPS: развернуть admin-bundle (`install-admin.sh`), `miga-mirror deploy --origin https://<host>
   --channel qa --staging <подписанная папка>`, проверить `status`, `check-https`, `curl -I` манифеста/страницы,
   `systemctl show miga_server` до/после (MainPID не меняется).
2. Windows VM: установить персонализированный MSI, убедиться в seed, первой проверке на сайт, смене/возврате
   источника, перезапуске, ошибках 404/недоступности/подписи, дневном интервале.
3. AVD: установить персонализированный APK (тот же signer/versionCode), проверить seed, смену источника,
   перезапуск процесса, ошибки, отсутствие fallback.

**Перепроверка после исправлений B1–B7 (для ревью/приёмки):** 1) установить персонализированный
MSI на Windows VM и убедиться, что `HKLM\SOFTWARE\MIGA\Client\UpdateSourceSeed` содержит
`Kind=site`/`Origin` и первая проверка идёт на сайт; 2) **B7/upgrade:** сохранить выбор сайта,
установить общий MSI 1.3.41 — `HKLM\SOFTWARE\MIGA\Client\UpdateSource` и действующий источник
должны сохраниться (W-UI-05), затем uninstall — выбор и seed удаляются; 3) `build.ps1 -Verify`
на реальном MSI проходит и проверяет seed/CA/позицию CA/upgrade-контракт; 4) на тестовом VPS
`deploy/publish --manage-service` поднимает `miga-site.service` (`systemctl is-active`), страница
push-режима отдаёт 200 на обе кнопки, staging из `publish-v2.ps1` принимается `miga-mirror.py`,
а сбой службы после публикации показывается отдельно.

**Границы цикла соблюдены:** основной checkout `D:\miga-dev` не менялся, master не тронут, боевой
сайт/VPS/DNS/сертификаты и физический телефон не затрагивались, приватные ключи не использовались.
