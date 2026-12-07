# Android round 4 — annulment on new manifest, signed pause, single-flight, session identity

Base `9c2aa46` (Android base `7bc5ea8`). Only `miga_android/.../update/**` changed; Windows,
MSP, site, master/VPS/phone untouched. Runtime on AVD not run in this round.

## 1. Commit and diff

| Field | Value |
|---|---|
| Commit | `a494ce4` — `stage1(android): annul cached install on new manifest, signed pause, single-flight and session identity` |
| Files | 7 (6 production + 1 test), +571/−85 |
| Diff (LF, applies to `9c2aa46`) | `pult-artifacts/update-implementation/android-round4/android-round4.patch` |
| Diff SHA-256 | `044aa4d322bec563b6e0687325280f750f1e389041cae9b6f1a7151076fd4dbf` (53 056 B) |
| Working tree | clean for `miga_android` |

Content SHA-256:

| File | SHA-256 |
|---|---|
| `UpdateCoordinator.kt` | `81527118f07719692ae4134e960464b958b04c81c0fbca3e1965f97fd3a76f63` |
| `UpdateInstaller.kt` | `7ae441ab42d35d91bafbd05b0289a8e76b2e980e194b43fa355d3f434a5895c3` |
| `UpdateSection.kt` | `009f93527ab8ce8639b751305554436562280d181dc0b9907d535fdd75f7968b` |
| `UpdateStateRules.kt` | `2638d54d411ec9aa7da86612eb0e0aeda1d5fc05da0115cf70fe0ecddb3f929d` |
| `UpdateStateStore.kt` | `6083a2be163b6c43b3011531f79191d7bda24b31ff3e909ff4cc1b1f526d1a3d` |
| `UpdateVerifier.kt` | `6654e57e9368a250d6f9a16cd0da3f31e795fc367313174bf7a484d0cda2982e` |
| `UpdatePauseAndHandoffTest.kt` | `9a4a28d256f00e600ffbed5f61127be07edd3c2770a47aa82a28c076b998b963` |

## 2. B1 — a new manifest annuls the saved install

- `check()` no longer returns early in `NEEDS_PERMISSION` (`UpdateCoordinator.kt:150`); after
  authentication, a manifest whose `manifestSha256` differs from the verified one calls
  `invalidateInstall()` (`:191`), and any rejected new manifest is invalidated in
  `handleCheckFailure` before the UI state is published (`:504`).
- `invalidateInstall()` (`:554`) abandons the PackageInstaller session, deletes the APK,
  clears `verified`, `manifestBytes`, `acceptedAt`, `handoff` and the pending prefs/manifest.
- `InstallInvalidation` keeps `FETCH/TLS/STORAGE/CANCELLED` (`UpdateStateRules.kt`), so a
  transport failure or an ordinary system-dialog cancel leaves the same allowed release
  retryable (sequence equality + same SHA-256).
- Same manifest during pending: artifact is kept (`sameManifest` branch, `:216`), any different
  manifest annuls it; UI shows the new release or "no update" (B1.2/B1.3).

## 3. B2 — signed pause (`revoked:true`) and its lifetime

Rules implemented: `PauseRules` (`UpdateStateRules.kt`), storage in `UpdateStateStore.recordPause`/
`clearPause` (`:99`, `:108`) with DataStore key `pause_sequence_<channel>` and the revocation
witness (HMAC over `…\npauseSequence`), read-merge at `:41`/`:57`, verifier gate
`PauseRules.blocks` (`UpdateVerifier.kt:107`).

- **Recording:** only a revocation-only `revoked:true` manifest (no `android` block) is a pause.
  After `verifyAuthentic` → authority gate → `recordRevocation`, the coordinator calls
  `recordPauseIfSigned` (`UpdateCoordinator.kt:196`, `:409`, `:545`) **before** `verifyPolicy`
  returns `UPD_REVOKED`; `pauseSequence = max(stored, payload.sequence)`.
