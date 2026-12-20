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

В прогоне на рабочей копии с базой c9f79f097dbf3768266b41eadd1c56e6df41ed92 и незакоммиченными изменениями MIGA-37 прошли все шесть вариантов и обе смены порта. SHA-256 проверенного сервера 1.4.4 равен `6f0c24ff4e4a2d9dbe48e65e4b1f2c40103150486135af78cb9ef71ba3e4759f`. SHA-256 архива `server-bundle.dat` равен `12e1bd887f3fa16d3f288718fddbcb8bb8d8e52aaa4c435a9b97c64612f3363b`. Другие сборки требуют повторной проверки. Установка из конечных MSI и APK, systemd, реальные VPS и прошивки роутеров в этот прогон не входят.
