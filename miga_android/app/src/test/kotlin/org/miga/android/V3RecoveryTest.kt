package org.miga.android

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import org.miga.android.V3Recovery.Action
import org.miga.android.MirrorCascade.Action as RouteAction

class V3RecoveryTest {
    @Test fun directIpTimeoutIsIndependentOfLiveControlReplies() {
        val health = DataPathHealth()
        val recovery = V3DataRecovery()
        health.usePath(1)
        for (now in 5_000L..20_000L step 5_000) {
            health.sent(now)
            health.replied()
            assertFalse(health.noResponse(now))
            assertEquals(now < 20_000L, recovery.checkActivePath { now < 20_000L })
        }
        assertTrue(recovery.pending)
        assertEquals(V3DataRecovery.Action.WAIT, recovery.check(dataReply = true, discoveryExpired = false))
        recovery.replacement()
        assertEquals(V3DataRecovery.Action.CHECK_IP, recovery.check(dataReply = false, discoveryExpired = false))
        assertEquals(V3DataRecovery.Action.VERIFIED, recovery.check(dataReply = true, discoveryExpired = false))
        assertFalse(recovery.pending)
    }

    @Test fun unsupportedIpProbesDoNotCauseAnotherReopen() {
        val recovery = V3DataRecovery()
        recovery.replacement()
        assertEquals(V3DataRecovery.Action.COMPATIBILITY, recovery.check(dataReply = false, discoveryExpired = true))
        // The native checker returns success while discovering and after an older server ignores discovery.
        repeat(4) { assertTrue(recovery.checkActivePath { true }) }
        assertFalse(recovery.pending)
    }

    @Test fun failedDirectRouteCannotReusePreviousReadinessOrTheResumeHandshake() {
        val recovery = V3DataRecovery()
        assertFalse(recovery.pending)
        recovery.failed()
        assertTrue(recovery.pending)
        assertEquals(V3DataRecovery.Action.WAIT, recovery.check(dataReply = true, discoveryExpired = false))
        recovery.replacement()
        assertEquals(V3DataRecovery.Action.CHECK_IP, recovery.check(dataReply = false, discoveryExpired = false))
        assertTrue(recovery.pending)
        assertEquals(V3DataRecovery.Action.VERIFIED, recovery.check(dataReply = true, discoveryExpired = false))
        assertFalse(recovery.pending)
    }

    @Test fun dataReplyCanRecoverAnOldPathAfterFailedResume() {
        val recovery = V3DataRecovery()
        recovery.failed()
        recovery.resumeFailed()
        assertEquals(V3DataRecovery.Action.REOPEN, recovery.check(dataReply = true, discoveryExpired = false))
        assertTrue(recovery.pending)
        recovery.ipReply()
        assertFalse(recovery.pending)
    }

    @Test fun normalResumeFailureDoesNotRequireDataPathVerification() {
        val recovery = V3DataRecovery()
        recovery.resumeFailed()
        assertFalse(recovery.pending)
        assertEquals(V3DataRecovery.Action.WAIT, recovery.check(dataReply = false, discoveryExpired = false))
    }

    @Test fun replacementWithoutEchoSupportContinuesWithStandardChecks() {
        val recovery = V3DataRecovery()
        recovery.replacement()
        assertTrue(recovery.pending)
        assertEquals(V3DataRecovery.Action.CHECK_IP, recovery.check(dataReply = false, discoveryExpired = false))
        assertEquals(V3DataRecovery.Action.COMPATIBILITY, recovery.check(dataReply = false, discoveryExpired = true))
        assertFalse(recovery.pending)
    }

    @Test fun slowReplacementGetsOneDiscoveryWindowWithoutAnUnlimitedExtension() {
        val route = MirrorCascade()
        route.verifyNewTransit(0L)
        assertEquals(RouteAction.CONTINUE, route.step(29_000L, false, false, false, ready = true))
        assertEquals(RouteAction.CONTINUE, route.step(36_000L, false, false, false, ready = true))
        assertEquals(RouteAction.REBUILD_ROUTE, route.step(45_000L, false, false, false, ready = true))
    }

    @Test fun serverRollbackDuringTargetOrTransitRetryDoesNotLoopOnIdle() {
        for (newTransit in listOf(false, true)) {
            val route = MirrorCascade()
            if (newTransit) route.verifyNewTransit(0L) else {
                route.step(0L, false, false, true)
                route.step(1_000L, true, false, false)
            }
            assertEquals(RouteAction.CONTINUE, route.step(12_000L, false, false, false))
            assertTrue(route.verifying)
            assertEquals(RouteAction.COMPATIBILITY, route.step(17_000L, false, false, false, true))
            assertFalse(route.recovering)
            assertEquals(RouteAction.CONTINUE, route.step(70_000L, false, false, false, true))
        }
    }

