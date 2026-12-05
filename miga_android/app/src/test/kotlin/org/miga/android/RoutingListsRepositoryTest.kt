package org.miga.android

import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test
import org.miga.core.Ipv4Interval

class RoutingListsRepositoryTest {
    private class Store : SettingsStore {
        var document: String? = null
        var routing: String? = null
        var preferences = FullPreferences()
        var failWrite = false
        var writes = 0
        override suspend fun read() = StoredSettings(document, preferences, routing)
        override suspend fun write(document: String, full: FullPreferences) {
            this.document = document
            preferences = full
        }
        override suspend fun writeBoth(document: String, full: FullPreferences, routing: String?) {
            if (failWrite) error("simulated write failure")
            this.document = document
            this.routing = routing
            preferences = full
            writes++
        }
    }

    private class Secrets : SecretStore {
        private val values = mutableMapOf<String, InvitationSecret>()
        override suspend fun get(ref: String): InvitationSecret = values[ref] ?: throw SecretUnavailable()
        override suspend fun put(ref: String, keys: InvitationSecret) { values[ref] = keys }
        override suspend fun delete(ref: String) { values.remove(ref) }
    }

    private class Fixture {
        val store = Store()
        val secrets = Secrets()
        var sessionActive = false
        val repository = SettingsRepository(store, secrets) { sessionActive }
        val profiles = mutableListOf<String>()

        suspend fun add(name: String, host: String): String {
            val id = repository.saveProfile(null, name, host, "12000", "12000",
                InvitationSecret(testInvitation(host, 12000, 12000))).profiles.last().id
            profiles += id
            return id
        }

        suspend fun enableLists(): ListUpdate = repository.switchRoutesMode(RoutesMode.LISTS)

        fun listFor(serverId: String): NamedList = repository.library.lists.single { it.serverId == serverId }
    }

    private suspend fun configured(): Fixture {
        val fixture = Fixture()
        val first = fixture.add("Amsterdam", "8.8.8.8")
        fixture.add("Berlin", "9.9.9.9")
        fixture.repository.assignPackage("org.example.one", first)
        fixture.repository.saveIpv4Rule(null, first, "8.8.9.7")
        fixture.repository.saveDomainRule(null, first, "openai.com")
        return fixture
    }

    @Test fun firstEnableSeedsOneListPerServerAndKeepsRouting() = runBlocking {
        val fixture = configured()
        val first = fixture.profiles.first()
        val before = fixture.repository.load()
        val update = fixture.enableLists()
        assertEquals(RoutesMode.LISTS, update.lists.mode)
        assertTrue(update.lists.seeded)
        assertEquals(2, update.lists.lists.size)
        assertEquals(setOf("Amsterdam", "Berlin"), update.lists.lists.map { it.name }.toSet())
        assertEquals(setOf(first, fixture.profiles.last()), update.lists.lists.map { it.serverId }.toSet())
        assertTrue(update.lists.ordinary.assignments == before.assignments)
        assertEquals(before.ipv4Rules.map { it.expression }, update.lists.ordinary.ipv4.map { it.expression })
        assertEquals(before.domainRules.map { it.pattern }, update.lists.ordinary.domains.map { it.pattern })
        assertTrue(before.sameRoutes(update.settings))
        assertEquals(update.settings, fixture.repository.load())
        assertNotNull(fixture.store.routing)
        // The library survives a restart and load() does not recompile a different document.
        val reopened = SettingsRepository(fixture.store, fixture.secrets) { false }
        assertEquals(update.settings, reopened.load())
        assertEquals(RoutesMode.LISTS, reopened.library.mode)
    }

