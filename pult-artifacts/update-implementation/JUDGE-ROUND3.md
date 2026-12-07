# JUDGE-ROUND3 — итоговый вердикт (freeze `18e10e2`)

Статус: **FINAL / HOLD до VM-лога**. Это не PASS по пакетам и не разрешение на
public release. Код заморожен: Windows **`18e10e2`** (ready race fixed, 42/42),
Android **`7bc5ea8`** (301/301 post-freeze). Собраны MSI **`0898CFCA…`**,
APK **`6C1D…`**, manifest seq26 **`A10FBFF4…`**. Windows VM на **точном новом
MSI** ещё не снят; если лога не будет — статус **BLOCKED**, не PASS. MSP и сайт
в этом цикле **не меняются**. Ветка `update-mechanism-stage1`, `D:\miga-dev`;
`master`, сайт, VPS, DNS, сертификаты, телефон не трогаются.

## 1. Вердикт по осям

| Ось | Статус | Обоснование |
|---|---|---|
| **A. Код** | **PASS / conditional GO** | `18e10e2` + `7bc5ea8`; 42/42 Windows, 301/301 Android; R1/R2 PASS, R3 P2, R4 readiness fix. Нужен лог после freeze/подтверждение tree. |
| **B. Пакеты** | **MSI PASS (build) / APK FAIL** | MSI `0898CFCA…` identity/CA/verify — OK, install pending; APK `6C1D…` Play Protect FAIL, version осталась 25; manifest seq26 verify OK. |
| **C. Сквозные** | **BLOCKED** | Windows VM на `0898CFCA…` не снят; Android final APK не установлен. Старые прогоны не переносятся. |
| **Merge** | **CONDITIONAL GO** | Код PASS; R4 P1 закрыт; P2/UX-runtime — условия. |
| **Public release** | **NO-GO** | APK FAIL/Play Protect, Windows VM pending, runtime 10.0.13, Authenticode, MSP вне цикла, Kaspersky/VPN. |

**Коротко:** код можно вливать после подтверждения логов; **публичный релиз
запрещён**. MSI — единственный кандидат; APK — FAIL.

## 2. Что собрано, что установлено

| Артефакт | Состояние |
|---|---|
| MSI `0898CFCAEB8FE0E6E7F12C3BA9E0D82911FE4D91CB136D128B7FC7F0D796FADE` | **Собран** из `18e10e2`; 1.3.36, CA 1397/1398/6601, Linux 1.3.0.8, runtime 10.0.13, Authenticode **NotSigned**. На VM **не установлен** (pending integration-tester). |
| APK `6C1D5381058CC148C376A0F0EEF5B60DD34A5736F0765C8A9F88CE85C4BF9586` | **Собран** из `7bc5ea8`; v26/1.3.20-qa, cert `d35c82d7…`, v3-only. **Play Protect FAIL**, version осталась 25; не установлен. |
| Manifest seq26 `A10FBFF4A4884DF58BECEFE8677A41903430C5769FD85F746477B7EA5C6989E1` | **Проверен**: `windows/msi` + `android` OK, HTTPS 200. |
| MSP `F5E5B113…` | **Не пересобирался/не входит в цикл**; full MSI — путь. |
| Windows VM `F5C6…`/`DD988…` | Исторические прогоны на других MSI; **не доказательство** `0898CFCA…`. |
| Android `D5D3…` | Play Protect REJECT; **не установлен**; не текущий APK. |

## 3. Матрица PASS/FAIL/BLOCKED

### Код

| ID | Проверка | Статус | Доказательство/условие |
|---|---|---|---|
| A-01 | Windows 42/42 | **PASS (conditional)** | 42/42 после `18e10e2`; лог/подтверждение tree |
| A-02 | Android 301/301 | **PASS (conditional)** | 301/301 post-freeze; XML/лог |
| R1-W/A | Authority gate | **PASS (code/unit)** | read-only gate до записи; 42/301 |
| R2-W/A | offered/installed | **PASS (code/unit)** | predicates, `UPD_REVOKED_OFFERED` |
| R3-A | revalidation 4 пути/TTL | **PASS (code), P2** | TTL 900; expected `manifestSha256` — P2 |
| R4-W | recovery/readiness | **PASS (code), P1 fixed** | `18e10e2` readiness до закрытия GUI; VM pending |
| UX-W1/W2 | 1602/1603 | **code fixed / VM PENDING** | `installer_exit_code`; баннеры не сняты |
| UX-W3–W9/A1–A3 | UX runtime | **PENDING** | без VM/AVD UI не PASS |

