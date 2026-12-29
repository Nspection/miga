package org.miga.android.update

import org.junit.Assert.assertFalse
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.time.Duration
import java.time.Instant

/**
 * MIGA-1 source rules that do not need an Android context: canonical origin validation
 * (DESIGNER §6.3), the fixed manifest path on every origin, and the 24-hour schedule (D8).
 * DataStore persistence itself is covered by the runtime acceptance plan (AVD, Q1).
 */
class UpdateSourceStoreTest {
    @Test fun currentSessionResultWinsOverStale503AndCancellationEvenAfterReopening() {
        val source = UpdateSource(UpdateSourceKind.SITE, "https://a.example.org", UpdateSourcePriority.SELECTED,
            revision = 7)
        val old = UpdateLastCheckRecord(Instant.EPOCH, UpdateLastCheckRecord.OUTCOME_FAILED,
            UpdateCodes.SOURCE_UNREACHABLE, null, source.origin, source.origin, source.revision)
        val now = Instant.parse("2026-12-12T00:00:00Z")
        val signature = old.copy(checkedAt = now, busyOrigin = null, code = UpdateCodes.SIG_INVALID)
        val available = signature.copy(outcome = UpdateLastCheckRecord.OUTCOME_AVAILABLE, code = null,
            version = "1.4.21", versionCode = 52)
        val current = available.copy(outcome = UpdateLastCheckRecord.OUTCOME_UP_TO_DATE, version = "1.4.20")
        for (result in listOf(signature, available, current)) {
            val state = UpdateUiState(installedVersionName = "1.4.20", installedVersionCode = 51,
                latestCheck = UpdateCheckSnapshot(source, result))
            // Old data after a failed write, a failed read, then a successful read.
            for (stored in listOf(UpdateCheckHistory(old), UpdateCheckHistory(old, cancelled = true),
                    UpdateCheckHistory(), UpdateCheckHistory(result))) {
                val effective = state.checkHistory(source, stored)
                assertEquals(UpdateCheckHistory(result), effective)
                assertEquals(now, effective.completed?.checkedAt)
                assertFalse(requireNotNull(effective.completed).isSourceBusy(source.origin))
                assertEquals(result == available, updatesSettingsStatus(state, effective).second)
                if (result == signature) assertEquals(UpdateSourceTexts.CHECK_SIGNATURE, lastResultText(effective.completed))
            }
            val cancelled = state.copy(latestCheck = UpdateCheckSnapshot(source, result, cancelled = true))
            val history = cancelled.checkHistory(source, UpdateCheckHistory(old))
            assertEquals(UpdateCheckHistory(result, cancelled = true), history)
            assertEquals(UpdateSourceTexts.CANCELLED to false, updatesSettingsStatus(cancelled, history))
            for (other in listOf(source.copy(revision = 8), source.copy(preferGitHub = true),
                    source.copy(channel = "other"), source.copy(origin = "https://b.example.org"))) {
                assertEquals(UpdateCheckHistory(), cancelled.checkHistory(other, UpdateCheckHistory()))
                assertEquals(UpdateCheckHistory(), state.checkHistory(other, UpdateCheckHistory()))
            }
        }
    }

    @Test fun missingManifestHasOneExplanationAndKeepsGitHubFallbackStatus() {
        val missing = UpdateLastCheckRecord(Instant.EPOCH, UpdateLastCheckRecord.OUTCOME_FAILED,
            UpdateCodes.NO_MANIFEST, null)
        for (summary in listOf(emptyList(), listOf("GitHub: недоступен."))) {
            val details = summary + listOfNotNull(checkFailureSourceStatus(UpdateDelivery.SITE, UpdateCodes.NO_MANIFEST)) +
                lastResultText(missing)
            assertEquals(summary + UpdateSourceTexts.NO_MANIFEST, details)
        }
        assertEquals("Выбранный сайт: недоступен.",
            checkFailureSourceStatus(UpdateDelivery.SITE, UpdateCodes.SOURCE_UNREACHABLE))
        assertEquals("Выбранный сайт: проверка доверия не пройдена.",
            checkFailureSourceStatus(UpdateDelivery.SITE, UpdateCodes.TLS))
    }