    @Test fun disableRestoresOrdinaryRulesAndReenableDoesNotReseed() = runBlocking {
        val fixture = configured()
        val before = fixture.repository.load()
        fixture.enableLists()
        val seeded = fixture.repository.library.lists.map { it.id }
        val disabled = fixture.repository.switchRoutesMode(RoutesMode.ORDINARY)
        assertEquals(RoutesMode.ORDINARY, disabled.lists.mode)
        assertEquals(before.assignments, disabled.settings.assignments)
        assertEquals(before.ipv4Rules, disabled.settings.ipv4Rules)
        assertEquals(before.domainRules, disabled.settings.domainRules)
        assertEquals(before.full, disabled.settings.full)
        assertTrue(before.sameRoutes(disabled.settings))
        assertEquals(seeded, disabled.lists.lists.map { it.id })
        assertTrue(disabled.lists.seeded)
        assertEquals(disabled.settings, fixture.repository.load())
        // Deleting every list and enabling again shows an empty screen instead of reseeding.
        fixture.repository.deleteList(seeded.first())
        fixture.repository.deleteList(seeded.last())
        assertTrue(fixture.repository.library.lists.isEmpty())
        val reenabled = fixture.repository.switchRoutesMode(RoutesMode.LISTS)
        assertTrue(reenabled.lists.lists.isEmpty())
        assertTrue(reenabled.lists.seeded)
        assertTrue(reenabled.settings.assignments.isEmpty())
    }

    @Test fun listEditsAreAllowedDuringSessionAndSnapshotCompilesFresh() = runBlocking {
        val fixture = configured()
        fixture.enableLists()
        val first = fixture.profiles.first()
        fixture.sessionActive = true
        val list = fixture.listFor(first)
        val update = fixture.repository.addListEntries(list.id, RouteTab.APPS, setOf("org.example.extra"))
        assertTrue(update.conflicts.isEmpty())
        assertEquals(setOf("org.example.one", "org.example.extra"), update.settings.assignments.keys)
        val session = fixture.repository.snapshot(setOf("org.example.one", "org.example.extra"), true)
        assertEquals(setOf("org.example.one", "org.example.extra"), session.packages)
        assertEquals(CaptureMode.PUBLIC_IPV4_RULES, session.captureMode)
        // Ordinary rule editing stays blocked, with the exact text from the specification.
        val failure = assertThrows(IllegalArgumentException::class.java) {
            runBlocking { fixture.repository.editRules(first, RouteTab.APPS, setOf("org.example.two"), true) }
        }
        assertEquals(LISTS_MODE_GUARD, failure.message)
    }

    @Test fun ordinaryOperationsAreGuardedInListsMode() = runBlocking {
        val fixture = configured()
        fixture.enableLists()
        val first = fixture.profiles.first()
        val ip = fixture.repository.library.ordinary.ipv4.single().id
        val domain = fixture.repository.library.ordinary.domains.single().id
        val calls = listOf<suspend () -> Unit>(
            { fixture.repository.editRules(first, RouteTab.APPS, setOf("org.example.two"), true) },
            { fixture.repository.assignPackage("org.example.three", first) },
            { fixture.repository.togglePackage("org.example.one") },
            { fixture.repository.saveIpv4Rule(null, first, "8.8.8.8") },
            { fixture.repository.saveDomainRule(null, first, "example.org") },
            { fixture.repository.deleteIpv4Rule(ip) },
            { fixture.repository.deleteDomainRule(domain) },
        )
        for (call in calls) {
            val failure = assertThrows(IllegalArgumentException::class.java) { runBlocking { call() } }
            assertEquals(LISTS_MODE_GUARD, failure.message)
        }
        assertTrue(fixture.repository.library.mode == RoutesMode.LISTS)
    }

