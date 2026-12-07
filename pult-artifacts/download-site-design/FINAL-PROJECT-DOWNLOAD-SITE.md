# MIGA download site and update source — final project

Status: **project only**. No implementation, no site/VPS/DNS/certificate changes,
no `master`, no release, no physical phone. This document is the single decision
record for Codex review before implementation.

Team inputs: `01-PRODUCT.md`, `02-SECURITY.md`, `03-DEVELOPER.md`, `04-UX.md`,
`05-REVIEW.md`, `06-JUDGE.md`.

## 1. Decision

Adopt **A2 — owner-hosted download page + additive v2 relative manifest + one
shared `miga-mirror` module**.

- The page is served by the **owner's VPS** (new or existing), at an existing HTTPS
  origin, under a dedicated path prefix such as `/miga/`. It is not the official
  publisher site and does not replace it.
- The page is a **delivery surface**, never a trust anchor. It lists versions,
  release notes and download buttons for the **original signed MSI/APK**.
- Updates from that page use a **new v2 manifest with relative artifact paths**.
  The v2 manifest is signed by the publisher; the owner's VPS never holds the
  publisher private key.
- The official v1 manifest (`/update/<channel>/manifest.json`, absolute official
  URLs) remains byte-for-byte and is the fallback for old/current clients.
- A user-selected source is stored separately from VPN profiles; a VPN invitation
  never changes it silently.
- Full MSI is the update path. MSP is optional and not required by this project.

Rejected as primary: per-site absolute signed manifests (N signatures/N
sequences), download-page-only as an update channel, transparent redirects,
unsigned bootstrap wrappers, and changing the official v1 host now.

## 2. Two product scenarios

### A. New VPS

1. The owner installs MIGA on the new VPS with the normal installer.
2. In the MIGA admin install/first-run flow there is an optional checkbox
   `Создать страницу загрузок` (default off), a domain/host field, and a clear
   HTTPS prerequisite.
3. After VPN installation, `miga-mirror` creates a staging directory, verifies a
   publisher-signed v2 manifest and packages, and atomically publishes the page
   and mirror.
4. The admin shows the page URL, update-source URL, HTTPS state and current
   version; the owner copies the page link to friends.
5. The owner's own client stays on the official source unless the owner
   explicitly selects the mirror.

### B. Existing VPS

1. The owner opens the VPS card in MIGA Admin → `Сайт загрузок…` (Windows) or
   `Сайт загрузок` (Android).
2. The same module runs `status → stage/sync → verify → publish` without
   reinstalling MIGA or restarting the VPN.
3. The page is added under the existing web server; `/`, the VPN service and the
   existing certificates are untouched.
4. Re-running the action updates the page and keeps the previous release
   directory; a failed sync leaves the published state unchanged.
5. `Отключить сайт` removes/renames the manifest and disables the page; VPN and
   `miga_server` continue running.

## 3. Trust boundaries (security decision)

- Publisher signing key is **offline** and never on the VPS. The mirror has no
  signing capability.
- The owner can serve only the publisher-signed manifest bytes and the exact
  package bytes. Any modification breaks the signature, SHA-256, size or
  MSI/APK identity.
- Changing the source URL changes **transport only**. It never disables:
  - HTTPS with a trusted certificate and no redirects;
  - envelope signature and canonical payload checks;
  - `size`/`sha256` of every artifact;
  - `not_before`/`not_after`/freshness;
  - monotonic `sequence` / anti-rollback;
  - revocation/revocation_sequence;
  - platform/signer/applicability checks.
- A mirror cannot forge a newer release. It can withhold service, serve an older
  valid release (bounded by sequence/TTL), or log client IPs.
- The official v1 origin remains available for clients without a selected
  mirror. The mirror never silently replaces the official source.
- The page HTML, CSS, `SHA256SUMS.txt`, HTTP headers and filenames are **not**
  trusted for installation decisions. Only the signed manifest and package
  identity are.
- Exact-origin checks: no wildcard, no trailing-dot ambiguity, no userinfo,
  no fragment/query on artifact paths, no `..`/`%2e`/backslash, no cross-origin
  artifact, no redirect to another host.
- The v2 manifest has relative paths on a separate endpoint. v1 absolute URLs
  remain unchanged. A v1 client never sees v2; a v2 client falls back to v1
  official only as an explicit, logged action.

## 4. Manifest and source model

### 4.1 v2 manifest

New endpoint, for example:

