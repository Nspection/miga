# 06-JUDGE — download-site: итоговое решение

Статус: **проект, реализации нет**. Код, сайт, VPS, DNS, сертификаты, `master` и
телефон не менялись. Ветка `update-mechanism-stage1`, `D:\miga-dev`.
Прочитаны `01-PRODUCT.md`, `02-SECURITY.md`, `03-DEVELOPER.md`, `05-REVIEW.md`;
`04-*` в каталоге отсутствует — если появится, перечитать нумерацию вариантов.
Решения ниже — по существу, с указанием «код подтверждает / нужно проверить».

## 1. Вердикт

**Рекомендуется один вариант: A2 — страница загрузок на текущем origin
(`https://45.90.16.221/`) + аддитивный v2-манифест с относительными путями +
общий серверный модуль `miga-mirror`.** Новый хост/поддомен сейчас не нужен;
замена v1 на v2 — запрещена; per-mirror absolute-манифесты и
download-page-only как канал обновления — отклонены.

Почему так:

- **Страница** решает задачу «скачать официальный MSI/APK» без смены источника
  обновлений; это совместимо со старыми клиентами и не требует нового домена.
- **v2 relative** даёт mirrorable-манифест: один подписанный файл, артефакты
  относительно origin, без N подписей. Но v2 — **новый путь и новый клиент**;
  v1 (`absolute url`, официальный host) остаётся байт-в-байт для всех текущих
  клиентов. Поэтому возражение `05-REVIEW` «relative ломает старых» снимается:
  старые v2 просто не видят.
- **Общий модуль** убирает ad-hoc `publish-site.ps1` для зеркала: обе админки
  вызывают один CLI/RPC; атомарная публикация, previous, disable — без VPN.
- **Без MSP:** страница и канал используют полный MSI; `msp` опционален, старые
  клиенты его игнорируют.

## 2. Разногласия и решения

### 2.1. Mirrorable signed manifest

| Вариант | Решение | Почему |
|---|---|---|
| **M2: relative paths, schema 2** | **Выбран для v2** | Одна подпись на все зеркала; origin = origin манифеста; нет per-site подписей. Только новый путь `/update/<channel>/v2/manifest.json`; v1 не меняется. |
| M1: per-site absolute URLs | Отклонён как основной | N подписей/N sequence на каждое зеркало, ключ на каждую публикацию, риск рассинхронизации; допустим только как legacy v1. |
| M3: absolute URLs из подписанного `mirrors` | Отклонён | Двойная логика и тот же bootstrap; выигрыш не доказан. |
| Download-page-only | Отклонён как канал | HTML/ссылки не машиночитаемы, не дают sequence/revocation/подпись; страница — только доставка, не update-канал. |

Правила v2: `path` начинается с `/miga-`, без scheme/host, `..`, `%2e`, `\`,
`//`, query/fragment; резолв от origin манифеста; тот же scheme/host/port;
`size`/`sha256` обязательны; `schema:2`; `source.id` — только при cross-origin
CDN (в MVP не нужен); allowlist — official + явно импортированный descriptor.
**Код:** текущие `UpdateVerifier.ValidateArtifactUrl`/`Payload.RequireUrl`
требуют absolute HTTPS — **[П]**; v2 relative — **[BLOCKED, нужен код]**.
`05-REVIEW` прав: relative нельзя включать в v1; мы этого и не делаем.

### 2.2. Где задаётся источник

| Платформа | При установке | После установки |
|---|---|---|
| Windows | **MSI property `MIGA_UPDATE_SOURCE`** (публичное, не секрет) + `MIGA_UPDATE_SOURCE_ID`; CA проверяет https/allowlist и пишет `HKLM\SOFTWARE\MIGA\Client\Update`; default — official. Bootstrap: `msiexec /i … MIGA_UPDATE_SOURCE="https://…"`. | «Настройки → Обновления → Источник» (elevated, подтверждение), читается `UpdateSourceStore`; env `MIGA_UPDATE_*` — только Debug/стенд. |
| Android | **Нельзя**: `PackageInstaller` не передаёт параметры приложению. | «О приложении → Источник обновлений» + отдельный `.miga-source` (`ACTION_VIEW`, MIME `application/vnd.miga.update-source`); DataStore. `.miga` v1 не расширять. |