    @Test fun deletingAProfileRequiresDetachedListsAndClearsBindings() = runBlocking {
        val fixture = configured()
        fixture.enableLists()
        val second = fixture.profiles.last()
        // The second server has no rules but its seeded list is still bound to it.
        assertThrows(IllegalArgumentException::class.java) {
            runBlocking { fixture.repository.deleteProfile(second) }
        }
        val updated = fixture.repository.deleteConnection(second) { true }
        assertNull(updated.profiles.firstOrNull { it.id == second })
        assertNull(fixture.repository.library.lists.single { it.name == "Berlin" }.serverId)
        assertTrue(fixture.repository.library.ordinary.ipv4.none { it.profileId == second })
        assertEquals(updated, fixture.repository.load())
        // The mirror was rebuilt from the remaining enabled list.
        assertEquals(setOf(fixture.profiles.first()), updated.assignments.values.toSet())
    }

    @Test fun loadRepairsChangesMadeByAnotherBuildUnlessSessionIsActive() = runBlocking {
        val fixture = configured()
        val enabled = fixture.enableLists()
        val stale = enabled.settings.copy(assignments = emptyMap(), ipv4Rules = emptyList(), domainRules = emptyList())
        fixture.store.document = SettingsCodec.encode(stale)
        val reopened = SettingsRepository(fixture.store, fixture.secrets) { false }
        val repaired = reopened.load()
        assertTrue(enabled.settings.sameRoutes(repaired))
        assertEquals(RECONCILE_NOTICE, reopened.lastNotice)
        assertEquals(SettingsCodec.encode(repaired), fixture.store.document)
        // A damaged main document is never overwritten.
        fixture.store.document = "garbage"
        assertThrows(SettingsCorrupt::class.java) {
            runBlocking { SettingsRepository(fixture.store, fixture.secrets) { false }.load() }
        }
        assertEquals("garbage", fixture.store.document)
    }

    @Test fun failedWriteLeavesBothDocumentsUntouched() = runBlocking {
        val fixture = configured()
        fixture.enableLists()
        val document = fixture.store.document
        val routing = fixture.store.routing
        val settings = fixture.repository.load()
        fixture.store.failWrite = true
        assertThrows(IllegalStateException::class.java) {
            runBlocking {
                fixture.repository.addListEntries(fixture.listFor(fixture.profiles.first()).id,
                    RouteTab.APPS, setOf("org.example.extra"))
            }
        }
        assertEquals(document, fixture.store.document)
        assertEquals(routing, fixture.store.routing)
        fixture.store.failWrite = false
        val reopened = SettingsRepository(fixture.store, fixture.secrets) { false }
        assertEquals(settings, reopened.load())
    }

    @Test fun conflictResolutionIsOneAtomicWrite() = runBlocking {
        val fixture = configured()
        fixture.enableLists()
        val first = fixture.profiles.first()
        val a = fixture.listFor(first)
        val b = fixture.listFor(fixture.profiles.last())
        fixture.repository.addListEntries(b.id, RouteTab.APPS, setOf("org.example.one"))
        val blocked = fixture.repository.setListEnabled(b.id, true)
        assertFalse(blocked.conflicts.isEmpty())
        assertFalse(blocked.lists.lists.single { it.id == b.id }.enabled)
        // Disabling the other list and enabling this one is exactly one write.
        val writes = fixture.store.writes
        val fixed = fixture.repository.setListEnabled(b.id, true, ListConflictFix.DisableOther(a.id))
        assertTrue(fixed.conflicts.isEmpty())
        assertEquals(writes + 1, fixture.store.writes)
        assertTrue(fixed.lists.lists.single { it.id == b.id }.enabled)
        assertFalse(fixed.lists.lists.single { it.id == a.id }.enabled)
        assertEquals(mapOf("org.example.one" to fixture.profiles.last()), fixed.settings.assignments)
        // A failed write during a fix keeps the previous state.
        val document = fixture.store.document
        val routing = fixture.store.routing
        fixture.store.failWrite = true
        assertThrows(IllegalStateException::class.java) {
            runBlocking { fixture.repository.setListEnabled(b.id, false) }
        }
        assertEquals(document, fixture.store.document)
        assertEquals(routing, fixture.store.routing)
    }

