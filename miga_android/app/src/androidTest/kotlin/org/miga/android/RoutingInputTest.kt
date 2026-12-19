package org.miga.android

import androidx.activity.compose.setContent
import androidx.compose.foundation.layout.Column
import androidx.compose.material3.MaterialTheme
import androidx.compose.ui.test.*
import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.test.ext.junit.runners.AndroidJUnit4
import org.junit.Assert.assertEquals
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith

/** Synthetic rows only. Run with -PcomposeUiTest=true on the isolated test emulator. */
@RunWith(AndroidJUnit4::class)
class RoutingInputTest {
    @get:Rule val compose = createAndroidComposeRule<MainActivity>()

    @Test fun onlySwitchTogglesList() {
        val profile = ServerProfile("test", "Север", "192.0.2.1", 10000, 15000, "test")
        val row = RoutingRow(RuleList(name = "Список"), profile, active = true)
        val toggles = mutableListOf<Boolean>()
        compose.runOnUiThread {
            compose.activity.setContent {
                MaterialTheme {
                    Column {
                        RoutingCard(row, mapOf(profile.id to profile.name), false, true, emptyMap(),
                            { toggles.add(it) }, { _, _ -> }, {}, {}, {})
                    }
                }
            }
        }
        compose.onNodeWithText("Список").performTouchInput { click() }
        compose.onNodeWithText("На устройстве · Правил 0").performTouchInput { click() }
        compose.runOnIdle { assertEquals(emptyList<Boolean>(), toggles) }
        compose.onNodeWithContentDescription("Активность · Список · Север").assertIsOn()
            .performTouchInput { click() }
        compose.runOnIdle { assertEquals(listOf(false), toggles) }
    }

    @Test fun listNameKeepsFocusAndCursor() {
        val draft = RuleListDraft(RuleList(name = ""))
        compose.runOnUiThread {
            compose.activity.setContent {
                MaterialTheme { EditRules(draft, AppCatalogState(loading = false), SavedSettings(), {}, {}, null) }
            }
        }
        val field = compose.onNodeWithContentDescription("Название списка")
        field.performTouchInput { click() }
        // Allow the real keyboard to resize the dialog before continuing input.
        android.os.SystemClock.sleep(1000)
        val automation = androidx.test.platform.app.InstrumentationRegistry.getInstrumentation().uiAutomation
        val ime = android.os.ParcelFileDescriptor.AutoCloseInputStream(
            automation.executeShellCommand("dumpsys input_method")
        ).bufferedReader().use { it.readText() }
        org.junit.Assert.assertTrue("Keyboard disappeared while editing", ime.contains("mInputShown=true"))
        field.assertIsFocused().performTextInput("AC")
        field.performTextInputSelection(androidx.compose.ui.text.TextRange(1))
        field.performTextInput("B")
        field.assertIsFocused()
        compose.runOnIdle { assertEquals("ABC", draft.name) }
    }
}
