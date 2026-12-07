# ARCH-A-REVOCATION — отзыв, повтор и доверенный каталог

Ветка `update-mechanism-stage1`, HEAD `5fffdec`; updater-исходники проверены на
`3f7721f` (между ними — только документы, diff по `Updater/` и `update/` пуст).
Документ фиксирует **единые правила** для Windows и Android поверх уже
реализованного механизма; продуктовый код не менялся. Основание:
`ARCH-A-SECURITY.md` (§6, §9), `RELEASE_COMPATIBILITY.md` (пп. 4–5), исходники
`MIGA Agent/Updater/*`, `miga_android/.../update/*`.

## 1. Резюме

1. Отзыв ключа сейчас сохраняется **только вместе с принятым артефактом**:
   `UpdateCoordinator.VerifyDownloadedPackage` → `Verifier.Record`
   (`UpdateCoordinator.cs:127`), `confirmDownload` → `stateStore.write`
   (`UpdateCoordinator.kt:210`). Манифест без обновления для платформы
   (`UPD_PLATFORM`/`UPD_DOWNGRADE` → «нет обновлений», `UpdateCoordinator.cs:86-92`,
   `UpdateCoordinator.kt:160-163`) и манифест `revoked:true`
   (`UpdateVerifier.cs:88`, `UpdateVerifier.kt:145`) до записи не доходят — отзыв
   теряется. Это нарушает правило 1.
2. Повтор после отмены/`1618` запрещён на пути повторной проверки: проверка
   `payload.Sequence <= state.Sequence` (`UpdateVerifier.cs:76`,
   `UpdateVerifier.kt:57`) при уже записанном `sequence` даёт `UPD_SEQUENCE`,
   хотя это тот же подлинный манифест (и после перезапуска обхода нет). Это
   нарушает правило 2.
3. Доверенный каталог не проверяется: `HardenDirectory` глотает ошибки
   (`UpdateStateStore.cs:314-317`), owner/DACL/фактические права не
   подтверждаются, staging создаётся обычным `Directory.CreateDirectory`
   (`UpdateDownload.cs:161-162`). Это нарушает правило 3.
4. Правила ниже — нормативные (MUST). Расхождение с ними = `FAIL` приёмки по
   `RELEASE_COMPATIBILITY.md` п. 5.

## 2. Что проверено (факты)

| Место | Факт |
|---|---|
| `UpdateVerifier.cs:76-78` | `sequence <= state.Sequence` → `UPD_SEQUENCE`; равенство запрещено |
| `UpdateVerifier.cs:136-145` | `Record` пишет `sequence`, `revocation_sequence`, `revoked_keys`, `manifest_sha256` |
| `UpdateCoordinator.cs:86-92` | `UPD_PLATFORM`/`UPD_DOWNGRADE` → `UpToDate` без записи |
| `UpdateCoordinator.cs:125-127` | `Record` только после хэша и identity пакета (F-04) |
| `UpdateCoordinator.cs:203-210` | `DisabledUpdateStateStore.Record` → `UPD_STATE` |
| `UpdateStateStore.cs:89-121` | `Record` мержит `revoked_keys`, запрещает уменьшение счётчиков |
| `UpdateStateStore.cs:290-318` | `HardenDirectory`: reparse-check, owner=Admins, protected DACL; ошибки — только `Warn` |
| `UpdateDownload.cs:161-165` | staging `updates/<version>` и файл создаются без повторной проверки ACL |
| `UpdateInstaller.cs:238-247` | при `ExitedEarly` маркер пишется и **удаляется**, включая `0`/`3010` |
| `UpdateRecovery.cs:47-60` | успех = версия + хэши app/service; `driver` mismatch → reboot |
| `UpdateRecovery.cs:79,95-110` | состояние службы не входит в критерий успеха; ошибка старта только логируется |
| `UpdateVerifier.kt:57-70` | та же проверка `sequence <= lastSequence` |
| `UpdateCoordinator.kt:208-217` | запись состояния только после APK (F-04) |
| `UpdateStateStore.kt:70-72` | равенство `sequence` разрешено, если `stored == sequence`, но verifier до этого не доходит |
| `UpdateStateStore.kt:46-57` | `revocationSequence`/`revokedKeys` читаются из DataStore; свидетель хранит только `sequence` |

