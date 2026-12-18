package org.miga.android

import androidx.lifecycle.SavedStateHandle
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.runBlocking
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertSame
import org.junit.Assert.assertTrue
import org.junit.Test

class MirrorStateTest {
    @Test fun rotationKeepsTheControllerAndItsSecretsInMemory() {
        val controller = MirrorController(SavedStateHandle())
        val access = SiteAccess.of("owner-abc", "sentinel-password-1234567890", "a".repeat(32))
        controller.opened = true
        controller.page = MirrorPage.SETTINGS
        controller.tab = MirrorTab.UPDATES
        controller.domain = "https://example.org"
        controller.domainEdited = true
        controller.lightSite = true
        controller.sourceFolder = true
        controller.chosenChannel = "qa"
        controller.notice = "Проверяем выпуск"
        controller.showDetails = true
        controller.existingLogin = "owner-abc"
        controller.report = JSONObject().put("ready", true)
        controller.panel = SitePanelState(
            reply = JSONObject().put("origin", "https://example.org").put("site_mode", "light"),
            statusText = "Сайт включён", syncResult = "ok",
        )
        controller.ownerDialog = OwnerDialog(OwnerPurpose.FIRST_SETUP, "https://example.org",
            access.login, access.password, access.request)
        controller.access = access
        controller.waitingAccess = access

        // Rotation keeps the same ViewModel instance: state and the in-memory password are intact.
        assertSame(access, controller.access)
        assertSame(access, controller.waitingAccess)
        assertEquals(access.password, controller.ownerDialog?.password)
        assertEquals("https://example.org", controller.domain)
        assertEquals(MirrorTab.UPDATES, controller.tab)
    }

    @Test fun processRecreationRestoresNonSecretFieldsButNeverPasswords() {
        val saved = SavedStateHandle()
        val controller = MirrorController(saved)
        val access = SiteAccess.of("owner-abc", "sentinel-password-1234567890", "a".repeat(32))
        controller.opened = true
        controller.page = MirrorPage.SETTINGS
        controller.tab = MirrorTab.UPDATES
        controller.domain = "https://example.org"
        controller.domainEdited = true
        controller.lightSite = true
        controller.sourceFolder = true
        controller.chosenChannel = "qa"
        controller.notice = "Проверяем выпуск"
        controller.showDetails = true
        controller.existingLogin = "owner-abc"
        controller.report = JSONObject().put("ready", true)
        controller.panel = SitePanelState(
            reply = JSONObject().put("origin", "https://example.org").put("site_mode", "light"),
            statusText = "Сайт включён", syncResult = "ok",
        )
        controller.ownerDialog = OwnerDialog(OwnerPurpose.FIRST_SETUP, "https://example.org",
            access.login, access.password, access.request)
        controller.access = access
        controller.waitingAccess = access

        val snapshot = saved.keys().associateWith { saved.get<Any?>(it) }
        val serialized = snapshot.entries.joinToString("\n") { "${it.key}=${it.value}" }
        assertFalse(serialized.contains(access.password))
        assertFalse(serialized.contains(access.request))
        assertFalse(snapshot.keys.any { it.contains("password", ignoreCase = true) })

        // Simulate process recreation from the Bundle (the ViewModel is not retained).
        val restored = MirrorController(SavedStateHandle(snapshot))
        assertTrue(restored.opened)
        assertEquals(MirrorPage.SETTINGS, restored.page)
        assertEquals(MirrorTab.UPDATES, restored.tab)
        assertEquals("https://example.org", restored.domain)
        assertTrue(restored.domainEdited)
        assertTrue(restored.lightSite)
        assertTrue(restored.sourceFolder)
        assertEquals("qa", restored.chosenChannel)
        assertEquals("Проверяем выпуск", restored.notice)
        assertTrue(restored.showDetails)
        assertEquals("owner-abc", restored.existingLogin)
        assertEquals(true, restored.report?.optBoolean("ready"))
        assertEquals("https://example.org", restored.reply?.siteOrigin())
        assertEquals("Сайт включён", restored.panel.statusText)
        // Secrets are intentionally not part of SavedStateHandle.
        assertNull(restored.access)
        assertNull(restored.waitingAccess)
        assertNull(restored.ownerDialog)
    }

