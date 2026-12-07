# TESTER-WINDOWS-APPDRIVEN-PLAN — Stage 1, цикл от `9c2aa46`

Статус: **ROUND 1 / HARNESS + PLAN**. Runtime-прогона на новом тестовом MSI ещё нет; PASS не заявлен.
База цикла: `9c2aa467bfc9963955130b769cc6065e506e28fa`. Работа только в `D:\miga-dev`; Windows — только disposable VM `MIGA-Stage0-20261206`.
**MSP, public final-site, сайт, VPS, DNS, сертификаты, физический телефон — не менять.** Public версии/артефакты не переиздаются.

## 1. Задача цикла

Проверить **реальное app-driven обновление** с исходной сборки, **содержащей updater**, на **строго большую тестовую версию**:
- старый GUI закрывается по handshake;
- `MIGA.exe` заменяется;
- новый GUI стартует **в той же сессии**;
- служба/туннель восстанавливаются в прежнее состояние (Running/Stopped);
- отдельно: cancel `1602`, `1618`, retry, forced failure после старта транзакции, `3010`/reboot.

Ручной MSI `0898CF…` на чистой 1.3.35 уже подтверждён Codex — **не повторять**. Этот цикл использует baseline 1.3.36 (содержит updater) и отдельный тестовый MSI > 1.3.36.

## 2. Входы и freeze

| Вход | Значение / ожидание |
|---|---|
| База цикла | `9c2aa46` |
| Baseline VM | **1.3.36** (MSI `0898CF…`, ProductCode `{042C20BC-45D1-4B0B-B347-16D3C0BF57BF}`), updater UI присутствует |
| Целевой тестовый MSI | **PENDING**; ProductVersion **строго > 1.3.36**, тестовая сборка, не public |
| SHA-256 целевого MSI | PENDING; фиксируется до запуска |
| Тестовый manifest | PENDING; sequence > 26, подпись тестовым ключом; URL/артефакт — тестовый стенд |
| Public final-site | **не менять**; для прогона — копия site в `evidence/integration-round4/site` |
| MSP | OUT OF SCOPE; не пересобирать |

Перед запуском: `git show -s 9c2aa46`, `Get-FileHash` target MSI, `miga-update verify`, проверить `target.ProductVersion > installed 1.3.36`, `ProductCode` target ≠ installed.

## 3. Стенд

- VM `MIGA-Stage0-20261206`, baseline 1.3.36, `pultqa` session 1.
- Локальный HTTPS на host: `tools/update-publish/serve.py` с тестовым site (копия, не public final-site), порт 18443, тестовый leaf `Build/stage0-https-strict/keys/leaf.pem` (`CN=localhost`, SAN `localhost, 10.0.2.2`).
- В VM: `netsh interface portproxy` 127.0.0.1:18443 → 10.0.2.2:18443; root CA в `LocalMachine\Root`.
- Env процесса MIGA:
  `MIGA_UPDATE_MANIFEST_URL=https://localhost:18443/update/manifest.json`,
  `MIGA_UPDATE_ALLOWED_HOSTS=localhost`,
  `MIGA_UPDATE_ALLOW_LOCAL=1`.
- UIAutomation: `GearButton` → `UpdatesEntryButton` → окно «Версия и обновления» → `CheckButton` → `InstallButton`; подтверждение — default-кнопка/Enter. **Проверено на 1.3.36**: окно открывается, `CheckButton`/`InstallButton` доступны ([observe2-ui.txt](evidence/integration-round4/windows/logs/observe2-ui.txt)).
- Manual `/qn` не используется для app-driven; только для контроля baseline/чистоты, если понадобится.

## 4. Матрица

| ID | Сценарий | PASS-критерий |
|---|---|---|
| **W-APP-01** | App-driven success, service **Running** | old GUI PID исчез; target MSI установлен; `MIGA.exe` hash = target manifest; новый PID ≠ old, SessionId 1; `MigaClient` Running; `state.json`/`result.json` success; config/lists целы |
| **W-APP-02** | App-driven success, service **Stopped** | то же, но `MigaClient` остаётся Stopped; GUI session 1; нет «тихого» Running |
| **W-APP-03** | App-driven cancel `1602` | exit `1602`; старый GUI остаётся/возвращается; версия/файлы/служба/конфиг без изменений; marker/result cancelled; retry доступен |
| **W-APP-04** | App-driven `1618` + retry | exit `1618`/`UPD_INSTALL_BUSY`; GUI не закрылся; после освобождения retry того же manifest проходит |
| **W-APP-05** | Forced failure после старта транзакции | фактический exit/ошибка; watchdog вернул GUI session 1; служба восстановлена; версия прежняя; marker/result failed; нет ложного success |
| **W-APP-06** | `3010` + reboot | marker reboot-required; после reboot ARP/target hashes/service/config корректны; GUI session 1; повторный check не предлагает старое |
| **W-APP-07** | Session/relaunch | все GUI процессы SessionId 1; нет session 0; old GUI закрыт до `InstallValidate`; new GUI создан после `InstallFinalize` |
| **W-DATA** | Config / named lists | `config.json` hash before=after; `routing_lists.lists` имя/кол-во/сервер before=after; backup создан |
| **W-EVID** | Package/verify | exact target SHA = manifest; `miga-update verify` OK; ProductVersion target > 1.3.36; ProductCode target ≠ installed |

