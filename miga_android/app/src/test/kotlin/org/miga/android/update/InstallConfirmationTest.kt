package org.miga.android.update

import org.junit.Assert.assertEquals
import org.junit.Test
import kotlinx.coroutines.Job
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.yield

class InstallConfirmationTest {
    @Test fun foregroundWaitsForBackgroundOutcomeAndHonorsManualStop() {
        assertEquals(ForegroundRestore.WAIT, foregroundRestore(true, true, false))
        assertEquals(ForegroundRestore.START, foregroundRestore(true, false, false))
        assertEquals(ForegroundRestore.DONE, foregroundRestore(true, true, true))
        assertEquals(ForegroundRestore.DONE, foregroundRestore(false, true, false))
        assertEquals(ForegroundRestore.DONE, foregroundRestore(false, false, false))
    }

    @Test fun clickDuringCleanupWaitsOnceAndRechecksAuthority() = runBlocking {
        val queue = InstallAfterCleanup(this)
        var launches = 0
        for (mode in listOf("accepted", "changed", "cancelled")) {
            val cleanup = Job()
            var valid = true
            repeat(2) { check(queue.defer(cleanup, { valid }) { launches++ }) }
            yield()
            if (mode == "changed") valid = false
            if (mode == "cancelled") cleanup.cancel() else cleanup.complete()
            yield()
            check(!queue.defer(cleanup, { true }) { error("already complete") })
            assertEquals(1, launches)
        }
    }

    @Test fun onlyRestoreTheIntendedUpgradeOrLegacyInterruptedTunnel() {
        check(restoreAfterUpdate(true, true, false, 49, 49))
        check(!restoreAfterUpdate(false, true, true, 49, 49))
        check(!restoreAfterUpdate(true, true, false, 50, 49))
        check(!restoreAfterUpdate(true, false, false, 48, 49))
        check(restoreAfterUpdate(true, false, true, 48, 49))
    }

    @Test fun cachedFastAndSlowResultsAreDeliveredOnce() {
        for (early in listOf(true, false)) {
            val queue = InstallConfirmation<Int>()
            val shown = mutableListOf<Int>()
            val host: (Int) -> Unit = { shown.add(it) }
            if (!early) queue.attach(host)
            queue.offer(7) { it(7) }
            queue.offer(7) { it(7) }
            queue.attach(host)
            queue.detach(host)
            queue.attach(host)
            queue.offer(7) { it(7) }
            assertEquals(listOf(7), shown)
        }
    }

    @Test fun pausedHostIsReleasedAndTerminalCallbackWithdrawsRequest() {
        val queue = InstallConfirmation<Int>()
        val shown = mutableListOf<Int>()
        val old: (Int) -> Unit = { error("paused") }
        queue.attach(old)
        queue.detach(old)
        queue.offer(1) { it(1) }
        queue.finish(1)
        queue.attach { shown.add(it) }
        queue.detach(old)
        queue.offer(2) { it(2) }
        queue.finish(2)
        queue.offer(3) { it(3) }
        assertEquals(listOf(2, 3), shown)
    }
}