## 3. Правило 1 — отзыв сохраняется сразу и навсегда

**R1.1.** Отзыв (`revocation_sequence`, `revoked_keys`, `revoked_releases`)
сохраняется **сразу после аутентификации манифеста** — до проверки
применимости, платформы и флага `revoked`, — на каждом успешном `check`, даже
если обновления для платформы нет.

**R1.2.** Сохраняются только данные из манифеста, прошедшего подпись,
canonical-check и схему. Частично проверенный или неаутентифицированный ввод
не пишется никогда.

**R1.3.** Два независимых счётчика: `sequence` — принятие артефакта (F-04),
`revocation_sequence` — отзыв. Запись отзыва **не** двигает `sequence`, запись
артефакта не откатывает отзыв.

**R1.4.** Монотонность: `revocation_sequence` не уменьшается; множество
`revoked_keys` и `revoked_releases` только растёт (объединение); манифест, который
«забыл» ранее отозванный ключ, отвергается (`UPD_KEY_REVOKED`, уже реализовано).

**R1.5.** Запись атомарна и durable: temp+rename, затем read-back и сверка.
Windows: `sequence.json` + DPAPI-свидетель + HKLM-зеркало; Android: DataStore +
`noBackupFilesDir`-свидетель. Ошибка записи → `UPD_STATE`; установка при этом
**запрещена** (fail-closed), чтение и показ статуса — разрешены.

**R1.6.** Сохранение переживает перезапуск: после старта отзыв читается из
хранилища; «забыть» отзыв очисткой одного источника нельзя (максимум/объединение).

**R1.7.** Манифест `revoked:true`: сначала сохранить `revoked_releases`/
`revoked_keys`/`revocation_sequence`, затем показать «обновления отозваны» или
«установленная версия отозвана». После перезапуска предупреждение сохраняется.

**R1.8.** Нет блока платформы или версия не новее → отзыв всё равно сохранён,
затем обычный ответ «обновлений нет».

## 4. Правило 2 — повтор: равенство `sequence` разрешено только при том же SHA-256

Ключ повтора: `(channel, sequence, manifest_sha256)`; `key_id` входит в
подписанный payload и сверяется отдельно.

| Сохранено | Пришло | Решение |
|---|---|---|
| нет | любое | принять (первый запуск) |
| `seq < candidate` | больше | принять |
| `seq == candidate`, `sha == saved.manifest_sha256` | тот же манифест | **разрешить повтор** (идемпотентно), установку не блокировать |
| `seq == candidate`, `sha != saved.manifest_sha256` | другой манифест | отказ `UPD_SEQUENCE_CONFLICT`, установка запрещена |
| `seq > candidate` | меньше | отказ `UPD_SEQUENCE` (replay) |

**R2.1.** Повтор разрешён после: `1602` (отмена), `1618` (занято), `1603`
(rollback), отмены загрузки, перезапуска приложения, незавершённой установки по
маркеру. Новый `sequence` для этого не требуется. Внутри одного окна кнопка
«Установить» переиспользует скачанный пакет и работает; нарушение — на повторной
проверке («Проверить снова») и после перезапуска.

**R2.2.** При разрешённом повторе выполняются все проверки подписи, canonical,
схемы, времени и отзыва заново; ослаблений нет. `sequence` пишется идемпотентно
(равное значение допустимо только при совпадении SHA-256).

**R2.3.** Запрещено: повтор с другим SHA-256 артефакта; повтор манифеста с
`revoked:true`; повтор меньшего `sequence` даже если версия в нём «новее»;
повтор с изменённым `manifest_sha256` при том же `sequence`.

