# Именованные списки маршрутизации — техническая спецификация

Ветка: `feature/named-lists`, база `faf6fef`. Макеты: `ui-concepts/lists-mode.html` (A1–A14, N1–N2, W1–W13),
`ui-concepts/lists-composition.html` (01–10). Документ описывает только то, что есть в коде и утверждено моделью.
Ссылки даны как `файл:строка` по состоянию базы; строки — точки встраивания, а не готовый патч.

**Статус 1.3.34.** Режим именованных списков и библиотека входят в релиз; обмен настройками v2 со списками
отложен до 1.3.35 (раздел 2.5). Всё, что ниже относится к v2, — проект следующей версии и в приёмку 1.3.34
не входит.

---

## 0. Решения, которые нужно подтвердить до старта

Макеты расходятся с утверждённой моделью в четырёх местах (0.1–0.4); 0.5–0.6 — уточнения, которых в макетах нет.
Ниже — решение по умолчанию; если заказчик настаивает на макете, меняется объём работ (указан в скобках).

| № | Расхождение | Решение по умолчанию | Цена альтернативы |
|---|---|---|---|
| 0.1 | A5/02/04/07/08/10: элемент, уже лежащий в другом списке, «перейдёт сюда» при сохранении | Дубли между списками разрешены (модель, п.5). Показываем владельца как справку, ничего не переносим. Текст: «уже в «Берлин» · дубль допустим» (формулировка W6: «Совпадения с другими списками допустимы — проверим при включении») | Автоперенос при сохранении: +2 дня, ломает п.5 и делает проверку при сохранении непроверяемой |
| 0.2 | 04/07/10: при пересечении диапазонов «Берлин» теряет пересекающуюся часть (вычитание) | Не реализуем: пересечения без равенства остаются, конфликт блокирует включение/сохранение (модель, п.5–6) | Вычитание диапазонов: +4 дня, новый движок правил, регресс обычного режима |
| 0.3 | 04/07: группировка по /8, сортировка «по размеру», фильтр «только пересечения», drag&drop | В поставку не входят; список сортируется по значению, ошибки и владельцы показываются | +2 дня UI на платформу |
| 0.4 | 04/07: флаги «не выпускать напрямую» | В модели нет; не реализуем | +3 дня, меняет семантику маршрутизации |
| 0.5 | Android: «до 1000 на категорию» в форме списка, но основной документ тоже держит 1000 | На список ≤1000; объединение **включённых** списков ≤1000 на категорию (иначе документ не кодируется). Лимит проверяется при сохранении списка и при компиляции | Разрешить >1000: невозможно без смены версии `SavedSettings`, старый APK упадёт |
| 0.6 | Windows: сервер выключен (`enabled=false`), список на него привязан | Список считается «Действует», но правила не применяются; состояние строки — «Сервер отключён». В проверке конфликтов участвует (консервативно) | Исключать выключенные серверы: появится четвёртая точка проверки при включении сервера |

---

## 1. Модель данных

### 1.1 Термины и инварианты

- **Список** — `{id, name, serverId?, enabled, entries}`; `entries = apps + ipv4 + ipv6 + domains`.
- **Привязка** — `{listId, serverId, enabled}`. Так как привязка одна, она хранится полями самого списка:
  `listId = list.id`, `serverId = list.serverId`, `enabled = list.enabled`. Отдельной сущности и отдельного
  массива привязок нет — это исключает вторую привязку по построению.
- **Активная конфигурация** — маршрутизация, которую видит служба: в обычном режиме это правила основного
  документа, в режиме списков — скомпилированное объединение, записанное в тот же основной документ.
- **Неактивный набор** — правила обычного режима, снятые при включении списков; лежат в документе списков.
- **Режим** — `ORDINARY | LISTS`; хранится в документе списков, не в основном документе.

Инварианты (проверяются тестами):

1. `INV-1` Любая сборка читает основной документ и получает актуальную маршрутизацию; формат `SavedSettings`/`config.json`
   не меняет версию.
2. `INV-2` В режиме списков основной документ всегда содержит скомпилированное объединение включённых и привязанных списков.
3. `INV-3` Выключенный список не компилируется, не участвует в проверке пересечений и не занимает лимит.
4. `INV-4` Внутри списка точные дубли схлопываются при сохранении; пересечения без равенства сохраняются.
5. `INV-5` Пересечение включённых списков на разных серверах запрещено в трёх точках и при компиляции.
6. `INV-6` IPv6 хранится в составе, но не попадает ни в одно правило и ни в одну проверку пересечений.
7. `INV-7` Переключение режима полностью меняет маршрутизацию; неактивный набор сохраняется без потерь.
8. `INV-8` Старый APK/Agent/служба продолжают работать: читают обычные правила и не падают на неизвестных данных.

Поля `ipv6` нет ни в основном документе, ни в `servers[].redirect_*`: оно хранится только в библиотеке списков
и не участвует в маршрутизации.

### 1.2 Android

**Основной документ не трогаем.** `SavedSettings` остаётся schema 6 (`SettingsRepository.kt:38-54`), кодировщик
`SettingsCodec` (`:106-240`) не меняется. В режиме списков меняется только *содержимое* полей
`assignments / ipv4Rules / domainRules / captureMode / dnsProfileId` — на скомпилированное объединение.

**Документ списков** — отдельный ключ `routing_lists` в том же DataStore-файле `miga_settings`
(`AndroidStores.kt:21`). Отдельный ключ, а не отдельный файл, выбран сознательно: оба документа пишутся одним
атомарным `DataStore.edit`, поэтому состояние «списки применены, основной документ — нет» невозможно. Старый APK
этот ключ не читает и не удаляет; схема основного документа не меняется, падения на версии нет.

Добавить в `SettingsStore` (`SettingsRepository.kt:91-94`) метод `suspend fun writeBoth(document: String,
full: FullPreferences, routing: String?)`. Он **абстрактный**, а не с дефолтом: молчаливый дефолт «не сохранить
routing» опаснее правки трёх фейков. Реализации: `DataStoreSettings` (`AndroidStores.kt:38-56`) — один `edit`
с ключами `document`, `full_*`, `routing_lists` (атомарно оба документа); тестовые фейки
`SettingsRepositoryTest:249-265`, `SettingsMigrationTest:85-99`, `UserPackageTest:11-25` — сохраняют третий
документ в памяти. `StoredSettings` (`:83-89`) получает `routing: String? = null` третьим полем (дефолт сохраняет
существующие конструкторы); `DataStoreSettings.read()` заполняет его из ключа `routing_lists`.

Конструктор `SettingsRepository` (`:242-246`) не меняется. Репозиторий держит `private var library: RoutingLists`,
инициализирует его в `load()`, а каждая операция со списками перечитывает `stored.routing` (источник истины),
обновляет память и пишет оба документа только через `writeBoth`. `snapshot()` использует память; в продакшене
`load()` всегда вызывается до любых операций (`MigaViewModel.kt:29-33`).

**Обязательно:** все существующие записи основного документа заменяются на `writeBoth(..., routing = encode(library))`,
иначе миграция/сохранение профиля молча удалит библиотеку списков: `load():255`, `saveProfile:305`,
`renameProfile:344`, `deleteProfile:375`, `mutate:627`, `applyPackage:607`. Читать `routing` нужно из того же
`StoredSettings`, что и `document`, и возвращать его без изменений, если операция не трогает списки.

Все новые операции — под существующим `mutex` (`SettingsRepository.kt:247`), иначе гонка с `snapshot()`,
`applyPackage` и параллельной правкой. `ListConflictException` наследует `IllegalArgumentException`, чтобы
существующий `MigaViewModel.safeMessage` (`MigaViewModel.kt:35-40`) показал текст конфликта как есть.
`deleteProfile(id, cascade = false)` (`:365-382`) в режиме списков дополнительно требует отсутствия привязок:
иначе проверка «Remove rules before deleting this profile» сработает на скомпилированных правилах.

`routing_lists` — Base64 от бинарного документа (тот же приём, что `SettingsCodec`). Формат (big-endian
`DataOutputStream`, как в `SettingsCodec.encode`):

| Поле | Тип | Ограничение |
|---|---|---|
| `schemaVersion` | Int | `1` |
| `mode` | UTF | `ORDINARY` / `LISTS` |
| `seeded` | Boolean | засевание выполнялось |
| `listCount` | Int | `0..100` |
| для каждого списка: `id` | UTF | канонический UUID, уникален |
| `name` | UTF | 1..80, без управляющих символов |
| `hasServer` + `serverId` | Boolean + UTF | `serverId` — `ServerProfile.id` |
| `enabled` | Boolean | |
| `apps` | Int + UTF[] | ≤1000, канонический Android-пакет |
| `ipv4` | Int + UTF[] | ≤1000, `Ipv4Interval.normalize` |
| `ipv6` | Int + UTF[] | ≤1000, канонический IPv6/CIDR |
| `domains` | Int + UTF[] | ≤1000, `DomainNames.pattern` |
| `ordinary.assignmentCount` | Int | `0..1000` |
| `ordinary.assignments[]` | UTF package + UTF profileId | |
| `ordinary.ipv4Count` | Int | `0..1000` |
| `ordinary.ipv4[]` | UTF id + UTF profileId + UTF expression | канонические, UUID |
| `ordinary.domainCount` | Int | `0..1000` |
| `ordinary.domains[]` | UTF id + UTF profileId + UTF pattern | |

Проверки декодера: размер ≤1 000 000 байт, `available()==0` в конце, все id — канонические UUID, `serverId`
либо отсутствует, либо указывает на профиль (если id не найден — висячая привязка, состояние «Сервер недоступен»),
массивы без дублей после нормализации. Ошибка — `SettingsCorrupt("Списки маршрутов повреждены. Данные не изменены.")`,
основной документ не перезаписывается.

Kotlin-модель — новый файл `app/src/main/kotlin/org/miga/android/RoutingLists.kt`:

- `enum class RoutesMode { ORDINARY, LISTS }`
- `data class ListEntries(apps: List<String>, ipv4: List<String>, ipv6: List<String>, domains: List<String>)`
- `data class NamedList(id, name, serverId: String?, enabled: Boolean, entries: ListEntries)`
- `data class OrdinaryRoutes(assignments: Map<String,String>, ipv4: List<SavedIpv4Rule>, domains: List<SavedDomainRule>)`
- `data class RoutingLists(schemaVersion = 1, mode = ORDINARY, seeded = false, lists = emptyList(), ordinary = OrdinaryRoutes())`
- `object RoutingListsCodec { fun encode(...): String; fun decode(raw: String?): RoutingLists }`
- `object RoutingListsCompiler { fun compile(saved: SavedSettings, library: RoutingLists): CompiledRoutes; fun seed(saved: SavedSettings): RoutingLists; fun conflicts(...); fun contribution(list, profiles): ListEntries }`
- `data class CompiledRoutes(assignments: Map<String,String>, ipv4: List<SavedIpv4Rule>, domains: List<SavedDomainRule>)`
- `internal fun SavedSettings.withCompiledRoutes(compiled): SavedSettings` — подставляет поля, считает `captureMode`
  и `dnsProfileId`; вызывает `SettingsCodec.validate` перед возвратом.

