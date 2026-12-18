package org.miga.android

import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test

class SiteUpdateTest {
    private val origin = "https://example.org"

    @Test fun addressesPreferServerFieldsAndFallBackToSiteMode() {
        val full = JSONObject().put("origin", origin).put("site_mode", "full")
            .put("site_url", "$origin/").put("login_url", "$origin/?p=login")
            .put("download_url", "$origin/?p=download")
        val fullLinks = siteLinks(full)
        assertEquals("$origin/", fullLinks.siteUrl)
        assertEquals("$origin/?p=login", fullLinks.loginUrl)
        assertEquals("$origin/?p=download", fullLinks.downloadUrl)
        assertTrue(fullLinks.full)

        val light = JSONObject().put("origin", origin).put("site_mode", "light")
            .put("site_url", "$origin/miga/").put("login_url", JSONObject.NULL)
            .put("download_url", "$origin/miga/")
        val lightLinks = siteLinks(light)
        assertEquals("$origin/miga/", lightLinks.siteUrl)
        assertNull(lightLinks.loginUrl)
        assertEquals("$origin/miga/", lightLinks.downloadUrl)
        assertFalse(lightLinks.full)

        // Old module without explicit URL fields.
        val oldFull = JSONObject().put("origin", origin).put("site_mode", "full")
        assertEquals("$origin/", siteLinks(oldFull).siteUrl)
        assertEquals("$origin/?p=login", siteLinks(oldFull).loginUrl)
        assertEquals("$origin/?p=download", siteLinks(oldFull).downloadUrl)
        val oldLight = JSONObject().put("origin", origin).put("site_mode", "light")
        assertEquals("$origin/miga/", siteLinks(oldLight).siteUrl)
        assertNull(siteLinks(oldLight).loginUrl)
        assertEquals("$origin/miga/", siteLinks(oldLight).downloadUrl)

        val none = siteLinks(JSONObject())
        assertNull(none.siteUrl)
        assertNull(none.loginUrl)
        assertNull(none.downloadUrl)
    }

    @Test fun plannedAddressMatchesSiteType() {
        assertEquals("$origin/", plannedSiteUrl(origin, light = false))
        assertEquals("$origin/miga/", plannedSiteUrl(origin, light = true))
        assertNull(plannedSiteUrl("http://example.org", light = false))
        assertNull(plannedSiteUrl("bad", light = true))
    }

    @Test fun ownerRulesValidateLoginAndPasswordBytes() {
        assertTrue(SiteOwnerRules.validLogin("owner-abc_123"))
        assertTrue(SiteOwnerRules.validLogin("a.b"))
        assertFalse(SiteOwnerRules.validLogin("ab"))
        assertFalse(SiteOwnerRules.validLogin("a".repeat(65)))
        assertFalse(SiteOwnerRules.validLogin("owner name"))
        // Unified PHP/Android contract: Unicode letters/digits plus `_ . -`.
        assertTrue(SiteOwnerRules.validLogin("владелец"))
        assertTrue(SiteOwnerRules.validLogin("用户123"))
        assertTrue(SiteOwnerRules.validLogin("имя.owner-1"))
        assertTrue(SiteOwnerRules.validLogin("я".repeat(64)))
        assertFalse(SiteOwnerRules.validLogin("owner😀"))
        assertFalse(SiteOwnerRules.validLogin(" два"))
        assertFalse(SiteOwnerRules.validLogin("owner!"))
        assertNull(SiteOwnerRules.loginError("owner"))
        assertNotNull(SiteOwnerRules.loginError("ab"))

        // 12..72 UTF-8 bytes, not characters.
        assertTrue(SiteOwnerRules.validPassword("я".repeat(6))) // 12 bytes, 6 characters
        assertFalse(SiteOwnerRules.validPassword("я".repeat(5))) // 10 bytes
        assertTrue(SiteOwnerRules.validPassword("a".repeat(12)))
        assertTrue(SiteOwnerRules.validPassword("a".repeat(72)))
        assertFalse(SiteOwnerRules.validPassword("a".repeat(73)))
        assertFalse(SiteOwnerRules.validPassword("a".repeat(11)))
        assertFalse(SiteOwnerRules.validPassword("a".repeat(12) + "\u0000"))
        assertNull(SiteOwnerRules.passwordError("a".repeat(32)))
        assertNotNull(SiteOwnerRules.passwordError("short"))
    }