    @Test fun verifiedReplacementKeepsTransitAndResetsTheRetryBudget() {
        val route = MirrorCascade()
        assertEquals(RouteAction.CLOSE_TARGET, route.step(0L, false, false, true))
        // The old IP response must not confirm the new target.
        assertEquals(RouteAction.CONTINUE, route.step(500L, false, true, false))
        assertTrue(route.closing)
        assertEquals(RouteAction.OPEN_TARGET, route.step(4_000L, true, true, false))
        assertEquals(RouteAction.CONTINUE, route.step(6_000L, false, false, false))
        assertTrue(route.verifying)
        assertEquals(RouteAction.CONTINUE, route.step(7_000L, false, true, false))
        assertFalse(route.recovering)
        assertEquals(RouteAction.CLOSE_TARGET, route.step(50_000L, false, false, true))
    }

    @Test fun repeatedDataFailureOrFailedLoginRebuildsOnlyTheAffectedRoute() {
        for (loginFailed in listOf(true, false)) {
            val route = MirrorCascade()
            val sibling = MirrorCascade()
            assertEquals(RouteAction.CLOSE_TARGET, route.step(0L, false, false, true))
            assertEquals(RouteAction.OPEN_TARGET, route.step(4_000L, true, false, false))
            assertEquals(RouteAction.REBUILD_ROUTE, route.step(21_000L, loginFailed, false, !loginFailed))
            assertTrue(route.stalled)
            assertFalse(sibling.recovering)
            val replacement = MirrorCascade()
            replacement.verifyNewTransit(25_000L)
            assertEquals(RouteAction.CONTINUE, replacement.step(27_000L, false, false, false))
            assertTrue(replacement.verifying)
            assertEquals(RouteAction.CONTINUE, replacement.step(28_000L, false, true, false))
            assertFalse(replacement.recovering)
            assertFalse(sibling.recovering)
        }
    }

    @Test fun noHandshakeOrControlReplyCanExtendTheTransitDeadline() {
        for (closed in listOf(true, false)) {
            val route = MirrorCascade()
            route.step(100L, false, false, true)
            route.step(4_100L, closed, false, false)
            assertEquals(RouteAction.CONTINUE, route.step(35_099L, false, false, false))
            assertEquals(RouteAction.REBUILD_ROUTE, route.step(35_100L, false, false, false))
            assertEquals(RouteAction.REBUILD_ROUTE, route.step(35_101L, false, true, false))
        }
    }

    @Test fun checksAfterSleepWithoutWaitingForUserTraffic() {
        val recovery = V3Recovery(0)
        repeat(200) { assertEquals(Action.NORMAL, recovery.check(it * 5_000L)) }
        val wake = 1_503_000L
        assertEquals(Action.PROBE, recovery.check(wake))
        recovery.probeSent()
        assertEquals(Action.WAIT, recovery.check(wake + 150))
        assertEquals(Action.WAIT, recovery.check(wake + 2_249))
        assertEquals(Action.RESTART, recovery.check(wake + 2_250))
        assertTrue(recovery.restart)
    }

    @Test fun expiredAllocationSkipsProbes() {
        assertEquals(Action.PROBE, V3Recovery(0).check(599_999))
        assertEquals(Action.RESTART, V3Recovery(0).check(600_000))
        assertEquals(Action.RESTART, V3Recovery(0).check(28_800_000))
    }

    @Test fun busyControlChannelRetriesWithoutExtendingDeadline() {
        val recovery = V3Recovery(0)
        assertEquals(Action.PROBE, recovery.check(90_000))
        assertEquals(Action.PROBE, recovery.check(90_150))
        assertEquals(Action.RESTART, recovery.check(92_250))
    }

    @Test fun replyBeforeOrAfterWakeCheckKeepsTheSession() {
        val recovery = V3Recovery(0)
        recovery.replied(90_000)
        assertEquals(Action.NORMAL, recovery.check(91_000))
        assertEquals(Action.PROBE, recovery.check(151_000))
        recovery.replied(152_000)
        assertEquals(Action.NORMAL, recovery.check(161_000))
        assertFalse(recovery.restart)
    }

    @Test fun failedResumeRechecksTheOldPathAndCannotPostponeRestart() {
        val recovery = V3Recovery(0)
        recovery.resuming(1_000)
        assertEquals(Action.WAIT, recovery.check(5_000))
        recovery.resumeFailed(6_000)
        assertEquals(Action.PROBE, recovery.check(6_150))
        recovery.resumeFailed(7_000)
        assertEquals(Action.RESTART, recovery.check(8_250))
    }

    @Test fun successfulResumeClearsWakeChecks() {
        val recovery = V3Recovery(0)
        assertEquals(Action.PROBE, recovery.check(90_000))
        recovery.resuming(91_000)
        assertEquals(Action.WAIT, recovery.check(95_000))
        recovery.resumed(96_000)
        assertEquals(Action.NORMAL, recovery.check(100_000))
    }

    @Test fun stalledResumeHasABoundedLifetime() {
        val recovery = V3Recovery(0)
        recovery.resuming(1_000)
        recovery.resuming(21_000)
        assertEquals(Action.WAIT, recovery.check(35_999))
        assertEquals(Action.RESTART, recovery.check(36_000))
    }
}
