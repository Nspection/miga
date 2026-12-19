package org.miga.android

import java.io.IOException
import java.util.UUID
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Test

class RoutingOverviewTest {
    private fun id() = UUID.randomUUID().toString()
    private fun profile(name: String) = ServerProfile(id(), name, "1.1.1.1", 5100, 5101, id())
    private val a = profile("Москва")
    private val b = profile("Лондон")
    private val c = profile("Осло")
    private val source = "https://example.org/catalog"
    private val existing = RuleList(name = "Мои сайты", domains = listOf("old.example.org"), source = source, remoteId = 7, version = 2)
    private val free = RuleList(name = "Новости")
    private val lib = RuleLibrary(listOf(existing, free)).assign(a.id, existing.id, true).assign(b.id, existing.id, false)
    private val settings = SavedSettings(profiles = listOf(a,b,c), activeProfileId = a.id, library = lib)
    private fun item(id: Long, name: String = "List $id", version: Long = 3): CatalogItem {
        val list = RuleList(name = name, domains = listOf("new$id.example.org"), source = source, remoteId = id, version = version)
        return CatalogItem(id, name, "Автор", version, "android", list)
    }

    @Test fun catalogActionCountsTheCompletePreviewAcrossPages() = runBlocking {
        val selection = setOf(7L).togglePage(setOf(41L), true)
        val mixed = settings.prepareCatalog(source, selection, false) { item(it) }
        assertEquals("Добавить (1) и обновить (1)", mixed.actionLabel())
        assertEquals("Обновить (1)", settings.prepareCatalog(source, setOf(7L), true) { item(it) }.actionLabel())
        assertEquals("Добавить (1)", settings.prepareCatalog(source, setOf(41L), false) { item(it) }.actionLabel())
    }

    @Test fun filterAndHideDoNotMutatePreviouslySavedAssignments() {
        val stored = SettingsCodec.encode(settings)
        val restored = SettingsCodec.decode(stored)
        val rows = restored.routingRows()
        assertEquals(3, rows.count { it.manual })
        assertEquals(5, rows.count { it.matches(ASSIGNED_LISTS, "") })
        assertEquals(free, rows.single { it.matches(FREE_LISTS, "") }.list)
        assertEquals(2, rows.count { it.matches(ALL_LISTS, "OLD.example") })
        assertEquals(1, rows.count { it.manual && it.matches(ALL_LISTS, "НДОН") })
        assertEquals(1, rows.count { it.matches(b.id, "") && !it.disabled })
        assertTrue(rows.filterNot { it.disabled }.any { it.list == free })
        assertEquals(stored, SettingsCodec.encode(restored))
    }

    @Test fun disabledEmptyManualListsFollowNamedListsWithoutRemovingAssignments() {
        val rows = settings.copy(library = lib.copy(muted = setOf(a.id, b.id))).routingRows()
        assertEquals(listOf(a, b), rows.takeLast(2).map { it.server })
        assertTrue(rows.takeLast(2).all { it.manual && it.disabled && it.list.count == 0 })
        assertEquals(3, rows.count { !it.manual })
        assertTrue(rows.indexOfFirst { it.list == free } < rows.indexOfFirst { it.manual && it.disabled })
    }

    @Test fun serverSearchAndRulesQueryAreIndependent() {
        val labels = serverLabels(settings.profiles)
        val server = matchingServerOptions(labels, " НДОН ").single().key
        assertEquals(b.id, server)
        val rows = settings.routingRows()
        assertEquals(existing, rows.single { it.matches(server, "OLD.example") }.list)
        assertEquals(2, rows.count { it.matches(ALL_LISTS, "OLD.example") })
        assertFalse(rows.any { !it.manual && it.matches(ALL_LISTS, "НДОН") })
        assertEquals(free, rows.single { it.matches(FREE_LISTS, "НОВ") }.list)
        assertTrue(matchingServerOptions(labels, "нет такого").isEmpty())
        assertEquals(labels.keys.toList(), matchingServerOptions(labels, " ").map { it.key })
    }

