package org.miga.android

import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.IOException
import java.util.UUID

/**
 * MIGA-32 §3.4: a confirmed package import writes its access part (invitations / replaced
 * credentials) durably and neutrally, while the package network stays a separate draft.
 */
class MIGA32PackageAccessTest {
    private class Store : SettingsStore {
        var value: String? = null
        var full = FullPreferences()
        var failWrites = 0
        override suspend fun read() = StoredSettings(value, full)
        override suspend fun write(document: String, full: FullPreferences) {
            if (failWrites > 0) {
                failWrites--
                throw IOException("storage failure")
            }
            value = document
            this.full = full
        }
    }

    private class Secrets : SecretStore {
        val values = mutableMapOf<String, InvitationSecret>()
        override suspend fun put(ref: String, keys: InvitationSecret) {
            require(ref !in values) { "duplicate secret reference" }
            values[ref] = keys
        }
        override suspend fun get(ref: String) = values[ref] ?: throw SecretUnavailable()
        override suspend fun delete(ref: String) { values.remove(ref) }
    }

    private class Journal : AccessJournalStore {
        val entries = linkedMapOf<String, AccessJournalEntry>()
        override fun readAll(): List<AccessJournalEntry> = entries.values.toList()
        override fun save(entry: AccessJournalEntry) { entries[entry.operationId] = entry }
        override fun remove(operationId: String) { entries.remove(operationId) }
    }

    private class Fixture {
        val store = Store()
        val secrets = Secrets()
        val journal = Journal()
        val persistent = SettingsRepository(store, secrets) { false }
        val editor = SettingsEditor(secrets)
        val access = AccessOperations(persistent, journal)
        val draft: SettingsRepository get() = SettingsRepository(editor, editor) { false }
    }

    private suspend fun seeded(): Fixture {
        val fixture = Fixture()
        val a = fixture.persistent.saveProfile(null, "A", "8.8.8.8", "12000", "12000",
            InvitationSecret(testInvitation())).profiles.single()
        fixture.persistent.configureRouting(a.id, true)
        fixture.editor.load(fixture.store.read())
        return fixture
    }

    /** Distinct server key/client id per host: package auto-targeting matches access by identity. */
    private fun invitation(host: String, first: Int = 12000, last: Int = first): String {
        fun b(bytes: ByteArray) = java.util.Base64.getUrlEncoder().withoutPadding().encodeToString(bytes)
        val seed = (host.hashCode() and 0xFF).coerceAtLeast(1)
        val key = b(ByteArray(32) { ((it * 7 + seed) and 0xFF).toByte() })
        val id = b(ByteArray(16) { ((it * 5 + seed + 17) and 0xFF).toByte() })
        val json = """{"v":2,"host":"$host","ports":[$first,$last],"server_key":"$key","server_secret":"$key","client_id":"$id","client_secret":"$key"}"""
        return "miga2:" + b(json.toByteArray())
    }

    private fun row(name: String, host: String, invitation: String? , domains: List<String> = emptyList(),
                    id: String = UUID.randomUUID().toString()) =
        SharedServer(id, name, host, 12000, 12000, emptyList(), emptyList(), domains, invitation)

    private fun pack(vararg rows: SharedServer, routing: SharedRouting? = null) =
        UserPackage(rows.toList(), "android", routing)

    /** Mirrors MigaViewModel.previewPackage: draft preview normalised by routingDefaults. */
    private suspend fun preview(fixture: Fixture, pack: UserPackage, replace: Boolean = false,
                                routing: Boolean = false, targets: Map<String, ImportTarget>? = null): PackagePreview {
        val p = fixture.draft.previewPackage(pack, replace, routing, targets)
        return PackagePreview(p.before, routingDefaults(p.after), p.changes, p.secrets, p.replacedRefs)
    }

