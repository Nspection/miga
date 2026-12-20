# Изолированная проверка Linux для MIGA-37

Скрипт `tests/AccessIntegration.py` запускается в одноразовом контейнере без внешней сети. Не запускайте его на рабочем сервере. Проверка меняет сетевые интерфейсы, маршруты и правила iptables внутри контейнера.

## Подготовка

Нужны сервер, собранный через `build-portable.py`, серверные движки из `build-awg.py` и клиенты `Build/awg-client/linux/migaawg20`, `Build/awg-client/linux/migaawg31`. Использован локальный образ `miga37-transit:local` с Debian 12, Python 3.11.2, cryptography 38.0.4, OpenSSL 3.0.22, iproute2 и iptables. Образ не входит в релиз. Docker должен предоставлять гостю /dev/net/tun.

Изменение отчёта или ACCESS37.md само по себе не требует пересборки. Оба файла отсутствуют в списке SERVER_FILES. Изменение включённого в архив ADMIN_GRANT_PROTOCOL.md требует повторной упаковки. При изменении C++ или ServerVersion.inc перед упаковкой заново соберите сервер на Debian 11 с подготовленной статической OpenSSL 3.5.9 командой `python3 -B miga_server/build-portable.py Build/miga_server-linux --openssl-prefix /путь/к/openssl`.

Команды PowerShell из корня рабочей копии для подготовки архива и запуска проверки

```powershell
$ErrorActionPreference='Stop'
$hash=(Get-FileHash -LiteralPath Build/miga_server-linux).Hash.ToLowerInvariant()
python -B miga_server/build-vpn-install-bundle.py --server Build/miga_server-linux --server-sha256 $hash --assets-dir Build/bench37/linux-apk
if ($LASTEXITCODE -ne 0) { throw 'bundle failure' }
python -B miga_server/verify_bundle.py --require-access Build/bench37/linux-apk/vpn-server/server-bundle.dat Build/bench37/linux-apk/vpn-server/SHA256SUMS --server Build/miga_server-linux
if ($LASTEXITCODE -ne 0) { throw 'verify failure' }
docker run --rm --pull=never --network none --cap-add NET_ADMIN --device /dev/net/tun `
  -v "${PWD}/miga_server:/src:ro" `
  -v "${PWD}/Build:/build:ro" `
  miga37-transit:local sh -ec 'mkdir /bench
    cd /bench
    cp /build/bench37/linux-apk/vpn-server/server-bundle.dat miga-server-linux-x86_64.tar.gz
    sha256sum --status -c /build/bench37/linux-apk/vpn-server/SHA256SUMS
    tar -xzf miga-server-linux-x86_64.tar.gz
    sha256sum --status -c SHA256SUMS
    cp miga_server miga_server-linux
    cp /build/awg-client/linux/migaawg* .
    chmod 700 migaawg*
    bash install-access.sh preflight
    ip link add stub37 type dummy
    ip link set stub37 up
    ip addr add 192.0.2.5/24 dev stub37
    ip route add default dev stub37
    PYTHONPATH=. python3 -B /src/tests/AccessIntegration.py'
if ($LASTEXITCODE -ne 0) { throw 'integration failure' }
```

## Что проверяется

Используются настоящий сервер MIGA на цели и два процесса miga_access. Для зеркала файл состояния MIGA формируется тестом. Цель и зеркало работают в одном сетевом пространстве. До первого запроса ports и до первой выдачи проверяется запись двух портов в SQLite. Для каждой из трёх версий протокола выполняются создание, повтор запроса и отзыв напрямую и с закреплением.

Для AmneziaWG 2.0 и 3.1 полученный файл .conf целиком передаётся соответствующему клиенту. Подтверждается ответ ICMP из туннеля до шлюза и прекращение ответа после отзыва. Для прямого соединения дополнительно проверяется смена порта с сохранением ключей и отказ на старом порту. Для MIGA этот скрипт проверяет административные операции. На прямом MIGA выполняется client update с именем, лимитом и сроком, затем отключение и включение через access. В базе проверяются сохранность настроек и недоступность исходного ключа через старое поле во время отключения. Пакетный обмен MIGA проверяется отдельно в ProtocolNegotiationTests.cpp.

В прогоне на рабочей копии с базой 9436e57518b28c6a794115ac93205e95f72f3ebb и незакоммиченными изменениями MIGA-37 прошли все шесть вариантов, обе смены порта и сценарий совмещения client update с access update. Для сборки ELF использованы gcc 12.3.0 из gcc:12-bullseye, параллельная компиляция объектов с -O2 и штатная проверка build-portable.py. SHA-256 проверенного сервера 1.4.5 равен `70ce3cc6fcd6f8e2a6267fb272c17744b1f4c168c9c4672c38ef7c17493f8d8f`. SHA-256 архива `server-bundle.dat` равен `7a37ace60911855a59b13918a118f3c299cdc9f0bdb5651b1956eeef653a44d3`. Отдельно на Debian 12 выполнены 29 тестов test_miga_access, test_miga_transit и test_miga_awg, включая получение ранее запрошенного продления после истечения старого срока, освобождение закреплённого движка с последующим отзывом через перезапущенное зеркало и сохранение изменённых через client update параметров. В тестах доступа движок AmneziaWG заменён тестовым объектом. Проверка через реальный старый бинарник после отката не выполнялась. Пройдены 3 теста PortableBundleTests.py.

Другие сборки требуют повторной проверки. Установка из конечных MSI и APK, systemd, реальные VPS и прошивки роутеров в этот прогон не входят.


## MIGA-39. Повторный запуск и отзыв

Стенд воспроизводит guard, остановку группы процессов и cleanup из miga-access.service. Сам systemd в контейнере не запускается. После AccessIntegration.py в том же контейнере из того же рабочего каталога можно выполнить `PYTHONPATH=.:/src python3 -B /src/tests/AwgSlotIntegration.py --inside` для проверки повторного использования портов и лимитов.

Проверено 20.12.2026 на ядре сервера 1.4.5 из 44cde5fdd0f77946d55c1067cc44f30264c59519, Linux x64, Python 3.11, cryptography 44.0.3. SHA-256 тестового ELF 6c1ed0fc9e3a8953036976e369952b88e6e9143816d65a1c6963bc39b935935b. Использована системная OpenSSL сборочного контейнера gcc:12-bullseye. Для выпуска требуется отдельная сборка с OpenSSL 3.5.9.

- PASS для MIGA, AmneziaWG 2.0 и 3.1 напрямую и через зеркало. Повторный отзыв с тем же идентификатором операции, отсутствие строки на цели, состояния revoked=1 и pending=0 на обеих сторонах. Для AmneziaWG также проверены ICMP до отзыва устройства и блокировка после него.
- PASS для отказа в смене порта 2.0 после изменения состава устройств, повторного просмотра и передачи трафика на новом порту. Для 3.1 проверен старый запрос без токена.
- PASS для последовательного запуска обоих тестов, взаимного ограничения протоколов при одном месте, освобождения места и работы с двумя местами при лимите 1 на приглашение.

Статус зеркала имитируется. Реальные VPS, перезагрузка ОС, работа из установленных MSI и APK и откат этой проверкой не покрыты.