    @Test fun generatedOwnerCredentialsFitTheContractAndCanBeEdited() {
        val generated = SiteAccess.generate()
        assertTrue(generated.login.matches(Regex("owner-[a-z0-9]{10}")))
        assertTrue(SiteOwnerRules.validLogin(generated.login))
        assertTrue(generated.password.length == 32)
        assertTrue(SiteOwnerRules.validPassword(generated.password))
        assertFalse(generated.password.contains('='))

        val edited = SiteAccess.of("my_owner", "correct horse battery", generated.request)
        assertEquals("my_owner", edited.login)
        assertEquals("correct horse battery", edited.password)
        assertEquals(generated.request, edited.request)
        assertTrue(runCatching { SiteAccess.of("ab", "a".repeat(12), generated.request) }.isFailure)
        assertTrue(runCatching { SiteAccess.of("owner", "short", generated.request) }.isFailure)
    }

    @Test fun ownerCheckArgumentsNeverCarryPassword() {
        assertEquals(listOf("site-owner-check", "--origin", origin, "--login", "owner-x", "--json"),
            siteOwnerCheckArguments(origin, "owner-x"))
        assertThrows(IllegalArgumentException::class.java) { siteOwnerCheckArguments(origin, "ab") }
        assertEquals("available", ownerCheckState(JSONObject().put("ok", true).put("state", "available")
            .put("available", true)))
        assertEquals("taken", ownerCheckState(JSONObject().put("ok", true).put("state", "taken")
            .put("available", false)))
        assertEquals("invalid", ownerCheckState(JSONObject().put("ok", true).put("state", "invalid")
            .put("available", false)))
        assertThrows(AdminCommandFailure::class.java) {
            ownerCheckState(JSONObject().put("ok", false).put("error", "owner_check_failed"))
        }
        assertThrows(AdminCommandFailure::class.java) {
            ownerCheckState(JSONObject().put("ok", true).put("state", "weird"))
        }
    }

    @Test fun updateCommandsHaveTheExpectedShape() {
        assertEquals(
            listOf("site-update-check", "--origin", origin, "--channel", "qa", "--json"),
            siteUpdateCheckArguments(origin, "qa"),
        )
        val sha = "a".repeat(64)
        assertEquals(
            listOf("site-update", "--origin", origin, "--channel", "qa", "--expected-release", "1.4.2",
                "--expected-manifest-sha256", sha, "--json"),
            siteUpdateArguments(origin, "qa", "1.4.2", sha),
        )
        assertEquals(
            listOf("site-update", "--origin", origin, "--channel", "stable", "--json"),
            siteUpdateArguments(origin, "stable", "", ""),
        )
        assertThrows(IllegalArgumentException::class.java) { siteUpdateCheckArguments(origin, "beta") }
        assertTrue(siteUpdateArguments(origin, "qa", "", "", sha).containsAll(listOf("--target-manifest-sha256", sha)))
        assertThrows(IllegalArgumentException::class.java) { siteUpdateArguments("http://example.org", "qa", "", "") }
        assertThrows(IllegalArgumentException::class.java) { siteUpdateArguments(origin, "qa", "1.4.2", "bad") }
        assertThrows(IllegalArgumentException::class.java) { siteUpdateArguments(origin, "qa", "1.4.2", "") }
    }

    private fun release(name: String, channel: String = "qa", sequence: Long = 5) = JSONObject()
        .put("release", name).put("channel", channel).put("sequence", sequence)
        .put("manifest_sha256", "b".repeat(64))

    private fun checkJson(state: String, published: JSONObject?, latest: JSONObject?) = JSONObject()
        .put("ok", true).put("state", state).put("origin", origin).put("channel", "qa")
        .put("published", published ?: JSONObject.NULL).put("latest", latest ?: JSONObject.NULL)