Страница загрузок не может задать источник: браузер не передаёт URL установщику;
per-mirror MSI/APK — отдельная сборка/обёртка, отклонено. **Код:** MSI property
нет (`Package.wxs` только handshake) — **[П]**; Android PackageInstaller без
source — **[П]**; `.miga` v1 закрыт — **[П]**.

### 2.3. Один общий серверный модуль

**`miga-mirror`** — Python 3 CLI/библиотека на VPS, состояние
`/var/lib/miga-mirror/state.json`, контент — nginx root; без нового демона/порта,
без остановки VPN. Операции: `status`, `stage`, `stage-from-url`, `verify`,
`publish`, `rollback` (только до публикации), `disable`/`enable`, `gc`.
Обе админки вызывают одни и те же RPC `mirror_*`: Windows Admin — SFTP staging +
`mirror_publish`; Android Admin — `mirror_stage_from_url`/`mirror_sync` (16 КиБ
body). Приватный ключ на сервер не попадает; сервер принимает уже подписанный
manifest и проверяет подпись/байты.

**Атомарность:** staging на том же filesystem → проверка подписи/размера/hash →
`fsync` → `rename` в immutable `releases/<id>/` → `manifest.json.tmp` + `rename`
→ state. Ошибка — state/manifest не меняются. **Previous** хранится; после
публикации откат только release-forward (sequence), не старый manifest.
**Disable** — `disabled/` + state, 404/410 для клиента = «нет обновлений/нет
данных», VPN не трогается. **Код:** ad-hoc `publish-site.ps1` не покрывает
manifest/signature/rollback — **[П]**; модуль — **[BLOCKED, нет кода]**.

### 2.4. Совместимость и official fallback

- **v1 не меняется**: `/update/<channel>/manifest.json`, absolute official URLs,
  allowlist `45.90.16.221`; старые клиенты и текущие 1.3.36/1.3.20 продолжают
  работать. **Код:** absolute+allowlist — **[П]**.
- **v2 только для source-aware клиентов**: `/update/<channel>/v2/manifest.json`,
  relative paths; старые клиенты v2 не запрашивают. Новый клиент при настроенном
  mirror: mirror first → при ошибке **одна** попытка official с баннером; без
  молчаливой смены; 404/410 official — «нет данных», не ошибка сети.
- **Старые клиенты без updater** (1.3.35/1.3.18-qa/1.3.0) — только ручная
  установка со страницы; страница обязана это честно писать и не обещать
  автообновление. Stable 1.3.0 и QA 1.3.20 — разные ключи: предупреждение о
  несовместимости/потере данных, Gate 2.
- **No MSP dependency**: страница/канал — full MSI; `msp` не обязателен; при
  наличии — только pilot, fallback full MSI. **Код:** `msp` optional — **[П]**.

## 3. Матрица PASS/FAIL/BLOCKED

