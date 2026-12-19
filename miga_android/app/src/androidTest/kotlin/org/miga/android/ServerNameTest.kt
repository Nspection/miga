package org.miga.android

import androidx.compose.ui.test.*
import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.lifecycle.ViewModelProvider
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import org.junit.Assert.assertEquals
import org.junit.Assume.assumeTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith

@RunWith(AndroidJUnit4::class)
class ServerNameTest {
    @get:Rule val compose = createAndroidComposeRule<MainActivity>()

    @Test fun leavingDetailsRequiresDecision() {
        // Writes a synthetic profile. Only run on a fresh, explicitly selected test instance.
        assumeTrue(InstrumentationRegistry.getArguments().getString("isolatedMiga") == "true")
        val model = ViewModelProvider(compose.activity)[MigaViewModel::class.java]
        compose.waitUntil(15_000) { model.settings.value != null }
        assumeTrue(model.settings.value!!.profiles.isEmpty())
        compose.runOnUiThread {
            model.importInvitation(null, "Север", testInvitation("192.0.2.33"), {}, { error(it) })
        }
        compose.waitUntil(15_000) { model.settings.value!!.routeProfiles.isNotEmpty() }
        fun tap(text: String) = compose.onNodeWithText(text).performClick()
        fun name() = model.settings.value!!.routeProfiles.single().name
        fun field() = compose.onNode(hasSetTextAction())
        tap("Серверы")
        tap("Север")
        compose.onNodeWithText("Сохранить имя").assertDoesNotExist()
        field().performTextReplacement("Восток")
        compose.onNodeWithText("Сохранить имя").assertExists()
        field().performTextReplacement("Север")
        compose.onNodeWithText("Сохранить имя").assertDoesNotExist()
        field().performTextReplacement("Восток")
        tap("Маршруты")
        tap("Остаться")
        field().assertTextContains("Восток")
        tap("Маршруты")
        tap("Не сохранять")
        compose.runOnIdle { assertEquals("Север", name()) }
        tap("Серверы")
        tap("Север")
        field().performTextReplacement("Запад")
        compose.onNodeWithText("Сохранить имя").assertExists()
        compose.onNodeWithText("Правила маршрутизации").performScrollTo()
            .performSemanticsAction(androidx.compose.ui.semantics.SemanticsActions.OnClick)
        compose.waitUntil(5_000) {
            compose.onAllNodesWithText("Сохранить изменения имени?").fetchSemanticsNodes().isNotEmpty()
        }
        tap("Сохранить")
        compose.waitUntil(10_000) { name() == "Запад" }
        compose.onNodeWithText("Сохранить изменения имени?").assertDoesNotExist()
    }
}
