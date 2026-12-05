package org.miga.android

import kotlinx.coroutines.runBlocking
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertSame
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test

/**
 * The Full → Split mode switch in lists mode: a failed mode write must roll back through the
 * regular replace path using the handle of the session the service really installed, and a write
 * that committed despite an exception must not roll back at all.
 */
class ModeSwitchTest {
    @Before fun clearAppliedState() { VpnState.publish(null) }

    @After fun resetAppliedState() { VpnState.publish(null) }

    @Test fun failedWriteRollsBackThroughRegularPathAndKeepsPriorTimestamp() = runBlocking {
        val fixture = fixture()
        val oldSession = installedSession(fixture)
        val prior = AppliedState(SessionHandle(oldSession, 1L), 111L)
        val installer = FakeInstaller().apply { install(oldSession) }
        VpnState.publish(prior)
        val next = splitSnapshot(fixture, prior)
        fixture.store.failBeforeCommit = true

        val outcome = ModeSwitchCoordinator(installer).switch(prior.handle, next,
            FullPreferences(enabled = false, profileId = fixture.first), prior) { mode ->
            confirmModeCommit(fixture.repository, mode)
        }

        assertTrue("expected a rollback, got $outcome", outcome is ModeSwitchOutcome.RolledBack)
        assertEquals("the regular rollback path must run exactly once", 1, installer.rollbacks)
        assertEquals("the rollback must target the handle returned by replace", 2L, installer.rolledBackGeneration)
        val restored = checkNotNull(VpnState.appliedState.value)
        assertSame("the previous tunnel settings must be installed again", oldSession.source, restored.settings)
        assertEquals("the previous routes must be restored", prior.lists, restored.lists)
        assertEquals("the original application time must be kept", 111L, restored.at)
        assertEquals("the restored state must carry the new handle", 3L, restored.handle.generation)
        assertSame("the previous tunnel settings must be installed again", oldSession, installer.installed!!.settings)
        assertEquals("the failed write must not change the saved mode",
            FullPreferences(enabled = true, profileId = fixture.first), fixture.store.preferences)
        val message = outcome.applyMessage()
        assertNotNull("a rolled-back write must be reported to the user", message)
        assertTrue("the message must name the write error: $message",
            message!!.contains("Не удалось сохранить режим"))
        assertTrue("the message must claim the restored mode only after a real rollback: $message",
            message.contains("Прежний режим восстановлен"))
    }

    @Test fun committedWriteDespiteErrorIsNotRolledBack() = runBlocking {
        val fixture = fixture()
        val oldSession = installedSession(fixture)
        val prior = AppliedState(SessionHandle(oldSession, 1L), 111L)
        val installer = FakeInstaller().apply { install(oldSession) }
        VpnState.publish(prior)
        val next = splitSnapshot(fixture, prior)
        fixture.store.failAfterCommit = true

        val outcome = ModeSwitchCoordinator(installer).switch(prior.handle, next,
            FullPreferences(enabled = false, profileId = fixture.first), prior) { mode ->
            confirmModeCommit(fixture.repository, mode)
        }

        assertTrue("a committed write must be reported as committed, got $outcome",
            outcome is ModeSwitchOutcome.Committed)
        assertEquals("a committed write must never roll back", 0, installer.rollbacks)
        assertEquals("the committed split mode must stay saved",
            FullPreferences(enabled = false, profileId = fixture.first), fixture.store.preferences)
        assertSame("the new session must stay installed", next, installer.installed!!.settings)
        assertSame("the new session must stay applied", next.source, VpnState.appliedState.value?.settings)
        assertNotEquals("the new session is a different snapshot", prior.settings, VpnState.appliedState.value?.settings)
        assertTrue("a successful replace must publish a fresh handle",
            installer.installed!!.generation > 1L)
        assertNull("a committed write must not show an error to the user", outcome.applyMessage())
    }

    @Test fun committedWriteStillYieldsSettingsWhenLoadCannotRead() = runBlocking {
        val fixture = fixture()
        val splitMode = FullPreferences(enabled = false, profileId = fixture.first)
        fixture.store.failAfterCommit = true
        fixture.store.resetReads()
        // After the reset: read 1 confirmMode, read 2 stored mode, read 3 load() fails,
        // read 4 storedSettings() succeeds.
        fixture.store.failReadAt = 3

        val commit = confirmModeCommit(fixture.repository, splitMode)

        assertTrue("the write was committed, got $commit", commit is ModeCommit.Committed)
        val settings = (commit as ModeCommit.Committed).settings
        assertNotNull("a committed mode must always carry settings for the UI", settings)
        assertEquals("the committed mode must be visible in the returned settings", splitMode, settings!!.full)
    }