    @Test fun updateCheckParsesEveryDocumentedState() {
        val published = release("1.4.2")
        val latest = release("1.4.4-qa")
        val available = parseSiteUpdateCheck(checkJson("update_available", published, latest), origin, "qa")
        assertEquals(SiteUpdateState.UPDATE_AVAILABLE, available.state)
        assertEquals("1.4.2", available.published?.release)
        assertEquals("1.4.4-qa", available.latest?.release)
        assertEquals("b".repeat(64), available.published?.manifestSha256)

        val upToDate = parseSiteUpdateCheck(checkJson("up_to_date", latest, latest), origin, "qa")
        assertEquals(SiteUpdateState.UP_TO_DATE, upToDate.state)
        assertEquals("1.4.4-qa", upToDate.published?.release)

        val notPublished = parseSiteUpdateCheck(checkJson("not_published", null, latest), origin, "qa")
        assertEquals(SiteUpdateState.NOT_PUBLISHED, notPublished.state)
        assertNull(notPublished.published)
        assertEquals("1.4.4-qa", notPublished.latest?.release)

        val noRelease = parseSiteUpdateCheck(checkJson("no_release", null, null), origin, "qa")
        assertEquals(SiteUpdateState.NO_RELEASE, noRelease.state)

        val failed = parseSiteUpdateCheck(
            JSONObject().put("ok", false).put("error", "github_unavailable").put("detail", "HTTP 503"),
            origin, "qa", SiteReleaseRef("1.4.2", "qa", 5, "b".repeat(64)),
        )
        assertEquals(SiteUpdateState.ERROR, failed.state)
        assertEquals("github_unavailable", failed.errorCode)
        assertEquals("HTTP 503", failed.detail)
        assertEquals("1.4.2", failed.published?.release)

        val incomplete = parseSiteUpdateCheck(checkJson("update_available", published, null), origin, "qa")
        assertEquals(SiteUpdateState.ERROR, incomplete.state)
        assertEquals("invalid_response", incomplete.errorCode)
    }

    @Test fun bannerTextsDifferentiateStatesAndNeverCallErrorsActual() {
        val published = SiteReleaseRef("1.4.2", "qa", 1, "a".repeat(64))
        val latest = SiteReleaseRef("1.4.4-qa", "qa", 2, "b".repeat(64))
        val available = SiteUpdateCheck(SiteUpdateState.UPDATE_AVAILABLE, origin, "qa", published, latest)
        val banner = siteUpdateBanner(available, enabled = true, publishedFallback = null)!!
        assertEquals("В GitHub появился релиз 1.4.4-qa · QA", banner.title)
        assertEquals("Опубликовать 1.4.4-qa", banner.action)
        assertEquals("1.4.4-qa · канал qa", banner.actionDetail)
        assertTrue(banner.warning)
        val disabled = siteUpdateBanner(available, enabled = false, publishedFallback = null)!!
        assertTrue(disabled.text.contains("Сайт отключён"))

        val actual = siteUpdateBanner(SiteUpdateCheck(SiteUpdateState.UP_TO_DATE, origin, "qa", latest, latest),
            enabled = true, publishedFallback = null)!!
        assertEquals("Обновлений нет", actual.title)
        assertNull(actual.action)
        assertTrue(actual.success)

        val notPublished = siteUpdateBanner(
            SiteUpdateCheck(SiteUpdateState.NOT_PUBLISHED, origin, "qa", null, latest),
            enabled = true, publishedFallback = null,
        )!!
        assertEquals("В GitHub появился релиз 1.4.4-qa · QA", notPublished.title)
        assertEquals("Опубликовать 1.4.4-qa", notPublished.action)

        val error = siteUpdateBanner(
            SiteUpdateCheck(SiteUpdateState.ERROR, origin, "qa", published, errorCode = "signature_invalid"),
            enabled = true, publishedFallback = null,
        )!!
        assertEquals("Не удалось проверить релиз", error.title)
        assertTrue(error.text.contains("Подпись выпуска не подтверждена"))
        assertTrue(error.text.contains("Текущая публикация 1.4.2 не изменена"))
        assertFalse(error.title.contains("актуален"))
        assertEquals("Повторить проверку", error.action)
        assertTrue(error.retry)
        assertTrue(error.error)

        val noRelease = siteUpdateBanner(
            SiteUpdateCheck(SiteUpdateState.NO_RELEASE, origin, "qa", published, null),
            enabled = true, publishedFallback = null,
        )!!
        assertFalse(noRelease.title.contains("актуален"))
        assertNull(noRelease.action)

        val checking = siteUpdateBanner(
            SiteUpdateCheck(SiteUpdateState.CHECKING, origin, "qa", published, null),
            enabled = true, publishedFallback = null,
        )!!
        assertEquals("Проверяем доступный выпуск…", checking.title)
        assertNull(checking.action)

        val components = siteUpdateBanner(
            SiteUpdateCheck(SiteUpdateState.COMPONENTS_OUTDATED, origin, "qa", published,
                moduleRevision = "3.3.0", portalSchema = 6, portalSchemaRequired = 7),
            enabled = true, publishedFallback = null,
        )!!
        assertEquals("Компоненты сайта устарели", components.title)
        assertTrue(components.text.contains("Модуль сайта 3.3.0"))
        assertTrue(components.text.contains("6"))
        assertTrue(components.text.contains("7"))
        assertEquals("Обновить компоненты сайта", components.action)
    }

