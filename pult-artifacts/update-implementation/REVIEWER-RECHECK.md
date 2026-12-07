# REVIEWER-RECHECK — финальное ревью Stage 1 (`update-mechanism-stage1`)

Дата: 2026-12-07, ~15:00 MSK. Роль: независимый ревьюер. Проверял текущее рабочее дерево и
приложенные VM-логи; **код/MSI/APK не менял**, писал только в `pult-artifacts/update-implementation/`.
На хосте не устанавливал; VM-прогоны — по приложенным логам.

## 0. Проверено запуском/чтением

| Проверка | Результат |
|---|---|
| Пины `UpdateOptions.cs:95,103` / `UpdateTrust.kt:24,29` | `c2f6bad3…`/`251c8989…`; `check-trust.ps1` PASS |
| `D:\miga-update-keys\stage1-final{,-b}.key.json` | SPKI = `c2f6bad3…`/`251c8989…` — соответствуют пинам, вне repo |
| `miga-update verify` манифеста `final-site/update/manifest.json` (sha256 `d1904f1e…`, seq 11) | **OK windows/msi + OK android/apk** (воспроизвёл с `stage1-final.keyring.json`) |
| Payload seq 11 | app `96ef4052…`, service `9c9ede0c…`, driver `8da08533…`; MSI `6f9dcec6…`, APK `4ff52af5…` |
| `final-site/update/https-smoke.txt` (14:54) | `GET https://localhost:18443/update/manifest.json → 200`, скачанный sha256 = файл = `d1904f1e…` |
| `HandshakeTimeout` | `UpdateOptions.cs:47` = **120 с** (было 30) |
| `UpdateInstaller.StopTunnel` | `try/catch` — при сбое `RestoreTunnel(previous)` и `throw` (`:40-56`) |
| **VM run 1** `evidence/stage1-ca-final.txt`, `stage1-ca-msi.log` | `3010`; ARP 1.3.36; `MigaClient RUNNING`; MIGA pid 7468 session 1; хэши app `96EF4052…`, service `9C9EDE0C…`, driver `8DA08533…`; config `5196…`; `UpdateSignal` 14:42:01 (старт msiexec 14:41:35 → **26 с**), `UpdateWaitForGui` 14:42:25 («GUI already exited» — харнесс с `MIGA_WAIT_START=0`), `UpdateRelaunch` 14:44:12 → pid 7468, return 3010 |
| **VM run 2** `evidence/stage1-ca2-final.txt`, `stage1-ca2-msi.log`, `stage1-ca2-result.json` | `MigaClient` **STOPPED до MSI** (stop-first), `WinDivert` service не найден (1060); `start_filetime=134411178899199372` (реальный); `UpdateSignal` 14:51:34.9 → `WaitForGui` 14:51:35.4 **«waiting for the old GUI to exit»** → «old GUI exited» 14:51:45.6 (**≈10 с**, харнесс спал 8 с); `UpdateRelaunch` 14:51:45.6 → MIGA **pid 5720 session 1**; **MSI exit 0** 14:51:46.6 |
| MSI CA table (COM) | `UpdateSignal` type 1 seq 1397, `WaitForGui` type 1 seq 1398, `Relaunch` type 65 seq 6601; `InstallValidate=1400`, `InstallFinalize=6600` |
| APK | `versionCode 25`, `1.3.19-qa`, cert `d35c82d7…`, **v2** |
| Publisher guard | `publish.ps1:58-61` — отказ при нулевых/невалидных app/service/windivert SHA-256 |
| Windows GUI / updater tests | Debug `MIGA.dll` 14:21:03 содержит `UpdateWindow`/`CloseForUpdate`; `updater-tests-output.txt` — 20 cases |
| Android tests | `evidence/android-tests-20261207/` — **31 suite, 260 тестов, 0 падений, 61 update**; XML 14:24:50 (после пинов 14:20:27 и golden 14:20:37); `UpdateGoldenEnvelopeTest` 3/3, `UpdateVerifierTest` 31/31 |

## 1. Статус по ID