    @Test fun staleHandleIsRejectedWithoutTouchingAppliedState() = runBlocking {
        val fixture = fixture()
        val oldSession = installedSession(fixture)
        val prior = AppliedState(SessionHandle(oldSession, 1L), 111L)
        val installer = FakeInstaller().apply {
            install(oldSession)
            invalidateAfterInstall = true
        }
        VpnState.publish(prior)
        val next = splitSnapshot(fixture, prior)
        fixture.store.failBeforeCommit = true

        val outcome = ModeSwitchCoordinator(installer).switch(prior.handle, next,
            FullPreferences(enabled = false, profileId = fixture.first), prior) { mode ->
            confirmModeCommit(fixture.repository, mode)
        }

        assertTrue("a replaced session must not be rolled back, got $outcome",
            outcome is ModeSwitchOutcome.RollbackFailed)
        assertEquals("the actually installed session must be reported",
            installer.actual, (outcome as ModeSwitchOutcome.RollbackFailed).actual)
        assertSame("the factual applied state must stay the new one", next.source,
            VpnState.appliedState.value?.settings)
        assertNotEquals("the stale rollback must not restore the prior state", prior.at,
            VpnState.appliedState.value?.at)
        assertEquals("rollback must be attempted before it can go stale", 1, installer.rollbacks)
    }

    @Test fun failedRollbackReportsActualStateAndNeverClaimsTheOldMode() = runBlocking {
        val fixture = fixture()
        val oldSession = installedSession(fixture)
        val prior = AppliedState(SessionHandle(oldSession, 1L), 111L)
        val installer = FakeInstaller().apply {
            install(oldSession)
            failRollbackReplace = true
        }
        VpnState.publish(prior)
        val next = splitSnapshot(fixture, prior)
        fixture.store.failBeforeCommit = true

        val outcome = ModeSwitchCoordinator(installer).switch(prior.handle, next,
            FullPreferences(enabled = false, profileId = fixture.first), prior) { mode ->
            confirmModeCommit(fixture.repository, mode)
        }

        assertTrue("a failed rollback must be reported, got $outcome",
            outcome is ModeSwitchOutcome.RollbackFailed)
        assertEquals(installer.actual, (outcome as ModeSwitchOutcome.RollbackFailed).actual)
        assertSame("a failed rollback must leave the new session applied", next.source,
            VpnState.appliedState.value?.settings)
        assertNotEquals(prior.at, VpnState.appliedState.value?.at)
        val message = outcome.applyMessage()
        assertNotNull(message)
        assertTrue("a failed rollback must describe the factual tunnel state: $message",
            message!!.contains(installer.actual.describe()))
    }

    @Test fun unknownCommitNeverRollsBackBlindly() = runBlocking {
        val fixture = fixture()
        val oldSession = installedSession(fixture)
        val prior = AppliedState(SessionHandle(oldSession, 1L), 111L)
        val installer = FakeInstaller().apply { install(oldSession) }
        VpnState.publish(prior)
        val next = splitSnapshot(fixture, prior)
        fixture.store.failBeforeCommit = true
        fixture.store.failRead = true

        val outcome = ModeSwitchCoordinator(installer).switch(prior.handle, next,
            FullPreferences(enabled = false, profileId = fixture.first), prior) { mode ->
            confirmModeCommit(fixture.repository, mode)
        }

        assertTrue("an unreadable store must end as unknown, got $outcome",
            outcome is ModeSwitchOutcome.CommitUnknown)
        assertEquals("an unknown commit must not roll back", 0, installer.rollbacks)
        assertSame("the new session must stay installed", next.source, VpnState.appliedState.value?.settings)
        val message = outcome.applyMessage()
        assertNotNull(message)
        assertTrue("an unknown commit must ask for a restart: $message",
            message!!.contains("Перезапустите MIGA"))
    }

    @Test fun directRollbackWithForeignHandleIsStale() = runBlocking {
        val fixture = fixture()
        val oldSession = installedSession(fixture)
        val prior = AppliedState(SessionHandle(oldSession, 1L), 111L)
        val installer = FakeInstaller().apply { install(oldSession) }
        VpnState.publish(prior)

        val result = installer.rollback(SessionHandle(oldSession, 999L), oldSession, prior)

        assertTrue("a foreign handle must be stale", result is RollbackResult.Stale)
        assertEquals("a stale rollback must not touch AppliedState", prior, VpnState.appliedState.value)
        assertEquals("a stale rollback must not change the installed session", oldSession, installer.installed!!.settings)
    }

