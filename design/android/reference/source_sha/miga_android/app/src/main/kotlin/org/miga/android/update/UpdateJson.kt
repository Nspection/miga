package org.miga.android.update

import java.text.Normalizer

/**
 * Strict JSON reader and canonical writer for the signed update manifest.
 *
 * The profile is deliberately narrower than RFC 8259 (ARCH-A-SECURITY.md §3):
 * integers only, no `null`, no duplicate keys, lowercase ASCII object keys,
 * bounded depth/size, and a single canonical byte form used both for the
 * signature and for the byte-for-byte canonicality check.
 */
internal sealed interface JsonValue

internal class JObject(val values: Map<String, JsonValue>) : JsonValue
internal class JArray(val values: List<JsonValue>) : JsonValue
internal class JString(val value: String) : JsonValue
internal class JNumber(val value: Long) : JsonValue
internal class JBool(val value: Boolean) : JsonValue

internal class JsonLimits(
    val maxDepth: Int = 8,
    val maxKeys: Int = 64,
    val maxString: Int = 8192,
    val maxArray: Int = 64,
)

internal object CanonicalJson {
    private val keyPattern = Regex("[a-z0-9_.-]{1,48}")
    private val hexDigits = "0123456789abcdef"

    fun parse(text: String, code: String, limits: JsonLimits = JsonLimits()): JsonValue =
        Parser(text, code, limits).parseDocument()

    fun writeToString(value: JsonValue): String {
        val builder = StringBuilder()
        writeValue(builder, value)
        return builder.toString()
    }

    fun write(value: JsonValue): ByteArray = writeToString(value).toByteArray(Charsets.UTF_8)

    /**
     * Re-serialises [json] and compares it with the exact bytes that were signed.
     * Also rejects non-NFC strings, which byte comparison alone cannot detect because
     * the canonical writer copies code points verbatim.
     */
    fun requireCanonical(json: JsonValue, raw: ByteArray) {
        if (!isNormalized(json)) throw UpdateException(UpdateCodes.CANONICAL, "payload strings are not NFC")
        val canonical = write(json)
        if (!canonical.contentEquals(raw)) throw UpdateException(UpdateCodes.CANONICAL, "payload is not canonical")
    }

    fun isNormalized(value: JsonValue): Boolean = when (value) {
        is JString -> Normalizer.isNormalized(value.value, Normalizer.Form.NFC)
        is JObject -> value.values.values.all { isNormalized(it) }
        is JArray -> value.values.all { isNormalized(it) }
        else -> true
    }

    private fun writeValue(builder: StringBuilder, value: JsonValue) {
        when (value) {
            is JObject -> {
                builder.append('{')
                val keys = value.values.keys.sortedWith { left, right -> compareUtf8(left, right) }
                keys.forEachIndexed { position, key ->
                    if (position > 0) builder.append(',')
                    writeString(builder, key)
                    builder.append(':')
                    writeValue(builder, value.values.getValue(key))
                }
                builder.append('}')
            }
            is JArray -> {
                builder.append('[')
                value.values.forEachIndexed { position, item ->
                    if (position > 0) builder.append(',')
                    writeValue(builder, item)
                }
                builder.append(']')
            }
            is JString -> writeString(builder, value.value)
            is JNumber -> builder.append(value.value)
            is JBool -> builder.append(if (value.value) "true" else "false")
        }
    }

    private fun writeString(builder: StringBuilder, text: String) {
        builder.append('"')
        for (character in text) {
            when {
                character == '"' -> builder.append("\\\"")
                character == '\\' -> builder.append("\\\\")
                character < ' ' -> builder.append("\\u00")
                    .append(hexDigits[(character.code shr 4) and 0x0F])
                    .append(hexDigits[character.code and 0x0F])
                else -> builder.append(character)
            }
        }
        builder.append('"')
    }

    private fun compareUtf8(left: String, right: String): Int {
        val a = left.toByteArray(Charsets.UTF_8)
        val b = right.toByteArray(Charsets.UTF_8)
        val size = minOf(a.size, b.size)
        for (index in 0 until size) {
            val x = a[index].toInt() and 0xFF
            val y = b[index].toInt() and 0xFF
            if (x != y) return x - y
        }
        return a.size - b.size
    }