    @Test fun modernModuleDetectionIsNotFooledByOldSiteSetupV2() {
        val controller = MirrorController(SavedStateHandle())
        controller.panel = SitePanelState(reply = JSONObject("""
            {"configured":true,"origin":"https://example.org","site_mode":"full",
             "site_setup_v2":true,"github_supported":true,"site_url":"https://example.org/miga/"}
        """.trimIndent()))
        assertFalse(controller.modern)
        controller.panel = SitePanelState(reply = JSONObject("""
            {"configured":true,"origin":"https://example.org","site_mode":"full",
             "site_setup_v2":true,"github_supported":true,"site_update_supported":true,
             "portal_schema":7,"portal_schema_required":7}
        """.trimIndent()))
        assertTrue(controller.modern)
    }

    @Test fun eachVpsIdentityHasItsOwnViewModelKeyAndPanelState() {
        val first = VpnIdentity("first.example.org", "A".repeat(43))
        val second = VpnIdentity("second.example.org", "B".repeat(43))
        assertNotEquals(mirrorViewModelKey(first), mirrorViewModelKey(second))
        assertEquals(mirrorViewModelKey(first), mirrorViewModelKey(VpnIdentity(first.host, first.publicKey)))

        val one = MirrorController(SavedStateHandle())
        val two = MirrorController(SavedStateHandle())
        val secret = SiteAccess.of("owner-one", "sentinel-password-1234567890", "a".repeat(32))
        one.domain = "https://first.example.org"
        one.chosenChannel = "qa"
        one.access = secret
        one.ownerDialog = OwnerDialog(OwnerPurpose.FIRST_SETUP, one.domain, secret.login,
            secret.password, secret.request)
        two.domain = "https://second.example.org"
        two.chosenChannel = "stable"

        assertNull(two.access)
        assertNull(two.ownerDialog)
        assertEquals("https://first.example.org", one.domain)
        assertEquals("https://second.example.org", two.domain)
        assertEquals("qa", one.chosenChannel)
        assertEquals("stable", two.chosenChannel)

        // Leaving one card clears only that card's secrets and keeps its non-secret form state.
        one.onPanelLeft()
        assertNull(one.access)
        assertNull(one.ownerDialog)
        assertNull(one.waitingAccess)
        assertFalse(one.ownerShowPassword)
        assertFalse(one.ready)
        assertEquals("https://first.example.org", one.domain)
        assertEquals("qa", one.chosenChannel)
        assertNull(two.access)
        assertEquals("https://second.example.org", two.domain)
    }

    @Test fun leavingOrClosingAPanelClearsSecretsButKeepsNonSecretInput() {
        val controller = MirrorController(SavedStateHandle())
        val access = SiteAccess.of("owner-abc", "sentinel-password-1234567890", "a".repeat(32))
        controller.opened = true
        controller.domain = "https://first.example.org"
        controller.lightSite = true
        controller.chosenChannel = "qa"
        controller.access = access
        controller.waitingAccess = access
        controller.ownerDialog = OwnerDialog(OwnerPurpose.FIRST_SETUP, controller.domain,
            access.login, access.password, access.request)
        controller.ownerShowPassword = true
        controller.ownerCloseWarning = true
        controller.notice = "Проверяем"

        controller.onPanelLeft()
        assertNull(controller.access)
        assertNull(controller.waitingAccess)
        assertNull(controller.ownerDialog)
        assertFalse(controller.ownerShowPassword)
        assertFalse(controller.ownerCloseWarning)
        assertEquals("https://first.example.org", controller.domain)
        assertTrue(controller.lightSite)
        assertEquals("qa", controller.chosenChannel)
        assertTrue(controller.opened)
        assertTrue(controller.notice.isEmpty())
        assertTrue(controller.ownerSecretNotice?.contains("очищен") == true)
        controller.applyPendingSecretNotice()
        assertTrue(controller.notice.contains("Пароль владельца очищен"))
        assertTrue(controller.notice.contains("получите доступ заново"))
        assertNull(controller.ownerSecretNotice)

        // Explicit owner-save and cancel paths also drop their secrets.
        controller.access = access
        controller.ownerSaved()
        assertNull(controller.access)
        controller.ownerDialog = OwnerDialog(OwnerPurpose.FIRST_SETUP, controller.domain,
            access.login, access.password, access.request)
        controller.cancelOwnerDialog()
        assertNull(controller.ownerDialog)
    }