    @Test fun moveOneAssignmentAndAddOneMorePreserveUnrelatedLinks() {
        val row = settings.routingRows().single { it.server == b && it.list == existing }
        val moved = lib.reassign(row, c, settings.profiles)
        assertEquals(true, moved.assignments[a.id]?.get(existing.id))
        assertEquals(false, moved.assignments[c.id]?.get(existing.id))
        assertNull(moved.assignments[b.id])
        assertNull(lib.reassign(row, null, settings.profiles).assignments[b.id])
        val added = lib.reassign(RoutingRow(existing, null, false), c, settings.profiles)
        assertEquals(false, added.assignments[a.id]?.get(existing.id))
        assertEquals(false, added.assignments[b.id]?.get(existing.id))
        assertEquals(true, added.assignments[c.id]?.get(existing.id))
        assertThrows(IllegalArgumentException::class.java) { lib.reassign(row, a, settings.profiles) }
    }

    @Test fun activeConflictsIgnoreFiltersInactiveLinksAndSameServer() {
        val matching = free.copy(domains = existing.domains)
        val named = lib.store(matching).assign(a.id, free.id, true)
        val manual = settings.copy(library = named, domainRules = listOf(SavedDomainRule(id(), a.id, "*.example.org")))
        assertTrue(RoutePlan(manual).conflicts.isEmpty())
        val row = manual.routingRows().single { it.list == matching }
        val moved = named.reassign(row, c, manual.profiles)
        val next = manual.copy(library = moved)
        assertTrue(next.routingRows().none { it.matches(FREE_LISTS, "") })
        assertTrue(manual.newRouteConflicts(moved).isNotEmpty())
        assertTrue(manual.newRouteConflicts(named).isEmpty())
        assertTrue(RoutePlan(next.copy(library = moved.assign(c.id, free.id, false))).conflicts.isEmpty())
        assertTrue(RoutePlan(next.copy(profiles = listOf(a,b,c.copy(enabled = false)))).conflicts.isEmpty())
        val onlyManual = moved.assign(a.id, existing.id, false)
        assertTrue(RoutePlan(next.copy(library = onlyManual)).conflicts.isNotEmpty())
        val muted = next.copy(library = onlyManual.copy(muted = setOf(a.id)))
        assertTrue(RoutePlan(muted).conflicts.isEmpty())
        assertTrue(muted.newRouteConflicts(onlyManual).isNotEmpty())
    }

    @Test fun selectAcrossPagesAndSearchThenPreviewAndCommitOnce(): Unit = runBlocking {
        val pageOne = setOf(7L, 8L)
        val pageTwo = setOf(21L, 22L)
        val selected = emptySet<Long>().togglePage(pageOne, true).togglePage(pageTwo, true)
            .togglePage(setOf(8L, 22L), false).togglePage(setOf(21L), true)
        assertEquals(setOf(7L, 21L), selected)
        val preview = settings.prepareCatalog(source, selected, false) { item(it) }
        assertEquals(existing, settings.library.lists.first())
        val update = preview.changes.first()
        assertEquals(listOf("+ Домен · new7.example.org", "− Домен · old.example.org"), update.diff)
        val result = preview.applyTo(lib)
        val restored = SettingsCodec.decode(SettingsCodec.encode(settings.copy(library = result))).library
        assertEquals(lib.assignments, restored.assignments)
        assertEquals(existing.id, restored.localCopy(source, 7)?.id)
        assertEquals(existing.name, restored.localCopy(source, 7)?.name)
        assertEquals(3L, restored.localCopy(source, 7)?.version)
        val newId = restored.localCopy(source, 21)!!.id
        assertTrue(restored.assignments.values.none { newId in it })
        assertThrows(IllegalArgumentException::class.java) { preview.applyTo(result) }
        assertThrows(IllegalArgumentException::class.java) {
            runBlocking { settings.copy(library = restored).prepareCatalog(source, selected, false) { item(it) } }
        }
    }