**R2.4.** Точка записи `sequence` остаётся F-04 (после хэша и identity пакета):
неудачная загрузка не двигает счётчик, успешная — двигает, повтор идёт по
равенству. Это совместимо с R2.1 и не требует отката счётчика.

**R2.5.** Код ошибки конфликта — новый `UPD_SEQUENCE_CONFLICT`; текст
пользователю: «Манифест изменён без увеличения версии. Обновление отменено по
требованию безопасности». Логируется `saved.sha`, `candidate.sha`, `sequence`.

## 5. Правило 3 — доверенный каталог Windows, `3010`, критерии успеха

**R3.1. Контракт каталога.** Корень `%ProgramData%\MIGA\updates` (и `backup`),
staging `<root>\<version>`, маркер `state.json`, журнал `updater.log`. Проверки
(любая ошибка → `UPD_DIR_UNTRUSTED`, fail-closed: ни загрузки, ни установки, ни
записи состояния):

1. Нормализованный путь — под `%ProgramData%\MIGA`, без `..` и ADS; том локальный
   фиксированный (не сетевой/съёмный).
2. Каждый компонент пути от `%ProgramData%` до листа — не `ReparsePoint`
   (junction/symlink/mount point).
3. Owner — `Administrators` (S-1-5-32-544) или `SYSTEM` (S-1-5-18).
4. DACL защищена (`AreAccessRulesProtected == true`), наследование отключено.
5. Нет allow-ACE на запись/удаление/смену прав/смену владельца для
   непривилегированных SID (`Users`, `Everyone`, `Authenticated Users`,
   `INTERACTIVE`, `CREATOR OWNER`, `ANONYMOUS`).
6. Проба фактической записи: создать и удалить файл в каталоге; успех обязателен.
7. Для staging и файла пакета — те же 1–5, плюс owner admins/SYSTEM, размер и
   SHA-256 совпадают с манифестом.

**R3.2.** Если каталога нет — создать с явным SDDL (protected; SYSTEM и
Administrators FullControl; Users ReadAndExecute), затем **повторно** прогнать
1–6. Ошибка создания/проверки → `UPD_DIR_UNTRUSTED`.

**R3.3.** Проверка повторяется непосредственно перед `msiexec` (после открытия
пакета на чтение, `FileShare.Read`), чтобы закрыть TOCTOU. Несовпадение →
`UPD_DIR_UNTRUSTED`, установка не начинается.

**R3.4.** Текущий `HardenDirectory` обязан **бросать** исключение вместо `Warn`;
`Directory.CreateDirectory(staging)` заменяется созданием через доверенный
каталог с наследуемой защищённой DACL.

**R3.5. `3010`.** `3010`/`1641` = «установка зафиксирована, требуется
перезагрузка»; это **никогда не успех**. UI: «Требуется перезагрузка»; туннель
не включается, пока `windivert_sha256` не совпал; маркер сохраняется до
пост-проверки после перезагрузки.

**R3.6.** Если `msiexec` завершился до handshake с `0`/`3010`/`1603`, маркер
**не удаляется** (сейчас удаляется, `UpdateInstaller.cs:243-244`): следующий
старт обязан проверить версию/хэши. Удалять маркер можно только для `1602` и
`1618`, где состояние не менялось.

**R3.7. Критерии успеха (все обязательны):**
1. ARP `DisplayVersion` == целевой версии манифеста.
2. SHA-256 `MIGA.exe`, `miga_client.exe`, `WinDivert64.sys` == маркеру/манифесту.
3. Нет pending reboot (`PendingFileRenameOperations`, CBS) и нет расхождения
   `windivert`.
4. Если служба была запущена до обновления — после попытки старта (до 60 с,
   повтор с backoff) она `RUNNING`; иначе исход `Failed`/`RebootRequired`, маркер
   сохраняется.
5. Маркер очищается только при полном успехе; иначе — actionable-текст
   («перезагрузка» / «служба не запустилась» / «файлы не совпали»).