    @Test fun simpleInvitationRetriesTheSameCredentialAfterFailedSettingsWrite() = runBlocking {
        val fixture = seeded()
        val originalDocument = fixture.store.value
        val (original, targets) = fixture.persistent.readInvitationState()
        val qr = parseServerQr(invitation("9.9.9.9"))
        val input = ImportInvitation("B", qr, InvitationOrigin.ADMINISTRATION)
        val plan = planInvitation(input, qr, original, targets, emptySet(), null)
        assertTrue(plan.vpn)
        assertFalse(plan.admin)
        assertEquals(originalDocument, fixture.store.value)
        val ref = UUID.randomUUID().toString()
        fixture.store.failWrites = 1
        assertTrue(runCatching { fixture.persistent.commitInvitation(plan, qr, ref) }.exceptionOrNull() is IOException)
        assertEquals(originalDocument, fixture.store.value)
        val saved = fixture.persistent.commitInvitation(plan, qr, ref).settings
        val added = saved.profiles.single { it.secretRef == ref }
        assertFalse(added.hiddenFromRoutes)
        assertFalse(added.enabled)
        assertEquals(original.full, saved.full)
        assertEquals(original.profiles, saved.profiles - added)
        assertEquals(2, fixture.secrets.values.size)
        val (reopened, reopenedTargets, identical) = SettingsRepository(fixture.store, fixture.secrets) { false }
            .readInvitationPlanState(qr)
        assertTrue(planInvitation(input, qr, reopened, reopenedTargets, emptySet(), null, identical).empty)
    }

    @Test fun vpnReplacementKeepsOldEndpointAndSecretThroughDiscardAndRestartUntilApply() = runBlocking {
        val fixture = seeded()
        val old = fixture.editor.original.profiles.single()
        val originalSecret = fixture.secrets.get(old.secretRef)
        val fields = invitationFields(originalSecret.invitation)
            .put("ports", org.json.JSONArray().put(12001).put(12001))
            .put("client_secret", java.util.Base64.getUrlEncoder().withoutPadding().encodeToString(ByteArray(32) { 6 }))
        val qr = parseServerQr("miga2:" + java.util.Base64.getUrlEncoder().withoutPadding()
            .encodeToString(fields.toString().encodeToByteArray()))
        val input = ImportInvitation("VPS", qr, InvitationOrigin.REPLACEMENT, old.id)
        val (saved, targets, identical) = fixture.persistent.readInvitationPlanState(qr)
        assertEquals(targets.getValue(old.id).clientId, qr.clientId)
        assertTrue(identical.isEmpty())
        val plan = planInvitation(input, qr, saved, targets, emptySet(), old.id, identical)
        assertTrue(plan.deferredVpnReplacement)
        fixture.editor.stageVpnReplacement(old, qr)
        assertEquals(old, fixture.persistent.load().profiles.single())
        assertEquals(originalSecret, fixture.secrets.get(old.secretRef))
        val restarted = SettingsEditor(fixture.secrets)
        restarted.load(fixture.store.read())
        assertEquals(old, restarted.original.profiles.single())
        fixture.editor.discard()
        assertEquals(old, fixture.editor.draftSettings.profiles.single())
        val draft = fixture.editor.stageVpnReplacement(old, qr)
        fixture.persistent.applyPackage(fixture.editor.changes(), allowDuringSession = true,
            draft = fixture.editor.read(), expectedRouting = fixture.editor.originalRouting)
        val updated = fixture.persistent.load().profiles.single()
        assertEquals(old.id, updated.id)
        assertEquals(12001, updated.firstPort)
        assertEquals(draft.profiles.single(), updated)
        assertEquals(InvitationSecret(qr.invitation), fixture.secrets.get(updated.secretRef))
        assertFalse(fixture.secrets.values.containsKey(old.secretRef))
    }