    @Test fun acceptedOfferIsRenderedAsInstalledWithoutChangingCheckHistory() {
        val checkedAt = Instant.parse("2026-12-12T00:00:00Z")
        val history = UpdateLastCheckRecord(checkedAt, UpdateLastCheckRecord.OUTCOME_AVAILABLE,
            null, "1.4.21-qa", versionCode = 52)
        assertEquals("Доступна версия 1.4.21-qa.", lastResultText(history, "1.4.20-qa", 51))
        assertTrue(history.isOfferAvailable("1.4.21-qa", 51))
        assertEquals("Установлена версия 1.4.21-qa.", lastResultText(history, "1.4.21-qa", 52))
        assertFalse(history.isOfferAvailable("1.4.21-qa", 52))
        assertEquals("Установлена версия 1.4.22-qa.", lastResultText(history, "1.4.22-qa", 53))
        assertEquals("Установлена версия 1.4.21-qa.", lastResultText(history.copy(versionCode = null), "1.4.21-qa", 52))
        assertEquals("", lastResultText(history))
        assertEquals(checkedAt, history.checkedAt)
        assertEquals(UpdateLastCheckRecord.OUTCOME_AVAILABLE, history.outcome)
    }

    @Test fun checkRecordReadbackKeepsOnlyTheEffectiveOrigin() {
        val a = "https://a.example.org"
        val b = "https://b.example.org"
        val checked = java.time.Instant.parse("2026-12-12T00:00:00Z")
        val choice = UpdateSourceChoice(UpdateSourceKind.SITE, b, checked.plusSeconds(1).toString())
        val old503 = UpdateLastCheckRecord(checked, UpdateLastCheckRecord.OUTCOME_FAILED,
            UpdateCodes.SOURCE_UNREACHABLE, null, busyOrigin = a)
        val legacy = UpdateLastCheckRecord(checked, UpdateLastCheckRecord.OUTCOME_AVAILABLE, null, "1.3.40")
        val bound = legacy.copy(origin = a)

        assertEquals(old503, old503.forSource(a, null))
        assertEquals(true, old503.forSource(a, null)?.isSourceBusy(a))
        assertEquals(null, old503.forSource(b, choice))
        assertEquals(legacy, legacy.forSource(a, null))
        assertEquals(null, legacy.forSource(b, choice))
        assertEquals(null, bound.forSource(b, choice))
        assertEquals(bound, bound.forSource(a, null))
    }


    @Test
    fun saved503IsSpecificToThatOriginAndKeepsTheSchedule() {
        val now = Instant.parse("2026-12-12T12:00:00Z")
        val origin = "https://miga-qa.invalid"
        val old = UpdateLastCheckRecord(now, UpdateLastCheckRecord.OUTCOME_FAILED,
            UpdateCodes.SOURCE_UNREACHABLE, null)
        val busy = old.copy(busyOrigin = origin)
        assertFalse(old.isSourceBusy(origin))
        assertTrue(busy.isSourceBusy(origin))
        assertFalse(busy.isSourceBusy("https://other.invalid"))
        assertFalse(UpdateCheckSchedule.isDue(busy, now.plusSeconds(86399)))
        assertTrue(UpdateCheckSchedule.isDue(busy, now.plusSeconds(86400)))
    }

    @Test
    fun acceptsPublicHttpsOrigins() {
        assertEquals("https://vps.example.com", UpdateOrigin.normalizeOrNull("https://vps.example.com"))
        assertEquals("https://vps.example.com", UpdateOrigin.normalizeOrNull("https://VPS.Example.COM./"))
        assertEquals("https://vps.example.com", UpdateOrigin.normalizeOrNull("  https://vps.example.com/  "))
        assertEquals("https://203.0.113.10", UpdateOrigin.normalizeOrNull("https://203.0.113.10"))
    }

    @Test
    fun rejectsNonPublicOrMalformedOrigins() {
        val rejected = listOf(
            "", "vps.example.com", "http://vps.example.com", "ftp://vps.example.com",
            "https://user:pass@vps.example.com", "https://vps.example.com/update",
            "https://vps.example.com?x=1", "https://vps.example.com#frag", "https://vps.example.com:8443",
            "https://localhost", "https://127.0.0.1", "https://10.0.0.5", "https://192.168.1.5",
            "https://169.254.1.1", "https://printer.local", "https://intranet",
        )
        for (origin in rejected) {
            assertNull("origin must be rejected: $origin", UpdateOrigin.normalizeOrNull(origin))
        }
    }