    @Test fun sameOrOlderVersionsCannotBeSelectedAndDirectUpdatePreservesOrigin() = runBlocking {
        for (version in 1L..2L) {
            assertFalse(item(7, version = version).selectable(existing))
            assertThrows(IllegalArgumentException::class.java) {
                runBlocking { settings.prepareCatalog(source, setOf(7), false) { item(it, version = version) } }
            }
        }
        val preview = settings.prepareCatalog(source, setOf(7), true) { item(it) }
        assertEquals(source, preview.changes.single().after.source)
        assertEquals(lib.assignments, preview.updated.assignments)
        assertEquals(3, settings.prepareCatalog(source, setOf(11), false) { item(it) }.updated.lists.size)
    }

    @Test fun collisionFailureAndCancellationLeaveNoPartialImport() {
        val original = SettingsCodec.encode(settings)
        val ids = setOf(11L, 12L)
        for (name in listOf("новости", "list 11")) {
            assertThrows(IllegalArgumentException::class.java) {
                runBlocking { settings.prepareCatalog(source, ids, false) { if (it == 12L) item(it, name) else item(it) } }
            }
        }
        for (error in listOf(IOException(), CancellationException())) {
            assertThrows(error.javaClass) {
                runBlocking { settings.prepareCatalog(source, ids, false) { if (it == 12L) throw error else item(it) } }
            }
        }
        assertEquals(original, SettingsCodec.encode(settings))
    }

    @Test fun conflictResolutionDoesNotPublishUntilConfirmedAndRechecksBothAlternatives() {
        val add = free.copy(domains = listOf("old.example.org", "keep.example.org"))
        val original = settings.copy(library = lib.store(add).assign(b.id, free.id, false))
        val next = original.library.assign(b.id, free.id, true)
        val issue = original.activationConflict(next, free.id, b)!!
        assertEquals(setOf(a), issue.peers.keys)
        assertFalse(original.library.assignments.getValue(b.id).getValue(free.id))
        assertThrows(IllegalArgumentException::class.java) { original.copy(library = next).requireConflictFree() }
        val moved = issue.moveTo(a.id).requireConflictFree()
        assertEquals(false, moved.library.assignments[b.id]?.get(free.id))
        assertEquals(true, moved.library.assignments[a.id]?.get(free.id))
        assertEquals(add, moved.library.lists.last())
        val trimmed = issue.trim!!.requireConflictFree()
        assertEquals(listOf("keep.example.org"), trimmed.library.lists.last().domains)
        assertEquals(existing, trimmed.library.lists.first())
        assertEquals(next.assignments, trimmed.library.assignments)
        val extra = RuleList(name = "На том же сервере", domains = listOf("keep.example.org"))
        val blocked = original.activationConflict(next.store(extra).assign(b.id, extra.id, true), free.id, b)!!
        assertThrows(IllegalArgumentException::class.java) { blocked.moveTo(a.id) }
        assertNotNull(blocked.moveTo(b.id))
        assertNotNull(blocked.trim)
    }

    @Test fun severalPeersCanMoveAndPartialRangesRetainFreeParts() {
        val one = existing.copy(ips = listOf("9.9.9.3-9.9.9.5"))
        val two = RuleList(name = "Третья", ips = listOf("9.9.9.7"))
        val add = free.copy(ips = listOf("9.9.9.1-9.9.9.8"), domains = listOf("*.example.org"))
        val before = settings.copy(library = lib.store(one).store(two).store(add).assign(c.id, two.id, true))
        val issue = before.activationConflict(before.library.assign(b.id, add.id, true), add.id, b)!!
        assertEquals(3, issue.destinations.size)
        assertTrue(RoutePlan(issue.moveTo(b.id)).conflicts.isEmpty())
        assertEquals(setOf(a,c), issue.peers.keys)
        assertTrue(issue.preview.any { it.contains("весь шаблон") })
        val trimmed = issue.trim!!.requireConflictFree().library.lists.single { it.id == add.id }
        assertEquals(listOf("9.9.9.1-9.9.9.2","9.9.9.6","9.9.9.8"), trimmed.ips)
        assertTrue(trimmed.domains.isEmpty())
    }

