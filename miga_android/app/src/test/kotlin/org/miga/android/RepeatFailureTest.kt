package org.miga.android

import org.junit.Assert.*
import org.junit.Test
import java.io.Closeable
import org.miga.core.ConnectionController
import org.miga.core.RetryScheduler
import org.miga.core.StatsTaskScheduler

class RepeatFailureTest {
    @Test fun repeatedWriteFailuresAreBoundedButReaderExitBypassesBackoff() {
        val gate = SendRecovery()
        assertTrue(gate.allow("a", 1, 0, 0, true))
        assertFalse(gate.allow("a", 1, 0, 1, true))
        assertTrue(gate.allow("a", 1, 0, 5_000, true))
        assertTrue(gate.allow("a", 1, 0, 10_000, true))
        assertFalse(gate.allow("a", 1, 0, 15_000, true))
        assertTrue(gate.allow("a", 1, 0, 15_000, false))
        assertTrue(gate.allow("a", 1, 1, 15_000, true))
        assertTrue(gate.allow("a", 2, 0, 15_001, true))
    }

    @Test fun recoveredTokenStillDeliversReaderExit() {
        val tasks = mutableListOf<Runnable>()
        val scheduler = object : StatsTaskScheduler {
            override fun post(task: Runnable, delayMillis: Long) { tasks.add(task) }
            override fun remove(task: Runnable) { tasks.remove(task) }
        }
        var failures = 0
        var readerAlive = true
        var retries = 0
        val controller = ConnectionController<Int>(
            RetryScheduler { _, _ -> retries++; Closeable {} }, { 0L }, { it.toLong() },
            { _, _ -> Closeable {} }, { _, _ -> }, recover = { _, _ -> readerAlive })
        controller.available(1, 10)
        val token = controller.token
        val dispatcher = ServerEventDispatcher(setOf("a"), scheduler, { _, _, _ -> }, { _, generation -> failures++; controller.failed(generation) })
        dispatcher.beginCapture(1)
        dispatcher.offerFailure("a", token, 1)
        dispatcher.beginCapture(2)
        dispatcher.offerFailure("a", token, 1)
        tasks.single().run()
        assertEquals(0, failures)
        tasks.clear()
        repeat(10_000) { dispatcher.offerFailure("a", token, 2) }
        tasks.single().run()
        tasks.clear()
        assertEquals(1, failures)
        assertEquals(token, controller.token)
        assertEquals(0, retries)
        readerAlive = false
        dispatcher.offerFailure("a", token, 2)
        tasks.forEach { it.run() }
        assertEquals(2, failures)
        assertEquals(1, retries)
        controller.close()
        dispatcher.close()
    }
}