    @Test
    fun producesTheExactLocalValidationTexts() {
        assertEquals(UpdateSourceTexts.ORIGIN_EMPTY, UpdateOrigin.validationError(""))
        assertEquals(UpdateSourceTexts.ORIGIN_HTTP, UpdateOrigin.validationError("http://vps.example.com"))
        assertEquals(UpdateSourceTexts.ORIGIN_SCHEME, UpdateOrigin.validationError("vps.example.com"))
        assertEquals(UpdateSourceTexts.ORIGIN_USERINFO, UpdateOrigin.validationError("https://u:p@vps.example.com"))
        assertEquals(UpdateSourceTexts.ORIGIN_PATH, UpdateOrigin.validationError("https://vps.example.com/update"))
        assertEquals(UpdateSourceTexts.ORIGIN_PORT, UpdateOrigin.validationError("https://vps.example.com:8443"))
        assertEquals(UpdateSourceTexts.ORIGIN_LOCAL, UpdateOrigin.validationError("https://127.0.0.1"))
        assertNull(UpdateOrigin.validationError("https://vps.example.com"))
    }

    @Test
    fun manifestPathIsFixedForEveryOrigin() {
        val expected = if (org.miga.android.BuildConfig.VERSION_NAME.endsWith("-qa")) "qa" else "stable"
        assertEquals(expected, UpdateDefaults.CHANNEL)
        val site = UpdateSource(UpdateSourceKind.SITE, "https://vps.example.com", UpdateSourcePriority.SEED)
        assertEquals("https://vps.example.com/update/$expected/v2/manifest.json", site.manifestUrl)
        assertEquals("vps.example.com", site.host)
        assertTrue(!site.isOfficial)
        val official = UpdateSource(UpdateSourceKind.OFFICIAL, UpdateDefaults.OFFICIAL_ORIGIN,
            UpdateSourcePriority.SELECTED)
        assertEquals("https://45.90.16.221/update/$expected/v2/manifest.json", official.manifestUrl)
        assertTrue(official.isOfficial)
    }

    @Test
    fun dailyCheckIsDueAtStartAndAfter24Hours() {
        val now = Instant.parse("2026-12-11T12:00:00Z")
        assertTrue(UpdateCheckSchedule.isDue(null, now))
        val recent = UpdateLastCheckRecord(now.minus(Duration.ofHours(23)), UpdateLastCheckRecord.OUTCOME_UP_TO_DATE, null, "1.3.40")
        assertTrue(!UpdateCheckSchedule.isDue(recent, now))
        val old = UpdateLastCheckRecord(now.minus(Duration.ofHours(25)), UpdateLastCheckRecord.OUTCOME_UP_TO_DATE, null, "1.3.40")
        assertTrue(UpdateCheckSchedule.isDue(old, now))
        val exactly = UpdateLastCheckRecord(now.minus(Duration.ofHours(24)), UpdateLastCheckRecord.OUTCOME_FAILED, "UPD_NO_MANIFEST", null)
        assertTrue(UpdateCheckSchedule.isDue(exactly, now))
    }

    @Test
    fun originComparisonIsHostAndSchemeSensitive() {
        assertTrue(UpdateOrigin.sameOrigin("https://vps.example.com/update/x", "https://vps.example.com"))
        assertTrue(!UpdateOrigin.sameOrigin("https://evil.example/update/x", "https://vps.example.com"))
        assertTrue(!UpdateOrigin.sameOrigin("http://vps.example.com/update/x", "https://vps.example.com"))
    }

    @Test
    fun officialOriginIsTheBuildDefaultAndValid() {
        assertNotNull(UpdateOrigin.normalizeOrNull(UpdateDefaults.OFFICIAL_ORIGIN))
        assertEquals(UpdateDefaults.SOURCE_ORIGIN, UpdateOrigin.normalizeOrNull(UpdateDefaults.SOURCE_ORIGIN))
    }

    @Test
    fun sharedApkOfficialSeedIsNotAnOwnerSite() {
        // P2 #1: the shared APK keeps the official origin as its seed; it must not be shown as
        // «Сайт владельца» and «Вернуть официальный» must stay hidden.
        val resolved = UpdateSourceResolver.resolve(
            selection = null,
            seedOrigin = UpdateDefaults.OFFICIAL_ORIGIN,
            officialOrigin = UpdateDefaults.OFFICIAL_ORIGIN,
            channel = UpdateDefaults.CHANNEL,
        )
        assertTrue(resolved.isOfficial)
        assertEquals(UpdateSourcePriority.DEFAULT, resolved.priority)
        assertTrue(!resolved.seedSuperseded)
        assertEquals(UpdateSourceTexts.KIND_DEFAULT, resolved.kindText)
    }