    @Test fun peerDetailsKeepSeparateListsOnOneServerAndShowEverySharedRule() {
        val packages = (1..8).map { "org.example.app$it" }
        val first = existing.copy(apps = packages, ips = listOf("9.9.9.0/28", "9.9.9.9"))
        val second = RuleList(name = "B", domains = listOf("*.other.org"), ips = listOf("9.9.9.20-9.9.9.40"))
        val add = free.copy(apps = packages, domains = listOf("*.example.org", "x.other.org"),
            ips = listOf("9.9.9.8-9.9.9.23", "9.9.9.10"))
        val next = lib.store(first).store(second).store(add).assign(a.id, second.id, true).assign(b.id, add.id, true)
        val issue = settings.activationConflict(next, add.id, b)!!
        val (left, right) = issue.peers.getValue(a)
        assertEquals(first, left.list)
        assertEquals(packages, left.apps)
        assertEquals(first.domains, left.domains)
        assertEquals(listOf("*.example.org"), left.subjectDomains)
        assertEquals(listOf(org.miga.core.Ipv4Interval.parse("9.9.9.8-9.9.9.15")), left.ips)
        assertEquals(second, right.list)
        assertTrue(right.apps.isEmpty())
        assertEquals(second.domains, right.domains)
        assertEquals(listOf("x.other.org"), right.subjectDomains)
        assertEquals(listOf(org.miga.core.Ipv4Interval.parse("9.9.9.20-9.9.9.23")), right.ips)
        assertEquals(8, issue.preview.count { it.startsWith("− Приложение") })
        assertTrue("+ IP · 9.9.9.16-9.9.9.19" in issue.preview)
    }

    @Test fun everyRangeRemainsVisibleForItsServer() {
        val addresses = (1..20).map { "9.9.9.$it" }
        val other = RuleList(name = "B", ips = addresses.drop(10))
        val next = lib.store(existing.copy(ips = addresses.take(10))).store(other).assign(c.id, other.id, true)
            .store(free.copy(ips = listOf("9.9.9.0/27"))).assign(b.id, free.id, true)
        val issue = settings.activationConflict(next, free.id, b)!!
        assertEquals(addresses.take(10), issue.peers.getValue(a).single().ips.map { org.miga.core.Ipv4Interval.canonical(it) })
        assertEquals(addresses.drop(10), issue.peers.getValue(c).single().ips.map { org.miga.core.Ipv4Interval.canonical(it) })
    }

    @Test fun manualCannotMoveAndCatalogUpdateResolvesOnlyCurrentList() {
        val original = settings.copy(library = lib.copy(muted = setOf(b.id)),
            domainRules = listOf(SavedDomainRule(id(), b.id, "old.example.org"), SavedDomainRule(id(), b.id, "stay.example.org")))
        val issue = original.activationConflict(lib, b.id, b)!!
        assertEquals(listOf(b), issue.destinations)
        assertThrows(IllegalArgumentException::class.java) { issue.moveTo(a.id) }
        assertEquals(listOf("stay.example.org"), issue.trim!!.manual(b).domains)
        assertEquals(lib, issue.trim.library)
        val active = settings.copy(library = lib.store(free.copy(domains = listOf("new7.example.org"))).assign(b.id, free.id, true))
        val preview = runBlocking { active.prepareCatalog(source, setOf(7), false) { item(it) } }
        val conflict = active.activationConflict(preview.updated, existing.id, a)!!
        assertEquals(3L, conflict.trim!!.library.lists.first().version)
        assertTrue(conflict.trim.library.lists.first().domains.isEmpty())
        assertEquals(active.library.lists.last(), conflict.trim.library.lists.last())
        assertEquals(true, conflict.moveTo(b.id).library.assignments[b.id]?.get(existing.id))
        assertEquals(false, conflict.moveTo(b.id).library.assignments[a.id]?.get(existing.id))
    }
    @Test fun allAffectedListsCanMoveToFreshServerWithoutTouchingOthers() {
        val spare = profile("Свободный")
        val off = profile("Выключен").copy(enabled = false)
        val hidden = profile("Скрыт").copy(hiddenFromRoutes = true, enabled = false)
        val pending = profile("Ждёт приглашения").copy(requiresInvitation = true)
        val third = RuleList(name = "Третий", apps = listOf("org.example.chat"))
        val other = RuleList(name = "Посторонний", domains = listOf("keep.org"))
        val current = free.copy(apps = third.apps, domains = existing.domains)
        val library = lib.store(third).store(other).assign(c.id, third.id, true)
            .assign(a.id, other.id, true).assign(b.id, free.id, true)
        val before = settings.copy(library = library, profiles = settings.profiles + listOf(spare, off, hidden, pending))
        val draft = RuleListDraft(free).apply {
            fields[0] = third.apps.single()
            fields[1] = existing.domains.single()
        }
        val issue = before.activationConflict(library.store(current), free.id, b)!!
        assertEquals(setOf(a, b, c, spare), issue.destinations.toSet())
        assertEquals(3, issue.involved.size)
        for (server in issue.destinations) {
            val result = issue.moveTo(server.id)
            assertTrue(RoutePlan(result).conflicts.isEmpty())
            for (id in listOf(existing.id, current.id, third.id)) {
                assertEquals(true, result.library.assignments[server.id]?.get(id))
                for ((owner, links) in library.assignments) if (id in links && owner != server.id)
                    assertEquals(false, result.library.assignments[owner]?.get(id))
            }
            assertTrue(result.library.assignments[a.id]?.get(other.id) == true)
            assertEquals(current, result.library.lists.single { it.id == current.id })
            assertEquals(listOf(other), result.library.lists.filter { it.id == other.id })
        }
        assertThrows(IllegalArgumentException::class.java) { issue.moveTo(off.id) }
        assertEquals(free, before.library.lists.single { it.id == free.id })
        assertEquals("org.example.chat", draft.fields[0])
        assertEquals("old.example.org", draft.fields[1])
    }