    @Test fun cancelledTaskAfterLeavingPanelDoesNotOverwriteNewState() = runBlocking {
        val controller = MirrorController(SavedStateHandle())
        val testScope = CoroutineScope(SupervisorJob() + Dispatchers.Unconfined)
        controller.scopeOverride = testScope
        controller.domain = "https://example.org"
        controller.notice = "before"
        val gate = CompletableDeferred<Unit>()
        controller.startTask("test") {
            gate.await()
            controller.notice = "stale"
        }
        val staleJob = controller.task
        assertNotNull(staleJob)
        controller.onPanelLeft()
        val freshGate = CompletableDeferred<Unit>()
        controller.startTask("fresh") {
            controller.notice = "new"
            freshGate.await()
            controller.notice = "new-done"
        }
        val freshJob = controller.task
        assertNotNull(freshJob)
        gate.complete(Unit)
        staleJob?.join()
        // The old canceled task must not clear the new task reference or overwrite its state.
        assertEquals(freshJob, controller.task)
        assertEquals("new", controller.notice)
        assertNotEquals("stale", controller.notice)
        assertEquals("https://example.org", controller.domain)

        freshGate.complete(Unit)
        freshJob?.join()
        assertNull(controller.task)
        assertEquals("new-done", controller.notice)
        testScope.cancel()
    }

    @Test fun closingPanelClearsSecretsAndCancelsPendingWork() {
        val controller = MirrorController(SavedStateHandle())
        val access = SiteAccess.of("owner-abc", "sentinel-password-1234567890", "a".repeat(32))
        controller.opened = true
        controller.domain = "https://example.org"
        controller.chosenChannel = "qa"
        controller.waitingAccess = access
        controller.ownerDialog = OwnerDialog(OwnerPurpose.FIRST_SETUP, controller.domain,
            access.login, access.password, access.request)
        controller.ownerShowPassword = true
        controller.ownerCloseWarning = true
        controller.notice = "Проверяем"

        controller.togglePanel()
        // Closing the panel by button with an unsaved owner password warns and keeps it open.
        assertTrue(controller.opened)
        assertTrue(controller.ownerCloseWarning)
        assertNotNull(controller.ownerDialog)
        assertNotNull(controller.waitingAccess)

        controller.ownerForceClose()
        assertFalse(controller.opened)
        assertNull(controller.access)
        assertNull(controller.waitingAccess)
        assertNull(controller.ownerDialog)
        assertFalse(controller.ownerShowPassword)
        assertFalse(controller.ownerCloseWarning)
        assertTrue(controller.notice.isEmpty())
        // Non-secret form input is not discarded by closing the panel.
        assertEquals("https://example.org", controller.domain)
        assertEquals("qa", controller.chosenChannel)
    }

    @Test fun leavingWithEnteredFirstOwnerPasswordNotifiesOnReturn() {
        val controller = MirrorController(SavedStateHandle())
        val access = SiteAccess.of("owner-abc", "sentinel-password-1234567890", "a".repeat(32))
        controller.opened = true
        controller.domain = "https://example.org"
        controller.chosenChannel = "qa"
        controller.ownerDialog = OwnerDialog(OwnerPurpose.FIRST_SETUP, controller.domain,
            access.login, access.password, access.request)
        controller.ownerShowPassword = true

        controller.onPanelLeft()
        assertNull(controller.ownerDialog)
        assertFalse(controller.ownerShowPassword)
        assertTrue(controller.ownerSecretNotice?.contains("Пароль владельца очищен") == true)
        assertTrue(controller.ownerSecretNotice?.contains("Создание сайта") == true)
        assertNull(controller.access)
        assertNull(controller.waitingAccess)
        assertEquals("https://example.org", controller.domain)

        controller.applyPendingSecretNotice()
        assertNull(controller.ownerSecretNotice)
        assertTrue(controller.notice.contains("Пароль владельца очищен"))
        assertTrue(controller.notice.contains("Создание сайта"))
    }