    @Test
    fun personalizedFreshInstallUsesTheSiteSeed() {
        val resolved = UpdateSourceResolver.resolve(
            selection = null,
            seedOrigin = "https://vps.example.com",
            officialOrigin = UpdateDefaults.OFFICIAL_ORIGIN,
            channel = UpdateDefaults.CHANNEL,
        )
        assertTrue(!resolved.isOfficial)
        assertEquals(UpdateSourcePriority.SEED, resolved.priority)
        assertEquals("https://vps.example.com", resolved.origin)
        assertEquals(UpdateSourceTexts.KIND_SEED, resolved.kindText)
    }

    @Test
    fun installerSeedIsAdoptedAsADurableChoice() {
        // MIGA-2 п.18 (parity with Windows UpdateCoordinator.AdoptSeed): the personalized APK
        // seed is persisted once, so a later shared APK update (no seed) keeps the owner site.
        val seeded = UpdateSourceResolver.resolve(
            selection = null,
            seedOrigin = "https://vps.example.com",
            officialOrigin = UpdateDefaults.OFFICIAL_ORIGIN,
            channel = UpdateDefaults.CHANNEL,
        )
        val adoptedOrigin = UpdateSourceAdoption.adopt(seeded, selection = null)
        assertEquals("https://vps.example.com", adoptedOrigin)

        val adoptedChoice = UpdateSourceChoice(
            UpdateSourceKind.SITE,
            adoptedOrigin,
            "2026-12-11T00:00:00Z",
            UpdateSourceChoice.SOURCE_INSTALLER_ADOPTED,
        )
        val afterAdoption = UpdateSourceResolver.resolve(
            adoptedChoice, null, UpdateDefaults.OFFICIAL_ORIGIN, UpdateDefaults.CHANNEL)
        assertEquals("https://vps.example.com", afterAdoption.origin)
        assertEquals(UpdateSourcePriority.SEED, afterAdoption.priority)
        assertEquals(UpdateSourceTexts.KIND_SEED, afterAdoption.kindText)
        assertTrue(!afterAdoption.seedSuperseded)

        // After the shared APK update the seed component is gone; the saved choice still wins.
        val afterSharedUpdate = UpdateSourceResolver.resolve(
            adoptedChoice, null, UpdateDefaults.OFFICIAL_ORIGIN, UpdateDefaults.CHANNEL)
        assertEquals("https://vps.example.com", afterSharedUpdate.origin)
        assertTrue(!afterSharedUpdate.isOfficial)

        // Adoption runs once: an explicit choice (even official) is never overwritten, and the
        // shared build whose seed is the official origin has nothing to adopt.
        assertNull(UpdateSourceAdoption.adopt(afterAdoption, adoptedChoice))
        val officialChoice = UpdateSourceChoice(
            UpdateSourceKind.OFFICIAL, null, "2026-12-11T00:00:00Z")
        assertNull(UpdateSourceAdoption.adopt(
            UpdateSourceResolver.resolve(officialChoice, "https://vps.example.com",
                UpdateDefaults.OFFICIAL_ORIGIN, UpdateDefaults.CHANNEL), officialChoice))
        val sharedSeed = UpdateSourceResolver.resolve(
            null, UpdateDefaults.OFFICIAL_ORIGIN, UpdateDefaults.OFFICIAL_ORIGIN, UpdateDefaults.CHANNEL)
        assertEquals(UpdateSourcePriority.DEFAULT, sharedSeed.priority)
        assertNull(UpdateSourceAdoption.adopt(sharedSeed, null))
    }

    @Test
    fun aNewPersonalizationDoesNotSilentlyReplaceTheAdoptedSeed() {
        // P3: adopted seed + a new MSI/APK personalization: the saved site stays, and the UI
        // says that the new installer suggestion is not applied.
        val adopted = UpdateSourceChoice(
            UpdateSourceKind.SITE,
            "https://vps.example.com",
            "2026-12-11T00:00:00Z",
            UpdateSourceChoice.SOURCE_INSTALLER_ADOPTED,
        )
        val overNewSeed = UpdateSourceResolver.resolve(
            selection = adopted,
            seedOrigin = "https://new-owner.example.com",
            officialOrigin = UpdateDefaults.OFFICIAL_ORIGIN,
            channel = UpdateDefaults.CHANNEL,
        )
        assertEquals("https://vps.example.com", overNewSeed.origin)
        assertEquals(UpdateSourcePriority.SEED, overNewSeed.priority)
        assertTrue(overNewSeed.seedSuperseded)
        assertEquals(UpdateSourceTexts.KIND_SAVED_OVER_SEED, overNewSeed.kindText)
    }