Один PASS = один сценарий. `BLOCKED` — нет первичного лога; `FAIL` — прогон был и отклонение зафиксировано.

## 5. Evidence layout

```
pult-artifacts/update-implementation/evidence/integration-round4/windows/
  <run-id>/app-driven/
    app-result.json          # before/after, old/new PID, session, service, hashes, steps
    ui-*.txt                 # UIAutomation tree (Name/AutomationId/Bounds)
    *.png                    # screenshots
    updater.log / ca.log / install-*.log / msi.log
    marker-before.json / marker-after.json / result-<target>.json
    processes-before.txt / processes-after.txt
    config-before.json / config-after.json
  verify-target.txt
  source-hashes.txt
```

## 6. Команды (шаблон)

```powershell
# target identity
Get-FileHash <target.msi> -Algorithm SHA256
miga-update verify --manifest <test-manifest> --keyring <test-keyring> `
  --context <windows-context> --now <UTC> --allowed-host localhost --artifact <target.msi>

# local test site (copy, not public)
python tools\update-publish\serve.py --root evidence\integration-round4\site `
  --cert Build\stage0-https-strict\keys\leaf.pem --key Build\stage0-https-strict\keys\leaf.key `
  --port 18443 --bind 0.0.0.0

# VM app-driven: Guest-AppDriven.ps1 -Mode install -WorkDir ...
```

## 7. Текущий статус Round 1

- [x] Baseline 1.3.36 с updater проверен: `GearButton`/`UpdatesEntryButton`/`CheckButton` доступны; окно открывается.
- [x] Harness `Guest-AppDriven.ps1` обновлён: глобальный поиск `CheckButton`/`InstallButton`, observe-режим, подтверждение, old/new PID, session, service, hashes; parse OK.
- [x] Подготовлены каталоги evidence/integration-round4.
- [ ] Целевой тестовый MSI/manifest — жду; без него install не запускаю.
- [ ] W-APP-01…07 — PENDING; PASS только после первичных логов.
- [ ] MSP/public site не трогаю.

## 8. Открытый blocker harness (найден на baseline 1.3.36)

- Окно «Версия и обновления» и `CheckButton` доступны, но после check UI показывает:
  `Каталог обновлений имеет небезопасные права доступа. Обновление отключено до устранения причины.`
- ACL `C:\ProgramData\MIGA` и `...\updates` проверен elevated: owner `BUILTIN\Administrators`, protected, SYSTEM/Admin FullControl, Users RX. Ручная копия `HardenDirectory` (protect → SetOwner → SetACL → write probe) в elevated-сессии **проходит** ([acl-harden.txt](evidence/integration-round4/windows/logs/acl-harden.txt)).
- Проверен запуск через scheduled task `MIGARound4Task` с `/RL HIGHEST /IT` (скрипт elevated, session 1): тот же результат — `Каталог обновлений имеет небезопасные права доступа` ([task-check-result.json](evidence/integration-round4/windows/logs/task-check-result.json), [create-task.txt](evidence/integration-round4/windows/logs/create-task.txt)).
- Значит, дело не только в UAC-запуске: либо `MIGA.exe` в этом VM-контексте всё равно получает неполный токен, либо проверка/hardening в текущей сборке 1.3.36 не проходит на этом ACL. Ручной аналог hardening в elevated-сессии проходит. До target-прогона это **blocker harness/продукта**; target MSI 1.3.37 должен либо исправить проверку, либо дать точную ошибку в логе. PASS/FAIL не заявляю.
- До устранения app-driven установка не запускается; target MSI ещё не получен.

## 9. Ограничения и риски

1. Целевая версия должна быть **строго выше 1.3.36**; иначе updater покажет UpToDate, и это не проверка обновления.
2. Если target manifest/package — не тестовая версия, а public, прогон не засчитывается; public artifacts не менять.
3. App-driven cancel до handshake может не успеть из-за быстрого CA-signal; фиксирую фактический outcome, не подгоняю `1602`. Cancel после handshake идёт через watchdog — отдельная строка.
4. Service Stopped: если MIGA при старте сама поднимает службу, фиксирую фактическое начальное состояние и не заявляю stopped-PASS.
5. Forced failure — внешний fault injection (handle/ACL/terminate) без правки target MSI; фактический код записывается.
6. Named lists: если в baseline нет `routing_lists`, W-DATA будет BLOCKED по lists, а не PASS.
