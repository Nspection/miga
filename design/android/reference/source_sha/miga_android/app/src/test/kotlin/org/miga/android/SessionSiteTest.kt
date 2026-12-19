package org.miga.android

import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test

class SessionSiteTest {
    @Test fun pinRequiresExactCertificateBytes() {
        val hash = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"
        assertTrue(sitePinMatches(hash, "abc".encodeToByteArray()))
        assertFalse(sitePinMatches(hash, "abd".encodeToByteArray()))
        assertFalse(sitePinMatches(hash.dropLast(1), "abc".encodeToByteArray()))
    }

    @Test fun headerPreservesArgumentsAndDoesNotSendLocalPaths() {
        val key = "a".repeat(64)
        val args = listOf("site-update-check", "--json", "--release-only")
        val line = siteHeader(key, args, null, listOf("MIGA.msi" to 30L, "MIGA.apk" to 20L)).decodeToString()
        assertEquals(1, line.count { it == '\n' })
        assertTrue(line.endsWith("\n"))
        val header = JSONObject(line)
        assertTrue(header.isNull("stdin"))
        assertEquals("--release-only", header.getJSONArray("args").getString(2))
        assertEquals(20, header.getJSONArray("files").getJSONObject(1).getInt("size"))
        assertThrows(IllegalArgumentException::class.java) { siteHeader(key, args + "--folder", null, emptyList()) }
        assertThrows(IllegalArgumentException::class.java) { siteHeader(key, args, null, listOf("../a.apk" to 10L)) }
    }

    @Test fun rejectsTruncatedOrOversizedResponses() {
        assertTrue(readSiteResponse("{\"ok\":true}\n".byteInputStream()).getBoolean("ok"))
        assertThrows(IllegalStateException::class.java) { readSiteResponse("{}".byteInputStream()) }
        assertThrows(IllegalStateException::class.java) { readSiteResponse((" ".repeat(524289) + "{}\n").byteInputStream()) }
    }
}