    @Test
    fun acceptsPublicIpv6OriginsLikeTheOtherClients() {
        // P3: Windows, the signing CA and the Python verifier accept public IPv6 literals with
        // the same canonical form; Android must not reject a source the others accept.
        assertEquals("https://[2001:db8::1]", UpdateOrigin.normalizeOrNull("https://[2001:DB8::1]/"))
        assertNull(UpdateOrigin.normalizeOrNull("https://[::1]"))
        assertNull(UpdateOrigin.normalizeOrNull("https://[fe80::1]"))
        assertNull(UpdateOrigin.normalizeOrNull("https://[::ffff:192.168.0.1]"))
        assertNull(UpdateOrigin.validationError("https://[2001:db8::1]"))
        assertEquals(UpdateSourceTexts.ORIGIN_PORT,
            UpdateOrigin.validationError("https://[2001:db8::1]:8443"))
    }

    @Test
    fun signatureFailuresFromTheLastCheckUseTheSourceText() {
        // D14 (04-UX §3.6): unknown key and broken base64 are signature failures too; the
        // source block must not fall back to the generic "check failed" text.
        fun failed(code: String) = UpdateLastCheckRecord(
            Instant.parse("2026-12-11T12:00:00Z"), UpdateLastCheckRecord.OUTCOME_FAILED, code, null)
        assertEquals(UpdateSourceTexts.CHECK_SIGNATURE, lastResultText(failed(UpdateCodes.KEY_UNKNOWN)))
        assertEquals(UpdateSourceTexts.CHECK_SIGNATURE, lastResultText(failed(UpdateCodes.BASE64)))
        assertEquals(UpdateSourceTexts.CHECK_SIGNATURE, lastResultText(failed(UpdateCodes.SIG_INVALID)))
        assertEquals(UpdateSourceTexts.CHECK_SIGNATURE, lastResultText(failed(UpdateCodes.ENVELOPE)))
        assertEquals(UpdateSourceTexts.CHECK_SIGNATURE, lastResultText(failed(UpdateCodes.CANONICAL)))
        assertEquals(UpdateSourceTexts.CHECK_SIGNATURE, lastResultText(failed(UpdateCodes.SCHEMA)))
        for (code in listOf(UpdateCodes.SOURCE_UNREACHABLE, UpdateCodes.NO_MANIFEST)) {
            val message = lastResultText(failed(code))
            assertFalse(message.contains("верните официальный", ignoreCase = true))
            assertEquals(message, UpdateTexts.error(code, null))
        }
        // Other failures keep their own texts.
        assertEquals(UpdateSourceTexts.UNREACHABLE, lastResultText(failed(UpdateCodes.SOURCE_UNREACHABLE)))
        assertEquals(UpdateSourceTexts.FAILED, lastResultText(failed("UPD_FETCH")))
        assertEquals("Источник не изменён.", UpdateSourceTexts.NOT_CHANGED)
        assertTrue(!UpdateSourceTexts.SIGNATURE.contains("Установка", ignoreCase = true))
    }

    @Test
    fun availableDotUsesASemanticVersionComparison() {
        // P3: after installing 1.3.40 the offered 1.3.40 must not keep the dot, even when the
        // installed versionName carries a suffix; a genuinely newer offer does.
        assertTrue(isOfferNewer("1.3.40", "1.3.38"))
        assertTrue(!isOfferNewer("1.3.40", "1.3.40"))
        assertTrue(!isOfferNewer("1.3.40-qa", "1.3.40"))
        assertTrue(!isOfferNewer("1.3.40", "1.3.40-qa"))
        assertTrue(isOfferNewer("1.3.40", "1.3.38-qa"))
        assertTrue(isOfferNewer("1.3.40", "1.3.39.9"))
        assertTrue(!isOfferNewer(null, "1.3.40"))
        assertTrue(isOfferNewer("1.3.40", null))
        assertTrue(!isOfferNewer("nightly", "1.3.40"))
    }

    @Test
    fun signatureFailureUsesTheSourceTextNotTheInstallText() {
        // D14: a failed source check must not read like a failed installation.
        assertEquals("Подпись данных об обновлении не подтверждена. Источник не сохранён.",
            UpdateSourceTexts.SIGNATURE)
        assertTrue(!UpdateSourceTexts.SIGNATURE.contains("Установка", ignoreCase = true))
        assertEquals("Источник не изменён.", UpdateSourceTexts.NOT_CHANGED)
        assertEquals("По этому адресу нет данных об обновлениях MIGA.", UpdateSourceTexts.NO_MANIFEST_STEP)
    }

