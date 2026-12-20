package org.miga.android

import java.io.IOException
import org.junit.Assert.*
import org.junit.Test

class AwgHandoverTest {
    @Test fun retiredSocketCannotCloseItsSuccessor() {
        var active = Any()
        var sends = 0
        sendAwgFrame(active, { active }) {
            assertSame(active, it)
            active = Any()
            sends++
            throw IOException("retired")
        }
        assertEquals(1, sends)
        sendAwgFrame(active, { active }) { sends++ }
        assertEquals(2, sends)
        assertThrows(IOException::class.java) {
            sendAwgFrame(active, { active }) { throw IOException("current") }
        }
    }
}
