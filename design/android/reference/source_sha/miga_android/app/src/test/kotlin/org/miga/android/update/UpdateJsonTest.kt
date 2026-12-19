package org.miga.android.update

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.Assert.assertThrows

class UpdateJsonTest {
    private fun expect(code: String, block: () -> Unit) {
        val error = assertThrows(UpdateException::class.java) { block() }
        assertEquals(code, error.code)
    }

    @Test
    fun writesKeysInByteOrderWithoutWhitespace() {
        val value = JObject(linkedMapOf(
            "z" to JNumber(1),
            "a" to JObject(linkedMapOf("b" to JBool(true), "a" to JString("x"))),
            "m" to JArray(listOf(JNumber(1), JNumber(2))),
        ))
        assertEquals("{\"a\":{\"a\":\"x\",\"b\":true},\"m\":[1,2],\"z\":1}", CanonicalJson.writeToString(value))
    }

    @Test
    fun escapesQuotesBackslashesAndControlCharacters() {
        val value = JObject(linkedMapOf("k" to JString("a\"b\\c\u0001\n")))
        assertEquals("{\"k\":\"a\\\"b\\\\c\\u0001\\u000a\"}", CanonicalJson.writeToString(value))
    }

    @Test
    fun keepsCyrillicAsLiterals() {
        val value = JObject(linkedMapOf("k" to JString("Обновление")))
        assertEquals("{\"k\":\"Обновление\"}", CanonicalJson.writeToString(value))
    }

    @Test
    fun rejectsDuplicateKeys() {
        expect(UpdateCodes.SCHEMA) { CanonicalJson.parse("{\"a\":1,\"a\":2}", UpdateCodes.SCHEMA) }
    }

    @Test
    fun rejectsNull() {
        expect(UpdateCodes.SCHEMA) { CanonicalJson.parse("{\"a\":null}", UpdateCodes.SCHEMA) }
    }

    @Test
    fun rejectsFractionalNumbers() {
        expect(UpdateCodes.SCHEMA) { CanonicalJson.parse("{\"a\":1.5}", UpdateCodes.SCHEMA) }
        expect(UpdateCodes.SCHEMA) { CanonicalJson.parse("{\"a\":1e3}", UpdateCodes.SCHEMA) }
    }

    @Test
    fun rejectsLeadingZeros() {
        expect(UpdateCodes.SCHEMA) { CanonicalJson.parse("{\"a\":01}", UpdateCodes.SCHEMA) }
    }

    @Test
    fun rejectsTrailingData() {
        expect(UpdateCodes.SCHEMA) { CanonicalJson.parse("{\"a\":1} x", UpdateCodes.SCHEMA) }
    }

    @Test
    fun rejectsTooDeepNesting() {
        val text = "[".repeat(9) + "1" + "]".repeat(9)
        expect(UpdateCodes.SCHEMA) { CanonicalJson.parse(text, UpdateCodes.SCHEMA) }
    }

    @Test
    fun rejectsTooManyObjectKeys() {
        val text = "{" + (1..65).joinToString(",") { "\"k$it\":1" } + "}"
        expect(UpdateCodes.SCHEMA) { CanonicalJson.parse(text, UpdateCodes.SCHEMA) }
    }

    @Test
    fun rejectsNonCanonicalObjectKey() {
        expect(UpdateCodes.SCHEMA) { CanonicalJson.parse("{\"Key\":1}", UpdateCodes.SCHEMA) }
    }

    @Test
    fun detectsNonNormalizedStrings() {
        val decomposed = JObject(linkedMapOf("k" to JString("e\u0301")))
        val error = assertThrows(UpdateException::class.java) {
            CanonicalJson.requireCanonical(decomposed, CanonicalJson.write(decomposed))
        }
        assertEquals(UpdateCodes.CANONICAL, error.code)
    }

    @Test
    fun roundTripsStrictBase64() {
        val value = ByteArray(37) { (it * 7).toByte() }
        val encoded = java.util.Base64.getEncoder().encodeToString(value)
        assertArrayEquals(value, UpdateManifestParser.StrictBase64.decode(encoded, UpdateCodes.BASE64, 1024))
    }

    @Test
    fun rejectsBase64WithWhitespace() {
        val encoded = java.util.Base64.getEncoder().encodeToString(ByteArray(6))
        expect(UpdateCodes.BASE64) {
            UpdateManifestParser.StrictBase64.decode(encoded.substring(0, 4) + " " + encoded.substring(4), UpdateCodes.BASE64, 1024)
        }
    }

    @Test
    fun rejectsBase64WithoutPadding() {
        val encoded = "AAAAAA" // 4 zero bytes without padding
        expect(UpdateCodes.BASE64) { UpdateManifestParser.StrictBase64.decode(encoded, UpdateCodes.BASE64, 1024) }
    }

    @Test
    fun canonicalBytesAreStable() {
        val fixture = ManifestFixture()
        val first = CanonicalJson.write(fixture.payloadJson())
        val second = CanonicalJson.write(CanonicalJson.parse(String(first, Charsets.UTF_8), UpdateCodes.SCHEMA))
        assertArrayEquals(first, second)
        assertTrue(String(first, Charsets.UTF_8).startsWith("{\"android\":"))
    }
}