    @Test fun componentsOutdatedRequiresSupportedServerAndCurrentFullSchema() {
        assertFalse(siteComponentsOutdated(null))
        // An old module has no site_update_supported even before a site is configured.
        assertTrue(siteComponentsOutdated(JSONObject().put("configured", false)))
        assertTrue(siteComponentsOutdated(JSONObject().put("configured", true).put("site_mode", "full")))
        val newUnconfigured = JSONObject().put("configured", false).put("site_mode", "full")
            .put("site_update_supported", true).put("portal_schema", JSONObject.NULL)
            .put("portal_schema_required", 7)
        assertFalse(siteComponentsOutdated(newUnconfigured))
        val supportedFull = JSONObject().put("configured", true).put("site_mode", "full")
            .put("site_update_supported", true).put("portal_schema", 7).put("portal_schema_required", 7)
        assertFalse(siteComponentsOutdated(supportedFull))
        assertTrue(siteComponentsOutdated(supportedFull.put("portal_schema", 6)))
        // Light site has no portal schema; a supported module is not "outdated" just because schema is null.
        val light = JSONObject().put("configured", true).put("site_mode", "light")
            .put("site_update_supported", true).put("portal_schema", JSONObject.NULL)
            .put("portal_schema_required", 7)
        assertFalse(siteComponentsOutdated(light))
        val oldLight = JSONObject().put("configured", true).put("site_mode", "light")
        assertTrue(siteComponentsOutdated(oldLight))
    }

    @Test fun realOldModuleJsonUsesFullPortalAddressesAndOffersComponentUpdate() {
        // Representative status of the b53dc4e module: it claims site_setup_v2 but has no
        // site_update_supported/site-owner-check and advertises /miga/ for a full portal.
        val old = JSONObject("""
            {"configured":true,"enabled":true,"origin":"https://45.90.16.221",
             "channel":"qa","release":"1.4.2","site_mode":"full","source":"github",
             "github_supported":true,"site_setup_v2":true,"legacy_site":false,
             "site_url":"https://45.90.16.221/miga/",
             "update_url":"https://45.90.16.221/update/qa/v2/manifest.json"}
        """.trimIndent())
        val links = siteLinks(old)
        assertEquals("https://45.90.16.221/", links.siteUrl)
        assertEquals("https://45.90.16.221/?p=login", links.loginUrl)
        assertEquals("https://45.90.16.221/?p=download", links.downloadUrl)
        assertTrue(siteComponentsOutdated(old))
        assertFalse(siteModuleModern(old))
        val check = componentsOutdatedCheck(old, "qa")
        assertEquals(SiteUpdateState.COMPONENTS_OUTDATED, check.state)
        val banner = siteUpdateBanner(check, enabled = true, publishedFallback = null)!!
        assertEquals("Компоненты сайта устарели", banner.title)
        assertEquals("Обновить компоненты сайта", banner.action)

        val oldLight = JSONObject(old.toString()).put("site_mode", "light")
        assertEquals("https://45.90.16.221/miga/", siteLinks(oldLight).siteUrl)
        assertNull(siteLinks(oldLight).loginUrl)
        assertEquals("https://45.90.16.221/miga/", siteLinks(oldLight).downloadUrl)
        assertTrue(siteComponentsOutdated(oldLight))
    }