    @Test fun closingPanelWithoutSecretsKeepsNonSecretInput() {
        val controller = MirrorController(SavedStateHandle())
        controller.opened = true
        controller.domain = "https://example.org"
        controller.chosenChannel = "stable"
        controller.notice = "Проверяем"
        controller.togglePanel()
        assertFalse(controller.opened)
        assertTrue(controller.notice.isEmpty())
        assertEquals("https://example.org", controller.domain)
        assertEquals("stable", controller.chosenChannel)
        assertFalse(controller.ownerCloseWarning)
        assertNull(controller.access)
    }

    @Test fun runtimeErrorIsParsedShownAndClearedByNextStatus() {
        val controller = MirrorController(SavedStateHandle())
        controller.applyStatusRuntimeError(JSONObject().put("runtime_error", "restart_failed"))
        assertEquals("restart_failed", controller.runtimeError)
        val text = siteRuntimeErrorText(controller.runtimeError)
        assertTrue(text?.contains("Компоненты сайта обновлены") == true)
        assertTrue(text?.contains("служба сайта не перезапущена") == true)
        assertTrue(text?.contains("restart_failed") == true)
        assertTrue(text?.contains("возможна старая CSP/скрипт") == true)

        // A later status without runtime_error clears the stored error.
        controller.applyStatusRuntimeError(JSONObject().put("configured", true))
        assertNull(controller.runtimeError)
        assertNull(siteRuntimeErrorText(controller.runtimeError))

        controller.applyStatusRuntimeError(JSONObject().put("runtime_error", "site_permissions_invalid"))
        assertTrue(siteRuntimeErrorText(controller.runtimeError)?.contains("site_permissions_invalid") == true)
        controller.applyStatusRuntimeError(null)
        assertNull(controller.runtimeError)
    }

    private fun mirror(source: String = "github", configured: Boolean = true) =
        MirrorController(SavedStateHandle()).apply {
            panel = SitePanelState(JSONObject().put("origin", "https://example.org")
                .put("channel", "stable").put("source_channel", "qa")
                .put("source", source).put("configured", configured).put("enabled", true)
                .put("site_mode", "light").put("release_only_supported", true)
                .put("site_update_supported", true).put("module_revision", "3.4.0"))
            ready = true
            opened = true
            domain = origin
            lightSite = true
        }

    @Test fun freshChecksUseSavedSourceAndOnlyConfirmAnUnchangedOffer() = runBlocking {
        val c = mirror()
        var calls = 0
        var version = "1.4.7"
        var published = "1.4.6"
        val request: suspend (List<String>, SiteFolder?) -> JSONObject = { args, pair ->
            calls++
            assertNull(pair)
            assertEquals(siteUpdateCheckArguments(c.origin, "qa") + "--release-only", args)
            JSONObject().put("ok", true).put("state", if (published == version) "up_to_date" else "update_available")
                .put("published", JSONObject().put("release", published).put("manifest_sha256", "a".repeat(64)))
                .put("latest", JSONObject().put("release", version).put("manifest_sha256", "b".repeat(64)))
        }
        mirror("folder").search(request = request)
        mirror(configured = false).search(request = request)
        assertEquals(0, calls)
        c.search(request = request)
        assertEquals(1, calls)
        assertNull(c.updateConfirm)
        version = "1.4.8"
        c.search(c.updateCheck.latest, request)
        assertEquals(2, calls)
        assertNull(c.updateConfirm)
        assertEquals(version, c.updateCheck.latest?.release)
        c.search(c.updateCheck.latest, request)
        val args = releaseArguments(checkNotNull(c.updateConfirm))
        assertTrue(args.containsAll(listOf("site-update", "--release-only", "--target-manifest-sha256",
            "b".repeat(64), "--expected-release", published, "--expected-manifest-sha256", "a".repeat(64))))
        c.updateConfirm = null
        published = version
        c.search(c.updateCheck.latest, request)
        assertNull(c.updateConfirm)
        assertFalse(c.updateCheck.available)
        assertEquals(4, calls)
    }

    @Test fun revisionComparisonDoesNotDependOnReleaseOrSchema() {
        assertNull(compareSite(null, "3.5.0"))
        assertNull(compareSite("3.x.0", "3.5.0"))
        assertNull(compareSite("3.4.0", ""))
        assertEquals(0, compareSite("3.5.0", "3.5.0"))
        assertEquals(1, compareSite("3.10.0", "3.5.0"))
        assertEquals(-1, compareSite("3.4.0", "3.5.0"))
        val c = mirror()
        c.ready = false
        assertNull(c.comparison)
        c.ready = true
        c.panel = SitePanelState(c.reply!!.put("module_revision", JSONObject.NULL))
        assertTrue(c.compatible)
        assertNull(c.comparison)
        c.panel = SitePanelState(c.reply!!.put("release_only_supported", false))
        assertFalse(c.compatible)
    }

