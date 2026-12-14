package org.miga.android

import androidx.lifecycle.SavedStateHandle
import androidx.lifecycle.ViewModel
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertSame
import org.junit.Assert.assertTrue
import org.junit.Test

class MirrorStateTest {
    @Test fun rotationKeepsTheControllerAndItsSecretsInMemory() {
        val controller = MirrorController(SavedStateHandle())
        assertTrue(controller is ViewModel)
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
}
