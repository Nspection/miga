# Stage 1 вЂ” downloader fix handoff

Base `d8fe80c`; code **`8b49f69`**; branch `update-mechanism-stage1`.
No master/site/VPS/phone/release; Android/MSP/site/UDP unchanged.

## Fix

`PackageDownloader.DownloadAsync` now scopes the `.partial` `FileStream` tightly:
the `FileShare.None` handle is closed before `File.Move`. Size and SHA-256 are
checked before publication; `.partial` is removed on every error; ACL hardening
remains enabled in production (`HardenDownloadStaging=true`). Local directory,
write, flush and rename errors are **`UPD_FILE`** with `UpdateTexts.FileWriteFailed`,
not network errors.

Regression `DownloaderTestsAsync` (real temporary directory):
1. valid response publishes the MSI, SHA/size match, `.partial` absent;
2. wrong hash в†’ `UPD_HASH`, no final file, `.partial` absent;
3. rename onto a directory в†’ `UPD_FILE`, `.partial` absent.

**57/57** updater tests pass at `8b49f69`.

## Packages

| Artifact | Size | SHA-256 |
|---|---:|---|
| QA baseline 1.3.36 with downloader fix `release-download-baseline1336/MIGA-1.3.36-x64.msi` | 82 456 901 | `26BF3273B13C111A4B36A761A25FC65650A3F23E13B93D96DF3D8AE585FC18A5` |
| test target 1.3.37 `release-acl-target1337/MIGA-1.3.37-x64.msi` | 82 452 805 | `2B7AF9646F3FB826E8EF8ADE5C0CB035FF51BC3D290BBAAD65FB07F41F53D009` |
| signed test manifest seq41 | 1 320 | `22B5FA07DB7181A1656C0B6B92C14C592C670C92B5BD8FF4630175040BD49DDF` |

Target ProductCode `{59FA12F2-вЂ¦}`, app `FD63C52CвЂ¦`, service `C83BE3F5вЂ¦`; test
manifest windows-only, target URL under the test endpoint. Baseline app will be
checked after install; exact identity from build.
MSI Authenticode: NotSigned.

## Matrix

| ID | Scenario | Result | Evidence/reason |
|---|---|---|---|
| DL-1 | stream closed before File.Move | **PASS** | code + valid-download regression |
| DL-2 | size/SHA before publish; bad hash no final | **PASS** | regression |
| DL-3 | local failure в†’ UPD_FILE; `.partial` cleanup | **PASS** | regression |
| ACL | ReadAndExecute passes; write blocked | **PASS** | 54 ACL tests + 57 total |
| W-MANUAL-0898 | Codex clean 1.3.35в†’1.3.36 `0898вЂ¦` | **PASS (preserved)** | not rerun |
| W-BASE | install download-fix baseline `26BFвЂ¦` in VM | **BLOCKED (VM/guest control)** | `/qn` started from clean 1.3.35; after install phase guest control became unavailable; last query still 1.3.35; no exit/ARP/hash result |
| W-APP | app-driven 1.3.36в†’1.3.37 target `2B7AвЂ¦`, manifest seq41 `22B5вЂ¦` | **BLOCKED** | baseline not installed; target not downloaded/installed |
| A-APK/HTTPS | Android exact APK | **PASS (previous)** | unchanged by this cycle: `9EA1вЂ¦` installed via HTTPS/PackageInstaller, Play Protect no reject |
| A-REVOKE | full cancelв†’revokedв†’Retry | **PARTIAL/BLOCKED** | needs signed v28 test APK; unchanged |

PASS/FAIL/BLOCKED semantics: no PASS is claimed for the blocked VM paths.
`26BFвЂ¦` and `2B7AвЂ¦` are built; neither was accepted-installed in this cycle.
The `0898вЂ¦` PASS belongs to a different package.

## Installed vs built

- **Built:** baseline `26BFвЂ¦`, target `2B7AвЂ¦`, manifest `22B5вЂ¦`.
- **Installed:** none of the final pair; baseline install was interrupted by VM
  guest-control loss. Android result is from the previous exact APK `9EA1вЂ¦`.
- **Preserved:** Codex manual `0898вЂ¦` PASS.

## Next dependency

A working Windows VM/guest control is required to install `26BFвЂ¦` and observe
the downloader fix in the real UI, then app-driven to `2B7AвЂ¦` with manifest
`22B5вЂ¦`. Without it the VM rows remain BLOCKED, not PASS. Release remains NO-GO.
