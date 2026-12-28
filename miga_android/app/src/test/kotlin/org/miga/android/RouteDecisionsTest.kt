package org.miga.android

import org.junit.Assert.*
import org.junit.Test
import org.miga.core.DomainRuleSet
import org.miga.core.Ipv4Interval
import java.util.UUID

class RouteDecisionsTest {
    private fun id() = UUID.randomUUID().toString()
    private val a = ServerProfile(id(), "A", "1.1.1.1", 5010, 5011, id())
    private val b = a.copy(id = id(), secretRef = id())
    private fun rule(owner: ServerProfile, pattern: String) = SavedDomainRule(id(), owner.id, pattern)
    private fun ip(owner: ServerProfile, range: String) = SavedIpv4Rule(id(), owner.id, Ipv4Interval.normalize(range))
    private val base = SavedSettings(profiles = listOf(a, b), activeProfileId = a.id,
        domainRules = listOf(rule(a, "*.google.com")),
        ipv4Rules = listOf(ip(a, "11.0.0.0/24"), ip(a, "11.0.0.64/26")),
        library = RuleLibrary(mode = RoutesMode.ORDINARY))
    private val mixed = base.copy(domainRules = base.domainRules + rule(b, "accounts.google.com"),
        ipv4Rules = base.ipv4Rules + ip(b, "11.0.0.96/30"))
    private fun SavedSettings.choose(row: RouteSection, server: String?) = copy(
        library = library.copy(decisions = library.decisions + (row.key to row.decision(server))))
    private fun RoutePlan.at(host: Int) = ips.singleOrNull {
        Ipv4Interval.parse(it.expression).overlaps(Ipv4Interval.parse("11.0.0.$host"))
    }?.profileId

    @Test fun mixedOutcomesFollowThePlanAcrossResetUndoAndReload() {
        val withThird = mixed.copy(domainRules = mixed.domainRules + rule(b, "login.google.com"))
        val initial = withThird.withPreviousRoutes(base.copy(domainRules = emptyList()))
        val chosen = initial.choose(RoutePlan(initial).sections.single { it.value == "login.google.com" }, b.id)
        val rows = RoutePlan(chosen).sections
        val reset = rows.single { it.value == "login.google.com" }
        val blocked = rows.single { it.value == "accounts.google.com" }
        val previous = rows.single { it.tab == RouteTab.IP }
        val labels = mapOf(a.id to "A", b.id to "B")
        val draft = RouteDraft()
        draft.reconcile(rows)
        assertEquals("Сохранится прежний маршрут · A", draft.outcomeText(previous, labels))
        assertEquals("Заблокирован до назначения сервера", draft.outcomeText(blocked, labels))
        assertEquals("B", draft.outcomeText(reset, labels))
        draft.assign(listOf(reset), "")
        assertEquals("Будет заблокирован", draft.outcomeText(reset, labels))
        assertEquals("Сохранится прежний маршрут · 1\nЗаблокирован до назначения сервера · 1\nБудет заблокирован · 1",
            draft.summary(rows))
        draft.undo()
        assertEquals("B", draft.outcomeText(reset, labels))
        assertFalse(draft.summary(rows).contains("Будет заблокирован"))
        draft.assign(listOf(reset), "")
        draft.assign(listOf(blocked), a.id)
        val saved = chosen.copy(library = chosen.library.copy(decisions = chosen.library.decisions + draft.edits))
            .withPreviousRoutes(chosen)
        val reopened = RoutePlan(SettingsCodec.decode(SettingsCodec.encode(saved))).sections
        draft.submitted()
        draft.reconcile(reopened)
        assertEquals("Заблокирован до назначения сервера", draft.outcomeText(reopened.single { it.key == reset.key }, labels))
        assertEquals("A", draft.outcomeText(reopened.single { it.key == blocked.key }, labels))
        assertEquals("Сохранится прежний маршрут · A", draft.outcomeText(reopened.single { it.key == previous.key }, labels))
    }