```
https://<owner-host>/miga/update/qa/v2/manifest.json
```

Schema 2 is additive; v1 at `/update/qa/manifest.json` is untouched. v2 uses
`path` instead of an absolute artifact `url`:

```json
{
  "schema": 2,
  "purpose": "miga-update-manifest-v2",
  "channel": "qa",
  "sequence": 42,
  "windows": {
    "product_version": "1.3.36",
    "path": "/miga/update/releases/1.3.36/MIGA-1.3.36-x64.msi",
    "size": 82432325,
    "sha256": "...",
    "app_sha256": "...",
    "service_sha256": "...",
    "windivert_sha256": "...",
    "min_os_build": 19041,
    "min_supported": "1.3.34"
  },
  "android": {
    "version_code": 26,
    "version_name": "1.3.20-qa",
    "path": "/miga/update/releases/1.3.20/MIGA-1.3.20-qa.apk",
    "size": 19286747,
    "sha256": "...",
    "min_sdk": 29,
    "min_supported_code": 23,
    "signer_sha256": "..."
  }
}
```

Rules:

- `path` is resolved against the **manifest origin** (scheme+host+port), not
  against the manifest directory; it must stay on that origin.
- Only `/miga/...` paths with `.msi`, `.msp` or `.apk` are allowed; no absolute
  URL, `..`, encoded dot, backslash, `//`, query or fragment.
- `size`, `sha256`, platform identity and signature are mandatory.
- `sequence` is global per channel, not reset when switching source. The client
  stores the highest seen sequence; an older mirror manifest is rejected as a
  replay. A source switch cannot lower the sequence.
- v1 manifests use absolute official URLs and keep their existing verifier.
  v2 manifests are never accepted at the v1 path; v1 is never accepted at the v2
  path.
- The official publisher generates/signs v2 once; every owner mirrors the same
  bytes. The owner does not re-sign and does not need a publisher key.

### 4.2 Source descriptor (`.miga-source`)

A separate file/type, not an extension of the closed `.miga` v1 invitation:

```json
{
  "schema": 1,
  "kind": "miga-update-source",
  "id": "owner-vps-example",
  "base_url": "https://vps.example/miga/",
  "channel": "qa",
  "display_name": "MIGA на VPS владельца"
}
```

MIME: `application/vnd.miga.update-source`.

- The descriptor is **not** a trust anchor and need not be signed; the manifest
  signature is. The app displays the exact host and requires one explicit
  confirmation.
- It is imported only by an explicit user action. A VPN invitation, QR code,
  MSI/APK install or page visit does not import it.
- After confirmation the app stores `source_id`, origin, channel and last
  manifest hash; `Сбросить на официальный` is always one action.
- Re-import of the same source is idempotent; a different host requires a new
  confirmation.
- If the owner changes domain, a new descriptor is required; old source remains
  until changed or reset.

## 5. First launch and address transfer

### Windows

**Plain browser MSI cannot know the page URL.** MSI has no reliable Referer/URL
context. Do not claim otherwise.

- **Normal user:** install MSI from the page → after install, click
  `Настроить обновления с этого сайта` on the page (downloads `.miga-source`) or
  open the `.miga-source` from Downloads. MIGA owns the file association and
  shows `Источник обновлений: <host>` with `Подключить` / `Оставить официальный`.
- **Managed/bootstrap install (optional, not the default):**
  `msiexec /i MIGA.msi MIGA_UPDATE_SOURCE="https://<host>/miga/"`.
  The CA validates HTTPS and the host, then writes the seed to
  `HKLM\SOFTWARE\MIGA\Client\Update` and
  `%ProgramData%\MIGA\update-source.json`. The property is public, not a secret;
  it is only a seed and the app re-verifies on every use.
- The installer does **not** receive the URL from the browser automatically. A
  per-site bootstrapper (EXE/CMD) is rejected for the first version: unsigned
  wrappers fail SmartScreen and add a new attack surface.
- Official remains the default if the property is absent.

### Android

`PackageInstaller` **cannot pass an install-time URL** to the app. The same signed
APK from a browser does not know the page. Do not design a fake install-time
parameter.

- After installation, the page button opens the `.miga-source` (MIME intent) or
  the user chooses `Настройки → Обновления → Источник → Импортировать`.
- MIGA shows the host and asks once; after confirmation the source is stored in a
  dedicated DataStore, separate from VPN profiles.
- Official remains default. No automatic claim that a browser-installed APK
  knows the site.

