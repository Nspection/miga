package org.miga.android

import org.junit.Assert.*
import org.junit.Test

class UpgradeToV9Test {
    private val fixture = RoutingListsGoldenFixture
    private fun resource(name: String) = javaClass.getResourceAsStream("/$name")!!.bufferedReader().use { it.readText().trim() }
    private val old = StoredSettings(resource("lists-android-document.b64"), routing = resource("lists-android-store.b64"))

    @Test fun migrationRetainsBothModesAndNeverReimportsRemovedLists() {
        val stored = old.upgrade()
        assertNull(stored.routing)
        val saved = stored.decode()
        assertEquals(fixture.saved().ordinaryRoutes(), saved.ordinaryRoutes())
        assertEquals(fixture.library().lists.map { it.id }, saved.library.lists.map { it.id })
        assertTrue(saved.library.seeded)
        assertEquals(false, saved.library.assignments[fixture.SECOND]?.get(fixture.DRAFT))
        assertEquals(listOf("::1"), saved.library.dormantIpv6[fixture.UNSERVED])
        assertEquals(fixture.compiledDocument().assignments, RoutePlan(saved).apps)
        assertEquals(fixture.FIRST, saved.primaryVpnProfile?.id)
        val manual = saved.copy(library = saved.library.copy(mode = RoutesMode.ORDINARY))
        assertEquals(fixture.saved().assignments, RoutePlan(manual).apps)
        val reduced = saved.copy(library = saved.library.remove(fixture.WORK))
        assertEquals(reduced, StoredSettings(SettingsCodec.encode(reduced)).upgrade().decode())
        assertEquals(stored, stored.upgrade())
        assertNotEquals(old.snapshotHash(), stored.snapshotHash())
    }

    @Test fun corruptionAndMissingReferencesCannotBecomeEmptyLibraries() {
        assertThrows(Exception::class.java) { old.copy(routing = "invalid").upgrade() }
        val oldList = fixture.library()
        val broken = oldList.copy(lists = listOf(oldList.lists.first().copy(serverId = fixture.FIRST_SECRET)))
        assertThrows(IllegalArgumentException::class.java) { old.copy(routing = RoutingListsCodec.encode(broken)).upgrade() }
    }

    @Test fun ambiguousNamesAreRejectedButEachCategoryHasItsOwnLimit() {
        val library = fixture.library()
        fun upgrade(vararg lists: NamedList) = old.copy(routing = RoutingListsCodec.encode(
            library.copy(lists = lists.toList()))).upgrade()
        val work = library.lists.first()
        val duplicate = library.lists.last().copy(name = work.name.uppercase())
        assertThrows(IllegalArgumentException::class.java) { upgrade(work, duplicate) }
        val mixed = work.copy(enabled = false, entries = ListEntries(
            domains = List(800) { "d$it.org" }, ipv4 = List(500) { "8.8.${it / 256}.${it % 256}" }))
        val saved = upgrade(mixed).decode()
        assertEquals(1300, saved.library.lists.single().count)
        assertEquals(false, saved.library.assignments[work.serverId]?.get(work.id))
        assertEquals(saved, SettingsCodec.decode(SettingsCodec.encode(saved)))
        val full = mixed.copy(entries = ListEntries(apps = List(1000) { "org.example.p$it" },
            domains = List(1000) { "d$it.org" }, ipv4 = List(1000) { "8.8.${it / 256}.${it % 256}" },
            ipv6 = List(1000) { "2001:db8::${(it + 1).toString(16)}" }))
        val max = upgrade(full).decode()
        assertEquals(3000, max.library.lists.single().count)
        assertEquals(1000, max.library.dormantIpv6.getValue(work.id).size)
        assertEquals(max, SettingsCodec.decode(SettingsCodec.encode(max)))
    }

