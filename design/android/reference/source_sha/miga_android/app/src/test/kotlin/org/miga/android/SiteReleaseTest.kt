package org.miga.android

import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test

class SiteReleaseTest {
    @Test fun sitePlanKeepsExplicitChoiceAndUsesVerifiedSuggestionOnlyForNewSites() {
        val status = JSONObject().put("site_setup_v2", true).put("suggested_channel", "qa")
        assertEquals("qa", siteChannel(status, null, "stable"))
        assertEquals("stable", siteChannel(status, "stable", "qa"))
        status.put("configured", true).put("channel", "stable")
        assertEquals("stable", siteChannel(status, null, "qa"))
        assertEquals("qa", siteChannel(status, "qa", "stable"))
        assertEquals("qa", siteChannel(null, null, "qa"))
        assertEquals("stable", siteChannel(JSONObject().put("site_setup_v2", true), null, "qa"))
    }

    @Test fun replacementIsExplicitAndFolderIsVerifiedInTheSameSetup() {
        val status = JSONObject()
        assertEquals("Настроить или заменить сайт MIGA", siteSetupLabel(status))
        assertEquals("Создать сайт", siteSetupLabel(status.put("site_setup_v2", true)))
        assertEquals("Заменить сайт MIGA", siteSetupLabel(status.put("legacy_site", true)))
        val origin = "https://example.org"
        assertEquals(listOf("--channel", "qa", "--replace-legacy"),
            siteArguments(origin, "full", channel = "qa", replaceLegacy = true).takeLast(3))
        val stage = "/tmp/miga-site-abc12_34"
        assertEquals(listOf("--channel", "stable", "--replace-legacy", "--folder", stage),
            siteArguments(origin, "light", channel = "stable", replaceLegacy = true, folder = stage).takeLast(5))
        assertThrows(IllegalArgumentException::class.java) { siteArguments(origin, "light", folder = stage) }
        assertThrows(IllegalArgumentException::class.java) {
            siteArguments(origin, "light", channel = "qa", folder = "/tmp/..")
        }
        assertFalse("--replace-legacy" in siteArguments(origin, "full", channel = "stable"))
        assertThrows(IllegalArgumentException::class.java) { siteArguments(origin, null, replaceLegacy = true) }
        assertThrows(IllegalArgumentException::class.java) { siteArguments(origin, "full", channel = "custom") }
    }

    @Test fun changingSiteRequiresAReviewButUpgradingOldModuleHonorsTheCombinedAction() {
        val address = "https://example.org"
        val before = JSONObject().put("configured", false)
        val current = JSONObject().put("configured", false).put("site_setup_v2", true).put("legacy_site", true)
        assertTrue(confirmSiteTarget(before, current, address))
        assertTrue(confirmSiteTarget(null, current, address))
        before.put("site_setup_v2", true).put("legacy_site", false)
        assertThrows(AdminCommandFailure::class.java) { confirmSiteTarget(before, current, address) }
        current.put("legacy_site", false)
        assertFalse(confirmSiteTarget(before, current, address))
        current.put("configured", true)
        assertThrows(AdminCommandFailure::class.java) { confirmSiteTarget(before, current, address) }
        current.put("configured", false).put("origin", "https://other.example.org")
        assertThrows(AdminCommandFailure::class.java) { confirmSiteTarget(before, current, address) }
    }

    @Test fun preflightExplainsConflictsWithoutExposingRawErrorCodes() {
        val reply = JSONObject("""{"errors":["port_443_busy","docker_unavailable","unknown_reason"],
            "checks":{"listeners":{"443":"apache2"}}}""")
        val text = sitePreflightErrors(reply)
        assertTrue(text.contains("443") && text.contains("apache2") && text.contains("Docker"))
        assertFalse(text.contains("_"))
    }

