package org.miga.android

import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Test
import java.util.UUID

class MIGA32Test {
    private class Store : SettingsStore {
        var value: String? = null
        var full = FullPreferences()
        override suspend fun read() = StoredSettings(value, full)
        override suspend fun write(document: String, full: FullPreferences) {
            value = document
            this.full = full
        }
    }

    private class Secrets : SecretStore {
        val values = mutableMapOf<String, InvitationSecret>()
        override suspend fun put(ref: String, keys: InvitationSecret) { values[ref] = keys }
        override suspend fun get(ref: String) = values[ref] ?: throw SecretUnavailable()
        override suspend fun delete(ref: String) { values.remove(ref) }
    }

    @Test fun renameIsImmediateMetadataWhileRunningAndKeepsNetworkDraft() = runBlocking {
        val store = Store()
        val secrets = Secrets()
        var running = false
        val persistent = SettingsRepository(store, secrets) { running }
        val profile = persistent.saveProfile(null, "Старое", "8.8.8.8", "12000", "12000",
            InvitationSecret(testInvitation())).profiles.single()
        running = true
        val editor = SettingsEditor(secrets)
        editor.load(store.read())
        val draft = SettingsRepository(editor, editor) { false }
        draft.setProtocolLimit(ProtocolLimit.V30)
        assertTrue("protocol limit must be a network draft", editor.networkChanged)

        val renamed = persistent.renameProfile(profile.id, "Новое", profile.address)
        editor.renameSavedProfile(profile.id, renamed.profiles.single().name)
        val persisted = SettingsRepository(Store().also { it.value = store.value }, secrets) { false }.load()
        assertEquals("Новое", persisted.profiles.single().name)
        assertTrue("immediate rename lost the network draft", editor.networkChanged)
        assertTrue(editor.hasChanges)

        editor.discard()
        val afterDiscard = editor.read().decode()
        assertEquals("Новое", afterDiscard.profiles.single().name)
        assertEquals(ProtocolLimit.Automatic, afterDiscard.protocolLimit)
        assertFalse(editor.networkChanged)
    }

    @Test fun nameAndThemeAreNotNetworkPending() = runBlocking {
        val store = Store()
        val secrets = Secrets()
        val persistent = SettingsRepository(store, secrets) { false }
        val profile = persistent.saveProfile(null, "Имя", "8.8.8.8", "12000", "12000",
            InvitationSecret(testInvitation())).profiles.single()
        val editor = SettingsEditor(secrets)
        editor.load(store.read())
        val draft = SettingsRepository(editor, editor) { false }
        draft.renameProfile(profile.id, "Другое", profile.address)
        editor.selectTheme(ThemeChoice.DARK)
        assertTrue("legacy full diff should still see metadata", editor.hasChanges)
        assertFalse("metadata must not gate Apply", editor.networkChanged)
    }

    @Test fun protocolLimitStaysDraftUntilApplyAndCanBeDiscarded() = runBlocking {
        val store = Store()
        val secrets = Secrets()
        val persistent = SettingsRepository(store, secrets) { false }
        persistent.saveProfile(null, "A", "8.8.8.8", "12000", "12000", InvitationSecret(testInvitation()))
        val before = store.value
        val editor = SettingsEditor(secrets)
        editor.load(store.read())
        val draft = SettingsRepository(editor, editor) { false }
        draft.setProtocolLimit(ProtocolLimit.V30)
        assertTrue(editor.networkChanged)
        assertEquals(ProtocolLimit.Automatic, SettingsCodec.decode(store.value).protocolLimit)
        assertEquals(before, store.value)
        editor.discard()
        assertFalse(editor.networkChanged)
        assertEquals(ProtocolLimit.Automatic, editor.read().decode().protocolLimit)
    }

    @Test fun applyActionStateHasOneLabelAndHonestErrorOrSavedState() {
        assertEquals(ApplyActionKind.HIDDEN, applyActionState(false, false, false, false).kind)
        val draft = applyActionState(true, false, false, false)
        assertEquals("Применить изменения", draft.label)
        assertTrue(draft.enabled)
        assertEquals("Применяем…", applyActionState(true, false, true, false).label)
        assertFalse(applyActionState(true, false, true, false).enabled)
        val retry = applyActionState(true, false, false, true)
        assertEquals(ApplyActionKind.RETRY, retry.kind)
        assertEquals("Повторить", retry.label)
        assertTrue(retry.status.contains("Черновик сохранён"))
        val saved = applyActionState(false, true, false, true)
        assertEquals("Применить сохранённое", saved.label)
        assertEquals(ApplyActionKind.APPLY_SAVED, saved.kind)
        assertFalse(saved.status.contains("Черновик"))
    }

