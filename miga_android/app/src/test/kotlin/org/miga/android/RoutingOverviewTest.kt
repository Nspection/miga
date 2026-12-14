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

    @Test fun filterAndHideDoNotMutatePreviouslySavedAssignments() {
        val stored = SettingsCodec.encode(settings)
        val restored = SettingsCodec.decode(stored)
        val rows = restored.routingRows()
        val labels = serverLabels(restored.profiles)
        assertEquals(3, rows.count { it.manual })
        assertEquals(5, rows.count { it.matches(ASSIGNED_LISTS, "", labels) })
        assertEquals(free, rows.single { it.matches(FREE_LISTS, "", labels) }.list)
        assertEquals(2, rows.count { it.matches(ALL_LISTS, "OLD.example", labels) })
        assertEquals(2, rows.count { it.matches(ALL_LISTS, "НДОН", labels) })
        assertEquals(1, rows.count { it.matches(b.id, "", labels) && !it.disabled })
        assertTrue(rows.filterNot { it.disabled }.any { it.list == free })
        assertEquals(stored, SettingsCodec.encode(restored))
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
        assertTrue(next.routingRows().none { it.matches(FREE_LISTS, "", emptyMap()) })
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
        val moved = issue.move!!.requireConflictFree()
        assertEquals(false, moved.library.assignments[b.id]?.get(free.id))
        assertEquals(true, moved.library.assignments[a.id]?.get(free.id))
        assertEquals(add, moved.library.lists.last())
        val trimmed = issue.trim!!.requireConflictFree()
        assertEquals(listOf("keep.example.org"), trimmed.library.lists.last().domains)
        assertEquals(existing, trimmed.library.lists.first())
        assertEquals(next.assignments, trimmed.library.assignments)
        val extra = RuleList(name = "На том же сервере", domains = listOf("keep.example.org"))
        val blocked = original.activationConflict(next.store(extra).assign(b.id, extra.id, true), free.id, b)!!
        assertNull(blocked.move)
        assertNotNull(blocked.trim)
    }

    @Test fun severalPeersCannotMoveAndPartialRangesRetainFreeParts() {
        val one = existing.copy(ips = listOf("9.9.9.3-9.9.9.5"))
        val two = RuleList(name = "Третья", ips = listOf("9.9.9.7"))
        val add = free.copy(ips = listOf("9.9.9.1-9.9.9.8"), domains = listOf("*.example.org"))
        val before = settings.copy(library = lib.store(one).store(two).store(add).assign(c.id, two.id, true))
        val issue = before.activationConflict(before.library.assign(b.id, add.id, true), add.id, b)!!
        assertNull(issue.move)
        assertEquals(setOf(a,c), issue.peers.keys)
        assertTrue(issue.preview.any { it.contains("весь шаблон") })
        val trimmed = issue.trim!!.requireConflictFree().library.lists.single { it.id == add.id }
        assertEquals(listOf("9.9.9.1-9.9.9.2","9.9.9.6","9.9.9.8"), trimmed.ips)
        assertTrue(trimmed.domains.isEmpty())
    }

    @Test fun manualCannotMoveAndCatalogUpdateResolvesOnlyCurrentList() {
        val original = settings.copy(library = lib.copy(muted = setOf(b.id)),
            domainRules = listOf(SavedDomainRule(id(), b.id, "old.example.org"), SavedDomainRule(id(), b.id, "stay.example.org")))
        val issue = original.activationConflict(lib, b.id, b)!!
        assertNull(issue.move)
        assertEquals(listOf("stay.example.org"), issue.trim!!.manual(b).domains)
        assertEquals(lib, issue.trim.library)
        val active = settings.copy(library = lib.store(free.copy(domains = listOf("new7.example.org"))).assign(b.id, free.id, true))
        val preview = runBlocking { active.prepareCatalog(source, setOf(7), false) { item(it) } }
        val conflict = active.activationConflict(preview.updated, existing.id, a)!!
        assertEquals(3L, conflict.trim!!.library.lists.first().version)
        assertTrue(conflict.trim.library.lists.first().domains.isEmpty())
        assertEquals(active.library.lists.last(), conflict.trim.library.lists.last())
        assertEquals(true, conflict.move!!.library.assignments[b.id]?.get(existing.id))
        assertEquals(false, conflict.move.library.assignments[a.id]?.get(existing.id))
    }
}
