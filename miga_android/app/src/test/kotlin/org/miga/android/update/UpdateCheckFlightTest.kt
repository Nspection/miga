package org.miga.android.update

import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withContext
import org.junit.Assert.assertEquals
import org.junit.Test

class UpdateCheckFlightTest {
    @Test fun savingBStartsOneCheckBeforeACompletesAndDropsAsLate503() = runBlocking {
        val flight = UpdateCheckFlight()
        val aStarted = CompletableDeferred<Unit>()
        val releaseA = CompletableDeferred<Unit>()
        val requests = mutableListOf<String>()
        val stored = mutableListOf<String>()
        val displayed = mutableListOf<String>()

        val a = flight.create(this) {
            requests += "A"
            aStarted.complete(Unit)
            // Model a socket that supplies its response after the request job was cancelled.
            withContext(NonCancellable) { releaseA.await() }
            flight.serialized {
                stored += "A 503"
                displayed += "A 503"
            }
        }
        a.start()
        aStarted.await()
        val owner = this
        val b = flight.serialized {
            flight.create(owner) {
                requests += "B"
                flight.serialized {
                    stored += "B"
                    displayed += "B"
                }
            }
        }
        b.start()
        b.join()
        assertEquals(listOf("A", "B"), requests)
        releaseA.complete(Unit)
        a.join()
        assertEquals(listOf("B"), stored)
        assertEquals(listOf("B"), displayed)
    }
}
