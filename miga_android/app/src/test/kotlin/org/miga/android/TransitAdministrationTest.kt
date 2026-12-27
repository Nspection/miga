package org.miga.android

import kotlinx.coroutines.runBlocking
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test
import java.util.UUID

class TransitAdministrationTest {
    private val legacy = TransitCapabilities(false, emptySet())
    private val modern = TransitCapabilities(true, TransitMode.entries.toSet())
    private val commit = UUID.fromString("f2de1d61-bbdc-45fc-a1ab-206e1c070036")
    private val id = "cba8ba6248be4bed83b4784884355dbc"

    @Test
    fun onlyExplicitUnknownOperationIsLegacy() = runBlocking {
        assertEquals(legacy, readTransitCapabilities { throw AdministrationError("unknown_operation") })
        val timeout = runCatching { readTransitCapabilities { throw AdministrationError("admin_timeout") } }
        assertEquals("admin_timeout", (timeout.exceptionOrNull() as AdministrationError).code)
        val unsupported = runCatching { readTransitCapabilities { JSONObject().put("version", 1) } }
        assertEquals("transport_compatibility_unknown", (unsupported.exceptionOrNull() as AdministrationError).code)
    }

    @Test
    fun mixedPairStoresAutomaticIntentOnTheCapableSide() {
        val left = TransitIssuePlan.choose(TransitMode.AUTO, modern, legacy)
        val right = TransitIssuePlan.choose(TransitMode.AUTO, legacy, modern)
        assertEquals(TransitIssuePlan(TransitMode.AUTO, true, false, false), left)
        assertEquals(TransitIssuePlan(TransitMode.AUTO, false, true, false), right)
        assertEquals(right, TransitIssuePlan.decode(right.encode()))
        assertEquals("transport_legacy_only", (runCatching {
            TransitIssuePlan.choose(TransitMode.AUTO, legacy, legacy)
        }.exceptionOrNull() as AdministrationError).code)
        assertEquals("transport_legacy_manual", (runCatching {
            TransitIssuePlan.choose(TransitMode.MIGA, modern, legacy)
        }.exceptionOrNull() as AdministrationError).code)
        assertFalse(TransitIssuePlan.choose(TransitMode.TLS, legacy, legacy).managed)
        assertTrue(TransitIssuePlan.choose(TransitMode.HTTPS, modern, modern).managed)
    }

    @Test
    fun issueReturnsInvitationOnlyAfterPeerAcknowledgement() = runBlocking {
        val plan = TransitIssuePlan(TransitMode.AUTO, true, true, true)
        val trace = mutableListOf<String>()
        var committed = false
        val invitation = runTransitIssueStep(plan, false, "commit", JSONObject().put("route_id", id), commit) { peer, op, fields, request ->
            assertFalse(peer)
            assertEquals("transport_v2", op)
            val action = fields.getString("action")
            trace += if (fields.optBoolean("recover")) "recover" else action
            if (action == "commit") {
                assertEquals(commit, request)
                assertTrue(fields.getBoolean("managed"))
                committed = true
            } else assertNull(request)
            JSONObject().put("version", 2).put("id", id)
                .put("request_id", commit.accessId())
                .put("phase", if (!committed) "created" else if (action == "commit") "commit_pending" else "peer_issued")
                .apply { if (fields.optBoolean("recover")) put("versioned_invitation", "test-only") }
        }
        assertEquals(listOf("status", "commit", "status", "recover"), trace)
        assertEquals("test-only", invitation.getString("versioned_invitation"))
    }

    @Test
    fun committedIssueRecoversWithoutRepeatingCommit() = runBlocking {
        val calls = mutableListOf<String>()
        val result = runTransitIssueStep(TransitIssuePlan(TransitMode.AUTO, true, true, true),
            false, "commit", JSONObject().put("route_id", id), commit) { _, _, fields, request ->
            assertEquals("status", fields.getString("action"))
            assertNull(request)
            calls += if (fields.optBoolean("recover")) "recover" else "status"
            JSONObject().put("version", 2).put("id", id).put("request_id", commit.accessId())
                .put("phase", "peer_issued").put("versioned_invitation", "test-only")
        }
        assertEquals(listOf("status", "recover"), calls)
        assertEquals("test-only", result.getString("versioned_invitation"))
    }

