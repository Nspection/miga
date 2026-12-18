package org.miga.android

import java.io.IOException
import java.net.ConnectException
import java.net.SocketTimeoutException
import java.net.UnknownHostException
import javax.net.ssl.SSLHandshakeException
import org.junit.Assert.*
import org.junit.Test

class RuleUiTest {
    @Test fun distinguishServersEvenWhenEndpointMatches() {
        val first = ServerProfile("a", "VPN", "192.0.2.1", 80, 88, "secret")
        val profiles = listOf(first, first.copy(id = "b"), first.copy(id = "c", address = "192.0.2.2"),
            first.copy(id = "d", name = "Home"))
        val labels = serverLabels(profiles)
        assertEquals(4, labels.values.distinct().size)
        assertEquals("Home", labels["d"])
        profiles.take(3).forEach {
            assertTrue(labels.getValue(it.id).contains(it.address))
            assertFalse(labels.getValue(it.id).contains(it.secretRef))
        }
    }

    @Test fun reportNetworkAndTlsFailuresSeparately() {
        for (failure in listOf(UnknownHostException(), ConnectException(), IOException())) {
            val result = catalogConnectionError(failure)
            assertSame(failure, result.cause)
            assertTrue(result.message!!.contains("сети"))
            assertFalse(result.message!!.contains("сертификат"))
        }
        assertTrue(catalogConnectionError(SocketTimeoutException()).message!!.contains("вовремя"))
        assertTrue(catalogConnectionError(SSLHandshakeException("test")).message!!.contains("сертификат"))
    }
}