Хранилище: `androidx.datastore.preferences` уже подключён (`AndroidStores.kt:1-19`), новых зависимостей нет.

### 1.3 Windows

Основной документ — `config.json` службы, модель `ClientConfig` (`MIGA Agent/Models/ClientConfig.cs:11-44`).
Скомпилированные правила живут там же, где сейчас: `servers[].redirect_processes / redirect_ips / redirect_domains`
(`Models/ServerEntry.cs:44-51`). Добавляется **корневой объект** `routing_lists` — рядом с compiled-правилами,
как требует модель.

```json
{
  "protocol": 2,
  "routing_mode": "split",
  "primary_profile_id": "…",
  "servers": [ { "profile_id": "…", "redirect_processes": ["chatgpt.exe"], "redirect_ips": ["104.18.32.0-104.18.32.255"], "redirect_domains": ["openai.com"] } ],
  "routing_lists": {
    "version": 1,
    "enabled": true,
    "seeded": true,
    "lists": [
      { "id": "…uuid…", "name": "openai-work", "server": "vpn:6b1c…", "enabled": true,
        "apps": ["chatgpt.exe"], "ipv4": ["104.18.32.0-104.18.32.255"], "ipv6": ["2001:db8::/32"],
        "domains": ["openai.com", "*.oaistatic.com"] }
    ],
    "ordinary": [
      { "server": "vpn:6b1c…", "apps": [], "ipv4": ["203.0.113.7"], "domains": [] }
    ]
  }
}
```

- `lists[].server` — ключ привязки `"vpn:" + ProfileId` (32 hex). `SharedId` на ключ не влияет. Строки без
  `ProfileId` (ожидают приглашение) привязывать нельзя. Две строки с одинаковым `ProfileId` — ошибка
  валидации режима списков: «Один VPN-доступ используется в нескольких подключениях. Удалите дубликаты».
- `ordinary[].server` — **другой** ключ, `RoutingListsCompiler.RuleKey(entry)` (бывший
  `MainViewModel.RuleProfileKey`): `shared:` / `vpn:` / `placeholder:` по строке конфига. Обычные правила
  принадлежат строке, а не VPN-доступу, поэтому их нельзя ключевать по `ProfileId`. Обе схемы согласованы:
  `DetachServer`/`RemapServer` вызываются с обоими ключами (списки и `Ordinary`), компилятор ищет строку списка
  через `"vpn:" + ProfileId`, а `Ordinary` восстанавливает через `RuleKey`.
- `routing_lists` отсутствует, пока режим ни разу не включали: старые конфиги остаются байт-в-байт прежними
  (`JsonIgnoreCondition.WhenWritingNull`).
- Файл черновика `config.json.draft.json` (`MainViewModel.Drafts.cs:22,27`) получает поле `Lists` —
  полный `RoutingListsDocument`; старый Agent просто проигнорирует неизвестное поле при чтении
  (System.Text.Json по умолчанию), новый читает и восстанавливает черновик.

Классы — новый файл `MIGA Agent/Models/RoutingListsDocument.cs`:

- `RoutingListsDocument { int Version = 1; bool Enabled; bool Seeded; List<RouteList> Lists; List<OrdinaryRules> Ordinary; }`
- `RouteList { string Id; string Name; string? Server; bool Enabled; List<string> Apps; List<string> Ipv4; List<string> Ipv6; List<string> Domains; }`
- `OrdinaryRules { string Server; List<string> Apps; List<string> Ipv4; List<string> Domains; }`

`ClientConfig` (`Models/ClientConfig.cs:42-43`) получает `[JsonPropertyName("routing_lists")]
[JsonIgnore(Condition = WhenWritingNull)] public RoutingListsDocument? RoutingLists { get; set; }` последним
свойством — порядок сериализации существующих полей не меняется.

### 1.4 Совместимость со старыми сборками

| Сборка | Что видит | Поведение |
|---|---|---|
| Старый APK, режим списков | скомпилированные правила в schema 6 | Полная работа: просмотр, правка, удаление, запуск. Ключ `routing_lists` не читает. После его правок новый APK при загрузке с неактивной сессией заменяет основной документ компиляцией списков и пишет «Маршруты изменены другой версией MIGA и заменены списками.»; при активной сессии правка не применяется и будет заменена при следующей загрузке |
| Старый Agent, режим списков | `servers[].redirect_*`, `routing_mode` | Открывает конфиг и показывает скомпилированные правила по серверам. При **любой записи** конфигурации его модель не содержит `routing_lists`, поэтому поле исчезает из файла; маршруты `redirect_*` сохраняются. Подробнее — абзац ниже |
| Старая служба, режим списков | `config.json` | Игнорирует `routing_lists`, применяет `redirect_*`; конфиг не переписывает, служба не падает |
| Новый Agent/APK, обычный режим | как раньше | Ни одного упоминания списков в UI. Ключ `routing_lists` может оставаться в документе, если режим уже включали: библиотека сохраняется, на маршрутизацию не влияет |
| Старый клиент получает v2 `.miga` | `version != 1` | В 1.3.34 v2 не создаётся (2.5). При появлении в 1.3.35 старый клиент отклонит файл существующей ошибкой «Некорректный или неподдерживаемый пользовательский пакет MIGA»; данные не меняются |
| Новый клиент получает v1 `.miga` в режиме списков | `version == 1` | Отказ с текстом «Файл содержит правила обычного режима. Включите обычный режим, чтобы импортировать его»; данные не меняются |
| Новый клиент, обычный режим, v1-экспорт при непустой библиотеке | файл без `lists` | Файл переносит только обычные настройки и правила; библиотека остаётся на устройстве. UI предупреждает перед сохранением (2.5) |

**Ограничение старого Agent (сборка 1.3.32).** Новый `config.json` содержит корневой объект `routing_lists`.
Старый Agent читает его без ошибки: `System.Text.Json` по умолчанию игнорирует неизвестные свойства. Но в его
модели `ClientConfig` такого свойства нет, поэтому любая запись конфигурации — добавление или удаление профиля,
применение настроек — сериализует документ без `routing_lists`. Скомпилированные правила `servers[].redirect_*`
при этом сохраняются, и маршрутизация не меняется, однако библиотека списков и признак режима теряются. Новый
Agent после такой записи видит обычный режим; повторное включение списков засеет их из текущих правил
(раздел 3.1), то есть исходное разбиение на списки не восстановится. Старая служба конфиг не переписывает,
поэтому одна замена службы библиотеку не теряет.

### 1.5 Хранение: основной документ и библиотека

Обычные правила и библиотека списков — два независимых набора данных: на Android это два ключа DataStore,
на Windows — правила в `servers` и отдельный корневой объект `routing_lists` в том же `config.json`. В самих
правилах (`assignments/ipv4Rules/domainRules` и `servers[].redirect_*`) нет полей библиотеки — только
скомпилированный результат.

| | Android | Windows |
|---|---|---|
| Основной документ | `SavedSettings`, schema 6, ключ `document` в DataStore `miga_settings` (`SettingsRepository.kt:38-39`, `AndroidStores.kt:39-48`) | `config.json`, `protocol: 2`; правила — `servers[].redirect_*` (`ClientConfig.cs:13-14`, `ClientConfigCodec.cs:94-114`) |
| Библиотека | отдельный ключ `routing_lists` того же DataStore (`AndroidStores.kt:43`), бинарный документ schema 1 в Base64 (`RoutingLists.kt:42-48,231-235`) | корневой объект `routing_lists` (`ClientConfig.cs:45-47`, `RoutingListsDocument.cs:6-26`) |
| Запись | один `DataStore.edit` внутри `writeBoth` (`AndroidStores.kt:51-59`); и обычные сохранения, и операции списков пишут оба документа одной транзакцией (`SettingsRepository.kt:967-978`) | один файл: `ClientConfigService.SaveAsync` сериализует `ClientConfig` целиком (`ClientConfigService.cs:16-20,141`); компиляция и библиотека попадают в него вместе |
| Схема | `SettingsCodec` читает версии 1..6, текущая — `schemaVersion = 6` (`SettingsRepository.kt:38-39,163-164,214`) | `protocol: 2`, схема `routing_lists.version = 1` (`ClientConfigCodec.cs:34-37,186-193`) |

Следствия: старый APK читает основной документ и не знает о библиотеке; повреждённая библиотека не мешает
открыть основной документ — VPN работает по его маршрутам (`SettingsRepository.kt:279-320`); в обычном режиме
ключ `routing_lists` может присутствовать, если режим уже включали, и на маршрутизацию не влияет.

---

## 2. Компиляция

### 2.1 Android

Точки входа:

1. **Запись зеркала.** Каждая мутация списков в `SettingsRepository` (новый блок после `deleteDomainRule`,
   `SettingsRepository.kt:543`) вызывает `RoutingListsCompiler.compile` и пишет оба документа одним
   `writeBoth(encode(compiled), stored.full, encode(library))`. Если компиляция бросает — не пишется ничего.
2. **`snapshot()`** (`SettingsRepository.kt:632-673`) — единственная точка, откуда правила попадают в службу.
   В начале метода:

   ```
   val base = source ?: settingsStore.read().decode()
   val saved = if (library.mode == LISTS) base.withCompiledRoutes(compile(base, library)) else base
   ```

   Дальше существующая логика не меняется: `full.enabled` (`:634-640`), `captureMode` (`:642-643`), проверки
   приложений/приглашений (`:644-661`), `SessionSettings` (`:662-672`). Компиляция в `snapshot()` нужна, потому что
   `source` может быть копией (`MainActivity.kt:155-156`) и потому что основной документ мог быть изменён старой
   сборкой — служба всегда получает свежую компиляцию.

Алгоритм `RoutingListsCompiler.compile(saved, library)`:

1. Отобрать `active = lists.filter { it.enabled && it.serverId != null && saved.profiles.any { p -> p.id == it.serverId } }`.
2. Проверить `INV-5` по всем `active` (раздел 4) и лимиты: `apps/ipv4/domains` объединения ≤1000 каждое, списков ≤100,
   имя 1..80, элементы канонические.
3. Обойти `active`, отсортированные по `id`, внутри — элементы, отсортированные по канонической строке:
   - `apps`: `LinkedHashMap<String, String>`; если пакет уже есть у другого `serverId` — это конфликт (уже
     отловлен в п.2), иначе `check(owner == serverId)`.
   - `ipv4`: ключ `Ipv4Interval.parse`; точное равенство удаляется (`distinct` по интервалу); владелец — первый
     по порядку, при другом владельце — `check`.
   - `domains`: ключ `DomainNames.pattern`; точное равенство удаляется; при другом владельце — `check`.
   - `ipv6` не участвует.
4. Идентификаторы правил — детерминированные, чтобы компиляция была байт-стабильной (у `assignments` id нет):
   `UUID.nameUUIDFromBytes("miga-list/<listId>/ipv4/<normalized>")` и
   `UUID.nameUUIDFromBytes("miga-list/<listId>/domain/<pattern>")`. Формат id проходит `SettingsCodec.validate`
   (`:183-185`).