### Owner's own client

The page publication does not alter the owner's client source. The owner can
explicitly select the mirror to test it, or keep official. A new VPN invitation
only adds/changes VPN profiles; it does not touch the source store.

## 6. Admin UX

### VPS `Сайт загрузок`

Windows Admin: VPS card action `Сайт загрузок…`; Android Admin: section
`Сайт загрузок` (⇩). Contents:

- page URL with `Копировать ссылку`;
- update-source URL with `Копировать адрес`;
- HTTPS state: `Проверяем HTTPS…`, `HTTPS работает. Сертификат действителен до …`,
  `Сертификат истекает через N дней`, `HTTPS не настроен`,
  `Сертификат не является доверенным`, `Не удалось проверить HTTPS`;
- current release: version, channel, date, MSI/APK sizes/notes;
- previous release kept for manual installation (not offered to clients);
- actions `Включить сайт…`, `Обновить сайт`, `Опубликовать из папки…` (Windows),
  `Отключить сайт…`, `Проверить HTTPS`, `Открыть журнал`;
- root/SSH requirement clearly shown; no password/private key stored in the UI;
- no “rollback” button after publication: clients already saw a higher sequence;
  publish a new signed release instead. Previous files remain for manual install.

### Client `Настройки → Обновления → Источник`

- current source: `Официальный сайт MIGA` or hostname;
- `Сменить источник…` / `Импортировать .miga-source`;
- `Вернуть официальный`;
- before saving: HTTPS check, signature check, validity window, platform check;
  failure leaves the old source untouched;
- mirror unavailable: one explicit official check with banner; never silently
  switch; user can pin official;
- source is separate from VPN profile/connection; invitation cannot change it.

## 7. Common server module `miga-mirror`

One Python 3 CLI/library used by both admin surfaces; no new daemon or public
port:

- location `/usr/local/lib/miga-mirror/`, state
  `/var/lib/miga-mirror/state.json`, content under a configurable web root;
- operations: `status`, `stage`, `stage-from-url`, `verify`, `publish`,
  `rollback` (only before publication), `disable`, `enable`, `gc`;
- `stage`: same-filesystem staging, exact file names/sizes/hashes;
- `verify`: envelope/base64/signature/schema/sequence/TTL/artifact hashes,
  publisher public key pinned in the module (no private key on VPS);
- `publish`: fsync → rename into immutable `releases/<id>/` → manifest temp +
  rename → state write; failure leaves current state untouched;
- `previous`: keep previous bytes/dir; after publish, rollback is only a new
  signed manifest with a higher sequence (release-forward);
- `disable`: move/rename manifest, page state disabled, clients receive
  404/410 = “no update data”; VPN service untouched;
- `gc`: keep current + previous + configured count;
- `mirror_sync`: pull the publisher-signed v2 manifest and artifacts over HTTPS
  from the official source; no re-signing;
- `mirror_publish`: accept an already signed staging folder from the Windows
  admin (SFTP) or Android admin (server-side pull; 16 KiB RPC body limit);
- page generator: current versions, release notes, Windows/Android buttons,
  `.miga-source`, checksums, “manual install” warning for builds without updater;
- nginx: write to an existing configured root; no port/proxy/DNS/cert changes by
  the module; document root permissions checked; existing web server and `/`
  untouched; canonical manifest `Cache-Control: no-store`, immutable releases
  long-cache; TLS certificate validation before publish;
- one shared state machine and one RPC namespace for both admins:
  `mirror_status`, `mirror_stage_from_url`, `mirror_publish`,
  `mirror_rollback`, `mirror_disable`, `mirror_enable`, `mirror_gc`.

## 8. Page and mirror workflows

### Publish/update

1. Owner opens `Сайт загрузок`; module checks root/HTTPS.
2. Module obtains the publisher-signed v2 manifest + exact packages (official
   sync or signed folder).
3. Stage; verify signature/sequence/size/hash; generate page and manifest.
4. Atomic publish; keep previous; update state; show URL/versions.
5. On any failure: old page/manifest/state remain; error with log link.

### Coexistence with an existing web server

- No new listening port, no replacement of nginx/Apache.
- Dedicated prefix `/miga/`; configurable document root; existing `/` and
  `/update` routes are not modified.
- Certificate is the existing valid certificate or a separately provisioned
  ACME certificate; no certificate material is copied into the repository.
- If the host has no valid HTTPS, the page cannot be enabled; show explicit
  states, not a generic failure.
