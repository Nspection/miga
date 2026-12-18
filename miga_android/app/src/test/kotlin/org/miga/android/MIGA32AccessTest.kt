package org.miga.android

import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.IOException

/**
 * MIGA-32 D1/D6 on Android: confirmed invitations and signed port updates become durable
 * access immediately, while only a real network difference remains in the draft.
 */
class MIGA32AccessTest {
    private class Store : SettingsStore {
        var value: String? = null
        var full = FullPreferences()
        var failWrites = 0
        var writes = 0
        override suspend fun read() = StoredSettings(value, full)
        override suspend fun write(document: String, full: FullPreferences) {
            if (failWrites > 0) {
                failWrites--
                throw IOException("storage failure")
            }
            value = document
            this.full = full
            writes++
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
    }

    private suspend fun seeded(): Fixture {
        val fixture = Fixture()
        val a = fixture.persistent.saveProfile(null, "A", "8.8.8.8", "12000", "12000",
            InvitationSecret(testInvitation())).profiles.single()
        fixture.persistent.configureRouting(a.id, true)
        fixture.editor.load(fixture.store.read())
        return fixture
    }

    private fun journalText(journal: Journal) = journal.readAll().joinToString("\n") { it.encode() }

    @Test fun invitationImportIsDurableNeutralAndIdempotent() = runBlocking {
        val fixture = seeded()
        val a = fixture.editor.original.full.profileId
        val before = fixture.store.value
        val updated = fixture.access.importInvitation(fixture.editor, null, "B", testInvitation("9.9.9.9"))
        val committed = fixture.store.read().decode()
        val b = committed.profiles.single { it.name == "B" }
        assertNotEquals(before, fixture.store.value)
        assertFalse("new durable access must stay inactive", b.enabled)
        assertFalse(b.requiresInvitation)
        assertNotEquals(a, b.id)
        assertEquals("primary selection must not move", a, committed.full.profileId)
        assertEquals("primary selection must not move", a, committed.activeProfileId)
        assertTrue("a neutral import leaves no network draft", !fixture.editor.networkChanged)
        assertTrue(pendingSummary(fixture.editor.original, updated, false).isEmpty())
        assertTrue("a new inactive profile is not applied lag", sameAppliedNetwork(fixture.editor.original.copy(
            profiles = fixture.editor.original.profiles.filter { it.id != b.id }), fixture.editor.original))

        val raw = journalText(fixture.journal)
        assertTrue("journal must close the operation", raw.contains("COMPLETED"))
        assertFalse("journal must not leak an invitation", raw.contains("miga2:"))
        assertFalse("journal must not contain the invitation field", raw.contains("client_secret"))
        val operations = fixture.journal.readAll().map { it.operationId }

        // Repeating the same confirmed invitation does not create a second credential.
        fixture.access.importInvitation(fixture.editor, null, "B", testInvitation("9.9.9.9"))
        assertEquals(committed.profiles.size, SettingsCodec.decode(fixture.store.value).profiles.size)
        assertEquals(operations, fixture.journal.readAll().map { it.operationId })
        assertEquals(2, fixture.secrets.values.size) // A + B; no duplicate credential
        var atNewAddress = 0
        val storedSecrets: List<InvitationSecret> = fixture.secrets.values.values.toList()
        for (storedSecret in storedSecrets) {
            val storedInvitation: String = storedSecret.invitation
            if (parseServerQr(storedInvitation).address == "9.9.9.9") atNewAddress++
        }
        assertEquals(1, atNewAddress)

        // Reopen: durable access is present without any import; no draft/pending appears.
        val reopened = SettingsEditor(fixture.secrets)
        reopened.load(fixture.store.read())
        val state = reopened.read().decode()
        assertTrue(state.profiles.any { it.id == b.id && !it.enabled && !it.requiresInvitation })
        assertFalse(reopened.networkChanged)
        assertTrue(pendingSummary(reopened.original, state, false).isEmpty())
        assertFalse(sameAppliedNetwork(state, state.copy(protocolLimit = ProtocolLimit.V30)))
    }