    @Test fun boundManualPeersRestrictTheCommonServerAndTrimNeverChangesTheirRules() {
        val before = settings.copy(domainRules = listOf(SavedDomainRule(id(), a.id, "first.org"),
            SavedDomainRule(id(), c.id, "second.org")))
        val one = free.copy(domains = listOf("first.org"))
        val next = lib.store(one).assign(b.id, free.id, true)
        val issue = before.activationConflict(next, free.id, b)!!
        assertEquals(listOf(a), issue.destinations)
        assertEquals(before.domainRules, issue.moveTo(a.id).domainRules)
        assertThrows(IllegalArgumentException::class.java) { issue.moveTo(c.id) }
        val both = before.activationConflict(next.store(one.copy(domains = listOf("first.org", "second.org"))), free.id, b)!!
        assertTrue(both.destinations.isEmpty())
        assertEquals(before.domainRules, both.trim!!.domainRules)
        assertEquals(emptyList<String>(), both.trim.library.lists.last().domains)
    }

    @Test fun manualEditorOffersMovingNamedPeersToTheFixedServerBeforeAnyWrite() {
        val edited = settings.copy(domainRules = listOf(SavedDomainRule(id(), b.id, "*.example.org")))
        val pending = assertThrows(ManualConflict::class.java) { edited.checkManualChange(settings, b.id) }
        assertEquals(settings, pending.original)
        assertEquals(listOf(b), pending.conflict.destinations)
        val moved = pending.conflict.moveTo(b.id)
        assertEquals(edited.domainRules, moved.domainRules)
        assertEquals(false, moved.library.assignments[a.id]?.get(existing.id))
        assertEquals(true, moved.library.assignments[b.id]?.get(existing.id))
        assertTrue(pending.conflict.trim!!.domainRules.isEmpty())
    }

    @Test fun wholePageOnlySelectsNewOrNewerAndDoesNotClearOtherPages() {
        val second = existing.copy(id = id(), name = "Второй", remoteId = 8, version = 5)
        val third = existing.copy(id = id(), name = "Третий", remoteId = 9, version = 3)
        val local = lib.store(second).store(third)
        val page = listOf(item(7), item(8), item(9), item(10))
        val available = local.selectableIds(source, page)
        assertEquals(setOf(7L, 10L), available)
        val selection = setOf(21L, 10L)
        assertEquals(setOf(21L, 7L, 10L), selection.togglePage(available, true))
        assertEquals(setOf(21L), selection.togglePage(available, false))
    }
}