    @Test fun confirmedSnapshotUsesPassedLibraryAndIgnoresDraft() = runBlocking {
        val fixture = configured()
        fixture.enableLists()
        val confirmed = fixture.repository.library
        val source = fixture.repository.load()
        val first = fixture.listFor(fixture.profiles.first())
        fixture.repository.addListEntries(first.id, RouteTab.APPS, setOf("org.example.extra"))
        val split = fixture.repository.snapshotConfirmed(source,
            setOf("org.example.one", "org.example.extra"), true, confirmed)
        assertEquals(confirmed, split.routingLists)
        assertEquals(setOf("org.example.one"), split.packages)
        fixture.repository.setFullMode(true)
        fixture.repository.setFullProfile(fixture.profiles.first())
        val fullSource = fixture.repository.load()
        val full = fixture.repository.snapshotConfirmed(fullSource, emptySet(), false, confirmed)
        assertEquals(confirmed, full.routingLists)
        assertEquals(CaptureMode.FULL_PUBLIC_IPV4, full.captureMode)
        assertTrue(fixture.repository.library.lists.single { it.id == first.id }.entries.apps.contains("org.example.extra"))
    }

    @Test fun removeListEntriesTouchesOnlyTheSelectedCategory() = runBlocking {
        val fixture = configured()
        fixture.enableLists()
        val list = fixture.listFor(fixture.profiles.first())
        val before = list.entries
        val removed = fixture.repository.removeListEntries(list.id, RouteTab.APPS, setOf("org.example.one"))
        val after = removed.lists.lists.single { it.id == list.id }.entries
        assertTrue(after.apps.isEmpty())
        assertEquals(before.ipv4, after.ipv4)
        assertEquals(before.ipv6, after.ipv6)
        assertEquals(before.domains, after.domains)
    }

    @Test fun replaceListEntryCanonicalizesDeduplicatesAndDoesNotWriteOnConflict() = runBlocking {
        val fixture = configured()
        fixture.enableLists()
        val a = fixture.listFor(fixture.profiles.first())
        val b = fixture.listFor(fixture.profiles.last())
        fixture.repository.addListEntries(a.id, RouteTab.APPS, setOf("org.example.extra"))
        val beforeWrites = fixture.store.writes
        val same = fixture.repository.replaceListEntry(a.id, RouteTab.APPS, "org.example.extra", "org.example.extra")
        assertTrue(same.conflicts.isEmpty())
        assertEquals(beforeWrites, fixture.store.writes)
        val sameDomain = fixture.repository.replaceListEntry(a.id, RouteTab.DOMAINS, "openai.com", "OPENAI.COM")
        assertTrue(sameDomain.conflicts.isEmpty())
        assertEquals(beforeWrites, fixture.store.writes)
        val oldIpv4 = a.entries.ipv4.single()
        val toIpv6 = fixture.repository.replaceListEntry(a.id, RouteTab.IP, oldIpv4, "2001:db8::/32")
        assertTrue(toIpv6.conflicts.isEmpty())
        val v6 = toIpv6.lists.lists.single { it.id == a.id }.entries
        assertTrue(v6.ipv4.isEmpty())
        assertEquals(listOf("2001:db8::/32"), v6.ipv6)
        val toIpv4 = fixture.repository.replaceListEntry(a.id, RouteTab.IP, "2001:db8::/32", "8.8.4.4")
        assertTrue(toIpv4.conflicts.isEmpty())
        val v4 = toIpv4.lists.lists.single { it.id == a.id }.entries
        assertEquals(listOf("8.8.4.4"), v4.ipv4)
        assertTrue(v4.ipv6.isEmpty())
        val deduped = fixture.repository.replaceListEntry(a.id, RouteTab.APPS, "org.example.extra", "org.example.one")
        assertTrue(deduped.conflicts.isEmpty())
        assertEquals(listOf("org.example.one"), deduped.lists.lists.single { it.id == a.id }.entries.apps)

        fixture.repository.addListEntries(b.id, RouteTab.APPS, setOf("org.example.blocked"))
        fixture.repository.setListEnabled(b.id, true)
        val writes = fixture.store.writes
        val blocked = fixture.repository.replaceListEntry(a.id, RouteTab.APPS, "org.example.one", "org.example.blocked")
        assertFalse(blocked.conflicts.isEmpty())
        assertEquals(writes, fixture.store.writes)
        assertTrue(blocked.lists.lists.single { it.id == a.id }.entries.apps.contains("org.example.one"))
    }

