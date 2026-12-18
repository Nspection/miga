package org.miga.core

import java.io.File
import org.junit.Assert.*
import org.junit.Test

class RouteIndexTest {
    @Test fun boundariesAndConflicts() {
        val mask = DomainRule("a", "a", "*.example.net")
        val child = DomainRule("b", "b", "foo.example.net")
        val rules = DomainRuleSet(listOf(mask, child), skipConflicts = true)
        assertEquals("a", rules.profileFor("EXAMPLE.net."))
        assertNull(rules.profileFor("notexample.net"))
        assertNull(rules.profileFor("foo.example.net"))
        assertEquals("a", rules.profileFor("bar.foo.example.net"))
        assertThrows(IllegalArgumentException::class.java) { DomainRuleSet(listOf(child, mask)) }
        val intervals = listOf(StaticIpv4Rule("a", "a", Ipv4Interval(5, 15)),
            StaticIpv4Rule("b", "a", Ipv4Interval(7, 10)),
            StaticIpv4Rule("c", "a", Ipv4Interval(16, 17)),
            StaticIpv4Rule("d", "b", Ipv4Interval(19, 0xffffffffL)))
        val index = StaticIpv4RuleSet(intervals)
        assertEquals("a", index.profileFor(15))
        assertEquals("a", index.profileFor(17))
        assertNull(index.profileFor(18))
        assertEquals("b", index.profileFor(-1))
        assertThrows(IllegalArgumentException::class.java) { StaticIpv4RuleSet(intervals +
            StaticIpv4Rule("e", "b", Ipv4Interval(15, 15))) }
    }

    @Test fun benchmark() {
        val folder = System.getenv("MIGA_BENCH") ?: return
        val log = File(folder, "jvm.txt")
        log.writeText("count owners build_ms domain_ns_p50_p95 ip_ns_p50_p95\n")
        for (n in listOf(1426, 3918, 10000, 50000, 100000)) for (owners in listOf(1, 3)) {
            if (n == 3918 && owners > 1) continue
            if (n > 10000 && System.getenv("MIGA_BASE") != null) continue
            val prefix = if (n == 3918) "all" else ""
            val patterns = File(folder, prefix + "patterns.txt").readLines()
            val ranges = File(folder, prefix + "ranges.txt").readLines().map(Ipv4Interval::parse)
            val domains = List(patterns.size + (n - patterns.size - ranges.size) / 2) {
                DomainRule("$it", if (n == 3918) "0" else "${it % owners}",
                    patterns.getOrNull(it) ?: "*.d$it.example")
            }
            val ips = List(n - domains.size) {
                val v = it.toLong() * 2
                StaticIpv4Rule("$it", if (n == 3918 && it < ranges.size) "0" else "${it % owners}",
                    ranges.getOrNull(it) ?: Ipv4Interval(v, v))
            }
            val start = System.nanoTime()
            val names = DomainRuleSet(domains, skipConflicts = true)
            val addresses = StaticIpv4RuleSet(ips)
            val build = (System.nanoTime() - start) / 1000000.0
            fun sample(query: (Int) -> String?): String {
                val times = LongArray(2000)
                for (i in -500 until times.size) {
                    val t = System.nanoTime()
                    val answer = query(i)
                    val elapsed = System.nanoTime() - t
                    assertEquals(i % 2 == 0, answer != null)
                    if (i >= 0) times[i] = elapsed
                }
                times.sort()
                return "${times[1000]}/${times[1900]}"
            }
            val d = sample { names.profileFor(if (it % 2 == 0) "discord.com" else "outside.invalid") }
            val ip = sample { addresses.profileFor(if (it % 2 == 0) ranges.last().last.toInt() else -1) }
            log.appendText("$n $owners $build $d $ip\n")
        }
    }
}