6. Журнал содержит версию, три хэша, состояние службы, код `msiexec`.

## 6. Тест-кейсы

| ID | Сценарий | Ожидание |
|---|---|---|
| R1-01 | Манифест без блока `windows`, отзывает ключ | отзыв сохранён; UI «обновлений нет»; после рестарта отзыв на месте |
| R1-02 | `revoked:true` + `revoked_keys` | отзыв сохранён до отказа; после рестарта предупреждение сохраняется |
| R1-03 | Манифест отзывает ключ, версия не новее | отзыв сохранён, установки нет |
| R1-04 | Отзыв, затем перезапуск процесса | `revoked_keys`/`revocation_sequence` прочитаны; манифест без отзыва отвергнут `UPD_KEY_REVOKED` |
| R1-05 | Ошибка записи состояния (ACL/DPAPI) | `UPD_STATE`, установка запрещена, чтение работает |
| R1-06 | Android: отзыв, затем `am force-stop` | отзыв сохранён (DataStore), свидетель не обязателен |
| R2-01 | `1602` отмена, затем повторный check | тот же манифест принят (равенство seq+sha), установка доступна |
| R2-02 | `1618` занято, затем повтор | принят, без `UPD_SEQUENCE` |
| R2-03 | `1603`, затем повтор | принят; повторная установка разрешена |
| R2-04 | Повтор после перезапуска приложения | принят (состояние сохранено) |
| R2-05 | Равный `sequence`, другой SHA-256 | `UPD_SEQUENCE_CONFLICT`, установки нет |
| R2-06 | Меньший `sequence` | `UPD_SEQUENCE`, установки нет |
| R2-07 | Больший `sequence` | обычный путь |
| R2-08 | Повтор с другим SHA-256 артефакта | `UPD_HASH`/`UPD_SEQUENCE_CONFLICT`, файл удалён |
| R3-01 | Каталог с owner `Users` | `UPD_DIR_UNTRUSTED`, ни загрузки, ни установки |
| R3-02 | DACL даёт `Users` запись | `UPD_DIR_UNTRUSTED` |
| R3-03 | Junction/symlink в пути | `UPD_DIR_UNTRUSTED` |
| R3-04 | Каталог отсутствует | создан с protected SDDL, проверки 1–6 пройдены |
| R3-05 | Ошибка `SetAccessControl` | fail-closed, установка не начинается |
| R3-06 | Подмена файла между проверкой и `msiexec` | `UPD_DIR_UNTRUSTED`/`UPD_HASH` |
| R3-07 | `3010` до handshake | маркер сохранён, UI «требуется перезагрузка», успеха нет |
| R3-08 | После перезагрузки версия/хэши совпали, служба `RUNNING` | успех, маркер очищен |
| R3-09 | Служба не стартовала | не успех; маркер сохранён; текст про службу |
| R3-10 | Хэш `windivert` не совпал | «туннель недоступен до перезагрузки», успеха нет |

## 7. Чек-лист Developer

1. **Разделить верификацию на два шага:** `VerifyAuthentic` (envelope →
   подписи → canonical → схема → канал → время) и `VerifyPolicy` (sequence с
   правилом R2, отзыв, применимость). Координатор: `Authentic` →
   `RecordRevocation` → `Policy`. Фасад `Verify` сохранить для тестов.
2. **`IUpdateStateStore.RecordRevocation(channel, revocationSequence, revokedKeys,
   revokedReleases)`** — отдельный монотонный метод; вызывать сразу после
   `VerifyAuthentic` на обоих платформах, до любых early-return.
3. **Windows `UpdateVerifier`:** вычислить `manifestSha256` до проверки
   последовательности; равенство разрешать только при совпадении SHA-256;
   новый код `UPD_SEQUENCE_CONFLICT` (+ текст в `UpdateTexts`).
4. **Android `UpdateVerifier.verify`:** добавить `lastManifestSha256`; та же
   матрица; `UpdateStateStore.write` — равенство только при совпадении SHA-256.