    @Test fun routesPendingUsesOnlyTheAppliedState() = runBlocking {
        val fixture = configured()
        fixture.enableLists()
        val saved = fixture.repository.load()
        val lists = fixture.repository.library
        val applied = AppliedState(saved, lists, 1)
        assertFalse(routesPending(saved, lists, applied))
        assertFalse(routesPending(saved, lists, null))
        val changed = lists.copy(lists = lists.lists.map { it.copy(enabled = false) })
        assertTrue(routesPending(saved, changed, applied))
        assertTrue(routesPending(saved, lists.copy(mode = RoutesMode.ORDINARY), applied))
        val ordinaryApplied = AppliedState(saved, RoutingLists(lists = emptyList(), mode = RoutesMode.ORDINARY), 1)
        assertFalse(routesPending(saved, RoutingLists(lists = emptyList(), mode = RoutesMode.ORDINARY), ordinaryApplied))
        assertTrue(routesPending(saved.copy(assignments = emptyMap()), RoutingLists(lists = emptyList(), mode = RoutesMode.ORDINARY),
            ordinaryApplied))
    }

    @Test fun serverChangeWithMultipleFixesIsOneTransaction() = runBlocking {
        val fixture = Fixture()
        val a = fixture.add("A", "8.8.8.8")
        val b = fixture.add("B", "9.9.9.9")
        val c = fixture.add("C", "1.1.1.1")
        val d = fixture.add("D", "2.2.2.2")
        fixture.repository.assignPackage("org.example.one", a)
        fixture.repository.saveDomainRule(null, a, "d.example")
        fixture.enableLists()
        val aList = fixture.listFor(a)
        val bList = fixture.listFor(b)
        val cList = fixture.listFor(c)
        fixture.repository.setListEnabled(aList.id, false)
        fixture.repository.addListEntries(bList.id, RouteTab.APPS, setOf("org.example.one"))
        fixture.repository.setListEnabled(bList.id, true)
        fixture.repository.addListEntries(cList.id, RouteTab.DOMAINS, setOf("d.example"))
        fixture.repository.setListEnabled(cList.id, true)
        val writes = fixture.store.writes
        val partial = fixture.repository.setListServer(aList.id, d,
            listOf(ListConflictFix.DisableOther(bList.id)))
        assertFalse(partial.conflicts.isEmpty())
        assertEquals(writes, fixture.store.writes)
        assertEquals(a, fixture.repository.library.lists.single { it.id == aList.id }.serverId)
        val completed = fixture.repository.setListServer(aList.id, d,
            listOf(ListConflictFix.DisableOther(bList.id), ListConflictFix.DisableOther(cList.id)))
        assertTrue(completed.conflicts.isEmpty())
        assertEquals(writes + 1, fixture.store.writes)
        assertEquals(d, completed.lists.lists.single { it.id == aList.id }.serverId)
        assertTrue(completed.lists.lists.single { it.id == aList.id }.enabled)
        assertFalse(completed.lists.lists.single { it.id == bList.id }.enabled)
        assertFalse(completed.lists.lists.single { it.id == cList.id }.enabled)
    }

