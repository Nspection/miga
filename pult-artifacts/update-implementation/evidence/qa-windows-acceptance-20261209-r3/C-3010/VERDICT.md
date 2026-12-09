# C-3010 — BLOCKED (external, no 3010 on this target)

- Scenario: app-driven install with `MIGA.exe` held by a separate `MigaFileHolder.exe`
  (FileShare.Read); the installer should show FilesInUse and return 3010.
- Observed: `MainEngineThread is returning 0`; `files_in_use=false`; marker without
  `installer_exit_code=3010`; `reboot_required` not set; HKLM `RebootRequired` absent.
- Evidence: `result.json` (`error=BLOCKED: MSI did not return 3010 on this target`),
  `install-3010.log`, `ui-after-3010.txt`, `MigaFileHolder.exe`.
- Conclusion: the target does not schedule a reboot for this injection; 3010 was NOT
  reproduced and is not claimed. No synthetic code/marker was used.