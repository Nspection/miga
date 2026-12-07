# TESTER-WINDOWS-RESULT — Stage 1, round 3 (final MSI 0898CF…)

Дата: 2026-12-07, ~20:35 MSK. Роль: Integration tester (Windows). База цикла `c5de3fe`; финальный MSI собран из `18e10e2`.
Работа только в `D:\miga-dev`; Windows — только VM `MIGA-Stage0-20261206`. Host-установок нет, MSP/сайт/VPS не менялись.
**PASS не выдуман:** ниже отдельно указано, что измерено, а что BLOCKED.

## 1. Пакеты и проверки

| Объект | Значение |
|---|---|
| MSI | `release-round3-final3/MIGA-1.3.36-x64.msi`, 82 444 613 B, SHA-256 `0898CFCAEB8FE0E6E7F12C3BA9E0D82911FE4D91CB136D128B7FC7F0D796FADE` |
| Manifest | seq **26**, SHA-256 `A10FBFF4A4884DF58BECEFE8677A41903430C5769FD85F746477B7EA5C6989E1` |
| `miga-update verify` | **OK windows/msi**, sequence 26, key `miga-upd-2026a` ([verify-seq26.txt](evidence/integration-round3/windows/verify-seq26.txt)) |
| ProductVersion / ProductCode | 1.3.36 / `{042C20BC-45D1-4B0B-B347-16D3C0BF57BF}` |
| App / service / driver hashes по manifest | `1CD0300030520E03F36B4FDBB5D3439160B0ABBB6D88DB4FC9F47D72B564FE38` / `76E1297C36F0BD822D3F3A5D99529468D9CC2845E5DF8AC83B63BE6F2E6557F9` / `8DA08533…` |
| MSI log | `runs/manual-0898-running/msi.log`: `FindRelatedProducts` → `WIX_UPGRADE_DETECTED {CCED2678-4A6D-4987-A335-55DE9C6FF523}`; `Installation success or error status: 0`; `Restart required`; `MainEngineThread is returning 3010` |

## 2. Что выполнено (один установочный прогон)

Один manual `/qn` прогон финального MSI на VM, запуск elevated в session 1:
`msiexec /i "C:\...\MIGA-1.3.36-x64.msi" /qn /norestart /l*v "...\msi.log"`.

| Поле | Значение |
|---|---|
| MSI SHA | `0898cfca…` (совпал с manifest) |
| Exit code | **3010** |
| Длительность | 168.8 s |
| OS / session | session 1, elevated, пользователь `pultqa` |
| Before ARP | `1.3.35 {CCED2678…}` **и уже присутствовавший `1.3.36 {042C20BC…}`** — baseline не был идеально чистым |
| After ARP (result) | `1.3.36 {042C20BC-45D1-4B0B-B347-16D3C0BF57BF}` |
| After reboot ARP | только `1.3.36 {042C20BC…}`, старый ключ `CCED…` удалён |
| App / service / driver after | `1cd03000…` / `76e1297c…` / `8da08533…` |
| Config before/after | `5196360295e5324025371481254e6a87c150615f8f15d75af6b9b033ad003748` (не изменился) |
| Service after reboot | `MigaClient` **RUNNING**, `WinDivert` RUNNING |
| MIGA GUI | в manual-прогоне не запускалась для установки; session инициатора — 1 |

Первичка: [result.json ](evidence/integration-round3/windows/runs/manual-0898-running/result.json), [msi.log ](evidence/integration-round3/windows/runs/manual-0898-running/msi.log), [postreboot-probe.json ](evidence/integration-round3/windows/runs/manual-0898-running/postreboot-probe.json), [config-after.json ](evidence/integration-round3/windows/runs/manual-0898-running/config-after.json), [postreboot.png ](evidence/integration-round3/windows/runs/manual-0898-running/postreboot.png).

**Важно:** baseline перед прогоном содержал не только 1.3.35 `CCED…`, но и запись 1.3.36 `042C…` (до установки). Поэтому формально это **не доказательство «clean 1.3.35»**; MSI-лог при этом показывает `WIX_UPGRADE_DETECTED CCED…` и успешное завершение 3010, а после reboot остаётся один 1.3.36. Сценарий помечен ниже как **PASS с оговоркой по baseline / частично**, а не безусловный PASS.

