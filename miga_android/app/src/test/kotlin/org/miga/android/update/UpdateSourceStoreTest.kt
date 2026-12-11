package org.miga.android.update

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.time.Duration
import java.time.Instant

/**
 * MIGA-1 source rules that do not need an Android context: canonical origin validation
 * (DESIGNER §4.6), the fixed manifest path on every origin, and the 24-hour schedule (D8).
 * DataStore persistence itself is covered by the runtime acceptance plan (AVD, Q1).
 */
class UpdateSourceStoreTest {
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
        val site = UpdateSource(UpdateSourceKind.SITE, "https://vps.example.com", UpdateSourcePriority.SEED)
        assertEquals("https://vps.example.com/update/qa/v2/manifest.json", site.manifestUrl)
        assertEquals("vps.example.com", site.host)
        assertTrue(!site.isOfficial)
        val official = UpdateSource(UpdateSourceKind.OFFICIAL, UpdateDefaults.OFFICIAL_ORIGIN,
            UpdateSourcePriority.SELECTED)
        assertEquals("https://45.90.16.221/update/qa/v2/manifest.json", official.manifestUrl)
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
}
