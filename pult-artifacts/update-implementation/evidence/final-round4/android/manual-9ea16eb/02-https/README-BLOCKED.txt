HTTPS path blocked before PackageInstaller.

App: baseline 25, About -> 'Проверить обновления' (no local import).
Result: UI 'Нет подключения к интернету. Проверьте сеть и повторите.'
Server: no GET /update/manifest.json for the check (see https-server.log.err; last requests are older).
TCP: adb reverse tcp:18443->tcp:18443 present; nc 127.0.0.1 18443 returns RC=0 (TCP reachable).
TLS: AVD system CA store has 134 roots; test CA 'MIGA Stage0 Offline Test CA' is absent.
App: targetSdk 37, no networkSecurityConfig; UpdateNetwork uses platform default trust manager (UpdateNetwork.kt:14-17,126-153).
Therefore TLS chain validation fails, and no HTTP request reaches the stand.
Dependency: install the test CA into the AVD system trust store (root/writable system image) or provide a certificate trusted by AVD; do not use local import or disable verification.
