# C-FORCED — BLOCKED (environment fault during injection)

- Scenario: ACL deny (`CreateFiles, DeleteSubdirectoriesAndFiles`) on
  `C:\Program Files\M.I.G.A`, then app-driven install.
- Observed: install clicked at 06:07:10; the VM entered `VMState=aborted` during the
  transaction; no `result.json` and no 1603. The error dialog was never reached.
- Evidence: `host.log`, `guest-scenario.log` (last step `invoked-install`).
- Conclusion: no forced 1603 / rollback result; BLOCKED by the VM abort, not by the product.