5. Собрать `SavedSettings.withCompiledRoutes(...)`: `assignments`, `ipv4Rules`, `domainRules`, `dnsProfileId`
   (`used.sorted().firstOrNull()`, как в `editRules:453-454`), `captureMode = ASSIGNED_APPS`, если нет ipv4/domain,
   иначе `PUBLIC_IPV4_RULES`. `profiles`, `activeProfileId`, `full` не меняются.
6. `SettingsCodec.validate(result)` — финальный шлюз со всеми существующими инвариантами
   (`:199-239`: уникальность интервалов, отсутствие пересечений между профилями, каноничность домена).

Что дедуплицируется: только точные равенства (`apps` — по строке, `ipv4` — по нормализованному интервалу,
`domains` — по каноническому шаблону) в пределах объединения включённых списков. Пересечения без равенства
остаются: если оба списка на одном сервере, это один `profileId` и `StaticIpv4RuleSet`/`DomainRuleSet` их допускают
(`StaticIpv4Rules.kt:71-76`, `DomainRules.kt:45-55`); если на разных — компиляция уже упала на п.2.

Порядок и детерминизм: списки сортируются по `id`, элементы — по канонической строке; `SettingsCodec.encode`
сортирует `assignments` по имени (`:125`). Это даёт стабильный Base64 и golden-тест.

Удаление профиля (`deleteProfile:365-382`) в режиме списков: `lists.map { if (it.serverId == id) it.copy(serverId = null) }`,
`ordinary` без правил этого профиля, затем `compile` + `writeBoth`. Иначе правила исчезнут из зеркала, а привязка
останется «висячей» без объяснения пользователю.

### 2.2 Windows

Точка входа — **отдельный компилятор в Agent**, не служба: служба не должна знать про библиотеку, а старые
сборки не должны требовать обновления.

- `MIGA Agent/Services/RoutingListsCompiler.cs` (новый):
  - `Compile(ClientConfig config, RoutingListsDocument library, RoutingListsDocument? applied)` — правила строк:
    - `library.Enabled == true`: сбрасывает и заново заполняет `RedirectProcesses / RedirectIps / RedirectDomains`
      каждой `ServerEntry` объединением включённых и привязанных списков;
    - `library.Enabled == false && applied?.Enabled == true` (выключение режима): восстанавливает `Ordinary`
      в `redirect_*` по ключам `RuleProfileKey`; строки без записи в `Ordinary` остаются без правил — это
      отброшенные правила удалённого сервера;
    - `library.Enabled == false && applied?.Enabled != true` (обычный режим всё время): `redirect_*` не трогает,
      источник — вкладки.
  - `Validate(ClientConfig config, RoutingListsDocument library)` — схема, лимиты, привязки, пересечения
    (пересечения — только при `Enabled == true`).
  - `Seed(ClientConfig config)` — раздел 3.
  - `Conflicts(library, rows)` / `ConflictsFor(library, listId, rows)`.
  - `DetachServer(library, key)` / `RemapServer(library, oldKey, newKey)` — правят и `lists[].server`, и
    `ordinary[].server`; иначе после удаления/замены приглашения в `Ordinary` остаются правила старого ключа.
  - `SameList(a, b)` / `IsPending(library, applied, id)`.
  - `Contribution(list)`.
- Вызов: `MainViewModel.CaptureClientConfig` (`MainViewModel.cs:371-387`) после сборки `Servers`:
  `RoutingListsCompiler.Compile(config, listsSnapshot, _effectiveConfig?.RoutingLists)`; затем
  `ClientConfigCodec.Validate` вызывается внутри `ClientConfigService.SaveAsync` (`ClientConfigService.cs:140`).
- **Метаданные не должны терять библиотеку.** `SaveClientConfigAsync` (`MainViewModel.cs:346-369`) вызывается при
  добавлении/импорте/удалении профиля и пишет конфиг без участия `CommitPreparedConfigurationAsync`. Он обязан
  вызывать `CaptureClientConfig(useDraftLists: false)` (библиотека = применённая) и в
  `KeepEffectiveRulesAndOptions` (`MainViewModel.Drafts.cs:241-253`) копировать `active.RoutingLists` в
  `intended.RoutingLists`; иначе первое же добавление сервера удалит `routing_lists` из файла.
- **Черновик.** `ClientDraft` (`MainViewModel.Drafts.cs:24-30`) получает `RoutingListsDocument? Lists`;
  `BuildPreparedDraft` (`:48-77`) кладёт черновик библиотеки, если он отличается от применённой, и `IsEmpty`
  учитывает его; `RestorePreparedDraft` (`:162-219`) восстанавливает VM; `RebaseExternalOptions` (`:268-297`)
  включает `routing_lists` в `WithoutOptions` (внешнее изменение библиотеки — ошибка, а не тихая перезапись).
- **Синхронизация вкладок после Apply.** `CommitPreparedConfigurationAsync` (`:354-360`) после успешной записи
  вызывает новый `SyncTabsFromConfig(desired)`: под `_editingRoutingBatch = true` заменяет `RedirectProcesses /
  RedirectIps / RedirectDomains` каждой вкладки значениями из записанного конфига. Иначе после выключения режима
  (или перезапуска) обычный экран маршрутизации покажет скомпилированные правила списков вместо обычных.
- Применение: `CommitPreparedConfigurationAsync` (`MainViewModel.Drafts.cs:299-362`) — единственная точка записи;
  она уже делает compare-and-swap по ревизии (`:318`) и откат при неудачном reload (`:335-351`). Один файл —
  компиляция и библиотека пишутся атомарно (`ClientConfigService.cs:138-184`).

Нормализация при компиляции (переиспользовать, не писать заново):

| Тип | Функция | Результат в `redirect_*` |
|---|---|---|
| Процессы | `RoutingRuleInput.Normalize(RedirectKind.Process, value)` (`RoutingRuleInput.cs:21-24`) | нижний регистр, `.exe`, без пути, дедуп `OrdinalIgnoreCase` |
| IPv4 | `RoutingRuleInput.NormalizeIp` (`:26-44`) + `Ipv4Range.ToString()` (`UserPackageCodec.cs:241`) | `a.b.c.d` или `a.b.c.d-a.b.c.d`; CIDR разворачивается в диапазон; дедуп по `Ipv4Range` |
| Домены | `UserPackageCodec.Domain` (`:172-185`) | нижний регистр, IDN → punycode, маска `*.`; дедуп `Ordinal` |
| IPv6 | `RoutingRuleInput` новый `NormalizeIpv6` | никуда: хранится в `ipv6`, не компилируется |

Лимиты: `ClientConfigCodec.MaxRuleCount = 10 000` (`ClientConfigCodec.cs:9`) на тип **на сервер**. Компилятор
бросает `InvalidDataException` с текстом «На сервере «X» больше 10 000 правил типа «Домены». Сократите списки.»
и не пишет файл. Общий лимит списков — 100, имя 1..80, элементов на список ≤10 000 на тип.

Финальный шлюз — существующий `ClientConfigCodec.Validate` (`ClientConfigCodec.cs:82-117`): он уже проверяет
`redirect_*` на синтаксис, размер и `RequiresInvitation`; расширяется проверкой `routing_lists` (раздел 1.3).
Схема, лимиты и привязки проверяются всегда; пересечения между списками — только при `Enabled == true`
(иначе черновик нельзя было бы сохранить в промежуточном состоянии). `InvalidDataException` — чтобы сообщение
поймали существующие обработчики `SaveAndApplyConfigurationAsync` (`MainViewModel.cs:445-450`) и импорта.
Старые конфиги без ключа валидируются как раньше.

### 2.3 Служба: fail-closed при загрузке

**Android.** Новый код не нужен: `MigaVpnService.createEngine` (`MigaVpnService.kt:353-357`) конструирует
`StaticIpv4RuleSet` и `DomainRuleSet`, которые бросают на пересечении разных профилей; исключение валит
`install()` (`:215-240`) и VPN не поднимается. Тест должен это зафиксировать, а не переписывать.

**Windows.** `ConfigManager::Load` (`miga_client/src/ConfigManager.cpp:135-256`) читает неизвестные корневые ключи
молча, поэтому старые службы новый конфиг примут. Новую проверку добавляем **только при наличии
`routing_lists.enabled == true`**, чтобы не изменить поведение обычных конфигов и не сломать существующий
`RoutingIndexTests.cpp` (его фикстура намеренно содержит пересекающиеся диапазоны разных серверов и должна
загружаться).

- после разбора `servers` и до проверки `routing_mode` (`ConfigManager.cpp:217-232`) разобрать
  `config["routing_lists"]`: объект, `enabled` — boolean; иначе `config_invalid reason=routing_lists_shape`, `return false`;
- если `enabled` и `!invitationsPending` — проверить отсутствие пересечений между **включёнными** серверами по
  уже разобранным `ServerConfig`:
  - процессы: точное совпадение (уже в нижнем регистре, `ParseProcessRules:40-41`);
  - IPv4: пересечение `staticIPRule.ipRanges` (после `Normalize:92`);
  - домены: `domainRules` / `wildcardDomainSuffixes` — взаимное покрытие (`ServerConfig::IsDomainRedirect:10-28`
    плюс проверка «wildcard A покрывает exact B»);
  - при любом пересечении — `config_invalid reason=routing_lists_conflict`, `return false`.
- helper — новый `static bool RoutingRulesConflict(const vector<ServerConfig>&)` в `ConfigManager.cpp` (рядом с
  `ParseDomainRules:96`); заголовок `miga_client/include/ConfigManager.h` не меняется, helper внутренний.

Это защита от испорченного/отредактированного файла; компилятор Agent гарантирует отсутствие пересечений.

### 2.4 Что во что компилируется

| Список (поле) | Android | Windows |
|---|---|---|
| `apps` | `SavedSettings.assignments[package] = profileId` | `servers[i].redirect_processes` |
| `ipv4` | `SavedSettings.ipv4Rules` (`StaticIpv4Rule`) | `servers[i].redirect_ips` |
| `domains` | `SavedSettings.domainRules` (`DomainRule`) | `servers[i].redirect_domains` |
| `ipv6` | никуда | никуда |
| `enabled=false` | не участвует | не участвует |
| `serverId=null` / висячая привязка | не участвует | не участвует |
| `captureMode` Android | производная: есть ipv4/domain → `PUBLIC_IPV4_RULES`, иначе `ASSIGNED_APPS` (существующая формула `snapshot:642-643`) | не применимо |

`routing_mode`/`primary_profile_id`/`full_routing_profile_id` и `FullPreferences` не меняются: полный режим
приостанавливает списки, а не удаляет их.

### 2.5 Обмен настройками (v1; v2 отложен до 1.3.35)