    @Test fun nestedSubnetsAndPartialDecisionSurviveReload() {
        val settings = mixed.withPreviousRoutes(base)
        val plan = RoutePlan(settings)
        assertEquals(2, plan.sections.size)
        val row = plan.sections.single { it.tab == RouteTab.IP }
        assertEquals(3, row.sources.size)
        val selected = settings.choose(row, b.id)
        val restored = SettingsCodec.decode(SettingsCodec.encode(selected))
        assertEquals(selected, restored)
        assertEquals(mixed.ipv4Rules, restored.ipv4Rules)
        val compiled = RoutePlan(restored)
        assertEquals(1, compiled.conflicts.size)
        assertEquals(a.id, compiled.at(95))
        assertEquals(b.id, compiled.at(96))
        assertEquals(b.id, compiled.at(99))
        assertEquals(a.id, compiled.at(100))
        assertEquals(a.id, DomainRuleSet(compiled.dnsRules()).profileFor("accounts.google.com"))
        assertEquals(a.id, RoutePlan(restored.choose(row, null)).at(96))
    }

    @Test fun exactAndMaskHaveIndependentDestinationsAndStableProvenance() {
        val row = RoutePlan(mixed).sections.single { it.tab == RouteTab.DOMAINS }
        for (target in listOf(a, b)) {
            val chosen = mixed.choose(row, target.id)
            val compiled = RoutePlan(chosen.copy(profiles = listOf(b, a), domainRules = chosen.domainRules.reversed()))
            val index = DomainRuleSet(compiled.dnsRules())
            assertEquals(target.id, index.profileFor("accounts.google.com"))
            assertEquals(a.id, index.profileFor("mail.google.com"))
            assertEquals(a.id, index.profileFor("google.com"))
            assertEquals(a.id, index.profileFor("other.accounts.google.com"))
            val replaced = chosen.copy(profiles = listOf(a, b.copy(secretRef = id())))
            assertTrue(RoutePlan(replaced).sections.single { it.tab == RouteTab.DOMAINS }.stale)
            assertNull(DomainRuleSet(RoutePlan(replaced).dnsRules()).profileFor("accounts.google.com"))
            val hidden = chosen.copy(profiles = listOf(a, b.copy(hiddenFromRoutes = true)))
            assertTrue(RoutePlan(hidden).sections.isEmpty())
        }
    }

    @Test fun massAssignmentIncludesExactlySelectedRowsAndInvalidatesStaleScope() {
        for (count in listOf(99, 100, 101, 150)) {
            val saved = base.copy(domainRules = base.domainRules + List(count) { rule(b, "site$it.google.com") })
            val rows = RoutePlan(saved).sections
            assertEquals(count, rows.size)
            val draft = RouteDraft()
            draft.reconcile(rows)
            draft.assign(rows.take(100), b.id)
            assertEquals(maxOf(count - 100, 0), rows.count { draft.destination(it).isEmpty() })
            draft.assign(rows, a.id)
            assertEquals(count, draft.edits.size)
            draft.undo()
            assertEquals(minOf(100, count), draft.edits.size)
            draft.reconcile(rows.drop(1))
            assertThrows(IllegalArgumentException::class.java) { draft.assign(rows, a.id) }
        }
    }

