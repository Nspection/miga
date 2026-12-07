# DEVELOPER-TOOLS — фаза 1: подписанный манифест

Дата: 2026-12-07. Ветка `update-mechanism-stage1`, HEAD `d7d9c05`. Мои изменения —
только новый каталог `tools/update-manifest/`; продуктовый код, MSI, APK, сайт и VM
я не трогал. В рабочем дереве параллельно присутствуют чужие изменения
(`MIGA Agent/Updater/`, `miga_android/.../update/`, правки `MainActivity`/
`MigaApp`/`AndroidManifest`/`build.gradle.kts`) — к этой задаче они не относятся.
Формат приведён к `ARCH-A-SECURITY.md`: конверт `payload`+`signatures`, ES256-DER,
canonical JSON, порядок проверок §6.

**Статус:** фаза 1 выполнена. 46/46 тестов PASS, CLI проверен на замороженных
векторах. Коммит **не создан**: песочница запрещает запись `.git/index.lock`
(`Permission denied`), файлы лежат в рабочем дереве ветки; закоммитить должен
лид/Codex.

## Файлы

| Путь | Роль |
|---|---|
| `tools/update-manifest/README.md` | формат, canonical-правила, команды, интеграция, вопросы A |
| `tools/update-manifest/Directory.Build.props` | изоляция от продуктового `Directory.Build.props`, `net10.0`, warnings-as-errors |
| `src/Miga.UpdateManifest/CanonicalJson.cs` | canonical-профиль, лимиты, bounded-preview, строгие ключи/числа/NFC |
| `src/Miga.UpdateManifest/Envelope.cs` | конверт, `signatures` 1–2, `ES256-DER`, строгий base64 |
| `src/Miga.UpdateManifest/Payload.cs` | закрытая схема payload, `windows`/`android`/`msp`, timestamps |
| `src/Miga.UpdateManifest/Crypto.cs` | P-256, SPKI+pin, keyring, подпись/проверка, DER-only |
| `src/Miga.UpdateManifest/Verify.cs` | пайплайн §6, `no_update`, sequence store, хэш артефакта |
| `src/Miga.UpdateManifest/Errors.cs` | коды `UPD_*` |
| `src/Miga.UpdateManifest.Cli/Program.cs` | CLI: `keygen`, `hash`, `canonicalize`, `sign`, `verify`, `inspect` |
| `tests/.../Program.cs` | 46 тестов (позитив/негатив/канонизация/store/checksums) |
| `tests/.../FixtureGenerator.cs` | генератор векторов; приватные ключи только в памяти |
| `testdata/` | keyring (публичный), 3 фейковых пакета, 22 манифеста, `SHA256SUMS` |

## Команды и результаты

```powershell
dotnet build tools/update-manifest/src/Miga.UpdateManifest.Cli -c Release
dotnet build tools/update-manifest/tests/Miga.UpdateManifest.Tests -c Release
dotnet tools/update-manifest/tests/Miga.UpdateManifest.Tests/bin/Release/net10.0/Miga.UpdateManifest.Tests.dll `
  --testdata tools/update-manifest/testdata