- If another site already claims `/miga/`, choose a different prefix or a
  dedicated host; this is an explicit conflict check.

### Disable without stopping VPN

- `disable` removes/renames only the page/manifest paths and sets state.
- `miga_server`, tunnel, VPN profiles and firewall are untouched.
- Clients treat 404/410 as “no update data” and keep running; they can reset to
  official.
- Re-enable republishes the same current release with a higher/equal safe state;
  no VPN restart.

## 9. Integration points in current code

Confirmed by reading code:

- Windows source is constant/env: `UpdateOptions.cs` (`DefaultManifestUrl`,
  `ManifestUri`, `AllowedHosts`), `App.xaml.cs` `CreateDefault`.
- Windows verifier requires absolute HTTPS + allowlist:
  `UpdateVerifier.ValidateArtifactUrl`, `UpdateDownload.UpdateHttp.Validate`.
- Android source is Gradle `BuildConfig.UPDATE_MANIFEST_URL`;
  `UpdateManifest.kt` requires absolute HTTPS + allowlist;
  `UpdateNetwork.requireAllowedUrl`.
- Windows/Android `.miga` v1 codecs are closed-field; source cannot be changed by
  an invitation (this is a desired invariant, not a missing feature).
- MSI currently has no source property; Android `PackageInstaller` has no
  install-time parameter.
- `msp` is optional; full MSI fallback exists.
- Current page (`Build/release-1335/index.next.html`) advertises 1.3.35/1.3.18
  and a non-existent `1.3.20` link; this is **FAIL** for the future page and must
  not be copied.

Proposed changes (not implemented):

| Area | Files/functions |
|---|---|
| Windows source store | `UpdateOptions.cs`, new `UpdateSourceStore.cs`, `App.xaml.cs`, `MainWindow.xaml`, `UpdateWindow.xaml.cs` |
| Windows v2 | `UpdateVerifier.ValidateArtifactUrl/VerifyPolicy`, `UpdateDownload`, `UpdateCoordinator.CheckAsync` |
| Windows installer | `Package.wxs` + CA: public `MIGA_UPDATE_SOURCE`, validate/write HKLM; Build engineer |
| Windows file import | separate `.miga-source` activation; do not extend `.miga` v1 |
| Android source | `build.gradle.kts` default official, new DataStore, `MigaApp.kt` update section, `MainActivity` intent filter for `application/vnd.miga.update-source` |
| Android v2 | `UpdateManifest.kt`, `UpdateNetwork.kt`, `UpdateCoordinator.kt` relative resolver + 404/410 semantics |
| VPS | new `miga_server/admin_mirror_ops.py`, dispatch in `admin_rpc.py`, `miga-mirror` package, `install-admin.sh`/admin bundle; no VPN service changes |
| Admin UIs | `MIGA Admin/ManagedServerViewModel*`, `AdminWindow.xaml`; `AdminManagement.kt`, `AdminClient.kt` |
| Publisher | `tools/update-manifest` v2, `publish.ps1` relative base, `payload.example.json`; official v1 untouched |
| Site | new page generator; replace ad-hoc `publish-site.ps1` logic for mirror path, not official index |

## 10. Acceptance matrix

Legend: **CODE** = confirmed by reading current code; **TEST** = must be verified
on VM/AVD/Linux; **BLOCKED** = implementation or prerequisite missing.