    @Test fun emptyProfileCannotProveAnImportedBoundCredential() = runBlocking {
        val fixture = Fixture()
        val fields = invitationFields(invitation("8.8.8.8"))
        fields.put("client_id", java.util.Base64.getUrlEncoder().withoutPadding()
            .encodeToString("MIGA170123456789".encodeToByteArray()))
        fun candidate() = parseServerQr("miga2:" + java.util.Base64.getUrlEncoder().withoutPadding()
            .encodeToString(fields.toString().encodeToByteArray()))
        val bound = candidate()
        val id = UUID.randomUUID().toString()
        val empty = ServerProfile(id, "VPS", bound.address, bound.firstPort, bound.lastPort, id,
            requiresInvitation = true, enabled = false)
        fixture.store.write(SettingsCodec.encode(SavedSettings(profiles = listOf(empty))), FullPreferences())
        assertTrue(runCatching { fixture.persistent.readInvitationState(bound) }.exceptionOrNull() is UnverifiedBoundInvitation)
        assertTrue(fixture.secrets.values.isEmpty())
        fixture.secrets.put(id, InvitationSecret(bound.invitation))
        fixture.store.write(SettingsCodec.encode(SavedSettings(profiles = listOf(empty.copy(requiresInvitation = false)))), FullPreferences())
        assertEquals(id, fixture.persistent.readInvitationState(bound).second.values.single().profileId)
        fields.put("client_secret", java.util.Base64.getUrlEncoder().withoutPadding().encodeToString(ByteArray(32) { 7 }))
        val reason = runCatching { fixture.persistent.readInvitationState(candidate()) }.exceptionOrNull()
        assertTrue(reason is UnverifiedBoundInvitation)
        assertEquals("Этот доступ не подтверждён на данном устройстве. Запросите новое одноразовое приглашение.", reason?.message)
    }

    @Test fun packageInvitationWithoutNetworkIsDurableNeutralAndRepeatIsIdempotent() = runBlocking {
        val fixture = seeded()
        val source = row("B", "9.9.9.9", invitation("9.9.9.9"))
        val preview = preview(fixture, pack(source))
        assertTrue("package preview must contain the new invitation", preview.secrets.isNotEmpty())

        val updated = fixture.access.applyPackage(fixture.editor, preview)
        val committed = fixture.store.read().decode()
        val b = committed.profiles.single { it.name == "B" }
        assertFalse("new durable access must stay inactive", b.enabled)
        assertFalse(b.requiresInvitation)
        assertEquals("primary must not move", fixture.editor.original.full.profileId, committed.full.profileId)
        assertTrue("a neutral package access leaves no network draft", !fixture.editor.networkChanged)
        assertTrue(pendingSummary(fixture.editor.original, updated, false).isEmpty())
        assertEquals(1, committed.profiles.count { it.name == "B" })
        assertEquals(2, fixture.secrets.values.size)

        val raw = fixture.journal.readAll().joinToString("\n") { it.encode() }
        assertTrue("journal must close the package operation", raw.contains("COMPLETED"))
        assertFalse("journal must not leak an invitation", raw.contains("miga2:"))
        assertFalse("journal must not contain the invitation field", raw.contains("client_secret"))

        // Reopen: durable access is present without any import; no draft/pending appears.
        val reopened = SettingsEditor(fixture.secrets)
        reopened.load(fixture.store.read())
        assertTrue(reopened.read().decode().profiles.any { it.id == b.id && !it.enabled && !it.requiresInvitation })
        assertFalse(reopened.networkChanged)
        assertTrue(pendingSummary(reopened.original, reopened.read().decode(), false).isEmpty())

        // Repeating the same package: the existing profile is the target, no new access is created.
        val again = preview(fixture, pack(source), targets = mapOf(source.id to ImportTarget.Local(b.id)))
        assertTrue("repeat package must not produce a new credential", again.secrets.isEmpty())
        fixture.access.applyPackage(fixture.editor, again)
        assertEquals(2, fixture.store.read().decode().profiles.size)
        assertEquals(2, fixture.secrets.values.size)
        assertEquals(committed, fixture.store.read().decode())
    }