**Состояние 1.3.34.** Переносимый формат остаётся v1 (`format: miga-user`, `version: 1`): только обычные
настройки и правила, без библиотеки списков. Формат v2 с корневым `lists` в 1.3.34 не реализован, не создаётся
ни одной платформой и не входит в приёмку. Оба кодека принимают только `version == 1`; файл с `version: 2`
отклоняется существующей ошибкой «Некорректный или неподдерживаемый пользовательский пакет MIGA»
(`miga_android/app/src/main/kotlin/org/miga/android/UserPackage.kt:51-52,94-96`,
`MIGA Agent/Services/UserPackageCodec.cs:41-42,226`).

| Режим | Экспорт настроек | Импорт настроек |
|---|---|---|
| Списки включены | Кнопка «Поделиться настройками» скрыта (Windows, `MainWindow.xaml.cs:145-154`) или недоступна (Android, `PackageActions.kt:229`); на экране обмена — «Импорт и экспорт настроек в режиме списков появятся позже. Приглашения и доступ работают.» (`MainWindow.xaml:483-485`, `PackageActions.kt:217`). Прямой вызов отказывает: «Экспорт списков пока не поддерживается. Включите обычный режим.» (`RoutingListsCompiler.cs:37-38`, `RoutingLists.kt:213`) | Отказ: «Файл содержит правила обычного режима. Включите обычный режим, чтобы импортировать его.» (`RoutingListsCompiler.cs:35-36`, `RoutingLists.kt:211-212`, `SettingsRepository.kt:1100-1115`, `UserPackageExchange.cs:95-98`); данные не меняются. Приглашения и доступ продолжают работать |
| Списки выключены, библиотека пуста или отсутствует | v1 работает как раньше | v1 работает как раньше |
| Списки выключены, библиотека непуста | v1 переносит только обычные настройки; библиотека в файл не попадает. UI предупреждает: Android — «Файл перенесёт только обычные настройки. Именованные списки останутся на этом устройстве.» (`RoutingLists.kt:218-219`, диалог `PackageActions.kt:340-349`); Windows — диалог «Экспорт без именованных списков» (`ListsDialogs.cs:46-70`, вызов `PackageExchangeWindow.cs:352-356`) | v1 применяется как раньше; библиотека остаётся на устройстве без изменений (`SettingsRepository.kt:1110-1135`; Windows копирует `RoutingLists` в `after`, `UserPackageExchange.cs:104`) |

- В режиме списков обмен настройками сознательно недоступен: без формата v2 переносить списки нечем, а отдавать
  скомпилированные правила под видом обычных — значит соврать о режиме. Это ограничение релиза, а не дефект.
- v1 в обычном режиме при непустой библиотеке — единственный доступный перенос; предупреждение показывается
  до диалога сохранения, отмена не создаёт файл.
- Лимит v1 — 1 МиБ и 1000 элементов на тип (существующие проверки `UserPackage.kt:24,76-77`);
  лимиты библиотеки — разделы 2.2 и 6.1.

**Отложенный проект v2 (1.3.35).** `version: 2` с необязательным корневым `lists`; правило «формат соответствует
активному режиму»; `ipv6` переносится и не маршрутизируется на приёмнике; лимиты — 100 списков, 1000 элементов
на тип, файл ≤1 МиБ. Проект формата (в 1.3.34 не реализован):

```json
{ "format": "miga-user", "version": 2, "platform": "android",
  "servers": [ { "id": "…", "name": "Амстердам", "host": "203.0.113.10", "ports": [12000,12005],
                 "apps": [], "ipv4": [], "domains": [] } ],
  "lists": [ { "id": "…uuid…", "name": "openai-work", "server": "…id строки…", "enabled": true,
               "apps": ["com.openai.chatgpt"], "ipv4": ["104.18.32.0/24"], "ipv6": ["2001:db8::/32"],
               "domains": ["openai.com"] } ],
  "routing": { "primary": "…id строки…", "split": true } }
```

Фикстура `user-package-v2-lists.json` из 1.3.34 удалена вместе с линком в `ClientUiTests.csproj`: формат v2 в
этом релизе не реализован, а мёртвая фикстура создавала ложное впечатление готового обмена. При реализации
v2 в 1.3.35 её нужно добавить заново вместе с тестами (раздел 6.4).

---

## 3. Первое включение и переключение режима

### 3.1 Засевание (первое включение, `seeded == false`)

Обе платформы: один список на каждый сервер с действующим доступом (`requiresInvitation == false`),
**имя = имя сервера**, привязка = этот сервер, `enabled = true`, если у сервера есть хотя бы одно правило,
иначе `enabled = false` (пустой список не должен показывать «Действует»). Профили, ожидающие приглашение, в
списки не попадают: их правила остаются в `Ordinary` и вернутся при выключении режима. Состав — текущие правила
этого сервера. `id` детерминированный:
Android `UUID.nameUUIDFromBytes("miga-list/seed/<profileId>")`, Windows `UserPackageCodec.StableId("miga-list/seed/" + key)`.

- Android: `assignments.filterValues { it == p.id }.keys` → `apps`; `ipv4Rules.filter { profileId == p.id }` → `ipv4`;
  `domainRules` → `domains`; профили с `requiresInvitation` отфильтрованы (`RoutingLists.kt:485-501`).
- Windows: строки `_effectiveConfig` (применённого `config.json`, не вкладок) — `RedirectProcesses / RedirectIps /
  RedirectDomains`; привязка — `"vpn:" + ProfileId`, ключ записи в `Ordinary` — `RuleProfileKey(entry)`. Строки
  без `ProfileId` и строки с `RequiresInvitation` пропускаются: привязать их нельзя, а служба при ожидающем
  приглашении всё равно отключает пересылку; их правила сохраняются в `Ordinary` и вернутся при выключении режима
  (`RoutingListsCompiler.cs:142-166`).

Свойства засевания: `sameRoutes(before, after)` истинно — сразу после включения трафик не меняется. Это
обязательный тест и пункт приёмки.

### 3.2 Включение режима

**Android — одна транзакция** (`SettingsRepository.switchRoutesMode(LISTS)`):

1. `stored = settingsStore.read()`, `saved = stored.decode()`.
2. `updated = if (library.seeded) library.copy(mode = LISTS, ordinary = snapshotOf(saved)) else seed(saved).copy(seeded = true, mode = LISTS, ordinary = snapshotOf(saved))`.
   `snapshotOf(saved)` — `assignments/ipv4Rules/domainRules` текущего основного документа.
3. `compiled = compile(saved, updated)` (при засевании не может упасть: обычный документ уже прошёл `validate`).
4. `writeBoth(encode(saved.withCompiledRoutes(compiled)), stored.full, encode(updated))` — атомарно.
5. `mutableSettings`/`lists` обновляются в ViewModel.

Разрешено при активном VPN: как `editRules` (`SettingsRepository.kt:403`, `allowDuringSession = true`). В силу
вступает после «Применить изменения» (`MainActivity.reconfigure`, `:141-181`); при ошибке служба откатывает
прежний TUN (`MigaVpnService.replace:94-118`).

**Windows — черновик + Apply.** Переключатель в настройках меняет `RoutingListsDocument.Enabled` в черновике
(`RoutingListsViewModel`), список засевается сразу в черновик (чтобы экран списков был не пустым). `Ordinary`
снимается с **применённого** `config.json` (не с вкладок), иначе неприменённые правки обычных правил молча
попали бы в неактивный набор. `Apply` (`ApplyConfigurationCommand` → `CommitPreparedConfigurationAsync`)
компилирует и пишет один `config.json`. До Apply конфиг и служба не меняются; «не применено» показывается на
каждом затронутом списке.

Подтверждение (обе платформы, точные тексты):

- Включение: «Включить маршруты по спискам?» / «Текущие правила станут списками — по одному на сервер. Обычные
  правила сохранятся и вернутся при выключении режима.» Кнопки «Включить» / «Отмена».
- Если есть неприменённые правки обычных правил: Android — «Неприменённые изменения правил будут отброшены.»
  (`MigaApp.kt:466-478`); Windows — «Неприменённые изменения обычных правил будут отброшены: они не попадут
  в списки.» (`MainWindow.xaml.cs:101-107`).
- Выключение: «Выключить маршруты по спискам?» / «Вернутся правила по серверам. Списки сохранятся.»
  Кнопки «Выключить» / «Отмена».

### 3.3 Обратное переключение

`ORDINARY`:

- Android, одна транзакция: `library.ordinary` разворачивается в основной документ
  (`assignments/ipv4Rules/domainRules`, `profiles` фильтруются по существующим), `mode = ORDINARY`, библиотека
  списков сохраняется целиком (`lists`, `seeded`), `writeBoth(...)`. Если восстановленные правила не проходят
  `SettingsCodec.validate` (например, профиль удалён старой сборкой), операция отменяется с ошибкой и ничего не
  пишет.
- Windows: `Enabled = false` в черновике; `Compile` восстанавливает `redirect_*` из `Ordinary` по ключам
  `RuleProfileKey` (при отсутствии строки — правила этой строки отбрасываются), потому что после перезапуска
  в режиме списков вкладки содержат скомпилированные правила, а не обычные. Apply пишет файл и перезагружает
  службу (`RoutingListsCompiler.cs:58-71`).

**Что видит пользователь при выключении.**

- Диалог из 3.2: «Выключить маршруты по спискам?» / «Вернутся правила по серверам. Списки сохранятся.»;
  кнопки «Выключить» / «Отмена». Отмена не меняет ни режим, ни документ.
- Android: транзакция выполняется сразу; при включённом VPN маршрутизация меняется после «Применить изменения»
  (`MigaApp.kt:320-334`), до этого на «Туннеле» видно «Есть неприменённые изменения». Если восстановленный
  набор не проходит `SettingsCodec.validate` (например, профиль удалён старой сборкой), показывается ошибка,
  документ не меняется (`SettingsRepository.kt:697-714`).
- Windows: выключение меняет только черновик; пока не нажат «Применить изменения», `config.json` и служба
  работают по спискам. Если в черновике есть неприменённые правки списков, добавляется «Неприменённые изменения
  списков не попадут в конфигурацию: вернутся обычные правила по серверам. Сами списки сохранятся в библиотеке.»
  (`MainWindow.xaml.cs:101-107`).
- После применения действуют правила по серверам; библиотека сохраняется целиком (`lists`, `seeded`,
  `mode = ORDINARY`) и видна при повторном включении; засевание не повторяется (3.4).

Свойство: маршрутизация после выключения равна маршрутизации до первого включения, если обычные правила не
менялись. Это тест и пункт приёмки.

### 3.4 Повторное включение

`seeded == true` → засевание не повторяется, обычные правила заново снимаются в `ordinary` (могли измениться
в обычном режиме, в том числе старой сборкой), библиотека компилируется как есть. Удаление всех списков и
повторное включение даёт пустой экран A8/W8, а не засевание.

### 3.5 Прерванная запись и правки старой сборкой

- Android: собственные записи атомарны, «полуприменённого» режима нет. Единственный источник расхождения —
  старая сборка, изменившая основной документ. В `SettingsRepository.load()` (`:248-258`) после декодирования:
  если `mode == LISTS` — `expected = runCatching { compile(saved, lists) }`; если `expected != saved` и сессия не
  активна — `writeBoth(expected, stored.full, encode(lists))` и уведомление «Маршруты изменены другой версией MIGA
  и заменены списками.» `load()` возвращает именно скомпилированный `SavedSettings`, иначе UI покажет старые правила.
  Если компиляция не прошла — документ не трогаем, `snapshot()` упадёт с понятной ошибкой (fail-closed), список
  можно исправить в UI.