5. **`TrustedDirectory`** (Windows): owner/DACL/protected/reparse/проба записи;
   бросать `UPD_DIR_UNTRUSTED`; использовать для `UpdatesRoot`, `BackupRoot`,
   staging, маркера и файла пакета; повторная проверка перед `msiexec`.
6. **Маркер:** не удалять при `0`/`3010`/`1603` до handshake; удалять только при
   `1602`/`1618`.
7. **`UpdateRecovery`:** включить состояние службы в критерий успеха (п. R3.7);
   повторный старт службы с backoff; отдельный текст «служба не запустилась».
8. **Тесты:** добавить кейсы §6 в `MIGA Agent/tests/UpdaterTests.cs` и
   `miga_android/app/src/test/.../UpdateVerifierTest.kt` (+ `UpdateStateStore`
   unit-тесты); отдельный VM-прогон для R3-01…R3-10.
9. **Логи:** `revocation saved seq=… revoked_keys=…`, `retry allowed seq=… sha=…`,
   `retry conflict seq=… saved=… candidate=…`, `trusted dir ok/untrusted SDDL=…`.
10. **Отчёт:** сценарий, версии, `PASS/FAIL/BLOCKED`, ссылка на лог
    (`RELEASE_COMPATIBILITY.md` п. 5).

## 8. Проверка финального коммита (PASS/FAIL)

**Коммит не создан:** в этой сессии sandbox запрещает запись в `.git` (проба
`New-Item .git\__dsh_probe` → «Отказано в доступе»; `git add` → `index.lock:
Permission denied`), эскалация недоступна. Файл лежит в рабочем дереве как
untracked. Зафиксировать нужно командой:

```powershell
git add pult-artifacts/update-implementation/ARCH-A-REVOCATION.md
git commit -m "stage1: unified revocation, retry and trusted-dir security rules" `
  -- pult-artifacts/update-implementation/ARCH-A-REVOCATION.md
```

Предварительный вердикт по исходникам `3f7721f` (для updater-кода идентичны
`5fffdec`; не финальный коммит):

| Пункт | Критерий | 3f7721f | Доказательство |
|---|---|---|---|
| R1 | отзыв пишется до early-return и переживает рестарт | **FAIL** | запись только в `Updater/UpdateCoordinator.cs:127` и `update/UpdateCoordinator.kt:210`; early-return «нет обновлений» — `UpdateCoordinator.cs:86-92`, `UpdateCoordinator.kt:160-163`; `revoked:true` бросает до записи — `UpdateVerifier.cs:88-89`, `UpdateVerifier.kt:145` |
| R2 | равенство `seq`+`sha` разрешено, конфликт запрещён | **FAIL** | `payload.Sequence <= state.Sequence` → `UPD_SEQUENCE` (`UpdateVerifier.cs:76-78`, `UpdateVerifier.kt:57`); `sequence` пишется до установки, поэтому повтор после `1602`/`1618` отвергается |
| R3 | owner/DACL/reparse/проба, fail-closed | **FAIL** | `HardenDirectory` только `Warn` (`UpdateStateStore.cs:290-318`), owner/DACL не перечитываются, пробы записи нет; staging создаётся обычным `Directory.CreateDirectory` (`UpdateDownload.cs:161-162`) |
| R3.5–R3.7 | `3010` не успех, маркер сохранён, служба в критериях | **FAIL** | маркер удаляется при `ExitedEarly`, включая `0`/`3010` (`UpdateInstaller.cs:238-247`); состояние службы не входит в успех (`UpdateRecovery.cs:47-60,79,95-110`) |
| Тесты | кейсы §6 присутствуют и проходят | **FAIL** | в `Updater/tests/UpdaterTests.cs` и `update/UpdateVerifierTest.kt` есть только одиночные replay/expired/revoked; кейсов R1-01…R3-10 нет |

Повторная проверка после финального коммита разработчика: заполнить эту таблицу
по фактическому коду и добавить ссылки на логи прогонов (§6).