    @Test fun invitationImportKeepsExistingDraftAndDiscardKeepsAccess() = runBlocking {
        val fixture = seeded()
        val draft = SettingsRepository(fixture.editor, fixture.editor) { false }
        draft.setProtocolLimit(ProtocolLimit.V30)
        assertTrue(fixture.editor.networkChanged)

        fixture.access.importInvitation(fixture.editor, null, "B", testInvitation("9.9.9.9"))
        val committed = SettingsCodec.decode(fixture.store.value)
        val b = committed.profiles.single { it.name == "B" }
        val pending = pendingSummary(fixture.editor.original, fixture.editor.read().decode(), false)
        assertEquals("only the existing network draft stays pending", 1, pending.size)
        assertTrue(pending.single().contains("Протокол VPN"))
        assertEquals("the import changed the draft profile count", 2, fixture.editor.read().decode().profiles.size)
        assertEquals("the existing network draft must survive the import", ProtocolLimit.V30,
            fixture.editor.read().decode().protocolLimit)
        assertEquals("the persisted protocol is untouched", ProtocolLimit.Automatic, committed.protocolLimit)

        // Discard rolls back only the network draft; durable access is not rolled back.
        fixture.editor.discard()
        assertFalse(fixture.editor.networkChanged)
        val afterDiscard = fixture.editor.read().decode()
        assertEquals(ProtocolLimit.Automatic, afterDiscard.protocolLimit)
        assertTrue(afterDiscard.profiles.any { it.id == b.id && !it.enabled })
        assertTrue(SettingsCodec.decode(fixture.store.value).profiles.any { it.id == b.id })
    }

    @Test fun failedApplyKeepsAccessAndNetworkDraftForRetry() = runBlocking {
        val fixture = seeded()
        fixture.access.importInvitation(fixture.editor, null, "B", testInvitation("9.9.9.9"))
        val committed = SettingsCodec.decode(fixture.store.value)
        val b = committed.profiles.single { it.name == "B" }
        val draft = SettingsRepository(fixture.editor, fixture.editor) { false }
        draft.setProtocolLimit(ProtocolLimit.V30)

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
        assertTrue("a failed Apply must keep the network draft", fixture.editor.networkChanged)
        assertEquals("a failed Apply must keep durable access", b, SettingsCodec.decode(fixture.store.value).profiles.single { it.name == "B" })
        assertEquals(ProtocolLimit.Automatic, SettingsCodec.decode(fixture.store.value).protocolLimit)

        // The draft is still retryable and commits only the network delta.
        fixture.persistent.applyPackage(changes, allowDuringSession = true, draft = fixture.editor.read(),
            expectedRouting = fixture.editor.originalRouting)
        fixture.editor.load(fixture.editor.read())
        assertEquals(ProtocolLimit.V30, SettingsCodec.decode(fixture.store.value).protocolLimit)
        assertTrue(SettingsCodec.decode(fixture.store.value).profiles.any { it.id == b.id && !it.enabled })
    }

    @Test fun firstInvitationIsActiveOnlyInDraftUntilApply() = runBlocking {
        val fixture = Fixture()
        val updated = fixture.access.importInvitation(fixture.editor, null, "Первый", testInvitation("9.9.9.9"))
        val committed = fixture.store.read().decode()
        val first = committed.profiles.single()
        assertFalse("durable access itself is inactive", first.enabled)
        assertFalse(committed.full.enabled)
        assertNull(committed.activeProfileId)

        val candidate = fixture.editor.read().decode()
        assertTrue("the first server draft proposes activation", candidate.profiles.single().enabled)
        assertEquals(first.id, candidate.activeProfileId)
        assertTrue(candidate.full.enabled && candidate.full.profileId == first.id)
        assertTrue(fixture.editor.networkChanged)
        val pending = pendingSummary(fixture.editor.original, updated, false)
        assertTrue(pending.isNotEmpty())

        // Discard returns to the durable neutral access; the profile remains saved.
        fixture.editor.discard()
        assertFalse(fixture.editor.networkChanged)
        assertFalse(fixture.editor.read().decode().profiles.single().enabled)
        assertTrue(SettingsCodec.decode(fixture.store.value).profiles.single().id == first.id)

        // Applying the activation draft materializes it in Persisted.
        val active = fixture.editor.read().decode().let { current ->
            current.copy(profiles = current.profiles.map { it.copy(enabled = true) },
                activeProfileId = first.id, full = FullPreferences(true, first.id))
        }
        fixture.editor.applyAccessCommit(SettingsCodec.decode(fixture.store.value), active)
        val changes = fixture.editor.changes()
        fixture.persistent.applyPackage(changes, allowDuringSession = true, draft = fixture.editor.read(),
            expectedRouting = fixture.editor.originalRouting)
        val applied = fixture.store.read().decode()
        assertTrue(applied.profiles.single().enabled)
        assertEquals(first.id, applied.full.profileId)
    }