- Windows: сравнение `_effectiveConfig` с диском уже есть (`RebaseExternalOptions:268-297`). `routing_lists`
  включается в `WithoutOptions` (`:287-296`), поэтому внешнее изменение библиотеки даёт
  «Действующая конфигурация изменилась. Откройте MIGA заново. Черновик сохранён.».

---

## 4. Проверки пересечений

### 4.1 Правило

Конфликт — только между **включёнными** списками, у обоих есть сервер, серверы **разные**, и составы пересекаются.
Внутри одного сервера пересечения разрешены. Выключенный или непривязанный список не конфликтует ни с чем.
IPv6 не участвует. Полный режим проверку не отменяет (списки приостановлены, но включатся обратно).

Виды пересечения:

- `apps` — точное равенство (Android — с учётом регистра, Windows — `OrdinalIgnoreCase`);
- `ipv4` — пересечение интервалов, не только равенство (`Ipv4Interval.overlaps`, `Ipv4Range.Overlaps`);
- `domains` — `DomainNames.overlap` / `UserPackageCodec.DomainsOverlap` (маска покрывает точный домен и чужие маски).

### 4.2 Пять шлюзов

| # | Точка | Android | Windows |
|---|---|---|---|
| 1 | Включение списка | `SettingsRepository.setListEnabled` (новый, после `:543`), проверка по текущей библиотеке | `RoutingListsViewModel.SetEnabled(id, true)` → `ConflictsFor` |
| 2 | Смена сервера включённого списка | `SettingsRepository.setListServer` (новый) | `RoutingListsViewModel.SetServer(id, key)` |
| 3 | Сохранение содержимого включённого списка | `addListEntries` / `replaceListHosts` (новые) | `RouteListWindow` → `MainViewModel.AddListEntries/ReplaceListEntries` |
| 4 | Компиляция | `RoutingListsCompiler.compile`, п.2 | `RoutingListsCompiler.Compile`, вызов из `CaptureClientConfig:371` |
| 5 | Служба при загрузке | `MigaVpnService.createEngine:353-357` (существующий fail-closed) | `ConfigManager::Load:135-256`, новый helper |

Проверки 1–3 возвращают не исключение, а структуру `ListConflict` — UI показывает диалог с тремя выходами.
Проверка 4 бросает `ListConflictException`/`InvalidDataException`: это последний рубеж.

Переиспользовать (не дублировать):

- Android: `Ipv4Interval.parse/normalize/overlaps` (`StaticIpv4Rules.kt:10-57`), `DomainNames.pattern/overlap`
  (`DomainRules.kt:8-38`), `ruleKey` (`RouteOwners.kt:6-11`), regex пакета (вынести
  `internal fun androidPackage(value): String?` из `SettingsRepository.kt:413,466,476,212` в `RoutingLists.kt`
  и переиспользовать в обоих местах), `SettingsCodec.validate` (`:199-239`).
- Windows: `RoutingRuleInput.Normalize` (`RoutingRuleInput.cs:10-19`), `ClientConfigCodec.IsValidIpRule/TryReadIpv4`
  (`:119-138`), `Ipv4Range.TryParse/Overlaps` (`UserPackageCodec.cs:229-282`), `UserPackageCodec.DomainsOverlap`
  (`:187-195`) и `Domain` (`:172-185`).

### 4.3 Алгоритм и сложность

Нельзя делать O(n²) по элементам: на Windows 10 000 правил на тип. Для пары списков:

- `apps`: построить `HashSet` из одного, пройти второй — O(n).
- `ipv4`: нормализовать интервалы каждого списка, отсортировать по `first`, слить пересекающиеся внутри списка,
  затем слияние двух отсортированных массивов — O(n log n). Пересечение фиксируется для каждой пары диапазонов
  (для текста диалога достаточно первых трёх).
- `domains`: `HashSet` точных имён + список масок. Для каждого шаблона проверять точное совпадение, себя в чужом
  наборе и цепочку суффиксов (разбиение по точкам) — O(n · меток).

Проверки 1–3 считают конфликты только для одного списка против остальных включённых (O(k · n log n), k ≤ 100).
Компиляция проверяет все пары включённых (≤4950 пар) теми же функциями; на 10 000 правил это единицы миллисекунд,
но тест на производительность обязателен (раздел 6).

### 4.4 Тексты

**Диалог включения/смены сервера.** Android A7, Windows W7:

- Заголовок: «Список нельзя включить» (для смены сервера — «Список нельзя переключить»).
- Тело: «На «<сервер списка>» список «<список>» пересекается с «<другой список>» → <сервер другого>: <N> общих
  элементов. Один элемент не может идти сразу на два сервера.»
- Примеры (до 3): `openai.com · chat.openai.com · 104.18.32.0/24`; если больше — «и ещё N».
- Если конфликтов с несколькими списками: «Ещё пересечения: «X» → «Y».» одной строкой.

Действия и подписи — дословно из A7/W7:

| Действие | Android (A7) | Windows (W7) |
|---|---|---|
| Сменить сервер | «Сменить сервер на «Амстердам»» + «тогда списки идут на один сервер и не мешают друг другу» | «Сменить сервер на «Амстердам» — списки идут на один сервер» |
| Выключить другой | «Выключить «openai-work»» + «он останется, но перестанет действовать» | «Выключить «openai-work» — останется, но перестанет действовать» |
| Убрать общие элементы | «Убрать 3 общих элемента из этого списка» + «они останутся в «openai-work»» | «Убрать 3 общих элемента из этого списка — останутся в «openai-work»» |
| Отмена | «Отмена» | «Список останется выключенным» + «Отмена» |

**Конфликт при сохранении состава.** «Состав не сохранён» / «В списке «<X>» есть элементы, которые уже идут через
«<сервер>» в списке «<Y>»: <примеры>. Один элемент не может идти сразу на два сервера.» Действия:
«Убрать совпадающие элементы» / «Отмена».

**Пересечения без равенства** (диапазоны/маски, не совпадающие точно): третье действие недоступно, вместо него
строка «Пересекающиеся диапазоны нельзя разделить автоматически — измените состав вручную.»

### 4.5 Что делают разрешения

Каждое разрешение — **одна атомарная операция** (Android — одна запись `writeBoth`, Windows — одно изменение
черновика), иначе после первого изменения останется несогласованное состояние:

- «Сменить сервер» = `setListServer(id, other.serverId, enable = true)` — привязка к серверу другого списка и
  включение в одной операции.
- «Выключить другой» = `setListEnabled(other.id, false)` + `setListEnabled(id, true)` в одной операции.
- «Убрать общие элементы» = вычесть из **этого** списка элементы, точно совпадающие с другим списком (по
  нормализованным ключам), и включить/сохранить.
- Для сохранения состава — `addListEntries(id, values, skipConflicting = true)`: отбрасываются только те вводимые
  элементы, что пересекаются с другими включёнными списками на других серверах; остальные добавляются. При
  не-точных пересечениях операция не выполняется и показывается текст из 4.4.

После разрешения проверка повторяется: конфликтов может быть несколько, диалог показывается снова для следующего.

---

## 5. Интерфейс

Основной принцип: раздел маршрутов целиком принадлежит активному режиму. В обычном режиме ни одного упоминания
списков (строки, меню, счётчики, импорт/экспорт, туннель). Тексты — дословно из кадров, кроме перечисленных в 5.4–5.5.

### 5.1 Android — экраны и точки входа

Все новые экраны — `app/src/main/kotlin/org/miga/android/ListsScreens.kt` (новый файл). Точки входа — `MigaApp.kt`.

| Экран | Кадр | Вход | Куда встраивать |
|---|---|---|---|
| Строка режима в настройках | A1 | Настройки | `MigaApp.kt:382-423`, после блока «Соединение» (`:386-398`): `VariantRow("Маршруты по спискам", detail)`, detail = «Выключено» + пояснение / «Включено · раздел „Маршруты“ показывает только списки, настройки по серверам сохранены» |
| Экран «Списки» | A3, N1 | нижняя навигация «Маршруты» при `mode == LISTS` | `MigaApp.kt:355-381`, ветка `if (lists.mode == LISTS) RoutingListsScreen(...)` вместо `SimpleRoutes/RoutesScreen`; заголовок «Списки» + «＋» (contentDescription «Новый список»), без шестерёнки |
| Пусто: списков нет | A8 | экран списков | `RoutingListsScreen`, состояние `lists.isEmpty()` |
| Пусто: серверов нет | A9 | экран списков | `MigaApp.kt:358-361`, в режиме списков тексты A9 |
| Лист сервера | A4 | тап по строке «Сервер … ▾» | `ModalBottomSheet` в `ListsScreens.kt`: радио, «свободно / N общих элементов с «X»», «Без сервера — список сохранится, но действовать не будет», «Готово» |
| Меню строки | A6 | «⋮» | `DropdownMenu`: «Добавить элементы…», «Редактировать список…», «Очистить список», «Переименовать», «Удалить список» |
| Состав списка | A5 | тап по строке/«Состав ›»/«Добавить элементы…» | `Editor.LIST` (добавить в enum `MigaApp.kt:57`), состояние `editingListId` рядом с `:113`; ветка перед `:231`: `editor == Editor.LIST -> ListCompositionScreen(...)`; нижняя навигация скрывается сама (`:163`) |
| Замена состава | A11 | «Редактировать список…» | диалог в `ListsScreens.kt`: multiline-поле с текущими адресами и доменами, разбор «удалить/добавить», «Проверить замену» |
| Удаление | A12 | «Удалить список» | `AlertDialog`, тексты A12 |
| Переименование | A13 | «Переименовать» | `AlertDialog` с полем |
| Конфликт | A7 | включение/смена сервера/сохранение | `AlertDialog` с тремя действиями (4.4) |
| Туннель | A14 | Туннель | `HomeRouting.kt:28-44`: при `mode == LISTS` вместо «Основной профиль» — строка «Списки · 1 из 3 действует» → `Page.ROUTES`; тумблер (`:45-58`) остаётся; в полном режиме снова выбор сервера |
| Обмен | A10 | Обмен | `PackageActions.kt:217`: в режиме списков — «Импорт и экспорт настроек в режиме списков появятся позже. Приглашения и доступ работают.», кнопка «Поделиться настройками» недоступна (`:229`); выбор списков для v2 — 1.3.35 (2.5) |
| Полоса применения | A3 | экран списков | `ListsScreens.kt`: «Есть неприменённые изменения · Применить» (вызов `onReconfigure(null)`), в чистом состоянии «Применено в HH:mm» |