### Пакеты

| ID | Проверка | Статус | Условие |
|---|---|---|---|
| P-01 | MSI hash/identity/CA/payload | **PASS (build)** | `0898…`, 1.3.36, CA 1397/1398/6601, Linux 1.3.0.8, runtime 10.0.13 |
| P-02 | APK hash/identity/signature | **FAIL (runtime)** | `6C1D…` собран, но Play Protect FAIL; version 25 |
| P-03 | Manifest seq26/verify/TLS | **PASS** | `A10F…`, windows/msi+android, HTTPS 200 |
| P-04 | MSI install на VM | **BLOCKED** | точный `0898…`; лога нет — BLOCKED, не PASS |
| P-05 | APK install на AVD | **FAIL** | Play Protect, app 25 |
| P-06 | MSP | **N/A / not in cycle** | не пересобирать; full MSI fallback |
| P-07 | Authenticode/runtime | **condition** | NotSigned; runtime 10.0.13 vs 10.0.14 |

### Сквозные

| ID | Сценарий | Статус | Условие |
|---|---|---|---|
| E-W1 | Full MSI 3010/stopped/1603 на `0898…` | **BLOCKED** | VM-лог тестера |
| E-W2 | App-driven CA wait/relaunch | **BLOCKED** | VM-лог session 1/marker |
| E-W3 | Cancel/1618/retry | **BLOCKED** | VM-лог 1602/1618/retry |
| E-W4 | Recovery/UX 1602/1603/3010 | **BLOCKED** | VM-лог `installer_exit_code`/баннеры |
| E-A1 | Final APK PackageInstaller | **FAIL** | Play Protect; version 25 |
| E-A2 | R1/R2/R3 runtime | **BLOCKED** | AVD/logcat/DataStore/UI |
| E-A3 | VPN/data/stable 1.3.0 | **BLOCKED** | AVD/устройство |

## 4. Блокеры публикации

1. **Windows VM:** нет лога на точном `0898CFCA…`; без него E-W — BLOCKED, не PASS.
2. **APK:** Play Protect FAIL; версия осталась 25; финальный APK не установлен;
   v3-only + QA debug cert.
3. **Runtime:** MSI внутри runtime 10.0.13, не 10.0.14; Authenticode NotSigned.
4. **R4/UX:** ready race исправлен в `18e10e2`, но VM-сценарий recovery/3010/
   1602/1603 не снят.
5. **R3 P2:** expected `manifestSha256` не отдельный параметр; принять/исправить.
6. **MSP:** вне цикла; full MSI; не публиковать.
7. **Kaspersky/VPN:** исключены владельцем; public gate.
8. **Freshness:** 42/42 и 301/301 должны быть после `18e10e2`/`7bc5ea8`; иначе
   PASS не выставлять.

## 5. Что должен принять Codex

- **Код — conditional GO:** `18e10e2`/`7bc5ea8`, 42/42/301/301, R4 P1 fixed.
- **MSI — build PASS, install BLOCKED:** `0898…`; ждать VM; без лога — BLOCKED.
- **APK — FAIL:** Play Protect; не публиковать; A1/A2 на другом APK не считать.
- **Public release — NO-GO** до Windows VM, APK/Play Protect, runtime,
  Authenticode, Kaspersky/VPN.
- **MSP** — не пересобирать, не публиковать; full MSI fallback.

## 6. Что изменит вердикт

- VM-лог `0898…`: full/3010/stopped/1603 + CA/UX → E-W PASS.
- APK Play Protect PASS и A1/A2 на `6C1D…` → E-A PASS.
- R4/UX VM PASS + R3 P2 accepted/fixed → merge/UX gate.
- Runtime 10.0.14/accept 10.0.13 + Authenticode → release.
- Любой FAIL R1–R4/UX/APK → merge NO-GO или release NO-GO.