    private class Parser(
        private val text: String,
        private val code: String,
        private val limits: JsonLimits,
    ) {
        private var index = 0

        fun parseDocument(): JsonValue {
            skipWhitespace()
            if (index >= text.length) fail("document is empty")
            val value = parseValue(0)
            skipWhitespace()
            if (index != text.length) fail("trailing data after the JSON value")
            return value
        }

        private fun fail(message: String): Nothing = throw UpdateException(code, message)

        private fun skipWhitespace() {
            while (index < text.length) {
                when (text[index]) {
                    ' ', '\t', '\r', '\n' -> index++
                    else -> return
                }
            }
        }

        private fun parseValue(depth: Int): JsonValue {
            if (depth > limits.maxDepth) fail("nesting is too deep")
            if (index >= text.length) fail("unexpected end of document")
            return when (val character = text[index]) {
                '{' -> parseObject(depth)
                '[' -> parseArray(depth)
                '"' -> JString(parseString())
                't' -> { expect("true"); JBool(true) }
                'f' -> { expect("false"); JBool(false) }
                'n' -> fail("null is not allowed")
                else -> if (character == '-' || character in '0'..'9') parseNumber() else fail("unexpected character")
            }
        }

        private fun expect(word: String) {
            if (!text.startsWith(word, index)) fail("unexpected literal")
            index += word.length
        }

        private fun parseObject(depth: Int): JObject {
            index++
            val values = LinkedHashMap<String, JsonValue>()
            skipWhitespace()
            if (index < text.length && text[index] == '}') {
                index++
                return JObject(values)
            }
            while (true) {
                skipWhitespace()
                if (index >= text.length || text[index] != '"') fail("object key expected")
                val key = parseString()
                if (!keyPattern.matches(key)) fail("object key is not canonical")
                if (values.containsKey(key)) fail("duplicate object key")
                if (values.size + 1 > limits.maxKeys) fail("too many object keys")
                skipWhitespace()
                if (index >= text.length || text[index] != ':') fail("':' expected")
                index++
                skipWhitespace()
                values[key] = parseValue(depth + 1)
                skipWhitespace()
                if (index >= text.length) fail("unterminated object")
                when (text[index]) {
                    ',' -> index++
                    '}' -> { index++; return JObject(values) }
                    else -> fail("',' or '}' expected")
                }
            }
        }

        private fun parseArray(depth: Int): JArray {
            index++
            val values = ArrayList<JsonValue>()
            skipWhitespace()
            if (index < text.length && text[index] == ']') {
                index++
                return JArray(values)
            }
            while (true) {
                skipWhitespace()
                if (values.size + 1 > limits.maxArray) fail("array is too long")
                values.add(parseValue(depth + 1))
                skipWhitespace()
                if (index >= text.length) fail("unterminated array")
                when (text[index]) {
                    ',' -> index++
                    ']' -> { index++; return JArray(values) }
                    else -> fail("',' or ']' expected")
                }
            }
        }

        private fun parseString(): String {
            index++
            val builder = StringBuilder()
            while (true) {
                if (index >= text.length) fail("unterminated string")
                val character = text[index++]
                when {
                    character == '"' -> return builder.toString()
                    character == '\\' -> {
                        if (index >= text.length) fail("unterminated escape")
                        when (val escape = text[index++]) {
                            '"' -> builder.append('"')
                            '\\' -> builder.append('\\')
                            '/' -> builder.append('/')
                            'b' -> builder.append('\b')
                            'f' -> builder.append('\u000C')
                            'n' -> builder.append('\n')
                            'r' -> builder.append('\r')
                            't' -> builder.append('\t')
                            'u' -> {
                                if (index + 4 > text.length) fail("truncated unicode escape")
                                val hex = text.substring(index, index + 4)
                                if (hex.any { it !in '0'..'9' && it !in 'a'..'f' && it !in 'A'..'F' }) {
                                    fail("invalid unicode escape")
                                }
                                builder.append(hex.toInt(16).toChar())
                                index += 4
                            }
                            else -> fail("invalid escape")
                        }
                    }
                    character < ' ' -> fail("unescaped control character")
                    else -> builder.append(character)
                }
                if (builder.length > limits.maxString) fail("string is too long")
            }
        }

        private fun parseNumber(): JNumber {
            val start = index
            if (text[index] == '-') index++
            if (index >= text.length) fail("invalid number")
            if (text[index] == '0') {
                index++
            } else if (text[index] in '1'..'9') {
                while (index < text.length && text[index] in '0'..'9') index++
            } else {
                fail("invalid number")
            }
            if (index < text.length && (text[index] == '.' || text[index] == 'e' || text[index] == 'E')) {
                fail("only integers are allowed")
            }
            val raw = text.substring(start, index)
            if (raw == "-0") fail("negative zero is not allowed")
            return JNumber(raw.toLongOrNull() ?: fail("integer is out of range"))
        }
    }
}
