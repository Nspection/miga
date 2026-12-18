package org.miga.android

import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test

class AdminSiteStatusTest {
    @Test fun expiryWordAndEnableUseTheSameFreshResult() {
        val expected = mapOf(0 to "сегодня", 1 to "через 1 день", 2 to "через 2 дня",
            5 to "через 5 дней", 11 to "через 11 дней")
        expected.forEach { (days, phrase) ->
            val status = SiteHttpsStatus.fromReply(reply("expiring").apply {
                getJSONObject("https").put("days_left", days)
            })
            assertTrue(status.text.contains("Сертификат истекает $phrase."))
            assertTrue(status.canEnable)
        }
    }

    @Test fun aNewFailedOrInvalidHttpsObservationDisablesEnable() {
        val trusted = SiteHttpsStatus.fromReply(reply("working").apply {
            getJSONObject("https").put("not_after", "2026-12-31")
        })
        assertTrue(trusted.text.contains("2026-12-31"))
        assertTrue(trusted.canEnable)

        val failures = mapOf(
            "missing" to "HTTPS не настроен.",
            "untrusted" to "Сертификат не является доверенным.",
            "expired" to "Срок действия сертификата истёк.",
            "mismatch" to "Сайт отдаёт не те файлы",
            "unreachable" to "Не удалось проверить HTTPS.",
        )
        failures.forEach { (state, phrase) ->
            val current = SiteHttpsStatus.fromReply(reply(state))
            assertFalse(current.canEnable)
            assertTrue(current.text.startsWith(phrase))
        }
        assertFalse(SiteHttpsStatus.fromReply(JSONObject()).canEnable)
        val timeout = SiteHttpsStatus.failed("Не удалось связаться с VPS.")
        assertFalse(timeout.canEnable)
        assertTrue(timeout.text.contains("Не удалось связаться с VPS."))
    }

    @Test fun statusFailuresKeepConfirmedSyncSuccessOrRefusalVisible() {
        val starting = SitePanelState().refreshed(reply("working").put("configured", true)
            .put("enabled", true).put("release", "1.3.40"))
        val completedSync = starting.copy(syncResult = "Сайт обновлён: версия 1.3.41.")
        val timedOut = completedSync.refreshFailed("Не удалось связаться с VPS.")
        assertEquals(completedSync.syncResult, timedOut.syncResult)
        assertTrue(timedOut.statusText.contains("Не удалось обновить состояние сайта."))
        assertFalse(timedOut.https?.canEnable == true)

        val refusedSync = starting.copy(syncResult = "VPS не смог создать временный каталог для выпуска.")
        val malformed = assertThrows(AdminCommandFailure::class.java) {
            refusedSync.refreshed(reply("working").put("configured", true))
        }
        assertEquals("invalid_response", malformed.reason)
        val rejectedStatus = refusedSync.refreshFailed("VPS вернул неполный ответ.")
        assertEquals(refusedSync.syncResult, rejectedStatus.syncResult)
        assertTrue(rejectedStatus.statusText.contains("VPS вернул неполный ответ."))
        assertFalse(rejectedStatus.https?.canEnable == true)
    }

    private fun reply(state: String) = JSONObject().put("https", JSONObject().put("state", state))
}