    @Test fun packageInvitationAndRulesCommitAccessButKeepOnlyNetworkInDraft() = runBlocking {
        val fixture = seeded()
        val source = row("B", "9.9.9.9", invitation("9.9.9.9"), domains = listOf("work.example"))
        val preview = preview(fixture, pack(source))
        val updated = fixture.access.applyPackage(fixture.editor, preview)
        val committed = fixture.store.read().decode()
        val b = committed.profiles.single { it.name == "B" }
        assertFalse(b.enabled)
        assertFalse(b.requiresInvitation)
        assertTrue("rules of the package must not be persisted by the access commit", committed.domainRules.isEmpty())

        val draft = fixture.editor.read().decode()
        assertTrue("package rules stay a network draft", draft.domainRules.any { it.profileId == b.id && it.pattern == "work.example" })
        assertTrue(fixture.editor.networkChanged)
        assertTrue(pendingSummary(fixture.editor.original, draft, false).isNotEmpty())
        // Only the network (rule/routing/activity) is pending; access already committed.
        assertFalse(updated.domainRules.isEmpty())

        // Failed Apply: draft and access both stay, P still has no rule.
        val changes = fixture.editor.changes()
        fixture.store.failWrites = 1
        var failed = false
        try {
            fixture.persistent.applyPackage(changes, allowDuringSession = true, draft = fixture.editor.read(),
                expectedRouting = fixture.editor.originalRouting)
        } catch (_: IOException) {
            failed = true
        }
        assertTrue(failed)
        assertTrue(fixture.editor.networkChanged)
        assertTrue(fixture.store.read().decode().domainRules.isEmpty())
        assertEquals(b.id, fixture.store.read().decode().profiles.single { it.name == "B" }.id)
        assertFalse(fixture.store.read().decode().profiles.single { it.name == "B" }.enabled)

        // Retry commits the network delta; the access was not repeated or lost.
        fixture.persistent.applyPackage(changes, allowDuringSession = true, draft = fixture.editor.read(),
            expectedRouting = fixture.editor.originalRouting)
        fixture.editor.load(fixture.editor.read())
        val applied = fixture.store.read().decode()
        assertEquals(1, applied.domainRules.count { it.profileId == b.id })
        assertTrue(applied.profiles.single { it.id == b.id }.enabled)
        assertTrue(pendingSummary(fixture.editor.original, fixture.editor.read().decode(), false).isEmpty())
        assertFalse(fixture.editor.networkChanged)
        assertEquals(2, fixture.secrets.values.size)

        // Reopen: applied network + durable access are both present.
        val reopened = SettingsEditor(fixture.secrets)
        reopened.load(fixture.store.read())
        assertTrue(reopened.read().decode().domainRules.any { it.profileId == b.id })
        assertTrue(reopened.read().decode().profiles.single { it.id == b.id }.enabled)
    }

    @Test fun packageAccessSurvivesDiscardBeforeApply() = runBlocking {
        val fixture = seeded()
        val source = row("B", "9.9.9.9", invitation("9.9.9.9"), domains = listOf("work.example"))
        val preview = preview(fixture, pack(source))
        fixture.access.applyPackage(fixture.editor, preview)
        val committed = fixture.store.read().decode()
        val b = committed.profiles.single { it.name == "B" }
        fixture.editor.discard()
        assertFalse(fixture.editor.networkChanged)
        val afterDiscard = fixture.editor.read().decode()
        assertTrue(afterDiscard.domainRules.isEmpty())
        assertTrue(afterDiscard.profiles.any { it.id == b.id && !it.enabled && !it.requiresInvitation })
        assertTrue(pendingSummary(fixture.editor.original, afterDiscard, false).isEmpty())
        assertTrue(fixture.store.read().decode().profiles.any { it.id == b.id })
    }