    @Test fun categoryBoundariesAndLibraryRoundTrip() {
        val list = RuleList(name = "Test", apps = List(1000) { "org.test.p$it" },
            domains = List(1000) { "d$it.org" }, ips = List(1000) { "8.8.${it / 256}.${it % 256}" })
        val saved = fixture.saved().copy(library = RuleLibrary(listOf(list)))
        val encoded = SettingsCodec.encode(saved)
        listOf(list.apps, list.domains, list.ips).forEachIndexed { index, values ->
            val extra = listOf("com.demo.app", "hello.org", "8.9.0.1")[index]
            assertEquals(1000, previewRules(index, values.dropLast(1), extra, false).next.size)
            assertTrue(previewRules(index, values, extra, false).errors.isNotEmpty())
            assertThrows(IllegalArgumentException::class.java) {
                when (index) {
                    0 -> list.copy(apps = values + extra)
                    1 -> list.copy(domains = values + extra)
                    else -> list.copy(ips = values + extra)
                }.normalized()
            }
            assertEquals(saved, SettingsCodec.decode(encoded))
        }
        for (n in 9999..10001) {
            val lists = (0 until n step 1000).map { start ->
                RuleList(name = "L$start", apps = List(minOf(1000, n - start)) { "org.test.p${it + start}" })
            }
            val library = saved.copy(library = RuleLibrary(lists))
            assertEquals(library, SettingsCodec.decode(SettingsCodec.encode(library)))
        }
        assertEquals(listOf("Строка 3 · !"), previewRules(1, emptyList(), "a.org\n\n!", false).errors)
        assertEquals(RuleInput(listOf("a.org"), emptyList(), 1, 1), previewRules(1, listOf("b.org"), "A.org\na.org", true))
    }

    @Test fun upstreamV9HasNoExtensionAndKeepsCombinedMode() {
        val list = RuleList(name = "test", apps = listOf("org.example.new"))
        val library = RuleLibrary(listOf(list)).assign(fixture.FIRST, list.id, true)
        val saved = fixture.saved().copy(library = library)
        val old = StoredSettings(SettingsCodec.encode(saved))
        assertEquals(old, old.upgrade())
        assertEquals(setOf("org.example.new", "org.example.legacy"), RoutePlan(saved).apps.keys)
    }

    @Test fun siteCommandRequiresOriginAndKnownMode() {
        assertEquals(listOf("site-preflight", "--origin", "https://example.org", "--json"),
            siteArguments("https://example.org/", null))
        assertEquals(listOf("site-mode", "--origin", "https://example.org", "--mode", "full", "--json"),
            siteArguments("https://example.org", "full"))
        assertEquals(listOf("--mode", "light"), siteArguments("https://example.org", null, true).takeLast(2))
        assertThrows(IllegalArgumentException::class.java) { siteArguments("http://example.org", "light") }
        assertThrows(IllegalArgumentException::class.java) { siteArguments("https://example.org", "other") }
    }

    @Test fun accessIsExplicitAndRestrictedToOneSelectedServer() {
        val pack = fixture.saved().exportablePackage(ThemeChoice.SYSTEM)
        assertTrue(pack.servers.all { it.invitation == null })
        val subset = pack.select(PackageSelection(servers = setOf(fixture.FIRST), rules = pack.selectableRules()))
        val withAccess = subset.includeAccess(fixture.FIRST, "fixture")
        assertEquals(fixture.FIRST, withAccess.servers.single { it.invitation != null }.id)
        assertThrows(IllegalArgumentException::class.java) { subset.includeAccess(fixture.SECOND, "fixture") }
        assertThrows(IllegalArgumentException::class.java) { withAccess.includeAccess(fixture.FIRST, "replacement") }
    }

    @Test fun exportOnlyIncludesActiveCompatibleRules() {
        val saved = old.upgrade().decode()
        val exported = saved.exportablePackage(ThemeChoice.SYSTEM)
        assertEquals(listOf("com.openai.chatgpt"), exported.servers.flatMap { it.apps })
        assertTrue(exported.servers.flatMap { it.ipv4 }.none { ':' in it })
        assertEquals(saved.library, SettingsCodec.decode(SettingsCodec.encode(saved)).library)
    }
}
