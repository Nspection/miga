# C-1618 — BLOCKED (no 1618 code captured)

- Scenario: real second InstallExecute (guard MSI, 150 s custom action inside its
  transaction). `guard-in-transaction` was reached (see `scenario-r3-guard-in-transaction.log`).
- Observed: with the guard running, the app update check failed because the local HTTPS stand
  on 18443 had died (no manifest → no InstallButton); after the stand restart the UIA window was
  lost (`ElementNotAvailableException`). No `MainEngineThread is returning 1618`.
- Evidence: `result-r5.json`, `host-r5.log`, `scenario-r3-guard-in-transaction.log`,
  `HARNESS/Guard.wxs`.
- Conclusion: 1618 was NOT reproduced and is not claimed; BLOCKED by harness/stand state.