    @Test fun publicationAndUidMustMatchAndModeChoiceIsSeparate() {
        val first = RuleList(name = "A", apps = listOf("org.one"), source = "https://example.org", remoteId = 1, version = 1)
        val second = RuleList(name = "B", apps = listOf("org.two"))
        val lists = RuleLibrary(listOf(first, second), mode = RoutesMode.LISTS)
            .assign(a.id, first.id, true).assign(b.id, second.id, true)
        val settings = mixed.copy(library = lists)
        val uids = mapOf("org.one" to 7, "org.two" to 7)
        val row = RoutePlan(settings, uids).sections.single()
        val chosen = settings.choose(row, a.id)
        val compiled = RoutePlan(chosen, uids)
        assertEquals(mapOf(7 to a.id), assignedUidProfiles(compiled.apps, uids))
        assertTrue(RoutePlan(chosen, uids.mapValues { 8 }).apps.isEmpty())
        val ordinary = chosen.copy(library = chosen.library.copy(mode = RoutesMode.ORDINARY)).withPreviousRoutes(chosen, uids)
        assertEquals(2, RoutePlan(ordinary).conflicts.size)
        val back = ordinary.copy(library = ordinary.library.copy(mode = RoutesMode.LISTS))
        assertEquals(compiled.apps, RoutePlan(back, uids).apps)
        val reissued = chosen.copy(library = chosen.library.store(first.copy(remoteId = 2)))
        assertTrue(RoutePlan(reissued, uids).sections.single().stale)
    }

    @Test fun editorChangesAreNotAppliedUntilCommitAndLiveUpdateSucceed() {
        val row = RoutePlan(mixed).sections.first()
        val chosen = row.copy(selected = a.id)
        val next = mixed.library.copy(decisions = mapOf(row.key to row.decision(a.id)))
        val old = mixed.library.copy(decisions = mapOf(row.key to row.decision(b.id)))
        val failed = AppliedDecisions(mixed.library, null)
        assertTrue(failed.pending(chosen))
        assertEquals(1, failed.unresolved(listOf(chosen)))
        val rolledBack = AppliedDecisions(old, old)
        assertEquals(b.id, rolledBack.current(chosen))
        assertTrue(rolledBack.pending(chosen))
        assertTrue(AppliedDecisions(old, next).pending(chosen))
        val writing = AppliedDecisions(mixed.library, next)
        assertNull(writing.current(chosen))
        assertEquals(1, writing.unresolved(listOf(chosen)))
        assertNull(AppliedDecisions(old, next).current(chosen))
        assertNull(AppliedDecisions(next, old).current(chosen))
        val inactive = next.copy(mode = RoutesMode.LISTS)
        for (state in listOf(AppliedDecisions(inactive, inactive), AppliedDecisions(next, inactive),
            AppliedDecisions(inactive, next), AppliedDecisions(inactive, null))) {
            assertNull(state.current(chosen))
            assertTrue(state.pending(chosen))
            assertEquals(1, state.unresolved(listOf(chosen)))
        }
        assertTrue(AppliedDecisions(next, old).pending(chosen))
        assertTrue(rolledBack.pending(row.copy(selected = null)))
        val retried = AppliedDecisions(next, next)
        assertFalse(retried.pending(chosen))
        assertEquals(0, retried.unresolved(listOf(chosen)))
        assertEquals(a.id, AppliedDecisions(next, null).current(chosen))
    }

    @Test fun unassignedFilterReportsOnlyHiddenAppliedRowsMatchingSearch() {
        val rows = RoutePlan(mixed).sections
        val domain = rows.single { it.tab == RouteTab.DOMAINS }
        val ip = rows.single { it.tab == RouteTab.IP }
        val draft = RouteDraft()
        draft.reconcile(rows)
        draft.assign(listOf(domain), a.id)

        val chosen = mixed.copy(library = mixed.library.copy(decisions = draft.edits))
        val editedRows = RoutePlan(chosen).sections
        val editedDomain = editedRows.single { it.key == domain.key }
        val labels = mapOf(a.id to "A", b.id to "B")

        for ((visibleDomain, applied) in listOf(
            domain to AppliedDecisions(mixed.library, mixed.library),
            editedDomain to AppliedDecisions(chosen.library, mixed.library)
        )) {
            val result = searchRouteSections(listOf(visibleDomain), domain.value, "Не назначен", labels, applied)
            assertEquals(listOf(visibleDomain), result.rows)
            assertFalse(result.hidesAssigned)
        }

        val applied = AppliedDecisions(chosen.library, chosen.library)
        val hidden = searchRouteSections(editedRows, " ${domain.value.uppercase()} ", "Не назначен", labels, applied)
        assertTrue(hidden.rows.isEmpty())
        assertTrue(hidden.hidesAssigned)

        val outsideSearch = searchRouteSections(editedRows, ip.value, "Не назначен", labels, applied)
        assertEquals(listOf(ip), outsideSearch.rows)
        assertFalse(outsideSearch.hidesAssigned)

        val all = searchRouteSections(editedRows, domain.value, "Все", labels, applied)
        assertEquals(listOf(editedDomain), all.rows)
        assertFalse(all.hidesAssigned)
    }

