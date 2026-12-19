package org.miga.android

import java.util.UUID
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test

class RoutingListsCompilerTest {
    private fun uuid(seed: String): String = UUID.nameUUIDFromBytes(seed.toByteArray()).toString()

    private val first = uuid("profile/1")
    private val second = uuid("profile/2")
    private val missing = uuid("profile/missing")
    private val profiles = listOf(
        ServerProfile(first, "Amsterdam", "8.8.8.8", 12000, 12000, uuid("secret/1")),
        ServerProfile(second, "Berlin", "9.9.9.9", 12000, 12000, uuid("secret/2")),
    )

    private fun saved() = SavedSettings(profiles = profiles, activeProfileId = first)

    private fun list(name: String, serverId: String?, enabled: Boolean = true, apps: List<String> = emptyList(),
                     ipv4: List<String> = emptyList(), ipv6: List<String> = emptyList(),
                     domains: List<String> = emptyList()) =
        NamedList(uuid("list/$name"), name, serverId, enabled, ListEntries(apps, ipv4, ipv6, domains))

    @Test fun seedSkipsInvitationOnlyProfiles() {
        val invited = ServerProfile(uuid("profile/invited"), "Invited", "1.1.1.1", 12000, 12000,
            uuid("secret/invited"), requiresInvitation = true)
        val configured = SavedSettings(profiles = profiles + invited, activeProfileId = first,
            assignments = mapOf("org.example.invited" to invited.id))
        val seeded = RoutingListsCompiler.seed(configured)
        assertEquals(profiles.map { it.id }.sorted(), seeded.lists.mapNotNull { it.serverId }.sorted())
        assertTrue(seeded.lists.none { it.serverId == invited.id })
    }

    @Test fun contributionIgnoresNamesIpv6AndEquivalentIpv4Forms() {
        val cidr = list("A", first, ipv4 = listOf("104.18.32.0/24"), ipv6 = listOf("2001:db8::/32"),
            domains = listOf("openai.com"))
        val range = cidr.copy(name = "renamed", entries = cidr.entries.copy(
            ipv4 = listOf("104.18.32.0-104.18.32.255"), ipv6 = listOf("::1"),
            domains = listOf("openai.com")))
        assertEquals(RoutingListsCompiler.contribution(cidr, profiles),
            RoutingListsCompiler.contribution(range, profiles))
        val applied = RoutingLists(lists = listOf(cidr))
        val draft = RoutingLists(lists = listOf(range))
        assertTrue(sameRouting(draft, applied, profiles))
        assertFalse(sameRouting(RoutingLists(lists = listOf(range.copy(enabled = false))), applied, profiles))
        assertEquals(null, contributionOf(list("missing", missing), profiles))
    }

    @Test fun oneListPerServerUnionCollapsesExactDuplicatesAndKeepsOverlaps() {
        val a = list("A", first, apps = listOf("org.example.one"), ipv4 = listOf("8.8.9.0/24"),
            domains = listOf("openai.com"))
        val b = list("B", first, apps = listOf("org.example.one", "org.example.two"),
            ipv4 = listOf("8.8.9.128/25", "8.8.9.7"),
            domains = listOf("openai.com", "*.oaistatic.com"))
        // Reverse document order must not change the result.
        val compiled = RoutingListsCompiler.compile(saved(), RoutingLists(lists = listOf(b, a)))
        assertEquals(mapOf("org.example.one" to first, "org.example.two" to first), compiled.assignments)
        assertEquals(setOf("8.8.9.0/24", "8.8.9.128/25", "8.8.9.7"),
            compiled.ipv4.map { it.expression }.toSet())
        assertEquals(3, compiled.ipv4.size)
        assertTrue(compiled.ipv4.all { it.profileId == first })
        assertEquals(setOf("openai.com", "*.oaistatic.com"), compiled.domains.map { it.pattern }.toSet())
        val routed = saved().withCompiledRoutes(compiled)
        assertEquals(CaptureMode.PUBLIC_IPV4_RULES, routed.captureMode)
        assertEquals(routed, SettingsCodec.decode(SettingsCodec.encode(routed)))
    }