    private suspend fun fixture(): Fixture {
        val fixture = Fixture()
        fixture.first = fixture.repository.saveProfile(null, "Amsterdam", "8.8.8.8", "12000", "12000",
            InvitationSecret(testInvitation("8.8.8.8", 12000, 12000)), firstInvitation = true).profiles.last().id
        fixture.second = fixture.repository.saveProfile(null, "Berlin", "9.9.9.9", "12000", "12000",
            InvitationSecret(testInvitation("9.9.9.9", 12000, 12000)), firstInvitation = true).profiles.last().id
        fixture.repository.assignPackage("org.example.one", fixture.first)
        fixture.repository.saveIpv4Rule(null, fixture.second, "9.9.9.7")
        fixture.repository.switchRoutesMode(RoutesMode.LISTS)
        fixture.repository.setFullProfile(fixture.first)
        fixture.repository.setFullMode(true)
        return fixture
    }

    /** The session a real service would install: the handle owns exactly its source. */
    private suspend fun installedSession(fixture: Fixture): SessionSettings =
        fixture.repository.snapshotConfirmed(fixture.repository.load(), setOf("org.example.one"), true,
            fixture.repository.library)

    private suspend fun splitSnapshot(fixture: Fixture, prior: AppliedState): SessionSettings =
        fixture.repository.snapshotConfirmed(prior.settings.copy(full = FullPreferences(enabled = false, profileId = fixture.first)),
            setOf("org.example.one"), true, prior.lists)

    private class Fixture {
        val store = Store()
        val secrets = Secrets()
        val repository = SettingsRepository(store, secrets) { false }
        lateinit var first: String
        lateinit var second: String
    }

    private class Store : SettingsStore {
        var document: String? = null
        var routing: String? = null
        var preferences = FullPreferences()
        var failBeforeCommit = false
        var failAfterCommit = false
        var failRead = false
        var failReadAt = 0
        var writes = 0
        private var reads = 0
        fun resetReads() { reads = 0 }
        override suspend fun read(): StoredSettings {
            reads++
            if (failRead || failReadAt == reads) error("simulated read failure")
            return StoredSettings(document, preferences, routing)
        }
        override suspend fun write(document: String, full: FullPreferences) {
            this.document = document
            preferences = full
        }
        override suspend fun writeBoth(document: String, full: FullPreferences, routing: String?) {
            if (failBeforeCommit) error("simulated write failure")
            this.document = document
            this.routing = routing
            preferences = full
            writes++
            if (failAfterCommit) error("simulated acknowledgement failure")
        }
    }

    private class Secrets : SecretStore {
        private val values = mutableMapOf<String, InvitationSecret>()
        override suspend fun get(ref: String): InvitationSecret = values[ref] ?: throw SecretUnavailable()
        override suspend fun put(ref: String, keys: InvitationSecret) { values[ref] = keys }
        override suspend fun delete(ref: String) { values.remove(ref) }
    }

    private class FakeInstaller : SessionInstaller {
        var installed: SessionHandle? = null
        var serial = 0L
        var rollbacks = 0
        var rolledBackGeneration = -1L
        var invalidateAfterInstall = false
        var failRollbackReplace = false
        val actual = TunnelState(true, false, true, 1, 2)

        fun install(settings: SessionSettings) {
            installed = SessionHandle(settings, ++serial)
            VpnState.publish(AppliedState(checkNotNull(installed), 1000L))
        }

        override fun replace(expected: SessionHandle, next: SessionSettings): ReplaceResult {
            val previous = checkNotNull(installed) { "no installed session" }
            if (!sessionMatches(previous.settings, previous, expected, true)) throw SessionChangedException()
            val handle = SessionHandle(next, ++serial)
            installed = handle
            VpnState.publish(AppliedState(handle, System.currentTimeMillis()))
            if (invalidateAfterInstall) installed = SessionHandle(next, ++serial)
            return ReplaceResult(previous.settings, handle)
        }

        override fun rollback(handle: SessionHandle, previous: SessionSettings, prior: AppliedState): RollbackResult {
            rollbacks++
            rolledBackGeneration = handle.generation
            return rollbackSession(
                handle = handle,
                previous = previous,
                prior = prior,
                replace = { expected, next ->
                    if (failRollbackReplace) error("simulated rollback failure")
                    val previousSession = checkNotNull(installed) { "no installed session" }
                    if (!sessionMatches(previousSession.settings, previousSession, expected, true))
                        throw SessionChangedException()
                    val nextHandle = SessionHandle(next, ++serial)
                    installed = nextHandle
                    VpnState.publish(AppliedState(nextHandle, System.currentTimeMillis()))
                    ReplaceResult(previousSession.settings, nextHandle)
                },
                restoreApplied = { state, newHandle -> VpnState.publish(state.copy(handle = newHandle)) },
                observed = { actual },
            )
        }

        override fun observedTunnel(): TunnelState = actual
    }
}
