package org.miga.android

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test
import java.util.UUID

class RoutingCounterTest {
    private fun id() = UUID.randomUUID().toString()

    private fun profile(name: String, enabled: Boolean = true, hidden: Boolean = false,
                        invitation: Boolean = false, address: String = "1.1.1.1") =
        ServerProfile(id(), name, address, 5100, 5101, id(), requiresInvitation = invitation,
            enabled = enabled, hiddenFromRoutes = hidden)

    private fun domains(profile: ServerProfile, count: Int) =
        (1..count).map { SavedDomainRule(id(), profile.id, "rule$it.example.org") }

    @Test fun migaNewYorkFinland2ScenarioCountsServersWithRules() {
        val miga = profile("MIGA-1")
        val newYork = profile("NewYork")
        val finland = profile("Finland2", enabled = false)
        val settings = SavedSettings(
            profiles = listOf(miga, newYork, finland),
            activeProfileId = miga.id,
            assignments = mapOf("org.example.one" to miga.id, "org.example.two" to miga.id),
            domainRules = domains(newYork, 23),
        )
        val counter = settings.routingCounter()
        assertEquals(RoutingCounter(servers = 2, active = 2), counter)
        val label = routingLabel(settings)
        assertEquals("2 из 2 с правилами", label.title)
        assertEquals("Раздельное туннелирование", label.detail)
    }

    @Test fun threeNonEmptyWithOneDisabledIsTwoOfThree() {
        val a = profile("A")
        val b = profile("B")
        val c = profile("C", enabled = false)
        val settings = SavedSettings(
            profiles = listOf(a, b, c),
            assignments = mapOf("org.example.a" to a.id, "org.example.b" to b.id, "org.example.c" to c.id),
        )
        assertEquals(RoutingCounter(servers = 3, active = 2), settings.routingCounter())
        assertEquals("2 из 3 с правилами", routingLabel(settings).title)
    }

    @Test fun severalListsOnOneServerCountOnce() {
        val server = profile("Owner")
        val first = RuleList(name = "First", domains = listOf("one.example.org"))
        val second = RuleList(name = "Second", domains = listOf("two.example.org", "three.example.org"))
        val library = RuleLibrary(listOf(first, second), assignments = mapOf(
            server.id to mapOf(first.id to true, second.id to true),
        ))
        val settings = SavedSettings(profiles = listOf(server), activeProfileId = server.id, library = library)
        assertEquals(RoutingCounter(servers = 1, active = 1), settings.routingCounter())
        assertEquals("Owner", routingLabel(settings).title)
    }

    @Test fun emptyNamedListDoesNotIncreaseDenominator() {
        val server = profile("Only")
        val empty = RuleList(name = "Empty", apps = emptyList(), domains = emptyList(), ips = emptyList())
        val library = RuleLibrary(listOf(empty), assignments = mapOf(server.id to mapOf(empty.id to true)))
        val settings = SavedSettings(profiles = listOf(server), activeProfileId = server.id, library = library)
        assertEquals(RoutingCounter(servers = 0, active = 0), settings.routingCounter())
        assertEquals("Нет серверов с правилами", routingLabel(settings).title)
        assertEquals("Назначьте список правил серверу", routingLabel(settings).detail)
    }

    @Test fun disabledAssignmentCountsInDenominatorButNotInNumerator() {
        val active = profile("Active")
        val passive = profile("Passive")
        val list = RuleList(name = "Rules", domains = listOf("example.org"))
        val library = RuleLibrary(listOf(list), assignments = mapOf(
            active.id to mapOf(list.id to true),
            passive.id to mapOf(list.id to true),
        ))
        val settings = SavedSettings(profiles = listOf(active, passive), activeProfileId = active.id, library = library)
        // The list can be active on only one enabled server at a time; switch the second assignment off.
        val off = settings.copy(library = library.assign(passive.id, list.id, false))
        assertEquals(RoutingCounter(servers = 2, active = 1), off.routingCounter())
        assertEquals("1 из 2 с правилами", routingLabel(off).title)
    }

    @Test fun invitationProfilesAreExcluded() {
        val normal = profile("Normal")
        val pending = profile("Pending", invitation = true)
        val settings = SavedSettings(
            profiles = listOf(normal, pending),
            assignments = mapOf("org.example.a" to normal.id, "org.example.b" to pending.id),
        )
        assertEquals(RoutingCounter(servers = 1, active = 1), settings.routingCounter())
    }

    @Test fun hiddenAdminCountsOnlyWhenItHasAssignedRules() {
        val normal = profile("Normal")
        val hiddenEmpty = profile("HiddenEmpty", hidden = true, enabled = false)
        val hiddenRules = profile("HiddenRules", hidden = true, enabled = false)
        val base = SavedSettings(
            profiles = listOf(normal, hiddenEmpty, hiddenRules),
            assignments = mapOf("org.example.a" to normal.id, "org.example.b" to hiddenRules.id),
        )
        // HiddenRules is hidden, so activeLists never treats it as active, but it stays in the denominator.
        assertEquals(RoutingCounter(servers = 2, active = 1), base.routingCounter())
        assertEquals("1 из 2 с правилами", routingLabel(base).title)
        val noHiddenRules = base.copy(assignments = mapOf("org.example.a" to normal.id))
        assertEquals(RoutingCounter(servers = 1, active = 1), noHiddenRules.routingCounter())
        assertEquals("Normal", routingLabel(noHiddenRules).title)
    }

    @Test fun noServersOrNoRulesHaveClearStates() {
        assertNull(SavedSettings().primaryVpnProfile)
        assertEquals(RoutingCounter(0, 0), SavedSettings().routingCounter())
        assertEquals("Добавить сервер", routingLabel(SavedSettings()).title)
        assertEquals("Основной сервер", routingLabel(SavedSettings()).detail)

        val server = profile("MIGA-1")
        val noRules = SavedSettings(profiles = listOf(server), activeProfileId = server.id)
        assertEquals(RoutingCounter(0, 0), noRules.routingCounter())
        assertEquals("Нет серверов с правилами", routingLabel(noRules).title)
        assertEquals("Назначьте список правил серверу", routingLabel(noRules).detail)
    }

    @Test fun singleServerWithRulesShowsItsName() {
        val server = profile("MIGA-1")
        val settings = SavedSettings(
            profiles = listOf(server), activeProfileId = server.id,
            assignments = mapOf("org.example.a" to server.id, "org.example.b" to server.id),
        )
        assertEquals(RoutingCounter(1, 1), settings.routingCounter())
        assertEquals("MIGA-1", routingLabel(settings).title)
        assertEquals("Основной сервер", routingLabel(settings).detail)
    }

    @Test fun fullVpnModeIgnoresTheCounterLabel() {
        val a = profile("A")
        val b = profile("B")
        val settings = SavedSettings(
            profiles = listOf(a, b), activeProfileId = a.id,
            assignments = mapOf("org.example.a" to a.id, "org.example.b" to b.id),
            full = FullPreferences(enabled = true, profileId = b.id),
        )
        assertEquals("B", routingLabel(settings).title)
        assertEquals("Основной сервер", routingLabel(settings).detail)
    }
}
