package org.miga.android

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class ListInputTest {
    private fun line(result: ListParseResult, index: Int) = result.lines[index]

    @Test fun domainFromLinkLowercasesAndStripsTrailingDot() {
        val result = ListInput.parse(RouteTab.DOMAINS, "https://OpenAI.com./chat")
        val parsed = line(result, 0)
        assertEquals("openai.com", parsed.normalized)
        assertEquals("из ссылки взят домен · убрана точка в конце · строчные буквы", parsed.note)
        assertEquals(1, result.parsed)
        assertEquals(1, result.added)
    }

    @Test fun idnDomainIsConvertedToPunycode() {
        val result = ListInput.parse(RouteTab.DOMAINS, "BÜCHER.example")
        assertEquals("xn--bcher-kva.example", line(result, 0).normalized)
        assertEquals("IDN в латиницу", line(result, 0).note)
    }

    @Test fun wildcardIsPreservedAsPattern() {
        val result = ListInput.parse(RouteTab.DOMAINS, "*.OAISTATIC.com")
        assertEquals("*.oaistatic.com", line(result, 0).normalized)
    }

    @Test fun domainErrorsAreAttachedToTheirLine() {
        val result = ListInput.parse(RouteTab.DOMAINS, "openai.com\n\ncom\nopen ai.com")
        assertEquals("нужно минимум две части: имя.зона", line(result, 1).error)
        assertEquals("пробел внутри домена", line(result, 2).error)
        assertEquals(listOf(3, 4), result.lines.filter { it.error != null }.map { it.line })
        assertEquals(1, result.parsed)
        assertEquals(2, result.errors)
    }

    @Test fun ipv4IsCanonicalizedAndRangesAcceptDashes() {
        val result = ListInput.parse(RouteTab.IP, "8.8.9.9/24\n8.8.9.10–8.8.9.20")
        assertEquals("8.8.9.0/24", line(result, 0).normalized)
        assertEquals("канонический вид: 8.8.9.0/24", line(result, 0).note)
        assertEquals("8.8.9.10-8.8.9.20", line(result, 1).normalized)
    }

    @Test fun excludedRangeAndIpv6HaveTheirOwnMessages() {
        val result = ListInput.parse(RouteTab.IP, "10.0.0.0/8\n2001:DB8::/32")
        assertEquals("исключённый диапазон: локальные и служебные сети не идут через VPN", line(result, 0).error)
        assertEquals("2001:db8::/32", line(result, 1).normalized)
        assertEquals("IPv6 — сохраняется, но не маршрутизируется", line(result, 1).note)
        assertEquals(1, result.parsed)
        assertEquals(1, result.errors)
    }

    @Test fun packagesRejectExeFilesAndInvalidNames() {
        val result = ListInput.parse(RouteTab.APPS, "com.example.one\nchatgpt.exe\nbad name")
        assertEquals("com.example.one", line(result, 0).normalized)
        assertEquals("Файлы EXE относятся к Windows. Введите имя пакета Android.", line(result, 1).error)
        assertEquals("Недопустимое имя пакета Android: bad name", line(result, 2).error)
        assertEquals(2, result.errors)
    }

    @Test fun duplicatesOwnersAndSummaryFollowTheSpecification() {
        val owners = mapOf("org.example.one" to "Berlin")
        val result = ListInput.parse(RouteTab.APPS, "org.example.one\norg.example.one", emptyList(), owners)
        assertEquals(2, result.parsed)
        assertEquals(1, result.added)
        assertEquals(1, result.duplicates)
        assertEquals(1, result.owners)
        assertEquals("Berlin", line(result, 0).ownerList)
        assertNull(line(result, 0).note)
        assertEquals("Разобрано 2 · добавятся 1 · у «Berlin» 1 · повторов 1", result.summary())
    }

    @Test fun existingListElementsCountAsDuplicates() {
        val result = ListInput.parse(RouteTab.DOMAINS, "openai.com\nchat.openai.com", listOf("openai.com"))
        assertEquals(1, result.duplicates)
        assertEquals(1, result.added)
        assertEquals(setOf("openai.com", "chat.openai.com"), result.lines.mapNotNull { it.normalized }.toSet())
    }

    @Test fun equivalentIpv4FormsAreTheSameElement() {
        val result = ListInput.parse(RouteTab.IP, "8.8.9.0/24\n8.8.9.0-8.8.9.255")
        assertEquals(1, result.added)
        assertEquals(1, result.duplicates)
        assertEquals(listOf("8.8.9.0/24", "8.8.9.0-8.8.9.255"), result.lines.mapNotNull { it.normalized })
    }

    @Test fun emptyInputProducesNoLines() {
        val result = ListInput.parse(RouteTab.DOMAINS, " \n;;, ")
        assertTrue(result.lines.isEmpty())
        assertEquals(0, result.parsed)
        assertEquals("Разобрано 0", result.summary())
    }
}