Переиспользовать существующие элементы, а не копировать: `VariantRow`/`VariantPanel` (`VariantB.kt:44-91`),
`RouteAppIcon`, `Header`/`BackArrow` (`MigaApp.kt:485-506`), `RuleTransferDialog`-стиль. В `SimpleRoutes.kt`
поднять видимость `RouteCategories:217-226`, `RuleChoice:296-305`, `SelectionButtons:285-294` до `internal` и
вынести диалог выбора приложений (`:177-201`) в `internal @Composable fun AppPickerDialog(...)`, чтобы состав
использовал тот же пикер (с фильтрами «Все доступные / Назначенные» из кадра 05).

Связка с ViewModel: `MigaViewModel` (`MigaViewModel.kt:19-33,164-177`) получает
`val lists: StateFlow<RoutingLists?>`; `change(...)` после успешной операции кладёт в него `repository.library`.
Методы-обёртки повторяют существующий шаблон `change { ... }`: `switchRoutesMode`, `createList`, `renameList`,
`deleteList`, `setListEnabled(id, enabled, fix)`, `setListServer(id, serverId, fix)`, `addListEntries(id, tab,
values, skipConflicting)`, `removeListEntries`, `replaceListHosts`, `clearList`. `MigaApp` собирает
`val lists by model.lists.collectAsStateWithLifecycle()` и передаёт снимок в `RoutingListsScreen`,
`ListCompositionScreen` и `HomeRouting`; сигнатура `MigaViewModel.snapshot` (`:179-180`) не меняется.

Модель экрана состава (composition.html — источник правды): чипы «Домены / Адреса / Приложения» (порядок кадра),
счётчики, поиск, строки с чекбоксами, поле ввода с построчным разбором, «Добавить», панель выбора
(«Правила · в списке N, выбрано M», «Выбрать все», «Снять выделение», «Удалить выбранные (N)», «Удалить все
правила этого типа (N)»), «Заменить состав…», «До 1000 элементов на категорию», строка приоритета
`stringResource(R.string.route_priority)` (`strings.xml:27`). Группа «Недоступно N» — из `catalog.apps`
(«не установлено на этом устройстве — правило сохранится», «Удалить из списка»); подсказка общего UID —
`assignedUidProfiles`-логика (`SessionSettings.kt:8-19`) или существующая строка `shared_uid_conflict`.

### 5.2 Windows — экраны и точки входа

| Экран | Кадр | Вход | Куда встраивать |
|---|---|---|---|
| Строка режима | W1 | Настройки | `MainWindow.xaml:481-493`, первый пункт карточки: «Маршруты по спискам» + detail W1 |
| Таблица списков | W3, N1-аналог | «Маршрутизация» при `ListsMode` | `MainWindow.xaml:480`: обернуть в `Grid x:Name="RoutesHost"`, внутрь `views:RoutingEditor x:Name="RoutesPanel"` и новый `views:RoutingListsView x:Name="ListsPanel"`; в `MainWindow.xaml.cs:68-95` показывать по режиму |
| Пусто | W8 | таблица | `RoutingListsView` |
| Сервер в строке | W4, W5 | ComboBox в колонке «Сервер» | `RoutingListsView.xaml.cs`: editable ComboBox, фильтрация по вводу, «Совпадение: N», последний пункт «+ Добавить сервер…» (открывает существующий `AddVpnServer_Click`) |
| Состав | W6 | «Изменить»/«Добавить элементы…» | новый `Views/RouteListWindow.xaml(.cs)` — две колонки, как `RoutingEditor.xaml:36-80`; без выбора сервера; вкладки/чипы типов, счётчики, те же кнопки, что W6. «Процессы и приложения…» — существующий список процессов (вынести `ReadRunningProcessNames` из `RoutingAssignmentsWindow.xaml.cs:89-120` в `Services/ProcessNames.cs`), «Выбрать .exe…» — `OpenFileDialog`, «Выбрать из назначенных…» — новый пикер значений из всех списков с владельцем (выбор добавляет дубль, модель п.5) |
| Меню строки | W10 | «⋮» | `ContextMenu` в `RoutingListsView.xaml.cs`: «Добавить элементы…», «Редактировать список…», «Очистить список», «Переименовать…», «Удалить список…» |
| Конфликт | W7 | включение/смена сервера/сохранение | новый `Views/Dialogs/RouteListConflictWindow.xaml(.cs)` с тремя действиями (4.4); `IDialogService` не расширять |
| Удаление | W11 | «Удалить список…» | `IDialogService.ShowYesNo` с многострочным текстом W11 |
| Переименование/создание | A13-аналог | меню/«Новый список» | `IDialogService.ShowInputDialog` (`IDialogService.cs:48`) |
| Замена состава | W12 | «Редактировать список…» | окно с multiline-полем, предпросмотром «удалить/добавить», «Заменить состав» |
| Туннель | W13 | Туннель | `MainWindow.xaml:400-408`: `HomeProfileBox` скрывать при списках, показывать строку «Маршруты по спискам · 3 списка · 1 действует»; тумблер и `HomeApplyButton` (`:406-415`) остаются |
| Обмен | W9 | Обмен | `MainWindow.xaml:483-485`: `ListsExchangeNote` с текстом «Импорт и экспорт настроек в режиме списков появятся позже. Приглашения и доступ работают.»; кнопка «Поделиться настройками» скрыта при списках (`MainWindow.xaml.cs:145-154`). Выбор списков для v2 — 1.3.35 (2.5) |
| «Есть изменения» в маршрутизации | W2 | «Маршрутизация» | над `RoutesHost` `TextBlock` с видимостью `HasPreparedChanges`, текст «Есть изменения. Примените их в Туннеле.» |

`RoutingEditor` в обычном режиме не меняется: счётчик «Правила · в списке N, выбрано M», «Снять выделение» и
«Удалить все (N)» уже есть (`RoutingEditor.xaml.cs:123-137`), требование W2 выполнено.

Связка с моделью: `MainViewModel` получает свойство `RoutingListsViewModel Lists` (новый partial
`ViewModels/MainViewModel.RoutingLists.cs` или отдельный `RoutingListsViewModel.cs`), которое хранит черновик
библиотеки, применённую библиотеку и состояние строк. Изменения VM вызывают `PersistPreparedDraft()`,
`RecalculateConflicts()` (для обычных подсказок) и `OnPropertyChanged(nameof(HasPreparedChanges))`; `MainWindow`
показывает `RoutesPanel`/`ListsPanel` по `Lists.IsEnabled`. `HasPreparedChanges` (`MainViewModel.Drafts.cs:235-236`)
обязан учитывать черновик списков, и `PersistPreparedDraft` (`:126-160`) — поднимать его PropertyChanged, иначе
полоса «Есть неприменённые изменения» не появится.

### 5.3 Состояние применения

- Android: `saved` (зеркало) уже содержит скомпилированные правила. «Есть неприменённые изменения» — существующее
  `saved.sameRoutes(applied.source) == false` (`MigaApp.kt:301,365`). При `sameRoutes == true` бейджей нет и полоса
  чистая — это важно для переключения режима при активном VPN: маршрутизация не изменилась, применять нечего.
  Для бейджа по списку при изменившейся маршрутизации добавить `VpnState.appliedLists` и `VpnState.appliedAt`:
  `VpnState.kt:19-23`, вызовы `VpnState.applied(...)` в `MigaVpnService.kt:84,211,330,514` дополнить снимком
  библиотеки; `SessionSettings` (`SessionSettings.kt:21-51`) получает поле `routingLists: RoutingLists?`,
  `repository.snapshot` его заполняет. Бейдж = `contribution(list)` не равно вкладу применённой библиотеки. Чистое состояние — «Применено в HH:mm» (время последнего успешного
  `applied`; при `applied(null)` в `MigaVpnService.kt:514` время сбрасывается). Если применённой конфигурации нет
  (VPN ещё не запускался), бейджей нет, полоса показывает «Применено»: сохранённое применится при следующем
  запуске (существующее поведение, `UI_ACCEPTANCE.md`).
- Windows: `RoutingListsViewModel` хранит применённую библиотеку (`_effectiveConfig.RoutingLists`) и черновик;
  `IsPending(id)` сравнивает `SameList`. Чистое состояние — «Применено». Кнопка «Применить» — существующая
  `ApplyConfigurationCommand`; полоса показывается, когда `HasPreparedChanges`.
- Состояния строки: «Действует» / «Черновик» (выключен) / «Нет сервера» (включён, привязки нет) /
  «Сервер недоступен» (висячая привязка) / «Сервер отключён» (Windows, `ServerEntry.Enabled == false`).

### 5.4 Строки, которых нет в макетах или которые изменены

| Строка | Где | Причина |
|---|---|---|
| «уже в «Берлин» · дубль допустим» / «Совпадения с другими списками допустимы — проверим при включении» | состав, подсказка владельца | модель п.5, W6 |
| «Пересекающиеся диапазоны нельзя разделить автоматически — измените состав вручную.» | диалог конфликта | модель п.5 |
| «не маршрутизируется» | состав, подпись у IPv6-адреса (Android, `ListsScreen.kt:519`) | IPv6 хранится, но не маршрутизируется |
| «Сервер недоступен» | строка списка | висячая привязка после удаления/замены приглашения |
| «Сервер отключён» | строка списка (Windows) | честное состояние |
| «Списки маршрутов повреждены. Данные не изменены.» | snackbar/ошибка | декодер |
| «Маршруты изменены другой версией MIGA и заменены списками.» | snackbar | reconcile |
| «На сервере «X» больше 10 000 правил типа «Домены». Сократите списки.» | ошибка Apply (Windows) | лимит |
| «На Android в маршрутах может быть не больше 1000 приложений, адресов или доменов. Сократите включённые списки.» | ошибка сохранения/компиляции | лимит |
| «Файл содержит правила обычного режима. Включите обычный режим, чтобы импортировать его.» | импорт v1 в режиме списков | обмен v1 не переносит списки (2.5) |
| «Файл содержит списки. Включите режим списков, чтобы импортировать его.» | импорт (зарезервировано) | текст для v2 в 1.3.34 недостижим: файл `version: 2` отклоняется кодеком; появится в 1.3.35 |
| «Один VPN-доступ используется в нескольких подключениях. Удалите дубликаты.» | Apply (Windows) | уникальность привязки |
| «В списке «X» больше 10 000 правил типа «Домены». Сократите список.» | лимит списка без сервера (Windows) | у непривязанного списка нет имени сервера для текста выше |
| «Нельзя перенести в списки правила: «…». Исправьте их в обычном режиме.» | первое включение (Windows) | засевание отказывается терять нераспознанные правила |
| «Экспорт списков пока не поддерживается. Включите обычный режим.» | экспорт в режиме списков (обе платформы) | v2 отложен до 1.3.35 (2.5) |
| «Импорт и экспорт настроек в режиме списков появятся позже. Приглашения и доступ работают.» | экран «Обмен» (обе платформы) | то же; кнопка «Поделиться настройками» скрыта/недоступна |
| «Файл перенесёт только обычные настройки. Именованные списки останутся на этом устройстве.» | предупреждение v1-экспорта (Android) | библиотека не входит в v1 |
| «Экспорт без именованных списков» | заголовок диалога v1-экспорта (Windows) | то же |
| «канонический вид: …» | заметка о нормализации IPv4 (Android) | поясняет, что именно сохранено |