    @Test
    fun recoveryNeedsOnlyTargetAndTheOriginalCommitId() = runBlocking {
        val expectedCommit = accessPhaseId(id, "commit").accessId()
        val trace = mutableListOf<Boolean>()
        val result = recoverTransitIssue(id) { fields ->
            trace += fields.optBoolean("recover")
            JSONObject().put("version", 2).put("id", id).put("phase", "peer_issued")
                .put("request_id", expectedCommit).put("versioned_invitation", "test-only")
        }
        assertEquals("test-only", result?.getString("versioned_invitation"))
        assertEquals(listOf(false, false, true), trace)
        val mismatch = runCatching {
            recoverTransitIssue(id) {
                JSONObject().put("version", 2).put("id", id).put("phase", "peer_issued")
                    .put("request_id", commit.accessId())
            }
        }
        assertTrue(mismatch.isFailure)
    }

    @Test
    fun mixedPairSendsTheLegacyContractToTheOldNode() = runBlocking {
        val plan = TransitIssuePlan.choose(TransitMode.AUTO, modern, legacy)
        val payload = JSONObject().put("route_id", id)
        val reply = runTransitIssueStep(plan, true, "reserve", payload, commit) { peer, operation, fields, request ->
            assertTrue(peer)
            assertEquals("reserve", operation)
            assertSame(payload, fields)
            assertEquals(commit, request)
            JSONObject().put("route_id", id)
        }
        assertEquals(id, reply.getString("route_id"))
    }

    @Test
    fun changeReusesTheSameRevisionAndIdAfterAnUnknownReceipt() = runBlocking {
        val change = TransitChange(id, "initiator", TransitMode.HTTPS, 3, commit, false)
        assertEquals(change, TransitChange.decode(change.encode().toString()))
        val actions = mutableListOf<String>()
        val result = settleTransitChange(change, resumed = true) { action, fields, request ->
            actions += action
            val base = JSONObject().put("version", 2).put("id", id)
            if (action == "status") {
                assertEquals(commit.accessId(), fields.getString("request"))
                assertNull(request)
                base.put("phase", "unknown")
            } else {
                assertEquals(commit, request)
                assertEquals(3L, fields.getLong("revision"))
                assertEquals("https", fields.getString("mode"))
                base.put("phase", "peer_committed").put("request_id", commit.accessId())
            }
        }
        assertEquals(listOf("status", "set_mode"), actions)
        assertEquals("peer_committed", result.getString("phase"))
    }

    @Test
    fun refreshingTheSameRevisionKeepsTheUnsavedMode() {
        val detail = JSONObject().put("mode", "auto").put("revision", 4)
        assertEquals(TransitEditorRefresh(TransitMode.TLS, false), refreshTransitEditor(detail, TransitMode.TLS, 4))
        assertEquals(TransitEditorRefresh(TransitMode.AUTO, false), refreshTransitEditor(detail, TransitMode.TLS, null))
    }

    @Test
    fun newerRevisionKeepsTheDraftButRequiresReconciliation() {
        val detail = JSONObject().put("mode", "miga").put("revision", 5)
        assertEquals(TransitEditorRefresh(TransitMode.TLS, true), refreshTransitEditor(detail, TransitMode.TLS, 4))
        assertEquals(TransitEditorRefresh(TransitMode.MIGA, false), refreshTransitEditor(detail, TransitMode.TLS, null))
    }

    @Test
    fun anUnconfirmedEditorDoesNotDisplayAnAssumedMode() {
        assertNull(displayTransitEditorMode(TransitMode.AUTO, false, null, null))
        assertNull(displayTransitEditorMode(TransitMode.TLS, false, null, null))
    }

