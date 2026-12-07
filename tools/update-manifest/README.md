# tools/update-manifest

Библиотека, CLI и тестовые векторы для подписанного манифеста обновления MIGA.
Формат — `ARCH-A-SECURITY.md` (ветка `update-mechanism-stage1`): конверт
`payload` + `signatures`, canonical JSON, ECDSA P-256/SHA-256 **DER**.
Фаза 1: только манифест. Продуктовый код (`MIGA Agent/`, `miga_android/`,
`MigaInstaller.Wix/`) не изменяется.

## Состав

```
tools/update-manifest/
  Directory.Build.props                 изолированные настройки сборки (net10.0)
  src/Miga.UpdateManifest/              библиотека
    CanonicalJson.cs                    canonical-профиль, лимиты, bounded-preview
    Envelope.cs                         конверт, строгий base64
    Payload.cs                          модель payload, закрытая схема, timestamp
    Crypto.cs                           ключи, keyring, SPKI-пин, подпись/проверка
    Verify.cs                           пайплайн проверок, sequence store, хэш артефакта
    Errors.cs                           коды UPD_* и исключение
  src/Miga.UpdateManifest.Cli/          CLI `miga-update`
  tests/Miga.UpdateManifest.Tests/      46 тестов + генератор векторов
  testdata/                             замороженные векторы и SHA256SUMS
```

## Сборка и тесты

Из корня репозитория (Windows, .NET SDK 10):

```powershell
dotnet build tools/update-manifest/src/Miga.UpdateManifest.Cli/Miga.UpdateManifest.Cli.csproj -c Release
dotnet build tools/update-manifest/tests/Miga.UpdateManifest.Tests/Miga.UpdateManifest.Tests.csproj -c Release
dotnet tools/update-manifest/tests/Miga.UpdateManifest.Tests/bin/Release/net10.0/Miga.UpdateManifest.Tests.dll `
  --testdata tools/update-manifest/testdata
```

Ожидаемо: `all 46 tests passed`, код возврата `0`. Тесты не требуют сети и
приватных ключей. `dotnet run --project tools/update-manifest/tests/Miga.UpdateManifest.Tests -c Release`
находит `testdata` автоматически.

## Формат

`manifest.json` (конверт, один файл, ≤ 96 КиБ):

```json
{
  "schema": 1,
  "payload": "<base64(canonical UTF-8 payload)>",
  "signatures": [
    {"key_id": "miga-upd-2026a", "alg": "ES256-DER", "sig": "<base64(DER)>"}
  ]
}
```

Правила конверта: `schema` и `payload` обязательны, `signatures` — 1–2 элемента;
`alg` только `ES256-DER`; base64 — стандартный алфавит с `=`-padding, без пробелов;
`key_id` подписи обязан совпадать с `key_id` payload (минимум одна подпись);
дубликаты `key_id` — ошибка; каждая подпись должна проверяться, любая невалидная —
отказ. Конверт не подписан: `schema` конверта сверяется со `schema` payload,
`key_id` — с payload.

Payload (закрытая схема; неизвестное поле — `UPD_SCHEMA`):

| Поле | Тип | Обяз. | Смысл |
|---|---|---|---|
| `schema` | int | да | `1` |
| `purpose` | string | да | `miga-update-manifest-v1` |
| `product` | string | да | `miga` |
| `channel` | string | да | `qa` или `stable` |
| `key_id` | string | да | id ключа, подписавшего payload |
| `sequence` | int64 | да | монотонный счётчик канала, ≥ 1 |
| `generated_at` | timestamp | да | `YYYY-MM-DDTHH:MM:SSZ` |
| `not_before` / `not_after` | timestamp | да | окно действия, `not_before < not_after` |
| `revoked` | bool | да | `true` — ничего не устанавливать |
| `revoked_releases` | string[] | да | отозванные версии (может быть пустым) |
| `revoked_keys` | string[] | да | отозванные ключи, ≤ 32 |
| `revocation_sequence` | int64 | да | монотонный счётчик отзывов, ≥ 0 |
| `windows` | object | нет | блок Windows; отсутствие — «обновления нет» |
| `android` | object | нет | блок Android; отсутствие — «обновления нет» |

`windows`: `product_version`, `url`, `size`, `sha256`, `app_sha256`,
`service_sha256`, `windivert_sha256`, `min_os_build`, `min_supported`,
опционально `notes_ru` (≤ 2000) и `msp` (`url`, `size`, `sha256`,
`base_product_version`). `android`: `version_code`, `version_name`, `url`,
`size`, `sha256`, `min_sdk`, `min_supported_code`, `signer_sha256`,
опционально `notes_ru`. URL — только абсолютный `https://` без userinfo и
fragment; размер артефакта ≤ 250 МиБ; хэши — 64 строчных hex.

`msp` — пилотный патч: применяется, если установленная версия равна
`base_product_version`, иначе выбирается полный MSI.

## Canonical JSON

Правила обязательны для генератора и проверяются клиентом (переканонизация +
побайтовое совпадение):