    @Test fun identicalLegacyRangesOnDifferentProfilesAreNotSilentlyCollapsed() {
        val legacy = base.copy(ipv4Rules = listOf(ip(a, "11.0.0.0/24"), ip(b, "11.0.0.0-11.0.0.255")),
            domainRules = listOf(rule(a, "accounts.google.com"), rule(b, "accounts.google.com")))
        val restored = SettingsCodec.decode(SettingsCodec.encode(legacy))
        assertEquals(legacy, restored)
        assertEquals(2, RoutePlan(restored).sections.size)
        assertTrue(RoutePlan(restored).ips.isEmpty())
        assertTrue(RoutePlan(restored).domains.isEmpty())
    }

    @Test fun removingNarrowCoverageCannotExtendAnEarlierMaskChoice() {
        val original = mixed.copy(domainRules = mixed.domainRules + rule(b, "*.google.com"))
        val mask = RoutePlan(original).sections.single { it.value == "*.google.com" }
        val chosen = original.choose(mask, b.id)
        val edited = chosen.copy(domainRules = chosen.domainRules.filterNot { it.pattern == "accounts.google.com" })
        val revised = RoutePlan(edited.withPreviousRoutes(chosen))
        assertTrue(revised.sections.single { it.value == "*.google.com" }.stale)
        assertNull(DomainRuleSet(revised.dnsRules()).profileFor("accounts.google.com"))
    }

    @Test fun removingAnExceptionCannotExtendAnInheritedMaskRouteToAnotherOwner() {
        val neighbor = rule(a, "*.example.org")
        val original = mixed.copy(domainRules = mixed.domainRules + neighbor)
        val narrow = RoutePlan(original).sections.single { it.value == "accounts.google.com" }
        val chosen = original.choose(narrow, b.id)
        val overlap = chosen.copy(domainRules = chosen.domainRules + rule(b, "*.google.com"))
            .withPreviousRoutes(chosen)
        val previousMask = RoutePlan(overlap).sections.single { it.value == "*.google.com" }
        assertNull(previousMask.selected)
        assertEquals(a.id, previousMask.previous)
        val before = DomainRuleSet(RoutePlan(overlap).dnsRules())
        assertEquals(b.id, before.profileFor("accounts.google.com"))
        assertEquals(a.id, before.profileFor("mail.google.com"))

        val edited = overlap.copy(domainRules = overlap.domainRules.filterNot { it.pattern == "accounts.google.com" })
        val revised = edited.withPreviousRoutes(overlap)
        val restored = SettingsCodec.decode(SettingsCodec.encode(revised))
        val plan = RoutePlan(restored.withPreviousRoutes(restored))
        val mask = plan.sections.single { it.value == "*.google.com" }
        assertTrue(mask.stale)
        assertNull(mask.previous)
        val after = DomainRuleSet(plan.dnsRules())
        assertNull(after.profileFor("accounts.google.com"))
        assertNull(after.profileFor("mail.google.com"))
        assertEquals(a.id, after.profileFor("mail.example.org"))

        val confirmed = restored.choose(mask, a.id).withPreviousRoutes(restored)
        assertEquals(a.id, DomainRuleSet(RoutePlan(confirmed).dnsRules()).profileFor("accounts.google.com"))
    }