| ID | Scenario | Status | Evidence / check |
|---|---|---|---|
| P-01 | Page is delivery only, not trust | CODE | signed manifest is the only install authority |
| P-02 | Owner page on new VPS | TEST | Linux: page, HTTPS, copy link |
| P-03 | Add page to existing VPS | TEST | Linux: no VPN restart, existing `/` unaffected |
| P-04 | Page lists current versions/notes/buttons | TEST | link-check MSI/APK, MIME, hashes |
| P-05 | Owner shares page link | TEST | browser from separate host |
| P-06 | Owner client stays official | CODE | source store absent/default official today; after implementation test |
| S-01 | Publisher key never on VPS | CODE | no key in module design; verify package |
| S-02 | HTTPS/signature/hash/freshness/rollback unchanged | CODE for v1; TEST v2 | tamper matrix |
| S-03 | Owner cannot forge package/manifest | CODE | signature + hash + identity |
| S-04 | Source switch explicit; invitation cannot change | CODE | `.miga` codecs closed; new source store separate |
| M-01 | v2 relative manifest, v1 unchanged | BLOCKED | no v2 code; new tests |
| M-02 | Same signed manifest on multiple mirrors | BLOCKED | one publisher-signed v2; no owner key |
| M-03 | Global sequence / anti-rollback across source | BLOCKED | v2 state design/test |
| M-04 | Source descriptor `.miga-source` | BLOCKED | new MIME/parser/store/confirmation |
| W-01 | Browser MSI download/first run official | TEST | Windows VM; SmartScreen |
| W-02 | MSI property seed (managed) | BLOCKED | no property/CA; only optional managed path |
| W-03 | Post-install source via `.miga-source` | BLOCKED | no UI/import |
| W-04 | Windows old 1.3.32/1.3.35 pinned host | TEST | VM; no source UI |
| A-01 | Browser APK install/PackageInstaller | TEST | AVD; Play Protect may reject |
| A-02 | Android post-install source | BLOCKED | no DataStore/UI/intent |
| A-03 | Android stable/QA key mismatch/data warning | TEST | AVD; signer/cert |
| L-01 | Existing nginx/Apache coexistence | TEST | test Linux VPS |
| L-02 | HTTPS/ACME/no port conflict | TEST | test Linux VPS |
| L-03 | Atomic publish/previous/failure | BLOCKED | no module; test after |
| L-04 | Disable page, VPN continues | BLOCKED | no module; test after |
| L-05 | Mirror tamper/hash/signature/replay | TEST | test Linux + VM |
| F-01 | Mirror unavailable -> official fallback with banner | BLOCKED | no fallback code |
| F-02 | Old clients manual official path | CODE/TEST | no updater in 1.3.35/1.3.18; manual |
| F-03 | No MSP dependency | CODE | full MSI path; msp optional |
| F-04 | Page does not promise auto-update to old builds | FAIL current | `index.next.html`; fix page copy |

Codex must treat every **TEST/BLOCKED** row as open acceptance condition; no
PASS from this document alone.

## 11. What is confirmed and what remains

**Confirmed by code reading:** absolute HTTPS + allowlist in current clients;
no persisted user source; `.miga` v1 is closed and cannot change source; no MSI
source property; Android cannot receive install-time URL; `msp` optional; old
1.3.35/1.3.18 builds lack the updater/source feature; current page has a false
1.3.20 link and advertises builds without updater.

**Must be verified:** browser MSI/APK behavior, SmartScreen/Play Protect, MIME,
`Content-Disposition`/`nosniff`, PackageInstaller, Windows MSI property/CA,
source store/UI, `.miga-source` association, v2 relative resolver, fallback,
404/410, nginx/TLS/ACME, atomic publish/previous/disable, two mirrors, old
clients, VPN/data preservation.

**Prerequisites before implementation:** publisher must issue a signed v2
relative manifest (or explicitly reject the mirror feature); owner must have a
valid TLS certificate/domain; admin service needs a defined document root and
root/SSH policy; source/sequence storage and source descriptor must be designed
in code review; page copy must stop claiming old builds auto-update.

## 12. Open questions for Codex / owner

1. Is the owner page on the **owner's VPS origin** (recommended A2) or on the
   official origin? This project assumes owner VPS; official v1 unchanged.
2. Does the owner have a domain and ACME certificate, or only a short-lived IP
   certificate?
3. Who publishes the v2 manifest (publisher release process) and at which
   official URL can `miga-mirror` sync it?
4. Is the source descriptor unsigned-but-confirmed acceptable, or must it be
   signed by a separate site key? Do not use the publisher key for it.
5. Global sequence vs per-source sequence: this project requires global
   anti-rollback; confirm implementation.
6. Stable and QA channels on one page: separate sections/keys; prevent QA/stable
   key/data confusion.
7. Admin service rights to document root/nginx; existing server conflict policy.
8. Old clients and builds without updater: page must label manual installation;
   no auto-update promise.
9. Should v1 page-only ship before v2 source support? The mandatory scenario
   requires v2; page-only alone does not satisfy it.
10. Retention count for previous releases and privacy of mirror logs.

## 13. Codex review instruction

Review this project before implementation. Do not modify code based on it. Check:
trust boundary and relative URL rules; source descriptor; Windows/Android
first-run claims; `miga-mirror` atomicity and nginx coexistence; v1 compatibility;
rejection of page-only/per-site absolute variants; acceptance matrix evidence.
Return a PASS/FAIL/BLOCKED verdict per section and one recommended next step.