    @Test fun failedPackageAccessCommitLeavesNothingAndCanBeRetried() = runBlocking {
        val fixture = seeded()
        val source = row("B", "9.9.9.9", invitation("9.9.9.9"))
        val preview = preview(fixture, pack(source))
        val secretsBefore = fixture.secrets.values.size
        val storeBefore = fixture.store.value
        fixture.store.failWrites = 1
        var failed = false
        try {
            fixture.access.applyPackage(fixture.editor, preview)
        } catch (_: IOException) {
            failed = true
        }
        assertTrue(failed)
        assertEquals("failed access commit must not change settings", storeBefore, fixture.store.value)
        assertEquals("failed access commit must not leak a credential", secretsBefore, fixture.secrets.values.size)
        assertFalse(fixture.editor.networkChanged)
        assertTrue(fixture.journal.readAll().any { it.state == AccessJournalState.FAILED })

        // The same preview can be retried: the access is persisted once, still neutral.
        fixture.access.applyPackage(fixture.editor, preview)
        val committed = fixture.store.read().decode()
        assertTrue(committed.profiles.any { it.name == "B" && !it.enabled && !it.requiresInvitation })
        assertFalse(fixture.editor.networkChanged)
        assertEquals(1, committed.profiles.count { it.name == "B" })
        assertEquals(secretsBefore + 1, fixture.secrets.values.size)
    }

    @Test fun packageInvitationReplacesPlaceholderDurablyAndNeutrally() = runBlocking {
        val fixture = Fixture()
        val a = fixture.persistent.saveProfile(null, "A", "8.8.8.8", "12000", "12000",
            InvitationSecret(testInvitation())).profiles.single()
        fixture.persistent.configureRouting(a.id, true)
        val base = fixture.store.read().decode()
        val placeholder = ServerProfile(UUID.randomUUID().toString(), "P", "9.9.9.9", 12000, 12000,
            UUID.randomUUID().toString(), requiresInvitation = true)
        fixture.store.value = SettingsCodec.encode(base.copy(profiles = base.profiles + placeholder))
        fixture.editor.load(fixture.store.read())

        val source = row("P", "9.9.9.9", invitation("9.9.9.9"), id = placeholder.id)
        val preview = preview(fixture, pack(source))
        assertTrue(preview.secrets.isNotEmpty())
        fixture.access.applyPackage(fixture.editor, preview)
        val committed = fixture.store.read().decode()
        val p = committed.profiles.single { it.id == placeholder.id }
        assertFalse(p.requiresInvitation)
        assertFalse("a placeholder replacement must not silently activate the network", p.enabled)
        assertNotNull(fixture.secrets.values[p.secretRef])
        assertFalse(fixture.editor.networkChanged)
        assertTrue(pendingSummary(fixture.editor.original, fixture.editor.read().decode(), false).isEmpty())
    }

    @Test fun packageWithoutInvitationKeepsDraftOnlyPath() = runBlocking {
        val fixture = seeded()
        val a = fixture.editor.original.profiles.single()
        // A routes-only package row for the existing server: no invitation, only network delta.
        val source = SharedServer(UUID.randomUUID().toString(), "A", a.address, a.firstPort, a.lastPort,
            emptyList(), emptyList(), listOf("draft.example"), null, routesOnly = true)
        val preview = preview(fixture, pack(source, routing = SharedRouting(a.id, split = true)),
            targets = mapOf(source.id to ImportTarget.Local(a.id)))
        assertTrue(preview.secrets.isEmpty())
        val before = fixture.store.value
        fixture.access.applyPackage(fixture.editor, preview)
        assertEquals("a package without access must not write persisted settings", before, fixture.store.value)
        assertTrue(fixture.editor.networkChanged)
        assertTrue(fixture.editor.read().decode().domainRules.any { it.pattern == "draft.example" })
        assertTrue(fixture.journal.readAll().isEmpty())
        fixture.editor.discard()
        assertFalse(fixture.editor.networkChanged)
        assertTrue(fixture.editor.read().decode().domainRules.isEmpty())
    }
}
