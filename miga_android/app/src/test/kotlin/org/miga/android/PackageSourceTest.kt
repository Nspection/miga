package org.miga.android

import androidx.datastore.core.okio.OkioStorage
import androidx.datastore.preferences.core.PreferenceDataStoreFactory
import androidx.datastore.preferences.core.PreferencesSerializer
import kotlinx.coroutines.*
import okio.FileSystem
import okio.Path.Companion.toPath
import org.junit.Assert.*
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import org.miga.android.update.*
import java.io.File

class PackageSourceTest {
    @get:Rule val folder = TemporaryFolder()
    private val owner = "https://owner.example.org"
    private val manual = "https://manual.example.org"

    private suspend fun withPackage(directory: File, seed: String, action: suspend (UpdateSourceStore) -> Unit) {
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
        try {
            val sources = PreferenceDataStoreFactory.create(scope = scope) { directory.resolve("sources.preferences_pb") }
            // Okio uses NIO's atomic replacement on the JVM. FileStorage uses File.renameTo,
            // which cannot replace an existing preferences file on Windows.
            val checks = PreferenceDataStoreFactory.create(
                storage = OkioStorage(FileSystem.SYSTEM, PreferencesSerializer) {
                    directory.resolve("checks.preferences_pb").absolutePath.toPath()
                },
                scope = scope,
            )
            action(UpdateSourceStore(sources, checks, seed))
        } finally {
            scope.coroutineContext.job.cancelAndJoin()
        }
    }

    @Test fun manualCancellationSurvivesReopeningAndPreservesCompletedCheckHistory() = runBlocking {
        val directory = folder.newFolder()
        val checkedAt = java.time.Instant.parse("2026-12-12T00:00:00Z")
        val installed = UpdateUiState(installedVersionName = "1.4.20", installedVersionCode = 51)
        val available = UpdateLastCheckRecord(checkedAt, UpdateLastCheckRecord.OUTCOME_AVAILABLE,
            null, "1.4.21", origin = owner, versionCode = 52)

        withPackage(directory, owner) { store ->
            val source = store.resolve()
            store.recordManualCancellation(source)
            assertEquals(UpdateCheckHistory(cancelled = true), store.checkHistory(source))
            store.recordLastCheck(checkedAt, available.outcome, null, available.version,
                source.origin, false, source.revision, available.versionCode)
            assertEquals(UpdateCheckHistory(available), store.checkHistory(source))
            store.recordManualCancellation(source)
        }
        withPackage(directory, owner) { store ->
            val source = store.resolve()
            val reopened = store.checkHistory(source)
            assertEquals(UpdateCheckHistory(available, cancelled = true), reopened)
            assertEquals(UpdateSourceTexts.CANCELLED to false, updatesSettingsStatus(installed, reopened))
            assertFalse(store.checkHistory(source.copy(origin = manual)).cancelled)
            assertFalse(store.checkHistory(source.copy(revision = source.revision + 1)).cancelled)
            store.recordLastCheck(checkedAt.plusSeconds(60), available.outcome, null, "1.4.22",
                source.origin, false, source.revision, 53)
        }
        withPackage(directory, owner) { store ->
            val retried = store.checkHistory(store.resolve())
            assertEquals("Доступна версия 1.4.22" to true, updatesSettingsStatus(installed, retried))
        }
    }

    @Test fun fullAndLightKeepTheirDefaultsAfterSharedUpgrade() = runBlocking {
        for (full in listOf(true, false)) {
            val directory = folder.newFolder()
            val seed = "https://OWNER.example.org:443/"
            val portal = RuleCatalog.portalOrigin(null, full, seed)
            withPackage(directory, seed) {
                it.adoptPackageSource()
                assertEquals(owner, it.resolve().origin)
            }
            withPackage(directory, UpdateDefaults.OFFICIAL_ORIGIN) {
                it.adoptPackageSource()
                assertEquals(owner, it.resolve().origin)
                assertEquals(UpdateSourcePriority.SEED, it.resolve().priority)
                val restored = RuleCatalog.portalOrigin(portal, false, UpdateDefaults.OFFICIAL_ORIGIN)
                assertEquals(if (full) owner else "https://45.90.16.221", RuleCatalog.resolveSource(null, restored))
            }
        }
    }

    @Test fun portalFlagIsIndependentOfTheOfficialUpdateAddress() = runBlocking {
        val official = UpdateDefaults.OFFICIAL_ORIGIN
        val directory = folder.newFolder()
        withPackage(directory, official) {
            it.adoptPackageSource()
            assertNull(it.selection())
            assertEquals(official, it.resolve().origin)
            assertEquals(UpdateSourcePriority.DEFAULT, it.resolve().priority)
        }
        val full = RuleCatalog.portalOrigin(null, true, official)
        assertEquals(official, full)
        assertEquals(official, RuleCatalog.portalOrigin(full, false, official))
        assertNull(RuleCatalog.portalOrigin(null, false, official))
        assertEquals(manual, RuleCatalog.resolveSource(manual, full))
    }

    @Test fun startupNeverReplacesManualChoicesOrAnEarlierPackage() = runBlocking {
        for (previous in listOf(manual, UpdateDefaults.OFFICIAL_ORIGIN, "https://first.example.org")) {
            val directory = folder.newFolder()
            withPackage(directory, previous) {
                when (previous) {
                    manual -> it.saveSite(manual)
                    UpdateDefaults.OFFICIAL_ORIGIN -> it.saveOfficial()
                    else -> it.adoptPackageSource()
                }
            }
            for (seed in listOf(owner, UpdateDefaults.OFFICIAL_ORIGIN)) {
                withPackage(directory, seed) {
                    val before = it.selection()
                    it.adoptPackageSource()
                    assertEquals(before, it.selection())
                    assertEquals(previous, it.resolve().origin)
                    assertEquals(manual, RuleCatalog.resolveSource(manual, RuleCatalog.portalOrigin(null, true, seed)))
                }
            }
        }
    }
}