    @Test
    fun savedChoiceBeatsTheSeedAndExplainsIt() {
        val official = UpdateSourceResolver.resolve(
            selection = UpdateSourceChoice(UpdateSourceKind.OFFICIAL, null, "2026-12-11T00:00:00Z"),
            seedOrigin = "https://vps.example.com",
            officialOrigin = UpdateDefaults.OFFICIAL_ORIGIN,
            channel = UpdateDefaults.CHANNEL,
        )
        assertTrue(official.isOfficial)
        assertEquals(UpdateSourcePriority.SELECTED, official.priority)
        assertTrue(official.seedSuperseded)
        assertEquals(UpdateSourceTexts.KIND_SAVED_OVER_SEED, official.kindText)

        val otherSite = UpdateSourceResolver.resolve(
            selection = UpdateSourceChoice(UpdateSourceKind.SITE, "https://site-b.example", "2026-12-11T00:00:00Z"),
            seedOrigin = "https://vps.example.com",
            officialOrigin = UpdateDefaults.OFFICIAL_ORIGIN,
            channel = UpdateDefaults.CHANNEL,
        )
        assertEquals("https://site-b.example", otherSite.origin)
        assertTrue(otherSite.seedSuperseded)
        assertEquals(UpdateSourceTexts.KIND_SAVED_OVER_SEED, otherSite.kindText)
    }

    @Test
    fun preflightStepFourRejectsStaleReusedAndRevokedData() {
        // P2 #2: sequence roolback, "same sequence, different bytes", revocation and a
        // regressing revocation counter are separate refusals.
        val stored = StoredUpdateState(
            sequence = 100,
            manifestSha256 = "a".repeat(64),
            keyId = "key-a",
            revocationSequence = 5,
            revokedKeys = emptySet(),
            revokedReleases = emptySet(),
        )
        assertEquals(UpdateSourceTexts.STALE, UpdateSourcePreflightPolicy.evaluate(
            manifestSequence = 99, manifestSha256 = "b".repeat(64), revoked = false,
            signatureKeyIds = setOf("key-a"), revokedKeys = emptySet(),
            revocationSequence = 5, stored = stored,
        ))
        assertEquals(UpdateSourceTexts.SEQUENCE_CONFLICT, UpdateSourcePreflightPolicy.evaluate(
            manifestSequence = 100, manifestSha256 = "b".repeat(64), revoked = false,
            signatureKeyIds = setOf("key-a"), revokedKeys = emptySet(),
            revocationSequence = 5, stored = stored,
        ))
        assertEquals(null, UpdateSourcePreflightPolicy.evaluate(
            manifestSequence = 100, manifestSha256 = "a".repeat(64), revoked = false,
            signatureKeyIds = setOf("key-a"), revokedKeys = emptySet(),
            revocationSequence = 5, stored = stored,
        ))
        assertEquals(null, UpdateSourcePreflightPolicy.evaluate(
            manifestSequence = 101, manifestSha256 = "c".repeat(64), revoked = false,
            signatureKeyIds = setOf("key-a"), revokedKeys = emptySet(),
            revocationSequence = 6, stored = stored,
        ))
        assertEquals(UpdateSourceTexts.REVOKED, UpdateSourcePreflightPolicy.evaluate(
            manifestSequence = 101, manifestSha256 = "c".repeat(64), revoked = true,
            signatureKeyIds = setOf("key-a"), revokedKeys = emptySet(),
            revocationSequence = 6, stored = stored,
        ))
        assertEquals(UpdateSourceTexts.REVOKED, UpdateSourcePreflightPolicy.evaluate(
            manifestSequence = 101, manifestSha256 = "c".repeat(64), revoked = false,
            signatureKeyIds = setOf("key-b"), revokedKeys = setOf("key-b"),
            revocationSequence = 6, stored = stored,
        ))
        assertEquals(UpdateSourceTexts.REVOKED, UpdateSourcePreflightPolicy.evaluate(
            manifestSequence = 101, manifestSha256 = "c".repeat(64), revoked = false,
            signatureKeyIds = setOf("key-a"), revokedKeys = emptySet(),
            revocationSequence = 4, stored = stored,
        ))
    }
}