| ID | Статус | Комментарий |
|---|---|---|
| **F-01** | **FIXED** | Единые пины; verify обоих контекстов; `check-trust` PASS. |
| **F-02** | **FIXED** | Combined-манифест seq 11, единый `/update/qa/manifest.json`, HTTPS 200 + байтовое совпадение. |
| **F-03** | **FIXED** | Ключи вне repo; tracked-файлы без приватных ключей. |
| **F-04** | **FIXED** | Sequence после hash/identity; повтор после `UPD_HASH` разблокирован. Остаток P2: sequence списывается до установки. |
| **F-05** | **PARTIAL** | Windows → `UpToDate`; **Android** `DOWNGRADE` → «Файл не подходит…» (`UpdateVerifier.kt:152`, `UpdateSection.kt:76`). |
| **F-06** | **OPEN (P1)** | Revoked-ключи не персистятся; Android не проверяет `revocation_sequence`. |
| **F-07** | **OPEN (P1)** | ACL только добавляется, owner не проверяется; MSI не удерживается handle. |
| **F-08** | **OPEN (P1)** | `UpdateStateStore.cs:266-275` бросает `UPD_IO` из конструктора; `App.xaml.cs:126` — DI. |
| **F-09** | **FIXED** | `UpdateInstaller.StopTunnel:43-55` — `catch { RestoreTunnel(previous); throw; }`; в run 2 служба после харнесса STOPPED — это ожидаемо (нет маркера/приложения, которое её поднимет), а не дефект. Остаток P2: в `UpdateWindow.InstallAsync` нет внешнего `try/finally` вокруг `Launch` — исключение вне внутренних catch оставит службу остановленной. |
| **F-10** | **FIXED** | `HandshakeTimeout=120` (`UpdateOptions.cs:47`); run 1 дал 26 с до `UpdateSignal` (при 30 с был бы провал); run 2 — `UpdateSignal` ~0,5 с. Остаток P2: `VerifyPackage.ps1` не расширен, `UpdateSignal` в run 1 занял ~24 с — причину стоит зафиксировать. |
| **F-11** | **OPEN (P1)** | Артефакты — `localhost:18443`; клиенты разрешают только `45.90.16.221:443`; seam нет. |
| **F-12** | **OPEN (P2)** | `marker.clear()` на успехе; `STAGE_COMMITTED` без смены версии не разрешается. |
| **F-13** | **FIXED** | GUI собран после пинов; 20 updater-кейсов. |
| **F-28** | **FIXED** | Seq 11 service `9c9ede0c…` = установленный; app/driver совпадают; verify OK. |
| **F-29** | **OPEN (P1, release)** | MSI `6f9dcec6…` — upstream-сервер 1.3.0 + рантайм 10.0.13 (`DEVELOPER-WINDOWS.md:233-242`), не релизный 1.3.36. |
| **F-30** | **OPEN (P2)** | `Build/update-msi` `05eec247…` vs финальный `6f9dcec6…`; отчёт ссылается на `05eec247…`. |
| **F-31** | **FIXED** | Ключи в `D:\miga-update-keys`, SPKI = пины. |
| **F-32** | **P3** | `check-trust` — только tracked-файлы (`git grep`). |
| **F-33** | **FIXED** | `evidence/android-tests-20261207/` — 31 suite/260 тестов/0 падений/61 update, XML 14:24:50 (после смены пинов и golden); `UpdateGoldenEnvelopeTest` 3/3 PASS. |
| **F-34** | **FIXED** | `publish.ps1:58-61` — guard. |
| **F-36** | **FIXED** | `https-smoke.txt` теперь `https://localhost:18443/update/manifest.json → 200`, sha256 = `d1904f1e…` (совпадает с файлом). |
| **F-35** | **OPEN (P2)** | Service-хэш seq 10 (`04d17f56…`) был неверным, правильный получен измерением на VM; publisher не сверяет хэши с содержимым MSI. |

## 2. W1/W2/W5 — что теперь доказано

**W2 (CA wait) — PASS STRUCT-ONLY.** Run 2: `UpdateSignal` 14:51:34.9, `UpdateWaitForGui`
14:51:35.4 → «waiting for the old GUI to exit» → «old GUI exited» 14:51:45.6 (**≈9-10 с**; харнесс
спал 8 с), `UpdateRelaunch` 14:51:45.6 → MIGA pid 5720 session 1, MSI exit 0. Реальный
`MIGA_WAIT_START=134411178899199372` — проверка PID+времени прошла (иначе был бы 1603). Wait-путь
**выполнен** (не «already exited»), это закрывает прежнюю дыру; **но** «GUI» — процесс харнесса, а
не `MIGA.exe`; закрытие реального приложения по handshake (`CloseForUpdate`) по-прежнему не проверено.