    @Test
    fun editorShowsConfirmedModePendingOperationOrExplicitDraft() {
        assertEquals(TransitMode.TLS, displayTransitEditorMode(TransitMode.TLS, true, null, null))
        assertEquals(TransitMode.HTTPS, displayTransitEditorMode(TransitMode.HTTPS, false, null, 4))
        val pending = TransitChange(id, "initiator", TransitMode.MIGA, 3, commit, false)
        assertEquals(TransitMode.MIGA, displayTransitEditorMode(TransitMode.TLS, false, pending, null))
    }

    @Test
    fun explicitAutoUpgradesAReadyLegacyRouteEvenIfAutoWasAlreadySaved() {
        val caps = modern.copy(upgrade = true)
        val detail = JSONObject().put("mode", "tls").put("revision", 3)
        assertEquals(TransitEditAction.UPGRADE, planTransitEdit(detail, TransitMode.AUTO, caps))
        detail.put("mode", "auto")
        assertEquals(3L, transitEditorRevision(detail, TransitMode.AUTO))
        assertEquals(TransitEditAction.UPGRADE, planTransitEdit(detail, TransitMode.AUTO, caps))
        assertEquals(TransitEditAction.NONE, planTransitEdit(detail.put("managed", true), TransitMode.AUTO, caps))
    }

    @Test
    fun delegatedEditorCanReplayAnUndeliveredChangeForEveryJournalPhase() = runBlocking {
        for (saved in listOf(
            TransitChange(id, "editor", TransitMode.AUTO, 3, commit, upgrade = true),
            TransitChange(id, "editor", TransitMode.TLS, 3, commit, upgrade = false),
            TransitChange(id, "editor", TransitMode.AUTO, 4, commit, upgrade = false, requiresManaged = true),
        )) {
            val restored = TransitChange.decode(saved.encode().toString())
            assertEquals(saved, restored)
            val operation = if (saved.upgrade) "upgrade" else "set_mode"
            val initial = runCatching {
                settleTransitChange(saved, resumed = false) { action, params, request ->
                    assertEquals(operation, action)
                    assertEquals(saved.fields().toString(), params.toString())
                    assertEquals(commit, request)
                    throw AdministrationError("admin_timeout")
                }
            }
            assertEquals("admin_timeout", (initial.exceptionOrNull() as AdministrationError).code)
            val actions = mutableListOf<String>()
            val phase = if (saved.upgrade) "managed" else "peer_committed"
            val result = settleTransitChange(restored, resumed = true) { action, params, request ->
                actions += action
                if (action == "status") {
                    assertEquals(commit.accessId(), params.getString("request"))
                    assertNull(request)
                    throw AdministrationError("permission_denied")
                }
                assertEquals(commit, request)
                assertEquals(saved.revision, params.getLong("revision"))
                assertEquals(saved.fields().toString(), params.toString())
                JSONObject().put("version", 2).put("id", id).put("request_id", commit.accessId()).put("phase", phase)
            }
            assertEquals(listOf("status", operation), actions)
            assertEquals(phase, result.getString("phase"))
        }
    }

    @Test
    fun replayStillRequiresWriteAuthorizationAndTheOriginalRevision() = runBlocking {
        val change = TransitChange(id, "editor", TransitMode.AUTO, 4, commit, upgrade = false)
        for (code in listOf("permission_denied", "transport_revision_conflict")) {
            val actions = mutableListOf<String>()
            val result = runCatching {
                settleTransitChange(change, resumed = true) { action, params, request ->
                    actions += action
                    if (action == "status") throw AdministrationError("permission_denied")
                    assertEquals(commit, request)
                    assertEquals(4L, params.getLong("revision"))
                    throw AdministrationError(code)
                }
            }
            assertEquals(code, (result.exceptionOrNull() as AdministrationError).code)
            assertEquals(listOf("status", "set_mode"), actions)
        }
    }

