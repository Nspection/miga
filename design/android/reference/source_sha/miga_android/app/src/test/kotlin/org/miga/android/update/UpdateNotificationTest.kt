package org.miga.android.update

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class UpdateNotificationTest {
    private val now = 1_800_000_000L
    private val day = 24 * 60 * 60L
    private val dayMillis = 24 * 60 * 60 * 1000L

    private fun offer(nowSeconds: Long = now) = UpdateOffer(
        context = UpdateOfferContext("android", "https://example.org", "qa", 41, 42, "key-a",
            "a".repeat(64), "apk", 1234),
        versionName = "1.4.11-qa",
        manifestSha256 = "a".repeat(64),
        keyId = "key-a",
        acceptedAtSeconds = nowSeconds,
        notBeforeSeconds = nowSeconds - 60,
        notAfterSeconds = nowSeconds + day,
        artifactSize = 1234,
    )

    @Test fun reminderIsTwentyFourHoursFromActualShowIncludingClockMovedBack() {
        assertTrue(UpdateReminderRules.isDue(now, null))
        assertFalse(UpdateReminderRules.isDue(now + dayMillis - 60_000, now))
        assertTrue(UpdateReminderRules.isDue(now + dayMillis, now))
        // Clock moved backwards: never shortens the interval; deadline stays absolute UTC.
        assertFalse(UpdateReminderRules.isDue(now - 3 * 60 * 60 * 1000L, now))
        assertEquals(now + dayMillis, UpdateReminderRules.nextDueAtUtcMillis(now))
        assertTrue(UpdateReminderRules.isDue(now + dayMillis + 5, now))
    }

    @Test fun offerReuseIsBoundedByOneDayAndSignatureWindow() {
        val value = offer()
        assertTrue(value.isFreshAt(now))
        assertFalse("clock moved before verification", value.isFreshAt(now - 1))
        assertTrue(value.isFreshAt(now + day))
        assertFalse("older than one day", value.isFreshAt(now + day + 1))
        val expiring = offer().copy(notAfterSeconds = now + 30)
        assertTrue("10 minute verifier skew is kept", expiring.isFreshAt(now + 30 + UpdateVerifier.CLOCK_SKEW_SECONDS))
        assertFalse(expiring.isFreshAt(now + 30 + UpdateVerifier.CLOCK_SKEW_SECONDS + 1))
        val notYet = offer().copy(notBeforeSeconds = now + 700)
        assertFalse(notYet.isFreshAt(now))
        assertTrue(notYet.isFreshAt(now + 100))
        assertTrue(notYet.isFreshAt(now + 700))
    }

    @Test fun offerContextKeyChangesWithEveryConsentComponent() {
        val base = UpdateOfferContext("android", "https://example.org", "qa", 41, 42, "key-a",
            "a".repeat(64), "apk", 1234)
        assertNotEquals(base.copy(source = "https://other.example").key, base.key)
        assertNotEquals(base.copy(channel = "stable").key, base.key)
        assertNotEquals(base.copy(installedVersionCode = 40).key, base.key)
        assertNotEquals(base.copy(targetVersionCode = 43).key, base.key)
        assertNotEquals(base.copy(manifestKeyId = "key-b").key, base.key)
        assertNotEquals(base.copy(manifestSha256 = "b".repeat(64)).key, base.key)
        assertNotEquals(base.copy(artifactKind = "msp").key, base.key)
        assertNotEquals(base.copy(artifactSize = 1235).key, base.key)
        assertNotEquals(base.copy(platform = "windows").key, base.key)
        // Key is deterministic and the context can be built from a verified manifest.
        assertEquals(base.key, base.copy().key)
    }

    @Test fun contextFromVerifiedManifestUsesSourceAndVersionCode() {
        val verifier = verifierForTests()
        val verified = verifier.verify(ManifestFixture(versionCode = 42, versionName = "1.4.11-qa").build(),
            UpdateFixture.installed(versionCode = 41, versionName = "1.4.9-qa"), StoredUpdateState(), now)
        val source = UpdateSource(UpdateSourceKind.SITE, "https://Example.org/", UpdateSourcePriority.SELECTED, "qa")
        val context = UpdateOfferContext.android(source, verified, UpdateFixture.installed(versionCode = 41, versionName = "1.4.9-qa"), "qa")
        assertEquals("https://example.org", context.source)
        assertEquals(41, context.installedVersionCode)
        assertEquals(42, context.targetVersionCode)
        assertEquals("qa", context.channel)
        assertEquals("apk", context.artifactKind)
        assertEquals(verified.release.size, context.artifactSize)
        assertEquals(verified.payload.keyId, context.manifestKeyId)
        assertEquals(verified.manifestSha256, context.manifestSha256)
        val update = UpdateOffer.from(source, verified, UpdateFixture.installed(versionCode = 41, versionName = "1.4.9-qa"), "qa")
        assertEquals("1.4.11-qa", update.versionName)
        assertTrue(update.isFreshAt(now))
    }

    @Test fun startupIsAlwaysDueAndSuccessStartsDailyInterval() {
        val planner = UpdateAutoCheckPlanner()
        assertTrue(planner.isInitialDue)
        assertTrue(planner.isDue(now))
        planner.observeSuccess(now)
        assertFalse(planner.isInitialDue)
        assertFalse(planner.isDue(now + day - 1))
        assertTrue(planner.isDue(now + day))
    }

    @Test fun networkFailuresFollowOneFiveFifteenThenSixtyMinutes() {
        val planner = UpdateAutoCheckPlanner()
        val expected = listOf(60L, 300L, 900L, 3600L, 3600L)
        var at = now
        for (delay in expected) {
            planner.observeFailure(at, network = true)
            assertEquals(at + delay, planner.nextCheckAtSeconds(at))
            assertFalse(planner.isDue(at + delay - 1))
            assertTrue(planner.isDue(at + delay))
            at += delay
        }
        assertEquals(5, planner.consecutiveNetworkFailures)
    }

    @Test fun networkRetryNeverPostponesDailyAnchorAndBusyIsNotAResult() {
        val planner = UpdateAutoCheckPlanner()
        planner.observeSuccess(now)
        val anchor = planner.dailyAnchor
        // Manual check fails in the network, less than a day after the successful one.
        val failureAt = now + 3_600
        planner.observeFailure(failureAt, network = true)
        assertEquals(anchor, planner.dailyAnchor)
        assertEquals(failureAt + 60, planner.nextCheckAtSeconds(failureAt))
        // Even after the longest backoff, a failure shortly before the daily deadline must
        // not push the next check past the original daily anchor + 24h.
        val dailyDue = now + day
        val lateFailure = dailyDue - 100
        repeat(4) { planner.observeFailure(lateFailure, network = true) }
        assertEquals(3600L, UpdateAutoCheckRules.retryDelaySeconds(planner.consecutiveNetworkFailures))
        assertEquals(dailyDue, planner.nextCheckAtSeconds(lateFailure))
        // Busy does not change any counter or deadline.
        val before = planner.nextCheckAtSeconds(lateFailure)
        val failuresBeforeBusy = planner.consecutiveNetworkFailures
        planner.observeBusy()
        assertEquals(before, planner.nextCheckAtSeconds(lateFailure))
        assertEquals(failuresBeforeBusy, planner.consecutiveNetworkFailures)
    }

    @Test fun nonNetworkFailureDoesNotAdvanceDailyAnchorAndClockBackDoesNotShorten() {
        val planner = UpdateAutoCheckPlanner()
        planner.observeSuccess(now)
        planner.observeFailure(now + 100, network = false)
        assertEquals(now, planner.dailyAnchor)
        assertEquals(0, planner.consecutiveNetworkFailures)
        assertFalse(planner.lastWasNetworkFailure)
        assertTrue(planner.nextCheckAtSeconds(now + 100) > now + 100)
        // Moving the wall clock backwards keeps absolute retry/deadline values.
        val deadline = planner.nextCheckAtSeconds(now + 100)
        assertFalse(planner.isDue(now - 10 * day))
        assertEquals(deadline, planner.nextCheckAtSeconds(now - 10 * day))
    }
}