Остальные подписи (A1–A14, W1–W13, 01–10) берутся из макетов дословно и выносятся в
`miga_android/app/src/main/res/values/strings.xml` (после `:33`) для Android и в XAML/код — для Windows.

### 5.5 Чего в поставке не будет (из макетов)

- Автоперенос элемента в другой список при сохранении (0.1) — вместо этого справка о владельце.
- Вычитание/сужение чужих диапазонов (0.2) — вместо этого блокирующая проверка.
- Группировка по первому октету, сортировка «по размеру», фильтр «только пересечения», drag&drop (0.3).
- Флаги «не выпускать напрямую» (0.4).
- Показ «и ещё N строк · показать» как отдельного состояния: списки ленивые (`LazyColumn`/`ListView`), поэтому
  прокрутка и есть «показать».

### 5.6 Вёрстка

- Android: 320 dp × fontScale 1.5 (N1, N2), длинные имена, строка списка разъезжается по строкам, сервер
  переносится, «Состав ›» остаётся видимым, кнопки ≥48 dp, нижняя навигация использует существующий
  `perRow = if (maxWidth / fontScale < 200.dp) 2 else 4` (`MigaApp.kt:168`).
- Windows: окно 760 px и 150 % (кадр 09), две колонки складываются в одну, длинные домены переносятся.

### 5.7 Разбор ввода в составе

Один парсер на платформу, чистая функция (тестируется без UI): Android
`ListInput.parse(tab: RouteTab, text: String): ListParseResult` в `RoutingLists.kt`, Windows
`RoutingRuleInput.ParseLines(RedirectKind, string)` в `RoutingRuleInput.cs`. Результат:

`ListParseResult(lines: List<ParsedLine>, parsed: Int, added: Int, duplicates: Int, owners: Int, errors: Int)`,
`ParsedLine(line: Int, raw: String, normalized: String?, note: String?, error: String?, ownerList: String?)`.
`line` — 1-based, ошибки и заметки привязаны к строке, а не к полю (кадры 01–08).

Правила (порядок важен):

1. Разбить по `\n`, `;`, `,`; обрезать; пустые строки пропустить, но нумерацию исходных строк сохранить.
2. **Домен**: если строка содержит `://` — взять host (URI), иначе строку целиком; убрать точку в конце,
   `IDN.toASCII`/`IdnMapping`, нижний регистр; маска `*.` сохраняется; минимум две части. Ошибки: пробел/управляющий
   символ — «пробел внутри домена»; одна часть — «нужно минимум две части: имя.зона». Заметки: «из ссылки взят
   домен», «строчные буквы», «убрана точка в конце», «IDN в латиницу».
3. **IPv4**: `Ipv4Interval.parse` (адрес, CIDR, диапазон, `–`/`—`); ошибка исключённого диапазона — текст исключения
   «Rule includes an excluded IPv4 destination» переводится как «исключённый диапазон: локальные и служебные сети
   не идут через VPN» (кадр 04); канонический вид — `Ipv4Interval.normalize`. **На Windows** редактор списков, как
   и обычный редактор правил, принимает любой синтаксически корректный IPv4 (`Ipv4Range.TryParse`), включая
   локальные диапазоны: служба всё равно отправляет их напрямую. Ограничение публичных адресов действует только
   в переносимом формате v2 (`UserPackageCodec.ReadServer`), поэтому экспорт списка с непубличным диапазоном
   будет обязан отказывать в v2-обмене 1.3.35. Android запрещает такие диапазоны уже в парсере (`PublicRoutes.excluded`).
4. **IPv6**: строка с `:` и не IPv4 — канонизировать (`Ipv6Text`, собственный парсер без DNS); ошибка формата —
   «неверный формат IPv6»; при успехе `note = "IPv6 — сохраняется, но не маршрутизируется"`. В `ipv4` не попадает
   никогда.
5. **Приложение (Android)**: regex пакета; `.exe` — ошибка «Файлы EXE относятся к Windows. Введите имя пакета
   Android.» (существующая строка, `SettingsRepository.kt:412`); неустановленный пакет — не ошибка, попадает в
   группу «Недоступно».
6. **Процесс (Windows)**: `RoutingRuleInput.Normalize(Process, …)`; `.exe` обязателен; путь — ошибка «нужно имя
   файла, без пути»; нормализация в нижний регистр — заметка; `C:\…\firefox.exe` даёт только ошибку, имя из файла
   берётся кнопкой «Выбрать .exe…» / перетаскиванием.
7. **Повтор внутри списка** (после нормализации, включая уже сохранённые элементы) — `duplicates++`, тихая строка
   «Повторов: N — объединены». **Владелец** — элемент уже есть в другом списке: `owners++`, подсказка
   «уже в «Берлин» · дубль допустим», ввод не блокируется (решение 0.1).
8. Строка-итог: «Разобрано N · добавятся X · у «Берлин» 1 · повторов Y · ошибок Z» (части, равные нулю,
   опускаются; кадры 02/04/08). Все строки битые → кнопка «Добавить 0» неактивна, текст в поле сохраняется.
9. «Добавить» отправляет только валидные и не-дубли; при пересечении с включённым списком другого сервера —
   `skipConflicting` (4.5) либо диалог 4.4; частичный успех недопустим — либо всё добавлено, либо ничего.
10. Вставка больше 12 строк: показываем начало и конец, середина — в строке-итоге; лимит буфера — 65 536 символов
    (как `SimpleRoutes.kt:140`).

---

## 6. Тесты

### 6.1 Android, unit (`app/src/test/kotlin/org/miga/android/`)

`RoutingListsCodecTest.kt` (новый):
- round-trip всех полей, включая `ipv6`; повторное кодирование идемпотентно;
- отказ: версия ≠1, >100 списков, >1000 в категории, неканонический UUID/домен/интервал, дубли, размер >1 МБ,
  мусор в конце;
- `SettingsCorrupt`, а не общее исключение; основной документ не меняется (fake store).

`RoutingListsCompilerTest.kt` (новый):
- два включённых списка на одном сервере: объединение, точные дубли схлопнуты, пересечения без равенства
  сохранены (два `StaticIpv4Rule` с одним `profileId`);
- детерминизм: два прогона → одинаковый Base64, одинаковые id;
- `INV-3`: выключенный список не влияет ни на правила, ни на конфликты, ни на лимит;
- конфликты: apps равны, ipv4 равны и пересекаются, домены равны/маска покрывает; на разных серверах — ошибка,
  на одном — нет; висячая привязка — список не компилируется, ошибки нет;
- лимиты: 1001-й элемент списка, объединение 1001;
- `captureMode`: только приложения → `ASSIGNED_APPS`; есть ipv4/домен → `PUBLIC_IPV4_RULES`;
- результат проходит `SettingsCodec.decode(SettingsCodec.encode(x)) == x` и `validate`;
- golden: фиксированный вход → `lists-android-document.b64` (байт-в-байт) и `lists-android-store.b64`.

`RoutingListsRepositoryTest.kt` (новый):
- первое включение: один список на сервер, имена серверов, `sameRoutes(before, after)`;
- выключение: точное восстановление обычного документа, библиотека цела; повторное включение — без засевания;
- активная сессия: правки списков разрешены, `snapshot()` компилирует свежее; удаление профиля требует
  отключения;
- удаление профиля в режиме списков: привязки очищены, правило из `ordinary` удалено, зеркало пересобрано;
- «старая сборка»: подменить основной документ, `load()` чинит зеркало и возвращает признак уведомления;
  повреждённый основной документ не перезаписывается;
- гонки/сбои: `writeBoth` бросает → нет частичной записи; повторная загрузка видит прежнее состояние;
- guard: `editRules/assignPackage/saveIpv4Rule/saveDomainRule/deleteIpv4Rule/deleteDomainRule/togglePackage`
  в режиме списков бросают «Маршруты по спискам включены. Изменяйте состав списков.»;
- атомарность разрешений конфликта (4.5): «выключить другой + включить», «сменить сервер + включить»,
  «убрать общие + включить» — одна запись, после сбоя состояние прежнее.

`UserPackageTest.kt` (расширить):
- v1 encode/decode, существующий golden `user-package-v1.json`; строгие отказы (неизвестное поле, `version: 2`,
  >1 МиБ, >1000);
- импорт v1 в режиме списков — точный текст отказа; v2 encode/decode и golden `user-package-v2-lists.json`
  относятся к 1.3.35 и в прогон 1.3.34 не входят.

`SettingsMigrationTest.kt` (расширить): документ schema 6, собранный компилятором, читается неизменённым
`SettingsCodec` (страховка «старый APK не упадёт»).

Инструментальный тест (`app/src/androidTest/.../RoutingScaleInstrumentation.kt`): 3 списка × 1000 доменов,
1000 адресов, проверка лимита, компиляция и `snapshot` на устройстве, замер < 1 с.

### 6.2 Windows, ClientUi (`MIGA Agent/tests/ClientUi/RoutingListsTests.cs`, новый)

- `Compile`: один список на сервер; два на одном сервере; дедуп процессов без учёта регистра, IP после
  CIDR→диапазон, домены после IDN; `ipv6` не попадает в `redirect_*`;
- `Validate`: пересечения apps/ip/domains между серверами, same-server разрешён, `Enabled=false` не компилируется,
  duplicate `ProfileId` — ошибка, лимит 10 000 на сервер, `routing_lists` неверной схемы — отказ;
- `Seed`: имена серверов, привязки, набор правил до/после совпадает, пустые серверы — выключенные списки;
- draft/apply: включение в черновике не меняет `config.json`; `Apply` пишет `routing_lists` + compiled + reload;
  отмена/ошибка reload откатывает файл; `RestorePreparedDraft` возвращает черновик списков;
- метаданные: добавление/импорт приглашения и удаление профиля не применяют черновик списков; удаление
  очищает привязку и `ordinary`; замена приглашения переносит ключ `vpn:old → vpn:new`;
- UI (WPF, как `DraftRoutingTests`): W1→W3→W6→W7→W10→W11→W13, «не применено», полоса применения, три действия
  конфликта, отсутствие слова «список» на экране маршрутизации в обычном режиме;
- golden `lists-windows-config.json`: сериализатор `ClientConfigService` (`JsonSerializerOptions` из
  `ClientConfigService.cs:16-20`), байт-в-байт;
- совместимость: конфиг без `routing_lists` сериализуется как раньше (сравнение с фикстурой до изменений).

`ConfigMigrationTests.cs` (расширить, проект `InvitationTests.csproj`): `routing_lists` читается и валидируется;
неизвестный корневой ключ по-прежнему игнорируется; старый конфиг не меняется при Load/Save.

### 6.3 Служба C++ (`miga_client/tests/RoutingIndexTests.cpp`)

- конфиг с `routing_lists.enabled=true` и пересечением двух включённых серверов → `Load` возвращает false,
  прежняя конфигурация сохраняется;