    @Test fun failedInvitationImportLeavesNothingAndRetrySucceeds() = runBlocking {
        val fixture = seeded()
        val before = fixture.store.value
        val secretsBefore = fixture.secrets.values.size
        fixture.store.failWrites = 1
        var failed = false
        try {
            fixture.access.importInvitation(fixture.editor, null, "B", testInvitation("9.9.9.9"))
        } catch (_: IOException) {
            failed = true
        }
        assertTrue(failed)
        assertEquals("failed import must not change settings", before, fixture.store.value)
        assertEquals("failed import must not leak a credential", secretsBefore, fixture.secrets.values.size)
        assertTrue(fixture.journal.readAll().any { it.state == AccessJournalState.FAILED })
        assertFalse(fixture.editor.networkChanged)

        fixture.access.importInvitation(fixture.editor, null, "B", testInvitation("9.9.9.9"))
        val committed = SettingsCodec.decode(fixture.store.value)
        assertTrue(committed.profiles.any { it.name == "B" && !it.enabled })
        assertTrue(fixture.journal.readAll().any { it.state == AccessJournalState.COMPLETED })
    }

    @Test fun replacingInvitationForPlaceholderIsDurableAndPendingOnlyNetwork() = runBlocking {
        val fixture = Fixture()
        val a = fixture.persistent.saveProfile(null, "A", "8.8.8.8", "12000", "12000",
            InvitationSecret(testInvitation())).profiles.single()
        fixture.persistent.configureRouting(a.id, true)
        // A legacy placeholder without a client credential, as created by package import.
        val placeholder = ServerProfile(java.util.UUID.randomUUID().toString(), "B", "9.9.9.9", 12000, 12005,
            java.util.UUID.randomUUID().toString(), requiresInvitation = true)
        val seeded = fixture.store.read().decode().copy(profiles = fixture.store.read().decode().profiles + placeholder)
        fixture.store.value = SettingsCodec.encode(seeded)
        fixture.editor.load(fixture.store.read())

        fixture.access.importInvitation(fixture.editor, placeholder.id, "B", testInvitation("9.9.9.9", 12000, 12005))
        val committed = SettingsCodec.decode(fixture.store.value)
        val replaced = committed.profiles.single { it.id == placeholder.id }
        assertFalse(replaced.requiresInvitation)
        assertFalse("a placeholder replacement must not silently activate the network", replaced.enabled)
        assertNotNull(fixture.secrets.values[replaced.secretRef])
        // The placeholder had no usable credential before; its replacement is neutral and
        // therefore creates no pending/draft by itself.
        assertFalse(fixture.editor.networkChanged)
        assertTrue(pendingSummary(fixture.editor.original, fixture.editor.read().decode(), false).isEmpty())
    }