1. UTF-8 без BOM, без завершающего перевода строки и пробелов вне строк.
2. Ключи объектов: `[a-z0-9_.-]`, длина 1–48, сортировка по байтам.
3. Числа — только целые int64: без ведущих нулей, `-0`, экспоненты и дробей.
4. `null` запрещён; отсутствие поля означает «нет значения».
5. Строки — NFC; `"` и `\` экранируются как `\"` и `\\`; управляющие символы —
   `\u00xx` строчными; остальное, включая кириллицу, — литералами UTF-8.
6. Порядок массивов значим; дубликаты JSON-ключей и дубликаты в
   `signatures`/`revoked_keys`/`revoked_releases` — ошибка.
7. Схема закрытая: неизвестное поле на любом уровне — `UPD_SCHEMA`.

Лимиты: конверт ≤ 96 КиБ, payload ≤ 64 КиБ, глубина ≤ 8, ключей в объекте ≤ 64,
элементов массива ≤ 64, строка ≤ 8 КиБ, `notes_ru` ≤ 2000 символов.

## Ключи и trust store

Приватный ключ — только офлайн, вне git и вне артефактов. Публичный ключ
попадает в продукт как SPKI DER + SHA-256(SPKI); `keyring.json` для CLI —
публичный файл:

```json
{"schema": 1, "keys": [
  {"key_id": "miga-upd-2026a", "alg": "ES256-DER",
   "public_key_spki": "<base64>", "spki_sha256": "<64 hex>",
   "valid_from": "2026-12-01T00:00:00Z", "valid_to": "2031-12-01T00:00:00Z"}
]}
```

CLI сверяет `spki_sha256` с вычисленным хэшем (constant-time) и отклоняет
keyring с несовпадением (`UPD_KEY_INVALID`). Кривая — только P-256
(OID 1.2.840.10045.3.1.7); P1363-подпись отклоняется.

## Порядок проверки

Пайплайн (`ManifestVerifier.Verify`) повторяет §6 `ARCH-A-SECURITY`:

1. Конверт: размер, JSON, лимиты, дубликаты, строгий base64 → `UPD_ENVELOPE`/`UPD_BASE64`.
2. Bounded-preview payload: `schema`, `key_id`, `channel` → `UPD_ENVELOPE`.
3. `envelope.schema == payload.schema`, есть подпись с `key_id` payload → `UPD_ENVELOPE`.
4. Все подписи проверяются доверенными ключами → `UPD_KEY_UNKNOWN`/`UPD_SIG_INVALID`.
5. Переканонизация payload и побайтовое совпадение → `UPD_CANONICAL`.
6. Полная схема, `purpose`, `product` → `UPD_SCHEMA`.
7. Канал == каналу сборки → `UPD_CHANNEL`.
8. `sequence` > сохранённого для канала → `UPD_SEQUENCE`.
9. Время: `not_before − 10 мин ≤ now ≤ not_after + 10 мин`; `generated_at`
   не в будущем больше чем на 1 ч → `UPD_NOT_YET`/`UPD_EXPIRED`.
10. Отзыв: `revoked`, установленная версия в `revoked_releases`, подписывающий
    ключ в `revoked_keys`, устаревший `revocation_sequence` →
    `UPD_REVOKED`/`UPD_KEY_REVOKED`.
11. Применимость: блок платформы, `min_os_build`/`min_sdk`, `min_supported`,
    запрет downgrade → `UPD_PLATFORM` (мягкий `no_update`), `UPD_APPLICABILITY`,
    `UPD_DOWNGRADE`.
12. Артефакт: хост URL в allowlist, размер и SHA-256 файла → `UPD_URL`/`UPD_SIZE`/`UPD_HASH`.
13. Состояние (`--record`): `sequence`, `revocation_sequence`, `key_id`,
    `manifest_sha256`, `checked_at` — атомарно, только после успешных проверок.

`UPD_PLATFORM` — не ошибка: результат `no_update` (обновления для этой платформы нет).

## CLI

Собрать: `dotnet build tools/update-manifest/src/Miga.UpdateManifest.Cli -c Release`.
Далее `miga-update` = `dotnet tools/update-manifest/src/Miga.UpdateManifest.Cli/bin/Release/net10.0/miga-update.dll`.

```powershell
# 1. Ключ (Приватный ключ — ВНЕ репозитория, например %USERPROFILE%\.miga\update-keys)
miga-update keygen --out "$env:USERPROFILE\.miga\update-keys\release-2026a.json" `
  --key-id miga-upd-2026a --keyring-out build/keyring.json --public-out build/release-2026a.der

# 2. Проверить/получить canonical payload
miga-update canonicalize --in payload.json --check
miga-update canonicalize --in payload.json --out payload.canonical.json