**W1/3010.** Run 1 (1.3.35→1.3.36, служба RUNNING, харнесс `/qn` без stop-first): **3010**, ARP
1.3.36, служба RUNNING, хэши/конфиг совпали — это подтверждает причину 3010 (занятая служба/драйвер)
и корректную обработку `3010` как успеха+reboot. Run 2 (repair 1.3.36 поверх 1.3.36, служба STOPPED
до MSI): **0** — stop-first подтверждён. **Однако** апгрейд 1.3.35→1.3.36 с stop-first (полный W1)
всё ещё не выполнен: run 2 — repair той же версии.

**W5 (rollback) — не выполнялся.** Остаётся Stage 0 REUSE; в этой сессии отката нет.

**Оговорки к evidence:** в run 2 `MigaClient` после завершения **STOPPED** (ожидаемо для харнесса без
маркера/приложения); в списке процессов остались **две** MIGA (7468 от run 1 и 5720 от run 2),
msiexec 6476 в session 0. Для реального потока это артефакт харнесса, но показывает, что
`UpdateRelaunch` не проверяет уже запущенный экземпляр — в реальном сценарии старый GUI обязан
выйти по handshake.

## 3. Остаточные находки

- **F-35 (P2).** Хэши app/service/driver должны вычисляться из MSI/установленного образа; seq 10
  содержал `04d17f56…` вместо `9c9ede0c…`, ошибка поймана только VM. Добавить в publisher проверку
  «hash из MSI» (File table/stream) и запрет значений из произвольного `Build/*`.
- **F-37 (P3).** В `stage1-ca-final.txt` только config-hash «после»; сравнение «до/после» не
  приложено.
- **F-38 (P3).** `stage1-ca2-final.txt` не содержит ARP/хэшей/конфига (только службу и процессы);
  для run 2 доказательство успеха — лог MSI (`MainEngineThread returning 0`) и `stage1-ca2-result.json`
  (ARP 1.3.36), но хэши после run 2 не зафиксированы.

## 4. BLOCKED (не PASS)

1. **W1 в полном смысле:** апгрейд 1.3.35→1.3.36 через реальное приложение (handshake → закрытие
   `MIGA.exe` → CA wait → возврат) с stop-first; run 2 — repair, а не апгрейд.
2. **W5 (rollback)** на финальном MSI — не выполнялся.
3. **Релизный MSI** (F-29) — текущий STRUCT-ONLY.
4. **Android runtime:** системный диалог, возврат из настроек, смерть процесса, VPN, 24→25 —
   нет устройства/AVD; сетевой путь — F-11.
5. **MSP:** `.wixpdb` 1.3.35 отсутствует — BLOCKED.
6. **Kaspersky/реальный VPN-трафик** — BLOCKED.
7. Мой прогон `InvitationTests.exe` обрывается на `ConfigMigrationTests` (ACL среды) — 20
   updater-кейсов принимаю по логу, не как свой прогон.

## 5. Финальный вердикт

**P0 нет.** Закрыты F-01–F-04, F-09, F-10 (120 с), F-13, F-28, F-31, F-33, F-34, F-36; F-02/H2
подтверждены. VM-прогоны закрывают ключевую неопределённость Stage 0: stop-first даёт `0`, `3010`
объяснён занятой службой; CA реально ждёт процесс с проверкой времени и перезапускает GUI в
session 1.

- **Stage 1 (STRUCT-ONLY, без раздачи): go with conditions.** Осталось: F-05 Android; F-06; F-08;
  F-11 (seam/стенд); F-07 или письменное принятие риска; F-35 (хэши из MSI); внешний `try/finally`
  вокруг `Launch` (F-09 residual). F-33/F-36 закрыты — XML 31/260/61 и HTTPS 18443 приложены.
- **Публичный релиз/раздача: no-go.** Блокеры: F-29 (не релизный MSI), F-06 (отзыв ключей),
  F-07 (ACL/TOCTOU), F-11 (сетевой путь не проверяем), W1 в полном смысле и W5, Android runtime,
  MSP.

**Точные блокеры снятия no-go:** релизный MSI (сервер 1.3.36 + рантайм 10.0.14); W1 (апгрейд через
реальное приложение) и W5 в VM с логами; F-06; F-07; F-11; Android runtime 24→25; MSP `.wixpdb` или
явный отказ.