    @Test fun removingAnExceptionWithTheSameOwnerKeepsTheInheritedMaskRoute() {
        val narrow = RoutePlan(mixed).sections.single { it.value == "accounts.google.com" }
        val chosen = mixed.choose(narrow, a.id)
        val overlap = chosen.copy(domainRules = chosen.domainRules + rule(b, "*.google.com"))
            .withPreviousRoutes(chosen)
        val edited = overlap.copy(domainRules = overlap.domainRules.filterNot { it.pattern == "accounts.google.com" })
        val plan = RoutePlan(edited.withPreviousRoutes(overlap))
        val mask = plan.sections.single { it.value == "*.google.com" }
        assertFalse(mask.stale)
        assertEquals(a.id, mask.previous)
        val index = DomainRuleSet(plan.dnsRules())
        assertEquals(a.id, index.profileFor("accounts.google.com"))
        assertEquals(a.id, index.profileFor("mail.google.com"))
    }

    @Test fun unsupportedProcessInheritanceGivesAnExplicitDiagnostic() {
        val server = SharedServer(a.id, a.name, a.address, a.firstPort, a.lastPort,
            listOf("tool.exe /children"), emptyList(), emptyList(), null)
        val packet = UserPackageCodec.encode(UserPackage(listOf(server), "windows", null))
        val error = assertThrows(IllegalArgumentException::class.java) {
            UserPackageCodec.read(packet.inputStream())
        }
        assertTrue(error.message.orEmpty().contains("/children"))
    }

    @Test fun ipv6SectionsDoNotCollideWithIpv4OrOverflowPublicRange() {
        val saved = mixed.copy(ipv4Rules = mixed.ipv4Rules + listOf(
            ip(a, "3fff:ffff:ffff:ffff:ffff:ffff:ffff:ff00/120"),
            ip(b, "3fff:ffff:ffff:ffff:ffff:ffff:ffff:fffc/126")))
        val row = RoutePlan(saved).sections.single { ':' in it.value }
        val chosen = RoutePlan(saved.choose(row, b.id))
        assertEquals(a.id, chosen.neighbors(row).single().second)
        assertEquals(b.id, chosen.ips.single { Ipv4Interval.parse(it.expression) == Ipv4Interval.parse(row.value) }.profileId)
        assertEquals(2, chosen.conflicts.size)
        assertEquals(listOf("11.0.0.95" to a.id, "11.0.0.100" to a.id),
            chosen.neighbors(chosen.sections.single { it.value.startsWith("11.") }))
    }

    @Test fun tenThousandNestedRangesAreBoundedBeforeSortingConflictSets() {
        fun address(i: Int) = "11.0.${i / 256}.${i % 256}"
        val lists = List(10) { group ->
            RuleList(name = "nested-$group", ips = List(1000) { offset ->
                val i = group * 1000 + offset
                "${address(i)}-${address(20000 - i)}"
            })
        }
        fun settings(two: Boolean) = base.copy(library = RuleLibrary(lists, mode = RoutesMode.LISTS,
            assignments = lists.withIndex().groupBy { if (two && it.index % 2 == 1) b.id else a.id }
                .mapValues { (_, group) -> group.associate { it.value.id to true } }))
        val safe = settings(false)
        val prior = RoutePlan(safe)
        assertNull(prior.diagnostic)
        assertEquals(19999, prior.ips.size)
        val excessive = settings(true)
        val failed = RoutePlan(excessive)
        assertTrue(failed.diagnostic.orEmpty().contains("вложенных пересечений IP"))
        assertTrue(failed.sections.isEmpty() && failed.ips.isEmpty() && failed.apps.isEmpty())
        assertThrows(IllegalArgumentException::class.java) { excessive.withPreviousRoutes(safe) }
        assertEquals(a.id, prior.at(96))
    }
}