    @Test fun appliedLagIgnoresNamesButSeesProtocolAndRoutes() = runBlocking {
        val store = Store()
        val secrets = Secrets()
        val repository = SettingsRepository(store, secrets) { false }
        val profile = repository.saveProfile(null, "A", "8.8.8.8", "12000", "12000",
            InvitationSecret(testInvitation())).profiles.single()
        val base = repository.load()
        assertTrue(sameAppliedNetwork(base, base.copy(profiles = base.profiles.map {
            if (it.id == profile.id) it.copy(name = "Новое имя") else it
        })))
        assertFalse(sameAppliedNetwork(base, base.copy(protocolLimit = ProtocolLimit.V30)))
        assertFalse(sameAppliedNetwork(base, base.copy(dnsProfileId = profile.id)))
        assertFalse(sameAppliedNetwork(base, base.copy(activeProfileId = null)))
        assertFalse(sameAppliedNetwork(base, base.copy(captureMode = CaptureMode.PUBLIC_IPV4_RULES)))
        val withRule = base.copy(assignments = mapOf("org.example.app" to profile.id))
        assertFalse(sameAppliedNetwork(base, withRule))
    }

    @Test fun ruleOrPrimaryServerCannotBeDisabledAndLegacySnapshotRejectsInactiveRuleTarget() = runBlocking {
        val store = Store()
        val repository = SettingsRepository(store, Secrets()) { false }
        val a = repository.saveProfile(null, "A", "8.8.8.8", "12000", "12000", InvitationSecret(testInvitation())).profiles.single()
        val b = repository.saveProfile(null, "B", "9.9.9.9", "12000", "12000",
            InvitationSecret(testInvitation("9.9.9.9"))).profiles.single { it.name == "B" }
        repository.editRules(b.id, RouteTab.DOMAINS, setOf("work.example"), true)
        val before = repository.load()
        assertThrows(IllegalArgumentException::class.java) { runBlocking { repository.setServerEnabled(b.id, false) } }
        assertEquals(before, repository.load())
        repository.setFullProfile(a.id)
        repository.setFullMode(true)
        assertThrows(IllegalArgumentException::class.java) { runBlocking { repository.setServerEnabled(a.id, false) } }
        assertEquals(true, repository.load().profiles.single { it.id == a.id }.enabled)

        // Legacy/injected invalid state: a rule points to a disabled profile.
        val invalid = before.copy(profiles = before.profiles.map { if (it.id == b.id) it.copy(enabled = false) else it })
        assertThrows(IllegalArgumentException::class.java) {
            runBlocking { repository.snapshot(emptySet(), true, invalid) }
        }
        Unit
    }

    @Test fun removalPlanIsFailClosedOverDraftAppliedAndLiveUse() {
        val a = ServerProfile(UUID.randomUUID().toString(), "A", "8.8.8.8", 12000, 12000, UUID.randomUUID().toString())
        val b = ServerProfile(UUID.randomUUID().toString(), "B", "9.9.9.9", 12000, 12000, UUID.randomUUID().toString(), enabled = false)
        val base = SavedSettings(profiles = listOf(a, b), activeProfileId = a.id, full = FullPreferences(true, a.id))
        assertTrue(analyzeRemoveProfile(b.id, base, base, liveUsesProfile = false, administers = false).isNeutral)
        // VPN off: VpnState.applied is null when the tunnel is stopped. That is a valid fact
        // (no live session), so an unused reserved profile is still neutral and deleted at once.
        assertTrue(analyzeRemoveProfile(b.id, base, null, liveUsesProfile = false, administers = false).isNeutral)
        assertFalse("a live service using the profile is never neutral", analyzeRemoveProfile(b.id, base, null, liveUsesProfile = true, administers = false).isNeutral)
        assertFalse(analyzeRemoveProfile(b.id, base, base, liveUsesProfile = true, administers = false).isNeutral)
        val withRule = base.copy(domainRules = listOf(SavedDomainRule(UUID.randomUUID().toString(), b.id, "work.example")))
        assertFalse(analyzeRemoveProfile(b.id, withRule, base, false, false).isNeutral)
        assertFalse(analyzeRemoveProfile(b.id, base, withRule, false, false).isNeutral)
        val primary = base.copy(full = FullPreferences(true, b.id), profiles = listOf(a, b.copy(enabled = true)))
        assertFalse(analyzeRemoveProfile(b.id, primary, primary, false, false).isNeutral)
        val admin = analyzeRemoveProfile(b.id, base.copy(profiles = listOf(a, b.copy(hiddenFromRoutes = true))), base, false, true)
        assertTrue(admin.isNeutral && admin.adminOnly)
        Unit
    }

    @Test fun pendingSummaryIncludesWarmupAndShowsProtocolDraft() {
        val base = SavedSettings()
        assertTrue(pendingSummary(base, base, warmupDraft = true).any { it.contains("UDP-пути") })
        assertTrue(pendingSummary(base, base.copy(protocolLimit = ProtocolLimit.V30), false).any { it.contains("Протокол VPN") })
        assertTrue(pendingSummary(base, base, warmupDraft = false).isEmpty())
    }

    private class Draft(val editor: SettingsEditor, val repo: SettingsRepository, val store: Store, val a: ServerProfile, val b: ServerProfile)