    @Test fun compilationIsDeterministic() {
        val a = list("A", first, ipv4 = listOf("8.8.9.0/24"))
        val b = list("B", second, ipv4 = listOf("9.9.9.0/24"))
        val left = saved().withCompiledRoutes(RoutingListsCompiler.compile(saved(), RoutingLists(lists = listOf(a, b))))
        val right = saved().withCompiledRoutes(RoutingListsCompiler.compile(saved(), RoutingLists(lists = listOf(b, a))))
        assertEquals(SettingsCodec.encode(left), SettingsCodec.encode(right))
        assertEquals(left.ipv4Rules.map { it.id }.toSet(), right.ipv4Rules.map { it.id }.toSet())
    }

    @Test fun disabledUnboundAndDanglingListsDoNotParticipate() {
        val enabled = list("A", first, apps = listOf("org.example.one"))
        val disabled = list("B", second, enabled = false, apps = listOf("org.example.one"), ipv4 = listOf("8.8.9.9"))
        val unbound = list("C", null, enabled = true, apps = listOf("org.example.one"))
        val dangling = list("D", missing, enabled = true, apps = listOf("org.example.one"))
        val library = RoutingLists(lists = listOf(enabled, disabled, unbound, dangling))
        val compiled = RoutingListsCompiler.compile(saved(), library)
        assertEquals(mapOf("org.example.one" to first), compiled.assignments)
        assertTrue(compiled.ipv4.isEmpty())
        assertTrue(RoutingListsCompiler.conflicts(library, profiles).isEmpty())
    }

    @Test fun equalAppsOnDifferentServersBlockCompilation() {
        val a = list("A", first, apps = listOf("org.example.one"))
        val b = list("B", second, apps = listOf("org.example.one"))
        val failure = assertThrows(ListConflictException::class.java) {
            RoutingListsCompiler.compile(saved(), RoutingLists(lists = listOf(a, b)))
        }
        assertTrue(failure.message!!.contains("общих элементов"))
        val conflicts = RoutingListsCompiler.conflicts(RoutingLists(lists = listOf(a, b)), profiles)
        assertEquals(1, conflicts.size)
        assertEquals(1, conflicts.single().count)
        assertEquals(listOf("org.example.one"), conflicts.single().samples)
        assertTrue(conflicts.single().exact)
    }

    @Test fun equalAndOverlappingIpv4OnDifferentServersBlocksCompilation() {
        val equal = RoutingLists(lists = listOf(
            list("A", first, ipv4 = listOf("8.8.9.7")),
            list("B", second, ipv4 = listOf("8.8.9.7"))))
        assertThrows(ListConflictException::class.java) { RoutingListsCompiler.compile(saved(), equal) }
        val overlap = RoutingLists(lists = listOf(
            list("A", first, ipv4 = listOf("8.8.9.0/24")),
            list("B", second, ipv4 = listOf("8.8.9.128/25"))))
        val conflict = RoutingListsCompiler.conflicts(overlap, profiles).single()
        assertFalse(conflict.exact)
        assertEquals(1, conflict.count)
        assertThrows(ListConflictException::class.java) { RoutingListsCompiler.compile(saved(), overlap) }
    }

    @Test fun equalAndCoveringDomainsOnDifferentServersBlockCompilation() {
        val equal = RoutingLists(lists = listOf(
            list("A", first, domains = listOf("openai.com")),
            list("B", second, domains = listOf("openai.com"))))
        assertThrows(ListConflictException::class.java) { RoutingListsCompiler.compile(saved(), equal) }
        val covering = RoutingLists(lists = listOf(
            list("A", first, domains = listOf("*.openai.com")),
            list("B", second, domains = listOf("chat.openai.com"))))
        val conflict = RoutingListsCompiler.conflicts(covering, profiles).single()
        assertFalse(conflict.exact)
        assertThrows(ListConflictException::class.java) { RoutingListsCompiler.compile(saved(), covering) }
        val reverse = RoutingLists(lists = listOf(
            list("A", first, domains = listOf("chat.openai.com")),
            list("B", second, domains = listOf("*.openai.com"))))
        assertThrows(ListConflictException::class.java) { RoutingListsCompiler.compile(saved(), reverse) }
    }