    @Test fun oldModuleNewFullPortalRequiresComponentUpdateBeforeOwnerSelection() {
        val newSiteOldModule = JSONObject("""
            {"configured":false,"enabled":false,"origin":null,"site_mode":"full",
             "github_supported":true,"site_setup_v2":true,"legacy_site":false,
             "site_url":null,"suggested_channel":"qa"}
        """.trimIndent())
        assertTrue(siteComponentsOutdated(newSiteOldModule))
        assertFalse(siteModuleModern(newSiteOldModule))
        val check = componentsOutdatedCheck(newSiteOldModule, "qa")
        assertEquals(SiteUpdateState.COMPONENTS_OUTDATED, check.state)
        assertEquals("Компоненты сайта устарели",
            siteUpdateBanner(check, enabled = false, publishedFallback = null)?.title)

        val modernUnconfigured = JSONObject("""
            {"configured":false,"enabled":false,"origin":null,"site_mode":"light",
             "github_supported":true,"site_setup_v2":true,"legacy_site":false,
             "site_update_supported":true,"suggested_channel":"qa"}
        """.trimIndent())
        assertFalse(siteComponentsOutdated(modernUnconfigured))
        assertTrue(siteModuleModern(modernUnconfigured))
    }

    @Test fun failureReasonsMapCodesAndKeepDiagnosticDetail() {
        assertEquals("GitHub недоступен: HTTP 503",
            siteUpdateFailureReason("github_unavailable", "HTTP 503"))
        assertTrue(siteUpdateFailureReason("signature_invalid", null).contains("Подпись"))
        assertTrue(siteUpdateFailureReason("github_release_missing", null).contains("не найден"))
        assertTrue(siteUpdateFailureReason("mirror_busy", null).contains("занят"))
        assertTrue(siteUpdateFailureReason("site_changed", null).contains("изменилось"))
        assertFalse(siteUpdateFailureReason("unknown_code", "a\nb").contains("\n"))
    }

    @Test fun portalStateFailureExplainsStateAndPageSaveFailure() {
        val expected = "Изменение сайта отменено: не удалось сохранить состояние или страницу сайта. " +
            "Проверьте свободное место на диске и журнал VPS."
        assertEquals(expected, siteFailure("portal_state_failed"))
        val update = siteUpdateFailureReason("portal_state_failed", null)
        assertTrue(update.contains("Изменение сайта отменено: не удалось сохранить состояние или страницу сайта"))
        assertTrue(update.contains("Проверьте свободное место на диске и журнал VPS"))
        val detail = siteUpdateFailureReason("portal_state_failed", "disk full")
        assertTrue(detail.contains(update))
        assertTrue(detail.contains("disk full"))
        assertFalse(siteFailure("portal_state_failed").contains("_"))
    }

    @Test fun checkAndPublicationRequireComponentsBeforeUsingAnOldFullPortal() {
        val oldFull = JSONObject("""
            {"configured":true,"origin":"https://example.org","site_mode":"full",
             "channel":"qa","site_update_supported":true,"portal_schema":6,
             "portal_schema_required":7}
        """.trimIndent())
        val modernFull = JSONObject(oldFull.toString()).put("portal_schema", 7)
        val modernLight = JSONObject("""
            {"configured":true,"origin":"https://example.org","site_mode":"light",
             "channel":"qa","site_update_supported":true,"portal_schema":null,
             "portal_schema_required":7}
        """.trimIndent())
        val oldModule = JSONObject("""
            {"configured":true,"origin":"https://example.org","site_mode":"full",
             "channel":"qa","site_setup_v2":true,"github_supported":true}
        """.trimIndent())
        assertEquals(SitePublicationReadiness.NEEDS_COMPONENTS, sitePublicationReadiness(oldFull))
        assertEquals(SitePublicationReadiness.NEEDS_COMPONENTS, sitePublicationReadiness(oldModule))
        assertEquals(SitePublicationReadiness.READY, sitePublicationReadiness(modernFull))
        assertEquals(SitePublicationReadiness.READY, sitePublicationReadiness(modernLight))
        assertEquals(SitePublicationReadiness.NOT_CONFIGURED,
            sitePublicationReadiness(JSONObject().put("configured", false)))
        assertTrue(siteFailure("components_outdated").contains("Обновите компоненты"))
        assertFalse(siteFailure("components_outdated").contains("_"))
    }
}
