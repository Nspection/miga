# Android final acceptance — BLOCKED

- Run: $(System.Collections.Specialized.OrderedDictionary['run_id'])
- Started: $(System.Collections.Specialized.OrderedDictionary['started'])
- Finished: $(System.Collections.Specialized.OrderedDictionary['finished'])
- Freeze: $(System.Collections.Specialized.OrderedDictionary['freeze_sha'])
- Final APK: $(System.Collections.Specialized.OrderedDictionary['final_apk'])
- Final APK SHA-256: $(System.Collections.Specialized.OrderedDictionary['final_apk_sha256'])
- Baseline: $(System.Collections.Specialized.OrderedDictionary['baseline_apk_sha256'])
- Manifest: $(System.Collections.Specialized.OrderedDictionary['manifest_sha256']) sequence $(System.Collections.Specialized.OrderedDictionary['manifest_sequence'])
- Verdict: **BLOCKED**
- Reason: file picker returned to Add connection instead of update screen (r3-final-manifest.json)

## Checks

| ID | Статус |
|---|---|
| A-R3-01 | PASS |
| A-R3-02 | PASS |
| A-R3-03 | PASS |


## State

- **run_id**: final-6c1d538
- **started**: 2026-12-07T19:55:04.0064892+03:00
- **evidence_root**: D:\miga-dev\pult-artifacts\update-implementation\evidence\final-round3\android\runs\final-6c1d538
- **final_apk**: D:\miga-dev\pult-artifacts\update-implementation\release-android-round3\MIGA-1.3.20-qa.apk
- **final_apk_sha256**: 6c1d5381058cc148c376a0f0eef5b60dd34a5736f0765c8a9f88ce85c4bf9586
- **baseline_apk**: D:\miga-dev\pult-artifacts\update-implementation\final-android\MIGA-1.3.19-qa-baseline.apk
- **baseline_apk_sha256**: d95a9fdf76e2cfd07e047e1db0eff2e88e628ee111a7c0169a2e59d907b40720
- **manifest**: D:\miga-dev\pult-artifacts\update-implementation\final-site\update\manifest.json
- **manifest_sha256**: 10c6a8a0f0cfa8732b72c0485ad81d500c50fdc44644d1f793cd82d8f79900bf
- **freeze_sha**: 3c6efc782a07e81053c756bb7b901799dfb63088
- **final_version_code**: 26
- **final_version_name**: 1.3.20-qa
- **final_signer_sha256**: d35c82d75ece6f1e69d035934c5603a18d8a78a4a01ef69968005f34aeea1e04
- **manifest_sequence**: 24
- **manifest_key_id**: miga-upd-2026a
- **marker**: theme=dark
- **marker_domain**: 
- **verdict**: BLOCKED
- **reason**: file picker returned to Add connection instead of update screen (r3-final-manifest.json)
- **finished**: 2026-12-07T19:56:20.1494473+03:00


## Evidence

All XML, PNG, logcat, dumpsys, hashes and version checks are in this run
directory. SHA256SUMS.txt covers every evidence file except itself.

## Constraints honoured

- Only AVD MigaStage0Updater; no physical phone.
- Final APK installed only through the in-app updater + stock PackageInstaller;
  db install was used only for the baseline 25 setup.
- Play Protect / package_verifier_enable was not disabled or changed.
- No other APK was substituted for the final APK.