```

Результат: `all 46 tests passed`, сборка без предупреждений и ошибок. CLI на
`testdata/manifests/windows-valid.json` + `keyring.json` + контекст Windows 1.3.34:
`OK windows/msi channel=qa sequence=42 key=stage1-fixture-2026a`, exit `0`.

Покрыто: MSP/MSI-выбор, Android, expired/not-yet/generated-future, replay и
sequence, битая подпись, изменённый payload, неизвестный/отозванный ключ,
`revoked`, `revocation_sequence`, отсутствие платформы (`no_update`),
`min_supported`, канал, downgrade, чужой `product`, неканонический payload,
дубликаты ключей/подписей, P1363, schema mismatch, malformed/oversize,
hash/size/missing артефакта, canonical-правила, NFC, keyring pin, store,
целостность `SHA256SUMS`.

## SHA-256 замороженных векторов

```
b84d96e894b8542588769838342f118bfd3bf5df8165e302d1ac449e071bc7d5  keyring.json
ad6e68a877293abc516b262e6a85a56cb9c2f38facf50723861ec34927fe7cc2  manifests/windows-valid.json
2510eebd7a8feed70967a0ea4b8407b943a8218bb17c4adbac1aba21d3413c01  packages/android-1.3.19-qa.bin
8b6052856ddb621695609a7298fa10747efb0f38de25461b7c30107369d88ae1  packages/windows-1.3.36.bin
7e006237726068bfc04f24f6a8634c5a08f8af6515a6cebe2af37fef274c7dd9  packages/windows-1.3.36.msp.bin
```

Полный список — `testdata/SHA256SUMS` (26 строк). Приватные ключи тестовой
генерации не сохранены; `keyring.json` содержит только публичные SPKI и пины.

## Соответствие ARCH-A и отклонения

Совпадает: конверт `{schema,payload,signatures[{key_id,alg,sig}]}`; `key_id` в
payload и подписи; подпись по декодированным байтам payload; canonical-профиль
(ASCII-ключи по байтам, int64, без `null`, NFC, `\u00xx`); лимиты 96/64 КиБ,
глубина 8, 64 ключа/элемента, 8 КиБ строка, 2000 `notes_ru`; строгий base64;
порядок signature→canonical→schema→channel→sequence→time→revocation→applicability;
`UPD_*`-коды; MSP `base_product_version`; `no_update` для отсутствующей платформы.

Отклонения/уточнения:
1. **Состояние.** CLI `--record` пишет `sequence` после проверки артефакта, §6
   шаг 12 — до скачивания. Требуется правило retry после `UPD_HASH`/`UPD_SIZE`.
2. **Две подписи.** Требуется совпадение `key_id` хотя бы одной подписи с payload;
   вторая может быть другим доверенным ключом (ротация). Если A требует
   равенства всех — меняется одна проверка.
3. **`revoked_releases`** сравнивается и с `installed_version`, и с
   `installed_version_code`; каноническая форма поля не зафиксирована.
4. **`revocation_sequence`** проверяется только при `> 0` и наличии store.
5. **Пустые платформы:** манифест без `windows`/`android` — валидный `no_update`.
6. **`schema` payload ≠ 1** при envelope `schema=1` даёт `UPD_ENVELOPE`
   (проверка соответствия конверта), а не `UPD_SCHEMA`.

## Пробелы (не входят в фазу 1)

- TLS-загрузка, редиректы, allowlist порта, `Date`-сверка часов — транспорт клиента.
- Идентичность MSI (`ProductCode`/`ProductVersion`/`UpgradeCode`) и APK
  (`signer_sha256`/`versionCode`) — по §7–§8 ARCH-A, следующий этап.
- Продуктовые store: HKLM+DPAPI (Windows), DataStore+Keystore (Android).
- Kotlin-канонизатор/верификатор: клиент обязан переканонизировать payload,
  поэтому нужны те же векторы; в `testdata/` они уже есть.
- Fuzz/негативные лимиты сверх перечисленных; CI-прогон (сейчас ручной).

## Вопросы Architect A

1. Нормативно ли сохранение `sequence` до скачивания (§6 шаг 12) и как разрешать
   повтор того же манифеста после ошибки артефакта?
2. Ротация: обе подписи обязаны иметь `key_id == payload.key_id` или вторая —
   «следующий» ключ?
3. `revoked_releases`: версия Windows / `versionName` / `versionCode`?
4. `revocation_sequence`: строгий `>` всегда или только при непустых списках?
5. Пустые `windows`/`android`: `no_update` или `UPD_SCHEMA`?
6. MSP: при несовпадении `base_product_version` выбирается полный MSI;
   применяется ли `min_supported` к полному MSI так же?

## Точки интеграции (не трогал)

- **Windows:** `MIGA Agent/Services/UpdateManifest.cs` — порт/линк
  `CanonicalJson`+`PayloadCodec`+`EnvelopeCodec`+`ManifestVerifier`; ключи —
  константы SPKI+pin; `HttpClient` без редиректов/прокси; состояние HKLM+DPAPI;
  MSI identity через `MsiOpenDatabase`; установка — MSI+immediate CA (S3 PASS).
- **Android:** Kotlin-реализация правил (строгий base64, JCA DER, переканонизация),
  `getPackageArchiveInfo` для package/versionCode/`signer_sha256`,
  `PackageInstaller`, DataStore-маркер, `REQUEST_INSTALL_PACKAGES`.
- **Публикация:** `manifest.json` и `SHA256SUMS` — атомарно (`tmp`+`mv`),
  `Cache-Control: no-store`; приватный ключ только офлайн.
