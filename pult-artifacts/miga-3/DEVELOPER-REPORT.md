# MIGA-3 — отчёт разработчика

Исправления R1–R4 и актуальная матрица проверок описаны в [отчёте повторного ревью](REWORK-REPORT.md). Ниже сохранены результаты первого прохода.

Проверенный исходный коммит `09233f45645497f9413b072ca333147f1ab6ccf6`, дерево `54e003ccaa8c8ce847f157f80c93260053a15005`,
база MIGA-2 `674c853c4e34f0c8cc6d05e3c81aba106325f6ed`. Точный SHA checkout указан в [candidate.txt](evidence/candidate.txt).
Итоговый коммит отчёта добавляет документы и доказательства. Проверенные исходники остаются в указанном дереве.

## Сборки и автоматические проверки

Сборщик завершил 19 проверок с `exit 0`. [results.json](evidence/results.json), [SHA256SUMS](evidence/SHA256SUMS).

- .NET manifest tools 82/82, Python verifier 22/22, VPS mirror 25/25. Windows updater 85 кейсов, Invitation и ClientUi прошли. SDK .NET 10.0.402. У Agent/Admin/tests 29/10/3 предупреждения и 0 ошибок.
- Android Gradle 9.6.0, JDK 17. Чистый `:app:testDebugUnitTest` завершился `BUILD SUCCESSFUL` и `exit 0`. До исправления тот же Gradle падал на удалении длинного пути. Отдельно прошла очистка readonly-класса с путём 430 символов в Windows PowerShell 5.1. Заведомо несуществующая задача вернула исходный `exit 1`.
- WiX 7.0.0. Синтетические MSI, установка персонализированного свойства по контракту, VerifyPackage, миграция компонентов и 28 проверок правил CA прошли. [MSI contract](evidence/verifypackage-contract.json), [upgrade](evidence/verifypackage-upgrade.json).
- Publisher → mirror → HTTPS прошёл. SHA-256 отдаваемого манифеста совпал с подписанным. Локальная статическая страница проверена в трёх состояниях. [Publisher/mirror](evidence/publisher-mirror-e2e.json).
- Linux Server 1.3.0.8 собран по portable профилю Debian 11 x86-64, glibc 2.31, GCC 12.3.0, static OpenSSL 3.5.9. Входы Linux идентичны между сборочным `748f11aa493b091edfcc7370e05a6d3b957799c2` и проверенным исходным SHA. ELF SHA-256 `45725601641fc87718238e073b9669ed297864a5f243b6037ca45a68b454e95b`. Admin bundle `50e0ce5ed8904298a7e9f50af1b04be2e4c5de85c349387d684923955b182088`, сверены 25 файлов и хеш архива. [Linux build](evidence/linux-build.txt), [admin bundle](evidence/admin-bundle.json).
- Полный QA MSI 1.3.40 x64 неподписанный, SHA-256 `88767F247DBF76E979D0EAFE7D0D78EBBE99FB5A0249D3FCB3D7CF2918EF035F`. Собран из `32c752774b083d5164b678b60ef779a8d7fb5fe8`. До проверенного `09233f4` менялись комментарий про высоту, очистка и сборщик evidence. VerifyPackage сверил 506 файлов. Private System.Text.Json.dll 10.0.16 имеет SHA-256 `E80AFB8C02BE74BED4BF51616FD1E796E516823D77CC58261F8727C06624D675`, наблюдался тот же файл в установленном MSI. При выпуске используйте существующий `-DotNetRuntimeVersion 10.0.16`: значение по умолчанию в WiX остаётся 10.0.14. В NuGet сохраняется предупреждение NU1510, NU1903 для Agent ушло. [VerifyPackage QA MSI](evidence/msi-qa-verify.json), [бюллетень Microsoft](https://github.com/dotnet/runtime/security/advisories/GHSA-jhxf-6qff-p2jg).

## Живые прогоны

| Пункт | Статус | Наблюдение и доказательство |
| --- | --- | --- |
| Windows полный MSI 1.3.40 | PASS для установки и удаления | В офлайн linked clone `MIGA3-QA-Linked-20261212` установщик завершился 0, Agent запустился, снят private runtime SHA; при удалении исчезли служба и выбор источника. Версия ядра гостя 10.0.26100.9974 подтверждена отдельно. В исходном снимке API и реестр возвращали 26300. [Windows JSON](evidence/windows-msi-live.json) |
| Windows 1.3.35→1.3.40 и 1.3.36→1.3.40 | PASS для обновления, повтора и удаления | На обеих базах install/upgrade/repeat завершились 0; синтетический документ с профилем, правилом и именованным списком сохранился побайтово в том же пути. Явный выбор источника сохранён до удаления. MigaClient до и после `Stopped`. Хеши обеих QA-баз указаны в [Windows JSON](evidence/windows-msi-live.json) |
| Windows персонализированный MSI, adoption installer seed | PASS | MSI 1.3.40 с baked origin, SHA-256 `C38BC741B4DE434FA1276ED0C4D3C2FFCD6BEA056E760C83D702DF162BF56F12`. До установки отсутствовали seed и явный выбор. После install exit 0 присутствовал seed, при запуске Agent появился `installer-adopted`. Реально загруженная System.Text.Json.dll совпала с private runtime 10.0.16. После uninstall exit 0 оба ключа отсутствуют. Предварительный прогон общего MSI с параметром командной строки не подтвердил adoption. [Персонализированный MSI](evidence/windows-personalized-seed.json) |
| Windows W-UI-01, D5, D9 и откат | BLOCKED | Живой signed offer, фактический 3010/перезагрузка, Narrator, сбой и восстанавливающий откат не проверены. В офлайн VM отсутствует доверенный тестовый манифест для штатной сборки. |
| Android vc29→vc30, adoption и debug-восстановление | PASS для QA | API 34 / x86_64 / 420 dpi; `1.3.40-qa-qa`. vc29 из `674c853`, vc30 из `09233f4`, один QA signer. SHA-256 источника DataStore и маркер adoption проверены до и после upgrade. Обычный downgrade отклонён с `INSTALL_FAILED_VERSION_DOWNGRADE`; QA debug `adb install -r -d` вернул vc29 с тем же SHA настроек, затем восстановлен vc30. [APK JSON](evidence/android-apk-live.json), [dumpsys](evidence/vc30-after-dumpsys.txt) |
| Android D14 / P2-2 в фазе проверки, HTTP 503 | PASS для наблюдавшихся состояний | AVD использовал одноразовый CA в mount namespace zygote и ADB reverse до localhost. Неизвестный ключ и битая подпись показали отказ с действием «Проверить сейчас» и сохранили адрес. Два 503, включая «Повторить», записаны по прежнему пути v2. 404/410 и отказ TLS также наблюдались. [Сценарии](evidence/http-cases.json), [HTTPS журнал](evidence/android-https-requests.log), [ошибка подписи](evidence/09-bad-signature.png) |
| Android D11, P2-2 до/после передачи установщику, TalkBack | BLOCKED | Доверенный успешный offer, отзыв и откат sequence для нативной сборки с отдельным QA keyring и реальный отказ установщика не проходили вживую. Продуктовые якоря доверия и PackageInstaller не менялись. |
| Совместимость работающего туннеля и форматов | BLOCKED для живой сетевой проверки | Проведены локальные проверки миграции и установки. Профиль/правила/списки в работающем Windows/Android↔Linux туннеле, старые приглашения и смена версии по отдельности ждут стенда, с фактически работающим VPN. |
| D17/D18/D20 и D19 на VPS владельца | BLOCKED | Локальные VPS mirror/page и signed publisher→mirror прошли. Для живой админки, публикации, журнала, отключения сайта и возврата прежних SHA нужен отдельный обратимый контур. VPS владельца не использовался. |

На Android использованы QA APK `org.miga.android` с тестовым origin. SHA-256 vc29
`011BB74CDABAD651F3F7FBD3AD3FB9FF0B12A7554EB187F61B6DC2055296693E`,
vc30 `599115AA99C45F54C14733A5ADF0715AD5B68C4EED7450A9A620DDD928EFC49F`,
сертификата подписи `db4dc29faf9e8468785d32a0ad345b711ddfa7a679218e357898d2223810f484`.

## Статус блоков

| Блок | Статус | Итог |
| --- | --- | --- |
| 0. Решения | PASS | Клиентские тексты согласованы по UI_ACCEPTANCE, админские по DESIGNER-UX. Неопределённый прогресс и отмена ожидания D18 без смены RPC; метка «Важное обновление» скрыта до mandatory. Ротация QA и исторические сырые логи вынесены в отдельную работу. |
| 1. Бухгалтерия и evidence | PASS для сохранившихся материалов | 13 исторических коммитов MIGA-2, три сборки на принятом SHA, 29 отобранных файлов UI и манифест. Несуществующие в предоставленном архиве исторические dumpsys, Android «до» и кадр UpToDate отмечены в [манифесте](../miga-2/ui-acceptance/MANIFEST.md). |
| 2. Инструменты | PASS | Gradle exit 0, повторная очистка длинных и readonly-путей, чистый provenance, WiX obj изолированы, ELF и admin bundle верифицированы. |
| 3. Доверие клиентов | BLOCKED в части живых сценариев | Живая Android проверка отказов и 503 подтверждена; оставшиеся строки выше. |
| 4. Установочная матрица | BLOCKED для полного восстановления Windows | Windows QA install/upgrade/repeat/uninstall, adoption персонализированного seed и Android QA upgrade/отладочное восстановление прошли. Штатный Windows rollback и ветка с работающим туннелем остаются открыты. |
| 5. VPS владельца | BLOCKED | Без обратимого QA контура. |
| 6. Отчёт и handoff | PASS | Сводка, привязанные материалы, [примечания](RELEASE-NOTES.md) и [инструкция](CLEANUP.md) зафиксированы. |

## Передача

Стенды в отдельном контуре. В Windows linked clone сеть отключена, кандидат удалён по матрице.
Шара `MIGA3Input` доступна гостю только для чтения. В ней находятся `base-1335.msi`, `base-1336.msi`,
`candidate.msi`, `candidate-personalized.msi` и гостевые сценарии `guest-matrix-r3.ps1` и `guest-seed.ps1`. `MIGA3Output` служит только для QA JSON.
Исходная VM и физический Android остаются вне прогона.

На `Miga3Api34` установлен QA APK vc30 после подтверждённого восстановления. Использовались ADB server
порт 5038 и serial `emulator-5570`. Пакеты, сырые протоколы и одноразовый TLS-контур лежат
в выделенном каталоге артефактов текущей задачи. Test keyring и закрытые ключи исключены из Git.