    private suspend fun activationDraft(): Draft {
        val store = Store()
        val secrets = Secrets()
        val persistent = SettingsRepository(store, secrets) { false }
        val a = persistent.saveProfile(null, "A", "8.8.8.8", "12000", "12000", InvitationSecret(testInvitation())).profiles.single()
        persistent.saveProfile(null, "B", "9.9.9.9", "12000", "12000", InvitationSecret(testInvitation("9.9.9.9")))
        val base = persistent.load()
        val b = base.profiles.single { it.name == "B" }
        if (b.enabled) persistent.setServerEnabled(b.id, false)
        persistent.configureRouting(a.id, true)
        val editor = SettingsEditor(secrets)
        editor.load(store.read())
        return Draft(editor, SettingsRepository(editor, editor) { false }, store, a, b)
    }

    @Test fun activationReasonsRuleThenPrimaryThenManualVetoFollowV4() = runBlocking {
        // AC-F1: rule on inactive reserve auto-enables it; choosing it main keeps it enabled
        // after the rule is removed (PRIMARY remains).
        val one = activationDraft()
        one.repo.editRules(one.b.id, RouteTab.DOMAINS, setOf("work.example"), true)
        assertTrue("RULE did not enable the reserve in the draft", one.repo.load().profiles.single { it.id == one.b.id }.enabled)
        one.repo.configureRouting(one.b.id, true)
        one.repo.editRules(one.b.id, RouteTab.DOMAINS, setOf("work.example"), false)
        assertTrue("PRIMARY was lost after removing the rule", one.repo.load().profiles.single { it.id == one.b.id }.enabled)
        assertEquals(one.b.id, one.repo.load().full.profileId)

        // AC-F2: choosing the reserve main then returning to the previous main removes only
        // the automatic part; the draft is clean again.
        val two = activationDraft()
        two.repo.configureRouting(two.b.id, true)
        assertTrue("PRIMARY did not enable the reserve", two.repo.load().profiles.single { it.id == two.b.id }.enabled)
        two.repo.configureRouting(two.a.id, true)
        val back = two.repo.load()
        assertFalse("returning to the previous primary left the reserve enabled", back.profiles.single { it.id == two.b.id }.enabled)
        assertFalse("returning to the original state left a network draft", two.editor.networkChanged)

        // AC-F3: manual enable survives rule removal; manual off is a veto automation cannot overcome.
        val three = activationDraft()
        three.repo.setServerEnabled(three.b.id, true)
        assertTrue(three.repo.load().profiles.single { it.id == three.b.id }.enabled)
        three.repo.editRules(three.b.id, RouteTab.DOMAINS, setOf("work.example"), true)
        three.repo.editRules(three.b.id, RouteTab.DOMAINS, setOf("work.example"), false)
        assertTrue("manual activation did not survive removing the last rule",
            three.repo.load().profiles.single { it.id == three.b.id }.enabled)
        three.repo.setServerEnabled(three.b.id, false)
        assertFalse(three.repo.load().profiles.single { it.id == three.b.id }.enabled)
        val vetoState = three.repo.load()
        // Manual-off veto is fail-closed: adding a rule or choosing the server primary is
        // rejected (with a message to enable it explicitly) and the draft does not change.
        val vetoRule = assertThrows(IllegalArgumentException::class.java) {
            runBlocking { three.repo.editRules(three.b.id, RouteTab.DOMAINS, setOf("veto.example"), true) }
        }
        assertTrue(vetoRule.message.orEmpty().contains("вручную"))
        assertThrows(IllegalArgumentException::class.java) {
            runBlocking { three.repo.configureRouting(three.b.id, true) }
        }
        assertEquals(vetoState, three.repo.load())
        assertFalse(three.repo.load().profiles.single { it.id == three.b.id }.enabled)
        // Explicit enable clears the veto, after which a rule is allowed again.
        three.repo.setServerEnabled(three.b.id, true)
        three.repo.editRules(three.b.id, RouteTab.DOMAINS, setOf("veto.example"), true)
        assertTrue(three.repo.load().profiles.single { it.id == three.b.id }.enabled)
        three.repo.editRules(three.b.id, RouteTab.DOMAINS, setOf("veto.example"), false)
        assertTrue(three.repo.load().domainRules.none { it.pattern == "veto.example" })
        assertTrue("manual enable after the veto is a real draft change",
            three.repo.load().profiles.single { it.id == three.b.id }.enabled)

        // AC-F4: several rules keep the server active until the last one disappears.
        val four = activationDraft()
        four.repo.editRules(four.b.id, RouteTab.DOMAINS, setOf("one.example"), true)
        four.repo.editRules(four.b.id, RouteTab.DOMAINS, setOf("two.example"), true)
        assertTrue(four.repo.load().profiles.single { it.id == four.b.id }.enabled)
        four.repo.editRules(four.b.id, RouteTab.DOMAINS, setOf("one.example"), false)
        assertTrue("removing one of two rules deactivated the reserve",
            four.repo.load().profiles.single { it.id == four.b.id }.enabled)
        four.repo.editRules(four.b.id, RouteTab.DOMAINS, setOf("two.example"), false)
        assertFalse("removing the last rule did not collapse the automatic activation",
            four.repo.load().profiles.single { it.id == four.b.id }.enabled)
        assertFalse("collapsing automatic activation did not clear the draft", four.editor.networkChanged)
    }
}
