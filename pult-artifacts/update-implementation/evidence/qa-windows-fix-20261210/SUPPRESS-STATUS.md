# REBOOT=Suppress prompt fix — current status

## Product change
- `BuildArguments` now uses `/qb REBOOT=Suppress` (no `/norestart`, no modal reboot prompt from MSI).
- Regression expected argument updated.
- Tests: 62/62 PASS under PS 5.1 and pwsh 7.7.

## PFRO proof
Earlier exact-target run **without /norestart** proved:
- PFRO contains TBM934E.tmp -> miga_client.exe;
- after reboot service file = 1d65d2b9..., service Running, PFRO empty.
`VM/PFRO-PROOF.txt`.

## QA pair
New QA MSIs were built with private runtime and exact target service:
- baseline `Build/qa-fix/baseline-suppress.msi` 77,173,061 B, SHA `98064198ADF817B47265D7EF107BA05892832B05BDEEAC5CCF5000A68E2063C9`
  (size sanity check is open: this output is target-sized; do not claim baseline runtime test)
- target `Build/qa-fix/target-suppress.msi` 77,173,061 B, SHA `B1664DB903006CD5937825592CEFE3EBFC2D765426ADA6DE82347C002DD6C647`

## Runtime status
- The earlier QA baseline installed/launched GUI only after clean uninstall of exact 1.3.36; that package contains 531 files/private runtime.
- The **Suppress** QA pair has not been installed/tested end-to-end: manual FilesInUse automation and `VerifyPackage` exact-service helper check are still blocked.
- No claim of no modal prompt, 3010, hash, marker or RetryButton for the Suppress pair yet.