    @Test fun replaceListHostsSkipKeepsOnlyNonConflictingHosts() = runBlocking {
        val fixture = configured()
        fixture.enableLists()
        val a = fixture.listFor(fixture.profiles.first())
        val b = fixture.listFor(fixture.profiles.last())
        fixture.repository.addListEntries(b.id, RouteTab.DOMAINS, setOf("b.example"))
        val enabled = fixture.repository.setListEnabled(b.id, true)
        assertTrue(enabled.conflicts.isEmpty())
        val replaced = fixture.repository.replaceListHosts(b.id,
            listOf("openai.com", "new.example"), skipConflicting = true)
        assertTrue(replaced.conflicts.isEmpty())
        assertEquals(listOf("new.example"), replaced.lists.lists.single { it.id == b.id }.entries.domains)
        assertEquals(listOf("openai.com"), replaced.lists.lists.single { it.id == a.id }.entries.domains)
    }

    @Test fun skipConflictingAddsOnlyNonConflictingEntries() = runBlocking {
        val fixture = configured()
        fixture.enableLists()
        val first = fixture.profiles.first()
        val a = fixture.listFor(first)
        val b = fixture.listFor(fixture.profiles.last())
        fixture.repository.addListEntries(b.id, RouteTab.APPS, setOf("org.example.b"))
        val enabled = fixture.repository.setListEnabled(b.id, true)
        assertTrue(enabled.conflicts.isEmpty())
        fixture.repository.addListEntries(a.id, RouteTab.APPS, setOf("org.example.a"))
        val blocked = fixture.repository.addListEntries(b.id, RouteTab.APPS, setOf("org.example.a", "org.example.c"))
        assertFalse(blocked.conflicts.isEmpty())
        val skipped = fixture.repository.addListEntries(b.id, RouteTab.APPS,
            setOf("org.example.a", "org.example.c"), skipConflicting = true)
        assertTrue(skipped.conflicts.isEmpty())
        val apps = skipped.lists.lists.single { it.id == b.id }.entries.apps
        assertEquals(listOf("org.example.b", "org.example.c"), apps)
    }

    @Test fun serverFixKeepsTheRequestedServer() = runBlocking {
        val fixture = configured()
        fixture.enableLists()
        val first = fixture.profiles.first()
        val second = fixture.profiles.last()
        val a = fixture.listFor(first)
        val b = fixture.listFor(second)
        fixture.repository.addListEntries(b.id, RouteTab.APPS, setOf("org.example.one"))
        val fixed = fixture.repository.setListServer(b.id, first, ListConflictFix.DisableOther(a.id))
        assertTrue(fixed.conflicts.isEmpty())
        assertEquals(first, fixed.lists.lists.single { it.id == b.id }.serverId)
        assertFalse(fixed.lists.lists.single { it.id == a.id }.enabled)
    }

    @Test fun moveServerFixEnablesAndRebinds() = runBlocking {
        val fixture = configured()
        fixture.enableLists()
        val first = fixture.profiles.first()
        val second = fixture.profiles.last()
        val a = fixture.listFor(first)
        val b = fixture.listFor(second)
        fixture.repository.addListEntries(b.id, RouteTab.APPS, setOf("org.example.one"))
        val fixed = fixture.repository.setListServer(b.id, second, ListConflictFix.MoveServer(first))
        assertTrue(fixed.conflicts.isEmpty())
        val moved = fixed.lists.lists.single { it.id == b.id }
        assertTrue(moved.enabled)
        assertEquals(first, moved.serverId)
        assertEquals(mapOf("org.example.one" to first), fixed.settings.assignments)
        assertTrue(fixed.lists.lists.single { it.id == a.id }.enabled)
    }