## 3. App-driven — BLOCKED

Попытка открыть окно обновления в установленной 1.3.35:
- MIGA 1.3.35 запущена, `GearButton` нажата, панель «Настройки» открыта.
- UIAutomation-дерево панели содержит только `ListsModeToggle`, `DNS`, `Диагностика`; **`UpdatesEntryButton` отсутствует**.
- Снимок: [app-driven-blocker.png ](evidence/integration-round3/windows/runs/manual-0898-running/app-driven-blocker.png); дерево: [app-driven-blocker-ui.txt ](evidence/integration-round3/windows/runs/manual-0898-running/app-driven-blocker-ui.txt).
- В 1.3.35 нет пользовательского входа в updater; финальный MSI имеет ту же ProductVersion 1.3.36, поэтому «обновление из UI 1.3.35 → 1.3.36» невозможно в принципе без предварительной установки 1.3.36.
- App-driven сценарии **не выполнялись**; PASS не заявлен. Нужен baseline с updater UI и более новой версией (например, 1.3.36 → 1.3.37), либо отдельное решение заказчика о synthetic baseline.

## 4. Матрица

| ID | Сценарий | Статус | Причина / evidence |
|---|---|---|---|
| W-APP-01 | Успешное app-driven обновление | **BLOCKED** | в 1.3.35 нет `UpdatesEntryButton`; UI dump/screenshot; app-driven не запускался |
| W-APP-02 | App-driven cancel 1602 | **BLOCKED** | то же; нет UI входа |
| W-APP-03 | App-driven 1618 | **BLOCKED** | то же |
| W-APP-04 | App-driven forced failure после handshake | **BLOCKED** | то же |
| W-APP-05 | App-driven 3010/reboot | **BLOCKED** | то же |
| W-MSI-01 | Manual full MSI, service Running → 3010/reboot | **BLOCKED (clean baseline не подтверждён)** | exit **3010**, MSI log status 0 + restart, after reboot ARP 1.3.36, hashes/manifest, service Running, config цел. Baseline содержал также 1.3.36 `042C…`, поэтому «clean» не подтверждён |
| W-MSI-02 | Manual full MSI, service Stopped | **BLOCKED** | не запускался (лимит «не более одного прогона») |
| W-MSI-03 | Manual cancel 1602 + retry | **BLOCKED** | не запускался |
| W-MSI-04 | Manual 1618 + retry | **BLOCKED** | не запускался |
| W-MSI-05 | Manual forced failure 1603 + service restore | **BLOCKED** | не запускался |
| W-DATA-01 | Конфиг/профили/списки | **PARTIAL / BLOCKED (lists)** | `config.json` hash before=after; сервер `Compat live QA` (192.88.99.9) сохранён; `routing_lists` в конфиге **отсутствует** — именованные списки не проверены |
| W-SESSION-01 | Сессия инициатора / relaunch | **BLOCKED** | manual `/qn` не использует CA/GUI relaunch; app-driven недоступен |
| W-EVID-01 | Хеши/verify/пакет | **PASS** | MSI SHA = manifest, `miga-update verify` OK; exact ProductCode/Version; MSI log |
| W-MSP | MSP | **OUT OF SCOPE** | MSP/сайт не менялись; не пересобирался |

## 5. Что осталось

1. Чистый baseline 1.3.35 без второй ARP-записи и повторный manual full MSI (или подтверждение, что baseline считался допустимым).
2. App-driven возможен только на baseline с updater UI и **более новой** версией; текущая пара 1.3.35/1.3.36 этого не даёт.
3. Manual service Stopped, cancel 1602, 1618, forced failure — отдельные run-id, если разрешат дополнительные прогоны.
4. Именованные списки: нужен fixture/`routing_lists` в baseline; сейчас в config его нет.

## 6. Ограничения

- Один установочный прогон; повторных MSI не было.
- MSP не менялся и не проверялся.
- Host не устанавливал MSI; всё в VM.
- После прогона VM остаётся с установленной 1.3.36 final; snapshot `S0-1.3.35-installed` сохранён.