    @Test
    fun unrelatedStatusErrorsAndDenialAfterAReceiptDoNotReplayTheChange() = runBlocking {
        val change = TransitChange(id, "editor", TransitMode.AUTO, 4, commit, upgrade = false)
        val terminal = JSONObject().put("version", 2).put("id", id).put("request_id", commit.accessId())
            .put("phase", "peer_committed")
        val known = settleTransitChange(change, resumed = true) { action, _, request ->
            assertEquals("status", action)
            assertNull(request)
            terminal
        }
        assertSame(terminal, known)
        val missing = runCatching {
            settleTransitChange(change, resumed = true) { action, _, _ ->
                assertEquals("status", action)
                throw AdministrationError("access_not_found")
            }
        }
        assertEquals("access_not_found", (missing.exceptionOrNull() as AdministrationError).code)
        val actions = mutableListOf<String>()
        val deniedAfterReceipt = runCatching {
            settleTransitChange(change, resumed = false) { action, _, _ ->
                actions += action
                if (action == "status") throw AdministrationError("permission_denied")
                terminal.put("phase", "selecting")
            }
        }
        assertEquals("permission_denied", (deniedAfterReceipt.exceptionOrNull() as AdministrationError).code)
        assertEquals(listOf("set_mode", "status"), actions)
    }

    @Test
    fun genuinelyMixedRouteStoresAutoWithoutAttemptingAnUpgrade() {
        val detail = JSONObject().put("mode", "tls").put("revision", 3)
        assertEquals(TransitEditAction.SET_MODE, planTransitEdit(detail, TransitMode.AUTO, modern.copy(upgrade = false)))
        val tlsOnly = TransitCapabilities(true, setOf(TransitMode.TLS), upgrade = true)
        assertEquals(TransitEditAction.SET_MODE, planTransitEdit(detail, TransitMode.AUTO, tlsOnly))
    }

    @Test
    fun ordinaryEditsDoNotRequestATransportChangeAndStaleDraftsCannotSendOne() {
        val detail = JSONObject().put("mode", "tls").put("revision", 4)
        assertFalse(transitModeSaveRequested(detail, null, false, false))
        assertFalse(transitModeSaveRequested(null, 4L, false, false))
        assertFalse(transitModeSaveRequested(detail, 3L, false, false))
        assertFalse(transitModeSaveRequested(detail, 4L, true, false))
        assertTrue(transitModeSaveRequested(detail, 4L, false, false))
    }

    @Test
    fun delayedInspectDoesNotRefreshThePathOrItsMeasurements() {
        val measure = JSONObject().put("age_ms", 100).put("samples", 20).put("window_seconds", 25)
            .put("p50_ms", 29).put("loss", 0.05)
        val detail = JSONObject().put("path", "miga").put("measurements", JSONObject().put("miga", measure))
        assertEquals("miga", freshTransitPath(detail, 250L))
        assertNotNull(transitSample(detail, 250L)?.medianMillis)
        assertNull(freshTransitPath(detail, 5100L))
        assertNull(transitSample(detail, 5100L)?.medianMillis)
        assertNull(transitSample(detail, 5100L)?.loss)
    }

    @Test
    fun countersComeFromActivePathAndExpire() {
        val https = JSONObject().put("age_ms", 200).put("samples", 20).put("window_seconds", 25)
            .put("p50_ms", 42).put("loss", 0.15)
        val detail = JSONObject().put("path", "https_h2")
            .put("measurements", JSONObject().put("https_h2", https).put("miga", JSONObject()))
        val fresh = checkNotNull(transitSample(detail, 400))
        assertEquals(20, fresh.count)
        assertEquals(42.0, checkNotNull(fresh.medianMillis), 0.01)
        assertEquals(0.15, checkNotNull(fresh.loss), 0.001)
        assertNull(transitSample(detail, 2900)?.medianMillis)
        assertNull(transitSample(detail, 2900)?.loss)
        assertNull(transitSample(detail.put("path", JSONObject.NULL), 0))
    }
}