    @Test fun removeCommonFixSubtractsOnlyExactMatches() = runBlocking {
        val fixture = configured()
        fixture.enableLists()
        val first = fixture.profiles.first()
        val a = fixture.listFor(first)
        val b = fixture.listFor(fixture.profiles.last())
        fixture.repository.addListEntries(b.id, RouteTab.APPS, setOf("org.example.one", "org.example.two"))
        val fixed = fixture.repository.setListEnabled(b.id, true, ListConflictFix.RemoveCommon(a.id))
        assertTrue(fixed.conflicts.isEmpty())
        val enabled = fixed.lists.lists.single { it.id == b.id }
        assertTrue(enabled.enabled)
        assertEquals(listOf("org.example.two"), enabled.entries.apps)
        assertEquals(mapOf("org.example.one" to first, "org.example.two" to fixture.profiles.last()),
            fixed.settings.assignments)
    }

    @Test fun replaceListHostsKeepsAppsAndClassifiesHosts() = runBlocking {
        val fixture = configured()
        fixture.enableLists()
        val list = fixture.listFor(fixture.profiles.first())
        val updated = fixture.repository.replaceListHosts(list.id,
            listOf("8.8.9.0/24", "8.8.9.0-8.8.9.255", "2001:db8::/32", "*.oaistatic.com"))
        val entries = updated.lists.lists.single { it.id == list.id }.entries
        assertEquals(listOf("8.8.9.0/24"), entries.ipv4)
        assertEquals(listOf("2001:db8::/32"), entries.ipv6)
        assertEquals(listOf("*.oaistatic.com"), entries.domains)
        assertEquals(listOf("org.example.one"), entries.apps)
        assertEquals(CaptureMode.PUBLIC_IPV4_RULES, updated.settings.captureMode)
    }

    @Test fun mixedAddressKindsAreStoredSeparatelyAndDeduplicatedByInterval() = runBlocking {
        val fixture = configured()
        fixture.enableLists()
        val list = fixture.listFor(fixture.profiles.first())
        val update = fixture.repository.addListEntries(list.id, RouteTab.IP,
            setOf("8.8.9.0/24", "8.8.9.0-8.8.9.255", "2001:db8::1"))
        assertTrue(update.conflicts.isEmpty())
        val entries = update.lists.lists.single { it.id == list.id }.entries
        assertEquals(1, entries.ipv4.count { Ipv4Interval.parse(it) == Ipv4Interval.parse("8.8.9.0/24") })
        assertEquals(listOf("2001:db8::1"), entries.ipv6)
    }

    @Test fun replaceListHostsEnforcesTheEntryLimit() = runBlocking {
        val fixture = configured()
        fixture.enableLists()
        val list = fixture.listFor(fixture.profiles.first())
        val hosts = List(1001) { "host$it.example.com" }
        val failure = assertThrows(SettingsCorrupt::class.java) {
            runBlocking { fixture.repository.replaceListHosts(list.id, hosts) }
        }
        assertEquals(LISTS_LIMIT, failure.message)
    }

    @Test fun packagePreviewAndApplyRefuseListsMode() = runBlocking {
        val fixture = configured()
        fixture.enableLists()
        val saved = fixture.repository.load()
        val preview = PackagePreview(saved, saved, emptyList(), emptyMap(), emptySet(), fixture.store.routing)
        val failure = assertThrows(IllegalArgumentException::class.java) {
            runBlocking { fixture.repository.applyPackage(preview) }
        }
        assertEquals(ORDINARY_IMPORT_MODE, failure.message)
        val exportFailure = assertThrows(IllegalArgumentException::class.java) {
            runBlocking { fixture.repository.exportPackage(setOf(fixture.profiles.first()), emptySet()) }
        }
        assertEquals(LISTS_EXPORT_UNAVAILABLE, exportFailure.message)
    }

    @Test fun applyPackageDetectsConcurrentLibraryChange() = runBlocking {
        val fixture = configured()
        val saved = fixture.repository.load()
        val preview = PackagePreview(saved, saved, emptyList(), emptyMap(), emptySet(), "stale-routing")
        val failure = assertThrows(IllegalStateException::class.java) {
            runBlocking { fixture.repository.applyPackage(preview) }
        }
        assertEquals("Настройки изменились. Повторите предпросмотр.", failure.message)
    }
}
