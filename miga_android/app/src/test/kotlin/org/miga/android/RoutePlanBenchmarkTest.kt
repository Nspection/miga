package org.miga.android

import com.sun.management.ThreadMXBean
import org.junit.Assert.assertEquals
import org.junit.Test
import org.miga.core.DomainRuleSet
import org.miga.core.Ipv4Interval
import org.miga.core.StaticIpv4Rule
import org.miga.core.StaticIpv4RuleSet
import java.lang.management.ManagementFactory
import java.util.UUID
import kotlin.system.measureNanoTime

/** Opt in with MIGA24_BENCH=1. Synthetic input, no network, no profile or device access. */
class RoutePlanBenchmarkTest {
    private val a = ServerProfile(id(), "A", "11.0.0.1", 5000, 5001, id())
    private val b = a.copy(id = id(), name = "B", secretRef = id())
    private fun id() = UUID.randomUUID().toString()
    private fun host(i: Int) = "site$i.test.example"
    private fun ip(i: Int) = "11.${i / 256}.${i % 256}"
    private fun build(copies: Int, second: Boolean, nested: Boolean): SavedSettings {
        val lists = mutableListOf<RuleList>()
        val links = mutableMapOf<String, MutableMap<String, Boolean>>()
        for (copy in 0 until copies) {
            val owner = if (second && copy == copies - 1) b else a
            repeat(10) { batch ->
                val entries = batch * 1000 until (batch + 1) * 1000
                val range = if (!nested) ".96" else listOf(".0/24", ".64/26", ".96/30")[copy]
                val list = RuleList(name = "copy-$copy-$batch", domains = entries.map(::host),
                    ips = entries.map { ip(it) + range })
                lists += list
                links.getOrPut(owner.id) { mutableMapOf() }[list.id] = true
            }
        }
        return SavedSettings(profiles = listOf(a, b), library = RuleLibrary(lists, links, mode = RoutesMode.LISTS))
    }

    @Test fun measurePlanAndLookup() {
        if (System.getenv("MIGA24_BENCH") != "1") return
        val bean = ManagementFactory.getThreadMXBean() as? ThreadMXBean
        val heap = Runtime.getRuntime()
        fun retained(): Long {
            System.gc()
            Thread.sleep(75)
            return heap.totalMemory() - heap.freeMemory()
        }
        fun allocations() = bean?.getThreadAllocatedBytes(Thread.currentThread().id) ?: 0L
        fun record(name: String, input: SavedSettings, expected: Int): RoutePlan {
            repeat(2) { assertEquals(expected, RoutePlan(input).sections.size) }
            val times = mutableListOf<Long>()
            val bytes = mutableListOf<Long>()
            repeat(5) {
                val start = allocations()
                val time = measureNanoTime { assertEquals(expected, RoutePlan(input).sections.size) }
                times.add(time)
                bytes.add(allocations() - start)
            }
            val before = retained()
            val plan = RoutePlan(input)
            val delta = retained() - before
            println("MIGA24 $name median_ms=${times.sorted()[2] / 1e6} range_ms=${times.min()/1e6}..${times.max()/1e6}" +
                " allocated_MiB=${bytes.sorted()[2]/1048576.0} retained_estimate_MiB=${delta/1048576.0}" +
                " domains=${plan.domains.size} ips=${plan.ips.size} sections=${plan.sections.size}")
            return plan
        }
        fun lookup(label: String, plan: RoutePlan) {
            val dns = DomainRuleSet(plan.dnsRules())
            val ip = StaticIpv4RuleSet(plan.ips.map { StaticIpv4Rule(it.id, it.profileId, Ipv4Interval.parse(it.expression)) })
            val names = List(10000, ::host)
            val addresses = IntArray(10000) { (11 shl 24) or (it shl 8) or 96 }
            val times = mutableListOf<Long>()
            repeat(7) {
                var hits = 0
                val ns = measureNanoTime {
                    for (i in names.indices) {
                        if (dns.profileFor(names[i]) != null) hits++
                        if (ip.profileFor(addresses[i]) != null) hits++
                    }
                }
                assertEquals(20000, hits)
                times += ns
            }
            println("MIGA24 $label lookup_20000_median_ms=${times.sorted()[3]/1e6}")
        }
        lookup("unique", record("unique", build(1, false, false), 0))
        record("four-copies-one-owner", build(4, false, false), 0)
        val shared = build(2, true, false)
        val plan = record("two-owners", shared, 20000)
        val decisions = plan.sections.associate { it.key to it.decision(a.id) }
        lookup("resolved", record("resolved", shared.copy(library = shared.library.copy(decisions = decisions)), 20000))
        record("nested", build(3, true, true), 20000)
    }
}
