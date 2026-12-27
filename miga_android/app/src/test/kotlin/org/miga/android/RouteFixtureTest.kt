package org.miga.android

import androidx.datastore.preferences.core.PreferenceDataStoreFactory
import androidx.datastore.preferences.core.edit
import androidx.datastore.preferences.core.stringPreferencesKey
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.first
import org.junit.Assert.*
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import java.io.File
import java.util.UUID

/** Offline, no credentials, no Android components. Optional export for a clean debug emulator only. */
class RouteFixtureTest {
    @get:Rule val folder = TemporaryFolder()

    @Test fun legacyDataStoreShowsThreeSectionsAndSevenSources() = runBlocking {
        fun id(name: String) = UUID.nameUUIDFromBytes(name.toByteArray()).toString()
        fun profile(name: String, address: String) =
            ServerProfile(id(name), name, address, 5100, 5101, id("empty-$name"))
        val helsinki = profile("Хельсинки", "11.0.0.1")
        val berlin = profile("Берлин", "11.0.0.2")
        val apps = listOf("org.example.calls")
        val first = RuleList(id("first"), "Работа", apps, listOf("accounts.google.com"),
            listOf("11.0.0.0/24", "11.0.0.64/26")).normalized()
        val second = RuleList(id("second"), "Связь", apps, listOf("*.google.com"),
            listOf("11.0.0.96/30"), "https://catalog.invalid", 7L, 1L).normalized()
        val lists = RuleLibrary(listOf(first, second), mode = RoutesMode.LISTS, seeded = true)
            .assign(helsinki.id, first.id, true).assign(berlin.id, second.id, true)
        val saved = SavedSettings(profiles = listOf(helsinki, berlin), activeProfileId = helsinki.id,
            library = lists, assignments = mapOf("org.example.work" to helsinki.id),
            domainRules = listOf(SavedDomainRule(id("manual"), berlin.id, "*.google.com")))
        val file = folder.root.resolve("miga_settings.preferences_pb")
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
        try {
            val store = PreferenceDataStoreFactory.create(scope = scope) { file }
            val document = stringPreferencesKey("document")
            store.edit { it[document] = SettingsCodec.encode(saved) }
            val restored = StoredSettings(store.data.first()[document]).upgrade().decode()
            assertEquals(saved, restored)
            val plan = RoutePlan(restored)
            assertEquals(3, plan.sections.size)
            assertEquals(7, plan.sections.sumOf { it.sources.size })
            assertTrue(restored.library.decisions.isEmpty())
            assertFalse(restored.full.enabled)
        } finally {
            scope.coroutineContext.job.cancelAndJoin()
        }
        System.getenv("MIGA24_FIXTURE_DIR")?.let { directory ->
            val output = File(directory).resolve(file.name)
            require(!output.exists()) { "Fixture already exists" }
            file.copyTo(output)
        }
        Unit
    }
}
