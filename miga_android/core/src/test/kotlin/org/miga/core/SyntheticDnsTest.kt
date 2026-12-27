package org.miga.core

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class SyntheticDnsTest {
    private var time = 1000L
    private val clock = Clock { time }
    private val v4 = IpAddress(0x08080808)
    private val v6 = IpAddress.read(byteArrayOf(0x26, 6, 0x47, 0, 0x47, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1), 0, true)
    private val q = DnsQuestion("a.example.com", 1, 1)
    private fun dns(question: DnsQuestion, address: IpAddress) =
        DnsMessage(4, true, false, 0, question, listOf(DnsAddress(address, 10)))

    @Test fun v6RequiresCapabilityAndNeverInheritsAdOrLeaksTheRealAddress() {
        val store = SyntheticDns(clock) { _, _ -> 2 }
        val question = q.copy(type = 28)
        val zone = SyntheticDns.Zone(question, "x", 1)
        val answer = dns(question, v6)
        val empty = store.present(zone, answer, time, 3, false, 512)
        assertTrue(DnsParser.parse(empty)!!.addresses.isEmpty())
        val bytes = store.present(zone, answer, time, 3, true, 512)
        assertTrue(Ipv4Packet.u16(bytes, 2) and 32 == 0)
        val ip = DnsParser.parse(bytes)!!.addresses.single().address
        assertTrue(SyntheticPool.contains(ip))
        assertFalse(PublicRoutes.isPublic(ip))
        assertTrue(store.actual(zone, 0) == v6)
        assertTrue(store.actual(zone.copy(profile = "y"), 0) == null)
        assertTrue(store.actual(zone.copy(generation = 2), 0) == null)
        assertTrue(store.actual(zone.copy(question = q), 0) == null)
    }

    @Test fun bindingsOutliveRealAnswersAndRefreshCoalescesWithoutCrossingNetworks() {
        val store = SyntheticDns(clock) { _, _ -> 1 }
        val zone = SyntheticDns.Zone(q, "one", 1)
        val bytes = store.present(zone, dns(q, v4), time, 4, true, 512)
        val ip = DnsParser.parse(bytes)!!.addresses.single().address
        var calls = 0
        store.refresh(zone) { calls++ }
        assertTrue(calls == 0)
        time += 9000
        repeat(50) { store.refresh(zone) { calls++ } }
        assertTrue(calls == 1 && store.actual(zone, 0) == v4)
        time += 1000
        assertTrue(store.actual(zone, 0) == null && store.binding(ip) != null)
        store.remember(zone, dns(q, v4), time)
        store.reset(false)
        assertTrue(store.actual(zone, 0) == null && store.binding(ip) == null)
        store.reset(true)
        assertTrue(store.actual(zone, 0) == null && store.binding(ip) != null)
        time += 86_400_000
        assertTrue(store.binding(ip) == null)
    }

    @Test fun exhaustedPoolDoesNotInvalidateOtherNamesOrPublishRealAnswers() {
        var index = 0
        val store = SyntheticDns(clock) { _, _ -> (++index).takeIf { it <= 5000 } }
        repeat(5001) { n ->
            val question = q.copy(name = "$n.example.com")
            val zone = SyntheticDns.Zone(question, "one", 1)
            val bytes = store.present(zone, dns(question, v4), time, 4, true, 512)
            val result = DnsParser.parse(bytes)!!
            if (n < 5000) assertTrue(SyntheticPool.contains(result.addresses.single().address))
            else assertTrue(result.addresses.isEmpty() && result.rcode == 2)
        }
        assertTrue(store.binding(SyntheticPool.address(1, false))?.question?.name == "0.example.com")
        assertTrue(store.binding(SyntheticPool.address(5001, false)) == null)
    }
}
