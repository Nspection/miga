package org.miga.android

import kotlinx.coroutines.runBlocking
import org.junit.After
import org.junit.Assert.assertFalse
import org.junit.Assert.assertSame
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test

/**
 * T1/T2/T4: the applied session is identified by its handle, the projection-free state is the
 * only source, and a stale handle is rejected without touching the current tunnel.
 */
class SessionIdentityTest {
    @Before fun clearAppliedState() { VpnState.publish(null) }

    @After fun resetAppliedState() { VpnState.publish(null) }

    @Test fun repeatedApplyWithEqualContentAndDifferentObjects() = runBlocking {
        val library = RoutingLists(mode = RoutesMode.LISTS)
        val service = FakeSession()
        service.install(Recording.session(SavedSettings(), library))
        val startup = checkNotNull(VpnState.appliedState.value)

        val firstSource = SavedSettings().copy()
        val first = Recording.session(firstSource, library)
        val firstOutcome = ModeSwitchCoordinator(service).switch(startup.handle, first, FullPreferences(),
            startup) { ModeCommit.Committed(null) }
        assertTrue("the first Apply must pass, got $firstOutcome", firstOutcome is ModeSwitchOutcome.Committed)
        val firstHandle = checkNotNull(VpnState.appliedState.value).handle

        // Equal by content, a different object: the second Apply must target the installed handle.
        val secondSource = SavedSettings().copy()
        val second = Recording.session(secondSource, library)
        val secondOutcome = ModeSwitchCoordinator(service).switch(firstHandle, second, FullPreferences(),
            checkNotNull(VpnState.appliedState.value)) { ModeCommit.Committed(null) }
        assertTrue("a repeated Apply must pass, got $secondOutcome", secondOutcome is ModeSwitchOutcome.Committed)
        val applied = checkNotNull(VpnState.appliedState.value)
        assertSame("the single source must expose the installed snapshot", secondSource, applied.settings)
        assertTrue("the repeated Apply must publish a new handle",
            applied.handle.generation > firstHandle.generation)
    }

    @Test fun staleHandleIsRejectedWithoutTouchingTheCurrentTunnel() = runBlocking {
        val library = RoutingLists(mode = RoutesMode.LISTS)
        val service = FakeSession()
        service.install(Recording.session(SavedSettings(), library))
        val stale = checkNotNull(VpnState.appliedState.value).handle
        val firstSource = SavedSettings().copy()
        ModeSwitchCoordinator(service).switch(stale, Recording.session(firstSource, library),
            FullPreferences(), checkNotNull(VpnState.appliedState.value)) { ModeCommit.Committed(null) }
        val currentSource = checkNotNull(VpnState.appliedState.value).settings
        val currentHandle = checkNotNull(VpnState.appliedState.value).handle
        assertFalse("the old handle must not match the installed session",
            sessionMatches(currentHandle.settings, currentHandle, stale, true))

        val error = runCatching {
            ModeSwitchCoordinator(service).switch(stale, Recording.session(SavedSettings().copy(), library),
                FullPreferences(), checkNotNull(VpnState.appliedState.value)) { ModeCommit.Committed(null) }
        }.exceptionOrNull()
        assertTrue("a stale handle must be rejected, got $error", error is SessionChangedException)
        assertSame("the current tunnel must stay intact", currentSource, VpnState.appliedState.value?.settings)
        assertSame("the current handle must stay intact", currentHandle, service.installed)
    }

    @Test fun appliedStateHasNoDerivedProjections() {
        val names = VpnState::class.java.declaredMethods.map { it.name }.toSet()
        assertFalse("the applied settings projection must stay removed", "getApplied" in names)
        assertFalse("the applied lists projection must stay removed", "getAppliedLists" in names)
        assertFalse("the applied time projection must stay removed", "getAppliedAt" in names)
        assertTrue("the single applied state must remain", "getAppliedState" in names)
    }

    private class FakeSession : SessionInstaller {
        var installed: SessionHandle? = null
        var serial = 0L

        fun install(settings: SessionSettings) {
            installed = SessionHandle(settings, ++serial)
            VpnState.publish(AppliedState(checkNotNull(installed), 1000L))
        }

        override fun replace(expected: SessionHandle, next: SessionSettings): ReplaceResult {
            val previous = checkNotNull(installed) { "no installed session" }
            if (!sessionMatches(previous.settings, previous, expected, true)) throw SessionChangedException()
            val handle = SessionHandle(next, ++serial)
            installed = handle
            VpnState.publish(AppliedState(handle, 2000L))
            return ReplaceResult(previous.settings, handle)
        }

        override fun rollback(handle: SessionHandle, previous: SessionSettings, prior: AppliedState): RollbackResult =
            error("rollback is not used in this test")

        override fun observedTunnel(): TunnelState = TunnelState(true, false, true, 0, 0)
    }

    private object Recording {
        fun session(source: SavedSettings, library: RoutingLists): SessionSettings =
            SessionSettings(emptyMap(), emptyMap(), source = source, routingLists = library)
    }
}
