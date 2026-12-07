# JUDGE-ROUND2 — итоговый вердикт Stage 1

Статус: **FINAL** (без новых прогонов; только материалы `ff9f702`, `aef27c9`,
`c268597` и существующие логи). Код, `master`, сайт, VPS, DNS, сертификаты и
телефон не менялись. Ветка `update-mechanism-stage1`, `D:\miga-dev`.

## 1. Вердикт по осям

| Ось | Вердикт | Кратко |
|---|---|---|
| **A. Код** | **PASS / GO** | Windows `ff9f702`, Android `aef27c9`; 23/23 updater, 281/281 Android; docs/evidence `c268597`; новых прогонов нет. |
| **B. Пакеты** | **FAIL (partial)** | MSI `DD988…` — PASS (full install); MSP `F5E5…` — FAIL runtime; APK `D5D3…` — FAIL (Play Protect reject, not installed). |
| **C. Сквозные** | **PARTIAL** | Windows full 3010/stopped/forced1603 PASS; MSP chain FAIL; Android final APK FAIL; earlier A1/A2 separate. |
| **Public release** | **NO-GO** | MSP и Android final APK не готовы; MSP нельзя выдавать, APK не устанавливается. |
| **Code merge** | **GO** | Код и тесты закрыты; пакетные/сквозные провалы — release-гейты, не код. |

**Итог:** код можно вливать; **публичный релиз запрещён**. MSI full — единственный
подтверждённый установкой носитель; MSP и APK — нет.

## 2. Что установлено vs только собрано

| Артефакт | Состояние | Доказательство/условие |
|---|---|---|
| MSI `DD98878A…` 1.3.36 | **Установлен** на VM поверх 1.3.35: full 3010, stopped-service, forced 1603; ARP 1.3.36, service/driver/config сохранены | `evidence/integration-round2/runs/win-final-3010-01/`, `stage1-ca*`; полный `3010` — PASS |
| MSP `F5E5B113…` | **Только собран/проверен metadata**; runtime: `exit 0`, но файлы/версия не изменились | MSP runtime **FAIL**; как patch не применён, публиковать нельзя |
| APK `D5D3D70D…` v26 | **Только собран**; `PackageInstaller` отклонён Play Protect (`INSTALL_FAILED_VERIFICATION_FAILURE`), версия осталась 25 | `evidence/integration-round2/android-final-playprotect.log`, `android-final-result.txt` |
| Android A1/A2 (ранее) | **Установлен другой APK**, не финальный `D5D3…` | PASS A1/A2 не переносится на финальный APK (provenance) |
| Manifest seq23 `0EBCE71E…` | **Проверен** `windows/msi`, `windows/msp`, `android`; HTTPS 200 | `final-site/update/verify-*.txt`, `https-smoke.txt`; `verify-windows.txt` содержит старый `UPD_SIZE` FAIL — не приёмочный |
| Код `ff9f702`/`aef27c9` | **Собран/протестирован** 23/23 и 281/281 | docs `c268597`; новых прогонов нет |

## 3. Матрица PASS/FAIL/BLOCKED

| ID | Сценарий | Статус | Доказательство/комментарий |
|---|---|---|---|
| A-01 | Windows updater 23/23 на `ff9f702` | **PASS** | `_review-updater-ff9f702.log`: `23 cases passed` |
| A-02 | Android 281/281 на `aef27c9` | **PASS** | `android-update-tests-r1r2-final.log`, 281/281 |
| B-01 | MSI full install 1.3.35→1.3.36 | **PASS** | VM `win-final-3010-01`: 3010, ARP 1.3.36, app/service/driver/config |
| B-02 | MSI stopped-service / forced 1603 | **PASS** | `run-full-stopped.ps1`, `run-fail1603.ps1`; service/config восстановлены |
| B-03 | MSP apply/chain | **FAIL** | `exit0`, но файлы/версия не изменились; MSP не применён |
| B-04 | APK final install | **FAIL** | Play Protect `REJECT`; final APK не установлен |
| B-05 | Manifest/verify/HTTPS | **PASS** | `verify-windows-full`, `verify-windows-msp`, `verify-android`, HTTPS 200 |
| B-06 | `verify-windows.txt` | **FAIL (stale)** | старый `UPD_SIZE` 82432325 vs 9703424; не использовать как приёмочный |
| C-01 | Windows full 3010 | **PASS** | VM, `win-final-3010-01` |
| C-02 | Windows stopped-service | **PASS** | VM, service/driver/config |
| C-03 | Windows forced 1603/rollback | **PASS** | VM, version/config preserved |
| C-04 | MSP runtime chain | **FAIL** | MSP exit0 без изменений; full MSI fallback |
| C-05 | Android final A1/A2 | **FAIL/BLOCKED** | Play Protect; A1/A2 на другом APK |
| C-06 | Android earlier A1/A2 | **PASS (separate)** | не финальный APK; provenance не подтверждена |
| C-07 | Kaspersky/VPN | **BLOCKED/EXCLUDED** | владелец исключил; public gate |
| C-08 | Authenticode | **BLOCKED** | нет подписи MSI/APK |

## 4. Блокеры публикации

1. **MSP runtime FAIL.** `exit 0` при неизменных файлах/версии — «тихий успех»;
   MSP нельзя публиковать. Full MSI остаётся единственным путём.
2. **Android final APK FAIL.** Play Protect отклоняет `D5D3…`; финальный APK не
   установлен. Нужен allowlist/upload/политика тестовой среды или новый APK;
   A1/A2 на раннем APK не считается.
3. **Android provenance.** Финальный `D5D3…` v26/seq23 не проходил A1/A2;
   доказательство на другом APK не переносится.
4. **Runtime 10.0.13 vs 10.0.14.** MSI full установлен, но политика версии
   runtime требует либо обновить, либо письменно принять 10.0.13.
5. **Kaspersky/VPN** исключены владельцем: для public stable это открытый gate,
   для Stage 1 — принятый риск.
6. **Authenticode** MSI/APK отсутствует; SmartScreen/Play Protect — следствие.
7. **`verify-windows.txt`** — старый FAIL; удалить/перегенерировать, не
   использовать в приёмке.
8. **P2/P3 residuals** (state read-back, backup ACL, service backoff,
   `HomeShowApply`, mojibake) — не блокируют merge, но должны быть в тикетах.

## 5. Что Codex должен принять

- **Код — GO:** `ff9f702`/`aef27c9`, 23/23 и 281/281, docs `c268597`; новых
  прогонов не требуется.
- **MSI full — PASS:** 3010/stopped/forced1603; это единственный носитель
  обновления.
- **MSP — FAIL:** не публиковать; full MSI fallback; MSP-пилот закрыть или
  переделать.
- **APK final — FAIL:** не публиковать; Play Protect/установка не подтверждены;
  A1/A2 — только на раннем APK.
- **Public release — NO-GO** до MSP/APK/Play Protect, runtime 10.0.13,
  Kaspersky/VPN и Authenticode.
- **Android stable 1.3.0** — отдельный Gate 2 (ключ/данные), не входит в этот
  вердикт.

## 6. Что изменит вердикт

- MSP: файлы/версия реально меняются, chain PASS → MSP можно оценивать; иначе
  только full MSI.
- APK: Play Protect пропускает финальный `D5D3…` (или новый APK) и A1/A2 PASS
  на нём → Android release-блокер снят.
- Runtime 10.0.14 или письменное принятие 10.0.13 → F-29 закрыт.
- Kaspersky/VPN PASS + Authenticode → public release gate.
- Любой новый PASS — только с первичным логом на точном артефакте; счётчики и
  отчёты без логов не считаются.