- **Effect:** any candidate with `sequence <= pauseSequence` is refused by policy; cached
  artifacts are refused by `verifyInstall`; the latest allowed install is annulled by B1.
  UI: neutral `PAUSED` stage (`UpdateStage.PAUSED`, `PauseRules.isPausedState`) with the
  `UpdateTexts.paused()` text and "Проверить снова" — not a red `FAILED`/«Повторить`.
- **After restart:** `pauseSequence` is read from DataStore and the witness; `loadPendingInstall`
  does not restore the permission continuation (`PendingRestoreRules.shouldRestore` false when
  paused) and any earlier artifact stays blocked by revalidation.
- **Lifting:** only a new **trusted manifest with a platform block**, `sequence > pauseSequence`,
  `revoked:false`, valid signature/canonical/schema/channel/time and passing revocation/
  offered/applicability policy. On success the coordinator calls `stateStore.clearPause`
  (`:204`, `:413`) — `pauseSequence` becomes 0 atomically; the usual AVAILABLE flow follows.
- **Not lifting:** a newer revocation-only manifest (no platform block) fails policy with
  `UPD_PLATFORM` before `clearPause`, so it only updates revocations and keeps the pause.
  `revoked:true` **with** a platform block is refused as contradictory (`UPD_REVOKED`) and does
  **not** set a pause.
- `revoked:true` does not consume an already verified manifest before the pause is written:
  pause write precedes the policy error (B2.6).

## 4. B3 — single-flight hand-off

`SingleFlight` (`UpdateStateRules.kt`) is entered inside `beginInstall` (`UpdateCoordinator.kt:587`),
so `confirmDownload`, `continueInstall` (`:340`) and `onResumed` (`:323`) all pass through one
guard; the duplicate entry is a no-op (`UPD_INSTALL_BUSY` is not surfaced as an error) and the
flag is released in `finally` (`:612`) on success, refusal, exception and cancel.

## 5. B4 — session identity

- The callback `PendingIntent` carries `EXTRA_SESSION=sessionId` (`UpdateInstaller.kt:206`), the
  committed marker records it (`marker.writeSession`, `UpdateCoordinator.kt:605`).
- The receiver ignores a terminal callback whose session differs from the committed marker
  (`UpdateInstaller.kt:245-248`), clears the pending continuation on `STATUS_SUCCESS` (`:270`),
  and keeps `STATUS_PENDING_USER_ACTION` without clearing.
- The coordinator routes events by `SessionRouting.accepts(activeSessionId, event.sessionId)`
  (`:118`) and, after process death (`activeSessionId == null`), accepts only events matching the
  persisted committed marker/session; terminal events clear `activeSessionId`.

## 6. Tests

`:app:testDebugUnitTest --rerun` → **BUILD SUCCESSFUL, 316 tests, 0 failures** (was 301);
updater package **117** (was 102): `UpdateVerifierTest` 52, `UpdatePauseAndHandoffTest` **15
(new)**, `UpdateStateRulesTest` 11, `UpdateJsonTest` 16, `ApkIdentityTest` 9,
`UpdateGoldenEnvelopeTest` 3, `UpdateSequenceTest` 1.

New regressions (`UpdatePauseAndHandoffTest`): `revokedManifestRecordsPauseAndOffersNoInstall`,
`signedPauseBlocksCachedArtifactAtRevalidation` (cancel → signed `revoked:true` → retry does not
hand the old APK), `pauseBlocksEvenEqualSequence`, `newerTrustedManifestLiftsPause`,
`newerRevocationOnlyManifestKeepsPause`, `revocationMergeDoesNotClearPause`,
`pauseIsAStateNotAnError`, `rejectingNewManifestInvalidatesCachedInstall`,
`transportFailureAndOrdinaryCancelKeepTheVerifiedInstall`, `rejectedManifestDropsArmedHandoff`,
`ordinaryCancelKeepsSameReleaseRetryable` (same allowed release after a normal cancel),
`duplicateHandoffIsIgnored`, `resultsAreBoundToTheirSession`,
`pendingIsRestoredOnlyBeforeTheTargetVersion`, `pendingIsNotRestoredWhilePaused`.

Evidence: `pult-artifacts/update-implementation/android-round4/` — 34 XML, log, patch.

## 7. Not done / blocked

- Runtime on AVD (double resume, process death in settings, signed pause across restart) — not
  executed in this round; unit-level only.
- P2 from DESIGNER-ROUND4 not taken: split `REVOKED_OFFERED` offered/both and
  `INSTALL_BUSY` CONFLICT/BLOCKED texts, "Разрешение получено…" message, duplicate dialog,
  `VERIFICATION_STALE` explanation, global banner outside ABOUT, `contentDescription`/liveRegion.