| ID | Утверждение/сценарий | Статус | Доказательство / что проверить |
|---|---|---|---|
| C-01 | Текущие клиенты требуют absolute HTTPS + allowlist | **PASS (код)** | `UpdateVerifier.cs:224-230`; `UpdateManifest.kt:203-208` |
| C-02 | `.miga` v1 закрыт, источник не меняет | **PASS (код)** | `UserPackageCodec.cs`; Android codec |
| C-03 | MSI property источника отсутствует | **PASS (код)** | `Package.wxs` — только handshake |
| C-04 | Android install-time source невозможен | **PASS (код)** | PackageInstaller не передаёт параметры |
| C-05 | `msp` опционален, full MSI fallback | **PASS (код)** | `Payload.cs`, `UpdateOptions.UseMsp=false` |
| C-06 | v2 relative paths | **BLOCKED** | нет кода/тестов; нужен resolver + path-валидация |
| C-07 | v2 не ломает v1/старых | **PASS (проект)** | отдельный путь; v1 байт-в-байт; проверить старым APK/MSI |
| C-08 | Общий `miga-mirror` | **BLOCKED** | нет кода; CLI/RPC/атомарность не реализованы |
| C-09 | Атомарная публикация/previous/disable | **BLOCKED** | `publish-site.ps1` — ad-hoc, без manifest/rollback |
| C-10 | Windows source seed MSI property | **BLOCKED** | нет CA/registry; нужно с Build engineer |
| C-11 | Windows source после установки | **BLOCKED** | нет `UpdateSourceStore`/UI |
| C-12 | Android source после установки | **BLOCKED** | нет DataStore/UI/`.miga-source` |
| C-13 | Official fallback с баннером | **BLOCKED** | нет кода; нужен один official retry |
| C-14 | Страница не обещает автообновление старым | **FAIL (текущая)** | `index.next.html:76`; 1.3.18/1.3.35 без updater |
| C-15 | Page-only как канал | **FAIL** | не машиночитаемо, нет подписи/sequence |
| C-16 | Per-site absolute как основной | **FAIL** | N подписей/sequence; allowlist |
| L-01 | Linux: page/headers/MIME/link-check | **BLOCKED** | не запускалось; см. 05-REVIEW §4 |
| L-02 | Linux: manifest no-store, hash, range | **BLOCKED** | не запускалось |
| L-03 | Linux: atomic publish/previous/disable | **BLOCKED** | нет модуля |
| L-04 | Linux: nginx/TLS/ACME/404/410 | **BLOCKED** | не запускалось |
| W-01 | Windows VM: browser MSI, first run official | **BLOCKED** | не запускалось |
| W-02 | Windows VM: MSI property seed/after UI | **BLOCKED** | нет кода |
| W-03 | Windows VM: old 1.3.35/1.3.32, pinned host | **BLOCKED** | не запускалось |
| W-04 | Windows VM: mirror v2/fallback/tamper | **BLOCKED** | нет кода |
| A-01 | AVD: APK install/PackageInstaller | **BLOCKED** | не запускалось |
| A-02 | AVD: first run official/DataStore source | **BLOCKED** | нет кода |
| A-03 | AVD: stable 1.3.0 mismatch/data | **BLOCKED** | не запускалось |
| A-04 | AVD: mirror v2/fallback | **BLOCKED** | нет кода |

## 4. Ограничения и открытые вопросы

1. **Новый хост/поддомен** — только после клиента с новым allowlist и
   миграционного периода; официальный `45.90.16.221` остаётся рабочим. Сейчас
   новый хост — NO-GO.
2. **Домен/IP-сертификат**: IP-сертификат ~6,7 суток; для страницы нужен
   домен/ACME или подтверждённое автообновление; кто владеет DNS/TLS.
3. **Кто подписывает** manifest/страницу, где fingerprint; ключ — офлайн; кто
   публикует forward-manifest при rollback.
4. **Stable/QA на одной странице**: что видит 1.3.0/1.3.32/1.3.35; как не
   смешать debug-QA и release-stable; Gate 2 release-ключ.
5. **`.miga-source`**: файл vs QR/текст; подтверждение смены источника; кто
   пишет тексты.
6. **Права admin-службы** на document root/nginx; 404/410 семантика; лимит
   Android Admin 16 КиБ.
7. **Зеркала**: только официальные или сторонние; кто отвечает за TLS/трафик/
   репутацию; нужен ли подписанный список зеркал в MVP.
8. **MSP**: страница/канал — full MSI; MSP не обязателен, но если включать —
   отдельный gate и fallback.

## 5. Что проверить в VM/AVD/Linux до реализации

**Linux:** page 200 + link-check; MIME/`Content-Disposition`/`nosniff`;
manifest `no-store`, подпись/`size`/`sha256`; artifacts hash/range; atomic
stage+rename; previous; disable 404/410; nginx `/update`/`/miga-*`/ACME;
TLS/ACME; rollback-скрипт; два зеркала с одинаковыми байтами.

**Windows VM:** браузер MSI; первый запуск — official; MSI property seed;
after-install смена источника; старые 1.3.32/1.3.35; pinned host; v2 relative;
official fallback; tamper (hash/signature/sequence); 404/410.

**Android AVD:** APK install/PackageInstaller; первый запуск official;
DataStore source; `.miga-source`; stable 1.3.0 mismatch; v2 relative; fallback;
tamper. Всё — на финальных пакетах, с логами/скриншотами.

## 6. Итоговое решение

Принять **A2**: страница на текущем origin + аддитивный v2 relative manifest +
общий `miga-mirror`; v1 official остаётся нетронутым; per-site absolute,
page-only и новый хост сейчас — **отклонены**. Это один курс, а не меню.
Реализацию не начинать до закрытия C-06/C-08/C-09/C-10/C-11/C-12/C-13 и
проверок L/W/A; PASS — только по первичным логам, не по этому проекту.