# 3. Подписать: payload.json -> manifest.json (конверт)
miga-update sign --key "$env:USERPROFILE\.miga\update-keys\release-2026a.json" `
  --in payload.json --out manifest.json

# 4. Проверить манифест и артефакт
miga-update verify --manifest manifest.json --keyring build/keyring.json `
  --context context-windows.json --now 2026-12-07T12:00:00Z `
  --store state.json --artifact MIGA-1.3.36-x64.msi --record

# 5. Диагностика
miga-update hash --file MIGA-1.3.36-x64.msi
miga-update inspect --manifest manifest.json
```

Контексты (JSON, неизвестные поля запрещены):

```json
{"platform":"windows","channel":"qa","installed_version":"1.3.35","os_build":19045}
{"platform":"android","channel":"qa","installed_version":"1.3.18-qa",
 "installed_version_code":24,"sdk":34,"application_id":"org.miga.android"}
```

`--allowed-host` можно повторять; по умолчанию `45.90.16.221`. `--allow-noncanonical`
— только для диагностики. Коды возврата: `0` — `ok`/`no_update`, `1` — отказ
проверки, `2` — ошибка аргументов.

## Тестовые векторы

`testdata/` заморожен: публичный `keyring.json`, фейковые пакеты, 21 конверт,
`malformed.json` и `SHA256SUMS`. Приватные ключи не сохранялись. Покрыты: valid
(Windows MSP/MSI, Android), expired, not-yet, generated_at в будущем, replay/sequence,
битая подпись, изменённый payload, неизвестный ключ, отозванный ключ/релиз,
`revocation_sequence`, отсутствие платформы, `min_supported`, канал, downgrade,
чужой `product`, неканонический payload, дубликаты ключей/подписей, P1363,
`schema` mismatch, malformed/oversize, хэш/размер/отсутствие артефакта,
canonical-правила, NFC, keyring pin, sequence store.

Перегенерация (меняет ключи, подписи и все SHA-256; делать осознанно):

```powershell
dotnet tools/update-manifest/tests/Miga.UpdateManifest.Tests/bin/Release/net10.0/Miga.UpdateManifest.Tests.dll `
  --generate-fixtures tools/update-manifest/testdata
```

## Интеграция (не входит в фазу 1)

- **Windows:** перенести `CanonicalJson`, `PayloadCodec`, `EnvelopeCodec`,
  `ManifestVerifier` в `MIGA Agent/Services/UpdateManifest.cs` (или линковать
  исходники); ключи — константы SPKI+pin; загрузка — `HttpClient` без редиректов
  и прокси; состояние — HKLM + DPAPI; идентичность MSI — `MsiOpenDatabase`;
  установка — MSI + immediate CA (S3 PASS).
- **Android:** Kotlin-реализация тех же правил: строгий base64, JCA
  `SHA256withECDSA` (DER), переканонизация payload, проверка подписи до
  `PackageInstaller`; `getPackageArchiveInfo` для package/versionCode/
  `signer_sha256`; DataStore+свидетель для `sequence`; `REQUEST_INSTALL_PACKAGES`.
  Общие векторы — `testdata/`; расхождение канонизации ловится этими же файлами.
- **Публикация:** `manifest.json` — артефакт; `manifest.json` + `SHA256SUMS`
  публикуются атомарно (`tmp` + `mv`), `Cache-Control: no-store`.

## Ограничения и пробелы

- Нет TLS-загрузки, редиректов, allowlist порта — это транспорт клиента.
- Нет проверки идентичности MSI (`ProductCode`/`ProductVersion`) и APK
  (`signer_sha256`/`versionCode`) — следующий этап, по §7–§8 ARCH-A.
- Нет продуктовых реализаций состояния (HKLM+DPAPI, DataStore+Keystore).
- `--record` пишет состояние после проверки артефакта; §6 предписывает сохранять
  `sequence` до скачивания — см. вопрос 1 ниже.
- Keyring в `testdata/` публичный (только проверочные ключи); приватные ключи
  тестовой генерации не сохранялись.

## Вопросы к Architect A

1. **Состояние до скачивания.** §6 шаг 12 сохраняет `sequence` до загрузки; CLI
   пишет после проверки артефакта. Что считать нормой и как разрешить повтор
   того же манифеста после `UPD_HASH`/`UPD_SIZE` (сохранять `manifest_sha256` и
   разрешать retry при совпадении)?
2. **Ротация и две подписи.** Payload содержит один `key_id`; конверт допускает
   две подписи. Обязаны ли обе подписи иметь `key_id == payload.key_id`, или
   вторая может быть «следующим» ключом? Сейчас требуется совпадение хотя бы
   одной.
3. **`revoked_releases`.** Это версии Windows, `versionName` Android или
   `versionCode`? Сейчас сравниваются и имя установленной версии, и код.
4. **`revocation_sequence`.** Проверять `>` сохранённого всегда или только при
   непустых списках отзыва? Сейчас — только при `> 0` и при наличии store.
5. **MSP.** Если `msp` есть, но установленная версия ≠ `base_product_version`,
   выбирается полный MSI; применяется ли `min_supported` к полному MSI так же?
6. **Пустые платформы.** Манифест без `windows`/`android` — валидный `no_update`
   (сейчас так) или `UPD_SCHEMA`?