    @Test fun draftSurvivesTabsAndExitRequiresAnExplicitDiscard() {
        val c = mirror()
        c.page = MirrorPage.SETTINGS
        c.chosenChannel = "stable"
        c.selectTab(MirrorTab.ADVANCED)
        c.leave(true)
        assertTrue(c.dirty)
        assertEquals(true, c.exitToSummary)
        assertEquals(MirrorPage.SETTINGS, c.page)
        c.exitToSummary = null
        c.leave(false)
        assertTrue(c.opened)
        c.leave(true, discard = true)
        assertFalse(c.dirty)
        assertEquals("qa", c.selectedChannel)
        assertEquals(MirrorPage.SUMMARY, c.page)
    }

    @Test fun otherChannelIsStillLiveUntilPublicationSucceeds() {
        for (source in listOf("github", "folder")) {
            for ((published, selected) in listOf("qa" to "stable", "stable" to "qa")) {
                val c = mirror(source)
                val url = "${c.origin}/update/$published/v2/manifest.json"
                c.panel = SitePanelState(c.reply!!.put("release", "1.4.6").put("channel", published)
                    .put("source_channel", selected).put("update_url", url))
                val current = "1.4.6 (${published.uppercase()})"
                val offer = parseSiteUpdateCheck(JSONObject().put("ok", true).put("state", "not_published")
                    .put("published", JSONObject.NULL)
                    .put("latest", JSONObject().put("release", "1.4.7").put("manifest_sha256", "a".repeat(64))),
                    c.origin, selected)
                c.applySearchResult(offer, offer.latest)
                assertEquals("Канал ${published.uppercase()}. Для обновлений выбран ${selected.uppercase()}.", c.channelLabel)
                assertEquals(current, c.publicationLabel)
                val text = siteUpdateBanner(c.updateCheck, true, c.publicationLabel)!!.text
                assertTrue(text.contains("Опубликован $current. Доступен 1.4.7"))
                val args = releaseArguments(checkNotNull(c.updateConfirm))
                assertEquals(selected, args[args.indexOf("--channel") + 1])
                assertFalse(args.contains("--expected-release"))
                assertFalse(args.contains("--expected-manifest-sha256"))
                c.cancelPublication()
                assertNull(c.updateConfirm)
                assertEquals(current, c.publicationLabel)
                c.applySearchResult(offer.copy(state = SiteUpdateState.ERROR, errorCode = "signature_invalid"))
                assertEquals(current, c.publicationLabel)
                assertEquals(url, c.reply!!.getString("update_url"))
                assertFalse(c.publicationConfirmed(offer))
                c.panel = SitePanelState(c.reply!!.put("release", "1.4.7"))
                assertFalse(c.publicationConfirmed(offer))
                val live = SiteReleaseRef("1.4.7", selected)
                c.applySearchResult(offer.copy(state = SiteUpdateState.UP_TO_DATE, published = live))
                assertEquals("1.4.7", c.publicationLabel)
                assertEquals("Канал ${selected.uppercase()}.", c.channelLabel)
                assertEquals("${c.origin}/update/$selected/v2/manifest.json", c.reply!!.getString("update_url"))
                assertTrue(c.publicationConfirmed(offer))
                val custom = "${c.origin}/custom/manifest.json"
                c.panel = SitePanelState(c.reply!!.put("update_url", custom))
                c.applySearchResult(offer.copy(state = SiteUpdateState.UP_TO_DATE, published = live))
                assertEquals(custom, c.reply!!.getString("update_url"))
                c.panel = SitePanelState(c.reply!!.put("source_channel", published))
                assertFalse(c.publicationConfirmed(offer))
                c.applySearchResult(offer.copy(state = SiteUpdateState.UP_TO_DATE, published = live.copy(release = "stale")))
                assertEquals("1.4.7", c.reply!!.getString("release"))
            }
        }
    }
}