    @Test fun overlapsOnOneServerAreAllowed() {
        val a = list("A", first, ipv4 = listOf("8.8.9.0/24"), domains = listOf("openai.com"),
            apps = listOf("org.example.one"))
        val b = list("B", first, ipv4 = listOf("8.8.9.0/25"), domains = listOf("chat.openai.com"),
            apps = listOf("org.example.one"))
        val compiled = RoutingListsCompiler.compile(saved(), RoutingLists(lists = listOf(a, b)))
        assertEquals(2, compiled.ipv4.size)
        assertEquals(2, compiled.domains.size)
        assertEquals(1, compiled.assignments.size)
        assertTrue(RoutingListsCompiler.conflicts(RoutingLists(lists = listOf(a, b)), profiles).isEmpty())
    }

    @Test fun limitsApplyToListAndUnionOfEnabledLists() {
        val oversized = list("A", first, apps = List(1001) { "com.example.app$it" })
        val limited = assertThrows(SettingsCorrupt::class.java) {
            RoutingListsCompiler.compile(saved(), RoutingLists(lists = listOf(oversized)))
        }
        assertEquals(LISTS_LIMIT, limited.message)
        val left = list("A", first, domains = (0 until 600).map { "d$it.example.com" })
        val right = list("B", first, domains = (0 until 600).map { "e$it.example.com" })
        assertThrows(SettingsCorrupt::class.java) {
            RoutingListsCompiler.compile(saved(), RoutingLists(lists = listOf(left, right)))
        }
        val exact = list("C", first, domains = (0 until 1000).map { "d$it.example.com" })
        assertEquals(1000, RoutingListsCompiler.compile(saved(), RoutingLists(lists = listOf(exact))).domains.size)
    }

    @Test fun captureModeFollowsCompiledRules() {
        val appsOnly = RoutingLists(lists = listOf(list("A", first, apps = listOf("org.example.one"))))
        val assigned = saved().withCompiledRoutes(RoutingListsCompiler.compile(saved(), appsOnly))
        assertEquals(CaptureMode.ASSIGNED_APPS, assigned.captureMode)
        val withDomain = RoutingLists(lists = listOf(list("A", first, apps = listOf("org.example.one"),
            domains = listOf("openai.com"))))
        val public = saved().withCompiledRoutes(RoutingListsCompiler.compile(saved(), withDomain))
        assertEquals(CaptureMode.PUBLIC_IPV4_RULES, public.captureMode)
    }

    @Test fun emptyUnionPassesCodecRoundTrip() {
        val routed = saved().withCompiledRoutes(RoutingListsCompiler.compile(saved(), RoutingLists()))
        assertTrue(routed.assignments.isEmpty())
        assertTrue(routed.ipv4Rules.isEmpty())
        assertTrue(routed.domainRules.isEmpty())
        assertEquals(routed, SettingsCodec.decode(SettingsCodec.encode(routed)))
    }

    @Test fun seedCreatesOneListPerServerWithDeterministicIds() {
        val ruleId = uuid("rule/1")
        val domainId = uuid("rule/2")
        val configured = saved().copy(
            assignments = mapOf("org.example.one" to first),
            ipv4Rules = listOf(SavedIpv4Rule(ruleId, first, "8.8.9.7")),
            domainRules = listOf(SavedDomainRule(domainId, first, "openai.com")),
        )
        val seeded = RoutingListsCompiler.seed(configured)
        assertEquals(profiles.sortedBy { it.id }.map { it.name }, seeded.lists.map { it.name })
        assertEquals(profiles.sortedBy { it.id }.map { it.id }, seeded.lists.map { it.serverId })
        val amsterdam = seeded.lists.single { it.serverId == first }
        val berlin = seeded.lists.single { it.serverId == second }
        assertTrue(amsterdam.enabled)
        assertFalse(berlin.enabled)
        assertEquals(listOf("org.example.one"), amsterdam.entries.apps)
        assertEquals(listOf("8.8.9.7"), amsterdam.entries.ipv4)
        assertEquals(listOf("openai.com"), amsterdam.entries.domains)
        assertEquals(NamedList(uuid("miga-list/seed/$first"), "Amsterdam", first, true,
            ListEntries(listOf("org.example.one"), listOf("8.8.9.7"), emptyList(), listOf("openai.com"))),
            amsterdam)
        assertEquals(seeded, RoutingListsCompiler.seed(configured))
        // Seeding compiles back to the same routing table.
        assertTrue(configured.sameRoutes(configured.withCompiledRoutes(
            RoutingListsCompiler.compile(configured, seeded.copy(mode = RoutesMode.LISTS)))))
    }
}
