package org.miga.android

import androidx.compose.ui.semantics.LiveRegionMode
import androidx.compose.ui.semantics.SemanticsProperties
import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.compose.ui.test.onNodeWithContentDescription
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.lifecycle.ViewModelProvider
import androidx.test.ext.junit.runners.AndroidJUnit4
import org.junit.Assert.assertEquals
import org.junit.Assert.assertSame
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith

/**
 * MIGA-32 Compose/TalkBack smoke on a real emulator (AndroidJUnitRunner + compose-ui-test):
 * the pending counter exposes the same live-region semantics as its visible label, the sheet
 * lists the pending change and its discard action calls the ViewModel, and the draft survives
 * Activity recreation (ViewModel instance is retained).
 */
@RunWith(AndroidJUnit4::class)
class MigaAppComposeTest {
    @get:Rule
    val compose = createAndroidComposeRule<MainActivity>()

    private fun model(): MigaViewModel = ViewModelProvider(compose.activity)[MigaViewModel::class.java]

    private fun waitLoaded(model: MigaViewModel) {
        compose.waitUntil(15_000) { model.settings.value != null }
        // Start every test from a clean network draft.
        if (model.dirty.value || model.pendingChanges.value.isNotEmpty()) {
            model.discardChanges()
            compose.waitUntil(10_000) { !model.dirty.value && model.pendingChanges.value.isEmpty() }
        }
    }

    private fun stageProtocolDraft(model: MigaViewModel) {
        model.setProtocolLimit(ProtocolLimit.V30)
        compose.waitUntil(10_000) { model.pendingChanges.value.any { it.contains("Протокол VPN") } }
        compose.waitForIdle()
    }

    @Test
    fun pendingCounterSemanticsSheetAndDiscard() {
        val model = model()
        waitLoaded(model)
        stageProtocolDraft(model)

        val counter = compose.onNodeWithContentDescription("Что ожидает применения · 1")
        counter.assertExists()
        val counterConfig = counter.fetchSemanticsNode().config
        assertEquals(LiveRegionMode.Polite, counterConfig[SemanticsProperties.LiveRegion])

        val apply = compose.onNodeWithContentDescription("Применить изменения")
        apply.assertExists()
        val applyConfig = apply.fetchSemanticsNode().config
        assertEquals(LiveRegionMode.Polite, applyConfig[SemanticsProperties.LiveRegion])
        assertTrue(applyConfig[SemanticsProperties.StateDescription].contains("ожидающие применения"))

        counter.performClick()
        compose.onNodeWithText("Что ожидает применения").assertExists()
        compose.onNodeWithText("Протокол VPN", substring = true).assertExists()

        // The sheet's discard button calls MigaViewModel.discardChanges: the draft and the
        // counter disappear and the saved value is unchanged.
        compose.onNodeWithText("Отменить изменения").performClick()
        compose.waitUntil(10_000) { model.pendingChanges.value.isEmpty() && !model.dirty.value }
        compose.waitForIdle()
        compose.onNodeWithText("Что ожидает применения").assertDoesNotExist()
        compose.onNodeWithContentDescription("Что ожидает применения · 1").assertDoesNotExist()
        assertEquals(ProtocolLimit.Automatic, model.settings.value?.protocolLimit)
    }

    @Test
    fun pendingDraftAndCounterSurviveActivityRecreation() {
        val before = model()
        waitLoaded(before)
        stageProtocolDraft(before)
        compose.onNodeWithContentDescription("Что ожидает применения · 1").assertExists()

        compose.activityRule.scenario.recreate()
        compose.waitForIdle()

        val after = model()
        compose.waitUntil(10_000) { after.pendingChanges.value.any { it.contains("Протокол VPN") } }
        assertTrue("the network draft must survive Activity recreation", after.dirty.value)
        assertSame("the ViewModel instance survives rotation", before, after)
        compose.onNodeWithContentDescription("Что ожидает применения · 1").assertExists()
        after.discardChanges()
        compose.waitUntil(10_000) { after.pendingChanges.value.isEmpty() && !after.dirty.value }
    }
}