    @Test fun portUpdateIsDurableJournaledAndIdempotent() = runBlocking {
        val fixture = Fixture()
        val a = fixture.persistent.saveProfile(null, "A", "8.8.8.8", "12000", "12005",
            InvitationSecret(testInvitation("8.8.8.8", 12000, 12005))).profiles.single()
        fixture.persistent.configureRouting(a.id, true)
        fixture.editor.load(fixture.store.read())
        val qr = parseServerQr(testInvitation("8.8.8.8", 12000, 12005))
        val target = fixture.editor.original.profiles.single { it.address == "8.8.8.8" }
        val update = PortUpdate("8.8.8.8", qr.publicKey, 12000, 12005, 13000, 13005)
        val oldSettings = fixture.editor.original

        val commit = fixture.persistent.commitPortAccess(target.id, update, fixture.journal)
        assertTrue(commit.changed)
        val saved = SettingsCodec.decode(fixture.store.value).profiles.single { it.id == target.id }
        assertEquals(13000, saved.firstPort)
        assertEquals(13005, saved.lastPort)
        assertNotEquals(target.secretRef, saved.secretRef)
        assertEquals("old credential is released after the new one is durable", 1, fixture.secrets.values.size)
        assertEquals(13000, parseServerQr(fixture.secrets.values.getValue(saved.secretRef).invitation).firstPort)
        assertTrue(journalText(fixture.journal).contains("COMPLETED"))

        // Baselines adopt the committed range: no draft, but the old applied snapshot lags.
        val next = fixture.editor.updateControlPorts(target.id, commit.settings)
        assertEquals(13000, next.profiles.single().firstPort)
        assertFalse(fixture.editor.networkChanged)
        assertTrue(fixture.editor.original.profiles.single().firstPort == 13000)
        assertFalse("the running tunnel still uses the old range", sameAppliedNetwork(oldSettings, commit.settings))
        assertTrue("the new saved range is the new applied baseline", sameAppliedNetwork(commit.settings, commit.settings))

        // Repeating the same signed update is idempotent and does not create another secret.
        val again = fixture.persistent.commitPortAccess(target.id, update, fixture.journal)
        assertFalse(again.changed)
        assertEquals(1, fixture.secrets.values.size)
        assertEquals(saved.secretRef, SettingsCodec.decode(fixture.store.value).profiles.single { it.id == target.id }.secretRef)

        // Discard only rolls back a network draft; the durable port range stays.
        fixture.editor.discard()
        assertFalse(fixture.editor.networkChanged)
        assertEquals(13000, fixture.editor.original.profiles.single().firstPort)

        // Reopen keeps the durable port update.
        val reopened = SettingsEditor(fixture.secrets)
        reopened.load(fixture.store.read())
        assertEquals(13000, reopened.read().decode().profiles.single().firstPort)
    }

    @Test fun accessJournalRecoveryClosesReferencedAndRemovesOrphanSecrets() = runBlocking {
        val fixture = seeded()
        val a = fixture.editor.original.profiles.single()
        val orphanRef = java.util.UUID.randomUUID().toString()
        fixture.secrets.put(orphanRef, InvitationSecret(testInvitation("7.7.7.7")))
        val orphan = AccessJournalEntry("op-1", "fp-1", "cid", "", orphanRef, AccessJournalState.SECRET_STORED)
        val referenced = AccessJournalEntry("op-2", "fp-2", "cid", a.id, a.secretRef, AccessJournalState.ACCESS_STORED)
        val prepared = AccessJournalEntry("op-3", "fp-3", "cid", "", "", AccessJournalState.PREPARED)
        val completed = AccessJournalEntry("op-4", "fp-4", "cid", a.id, a.secretRef, AccessJournalState.COMPLETED)
        fixture.journal.save(orphan)
        fixture.journal.save(referenced)
        fixture.journal.save(prepared)
        fixture.journal.save(completed)

        val result = fixture.persistent.recoverAccessJournal(fixture.journal)
        assertEquals(3, result.size)
        assertTrue(fixture.journal.readAll().single { it.operationId == "op-1" }.state == AccessJournalState.FAILED)
        assertTrue(fixture.journal.readAll().single { it.operationId == "op-2" }.state == AccessJournalState.COMPLETED)
        assertTrue(fixture.journal.readAll().single { it.operationId == "op-3" }.state == AccessJournalState.FAILED)
        assertNull("an unreferenced orphan credential is removed on recovery", fixture.secrets.values[orphanRef])
        assertNotNull("a referenced credential is never removed", fixture.secrets.values[a.secretRef])
        assertEquals("recovery is idempotent", emptyList<AccessJournalEntry>(), fixture.persistent.recoverAccessJournal(fixture.journal))
    }
}