- тот же конфиг без ключа → загружается (регресс-защита существующего поведения);
- `routing_lists` неверной формы (`enabled` не bool, не объект) → false;
- пересечение только у выключенного сервера → загружается.

### 6.4 Интеграция и golden-фикстуры

Канонический набор 1.3.34 (в `miga_android/app/src/test/resources/`, линкуется в `ClientUiTests.csproj` по
образцу `:11`):

| Файл | Что фиксирует |
|---|---|
| `named-lists-v1.json` | человекочитаемая модель: 3 сервера, 3 списка (включён/черновик/без сервера), домены, IPv4, IPv6, приложения |
| `lists-android-document.b64` | точный основной документ Android после компиляции |
| `lists-android-store.b64` | точный документ списков Android (детерминированные id) |
| `lists-windows-config.json` | точный `config.json` Windows после Apply той же модели |

`user-package-v2-lists.json` из 1.3.34 удалён вместе с линком в `ClientUiTests.csproj`: формат v2 в этом
релизе не реализован, и мёртвая фикстура вводила в заблуждение. Для 1.3.35 её нужно вернуть вместе с тестами
v2 (2.5).

Интеграционные сценарии 1.3.34:
1. Android: seed → switch → snapshot → `sameRoutes` с исходным; правка списка → snapshot; switch back →
   документ равен исходному.
2. Windows: seed → Apply → `config.json` golden; перезапуск Agent → режим и применённая библиотека на месте;
   правка в черновик → отмена Apply → файл не изменился.
3. Обмен v1: Android экспорт → Windows импорт, Windows экспорт → Android импорт в обычном режиме; наборы
   обычных правил совпадают, библиотека на источнике не меняется.
4. Отказы обмена 1.3.34: в режиме списков экспорт и импорт v1 дают точные тексты 2.5 и не меняют данные;
   при выключенном режиме с непустой библиотекой экспорт требует подтверждения, файл создаётся без `lists`.
5. Round-trip v2 Android↔Windows и размер v2 на границе 1 МиБ — сценарии 1.3.35, в приёмку 1.3.34 не входят.

### 6.5 Что проверять на устройстве

Android:
1. A1: выключено/включено, последствия, сохранение списков.
2. Первое включение: `sameRoutes`, по списку на сервер, имена.
3. A3/N1: строка, бейдж, полоса, сервер, 320 dp × 1.5.
4. A4: свободный/конфликтный сервер, «Без сервера».
5. A5/05: разбор 10 строк (ссылка, регистр, IDN, точка, дубль, две битые, чужой владелец), ошибки под полем,
   мультивыбор и удаление.
6. A7: три выхода, каждый реально меняет состояние; отмена возвращает переключатель.
7. A12/A13: удаление/переименование, цена названа.
8. A14: туннель, «1 из 3 действует», Apply меняет трафик; полный режим приостанавливает списки и сохраняет
   библиотеку, при возврате в раздельный списки снова действуют.
9. A10: в режиме списков — пояснение «Импорт и экспорт настроек в режиме списков появятся позже…», кнопка
   «Поделиться настройками» недоступна; перенос списков (v2) — 1.3.35.
10. Обычный режим: ни одного упоминания списков; старые сценарии не изменились.
11. Старый APK (1.3.16-qa, versionCode 22) поверх новых данных: читает материализованные правила, запускает VPN;
   новые правки заменяются списками с уведомлением. Подробный сценарий — `miga_android/DEVICE_TESTS.md`.
12. Выключение режима: подтверждение, восстановление правил по серверам, библиотека цела и видна при повторном
   включении; до Apply при активном VPN маршрутизация прежняя.

Windows:
1. W1/W3/W4/W5: режим, таблица, сервер в строке, поиск.
2. W6: EXE вручную, «Выбрать .exe…», процессы, домены/адреса строкой, ошибки по строкам, «Добавятся/повторов».
3. W7: три выхода; W10/W11/W12: меню, удаление, замена состава.
4. W13: туннель, Apply, полный режим; в полном режиме списки приостановлены, подпись под строкой списков видна,
   при возврате списки действуют.
5. W2: обычный экран маршрутизации не изменился, «Есть изменения» на месте.
6. Старый Agent / старая служба с новым `config.json`: маршрутизация работает; старая служба не падает и конфиг
   не переписывает. Запись конфигурации старым Agent — ожидаемая потеря `routing_lists` (1.4), проверить и
   зафиксировать; новый Agent после этого видит обычный режим.
7. 760 px / 150 % (кадр 09).
8. Выключение режима: диалог, предупреждение о неприменённых правках списков, Apply восстанавливает `redirect_*`
   из `Ordinary`, библиотека остаётся.

### 6.6 Команды

- Android: `cd miga_android; ./gradlew.bat :core:test :app:testDebugUnitTest :app:lintDebug :app:assembleDebug`
  (по `miga_android/README.md`).
- Windows Agent: `dotnet run --project "MIGA Agent/tests/ClientUi/ClientUiTests.csproj"`; отдельный прогон
  `-- --home-and-service` для быстрой проверки Home/службы.
- Служба C++: `miga_client\tests\run-tests.cmd` из x64 Developer Command Prompt (существующий набор;
  `RoutingIndexTests` обязателен).

---

## 7. Порядок работ

Оценка — один разработчик, включая тесты; ревью и правки +20 %. Фазы 1 и 3 можно вести параллельно после 0.

| Фаза | Содержание | Проверяемый результат | Дни |
|---|---|---|---|
| 0 | Контракты: `RoutingLists.kt`, `RoutingListsDocument.cs`, кодеки библиотеки, канонические фикстуры, решения 0.1–0.6 | Unit-тесты кодеков зелёные; старые golden-файлы не изменились; пустой UI | 2 |
| 1 | Android-ядро: компилятор, seed, switch, атомарный `writeBoth`, reconcile, guards, `snapshot`, удаление профиля | `RoutingListsCompilerTest`/`RepositoryTest` + инструментальный прогон: seed→switch→snapshot даёт `sameRoutes`; golden Base64 | 4 |
| 2 | Android UI: A1, A3–A14, N1–N2, строки, состав, диалоги, Tunnel/Transfer | Ручной прогон по кадрам на устройстве; lint; обычный режим без упоминаний списков | 4 |
| 3 | Windows-ядро: модель, кодек, компилятор, seed/switch, draft/Apply, remap/detach, проверка в `ConfigManager::Load` | `RoutingListsTests` + `RoutingIndexTests`: старый конфиг грузится, конфликтный с ключом — нет; golden `config.json` | 4 |
| 4 | Windows UI: W1, W3–W13, окно состава, конфликт, меню, Tunnel/Share | WPF-тесты + ручной прогон кадров; W2 не изменился | 4 |
| 5 (1.3.35) | Обмен v2 — вне 1.3.34: форматы, экспорт/импорт, UI выбора списков, отказы, 1 МиБ | Round-trip Android→Windows→Android на golden-фикстуре; v1-сценарии не сломаны; в приёмку 1.3.34 не входит | 3 |
| 6 | Кросс-версия, устройство, приёмка: старый APK/Agent/служба, downgrade, версии Agent/службы и MSI, производительность, чек-лист | Матрица 1.4 пройдена; `DEVICE_TESTS.md` дополнен; измерения 1000/10 000 | 3 |

Итого по 1.3.34 — 21 человеко-день; фаза 5 (3 дня) относится к 1.3.35 и в итог не входит. Двумя разработчиками
(Android/Windows параллельно) — около 13 календарных дней, критический путь 0 → 1 → 2 → 6 (или 0 → 3 → 4 → 6).
Обмен списками в 1.3.34 не поставляется.

---

## 8. Риски

| Риск | Что сломает | Как ловится |
|---|---|---|
| Компилятор запишет документ, который старый APK не прочитает | Старый клиент падает/не стартует — сорван шлюз приёмки | Финальный `SettingsCodec.validate` + golden «скомпилированный документ читается неизменным кодеком» + ручной прогон старого APK |
| Расхождение двух документов Android | Активная маршрутизация не та, «Применить» показывает не то | Атомарный `writeBoth`; сбой записи не оставляет частичного состояния; reconcile на `load()` |
| Старая сборка правила маршруты в режиме списков | Правки молча исчезают | Reconcile + уведомление «Маршруты изменены другой версией MIGA и заменены списками»; тест |
| Старый Agent 1.3.32 сохраняет новый `config.json` | Библиотека списков и признак режима теряются; маршруты остаются | Документировано в 1.4; после записи новый Agent видит обычный режим; сценарий в `DEVICE_TESTS.md`; обновление Agent до 1.3.34 |
| Новая проверка в `ConfigManager::Load` затронет обычные конфиги | VPN перестанет подниматься у существующих пользователей | Проверка строго под `routing_lists.enabled`; `RoutingIndexTests` с пересечениями без ключа обязателен |
| `ClientConfigCodec` начнёт писать лишнее поле | Старые golden/диффы, лишние изменения файла | `WhenWritingNull`; тест «конфиг без списков сериализуется как раньше» |
| Дубли `ProfileId` в строках | Привязка неоднозначна, правила уходят не туда | Валидация режима списков + текст; UI-тест; при отказе Apply ничего не пишется |
| Замена приглашения меняет ключ привязки | Список теряет сервер | Remap `vpn:old → vpn:new` в `SaveClientConfigAsync`; тест |
| Удаление профиля оставляет привязку | Список «Действует», но не компилируется | `DetachServer`/очистка привязок; состояние «Сервер недоступен»; тест |
| Переключение режима при активном VPN | Обрыв или откат | Существующий `replace()` с откатом TUN; тест «Apply падает → прежняя конфигурация» |
| Метаданные (добавление сервера) применяют черновик списков | Пользователь не просил | `CaptureClientConfig(useDraftLists:false)` в `SaveClientConfigAsync`; тест |
| UI списков протекает в обычный режим | Нарушение «ни одного упоминания» | WPF-тест ищет «спис» на экране маршрутизации; ручной чек-лист A2/W2 |
| Лимиты 1000/10 000 не сходятся | Невозможно сохранить/применить | Проверка при сохранении и компиляции, тексты с числами; тесты границ ±1 |
| Производительность проверки на 10 000 правил | Зависание Apply | Алгоритмы из 4.3 + тест на 3×1000/10 000 с замером |
| Размер документа списков на Android | Медленный старт старого APK, отказ DataStore | Кэп 1 МБ; тест размера; лимиты на список |
| v2-файл не читается старым клиентом (1.3.35) | Пользователь не поймёт | В 1.3.34 v2 не создаётся; при реализации — точный текст существующей ошибки, тест и запись в 1.4 |
| IPv6 «попадёт» в маршрутизацию | Тихая поломка | Отдельное поле, не участвует в компиляции/конфликтах; тест «ipv6 не в redirect_*» |

**Шлюз приёмки (не сокращать):** старый APK, старый Agent и старая служба на новых данных — проходят матрицу 1.4;
обычный режим на обеих платформах побайтово и поведенчески не изменился; после засевания трафик не меняется;
обмен v1 и предупреждение о библиотеке проверены. Round-trip v2 в шлюз 1.3.34 не входит (2.5, 6.4).