    @Test fun defaultAddressExcludesNonPublicHosts() {
        assertEquals("https://8.8.8.8", publicSiteOrigin("8.8.8.8"))
        assertEquals("https://vpn.example.org", publicSiteOrigin("VPN.EXAMPLE.ORG"))
        listOf("localhost", "10.1.2.3", "127.0.0.1", "192.168.1.1", "100.64.1.1", "198.18.0.1",
            "203.0.113.5", "vpn.local", "owner@vps.org", "1.1.1.1:22", "vps.org/path", "::1").forEach {
            assertNull(it, publicSiteOrigin(it))
        }
        assertNull(JSONObject().put("origin", JSONObject.NULL).siteOrigin())
    }

    @Test fun credentialsRequireAnExactServerReceipt() {
        val access = SiteAccess.generate()
        val reset = SiteAccess.generate(access.login)
        assertNotEquals(access.password, reset.password)
        assertNotEquals(access.login, SiteAccess.generate().login)
        assertTrue(access.password.length in 24..72)
        assertTrue(access.request.matches(Regex("[0-9a-f]{32}")))
        assertFalse(access.toString().contains(access.password))
        assertEquals(access.password, access.stdin().getString("password"))
        assertFalse(access.confirmedBy(JSONObject()))
        assertFalse(access.confirmedBy(reset.stdin()))
        assertTrue(access.confirmedBy(JSONObject().put("owner_request_id", access.request)))
    }

    @Test fun selectionAcceptsExactlyOneOfEachInstaller() {
        assertEquals("a.MSI" to "b.Apk", installerNames(listOf("a.MSI", "b.Apk", "notes.txt")))
        for (names in listOf(listOf("a.msi"), listOf("b.apk"), listOf("a.msi", "a.msi", "b.apk")))
            assertThrows(AdminCommandFailure::class.java) { installerNames(names) }
    }

    @Test fun previewAndFolderAreSeparateAndValidated() {
        val origin = "https://example.org"
        val folder = "/tmp/miga-site-abc12_34"
        assertEquals(listOf("github", "--origin", origin, "--channel", "stable", "--json", "--check-only"),
            githubArguments(origin, "stable", true, null))
        assertEquals(listOf("--folder", folder), githubArguments(origin, "qa", false, folder).takeLast(2))
        assertThrows(IllegalArgumentException::class.java) { githubArguments(origin, "stable", true, folder) }
        assertThrows(IllegalArgumentException::class.java) { githubArguments(origin, "stable", false, "/tmp/..") }
        assertThrows(IllegalArgumentException::class.java) { githubArguments(origin, "other", false, null) }
    }

    @Test fun successRequiresTheExactConfirmedPublication() {
        val origin = "https://example.org"
        val result = JSONObject().put("release", "1.4.2")
        val status = JSONObject().put("release", "1.4.2").put("origin", origin)
            .put("enabled", true).put("source", "github").put("channel", "stable")
        fun notice(folder: Boolean = false) = publicationNotice(result, status, origin, "stable", folder)
        assertTrue(notice().contains("опубликован"))
        assertTrue(notice(true).contains("не подтверждена"))
        status.put("enabled", false)
        assertTrue(notice().contains("отключённым"))
        status.put("release", "1.4.1")
        assertTrue(notice().contains("не подтверждена"))
    }

    @Test fun oldServerWithNoReleaseStillHasAnAddress() {
        val old = JSONObject().put("configured", false).put("origin", "https://vpn.example.org")
        val state = SitePanelState().refreshed(old)
        assertTrue(state.statusText.contains("ещё не опубликован"))
        assertEquals("https://vpn.example.org", state.reply?.siteOrigin())
        assertFalse(old.optBoolean("github_supported"))
    }

    @Test fun checkTimeUsesLocalDateAcrossMidnight() {
        val zone = java.time.ZoneId.of("Europe/Moscow")
        assertEquals("15.12.2026, 01:05", localSiteCheckTime("2026-12-14T22:05:45Z", zone))
        assertEquals("время неизвестно", localSiteCheckTime("invalid", zone))
    }
}
