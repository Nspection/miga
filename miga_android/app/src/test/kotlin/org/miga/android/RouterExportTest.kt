package org.miga.android

import kotlinx.coroutines.runBlocking
import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test
import java.util.Base64
import java.util.UUID

class RouterExportTest {
    private val key = Base64.getEncoder().encodeToString(ByteArray(32) { 7 })
    private fun profile(v31: Boolean) = buildString {
        appendLine("[Interface]")
        appendLine("PrivateKey = $key")
        appendLine("Address = 10.1.2.4/32")
        appendLine("DNS = 1.1.1.1")
        appendLine("MTU = 1280")
        appendLine("Jc = 4")
        appendLine("Jmin = 40")
        appendLine("Jmax = 80")
        listOf(32,24,16,12).forEachIndexed { i, v -> appendLine("S${i+1} = $v") }
        repeat(4) { appendLine("H${it+1} = ${(it+1) * (if (v31) 1 else 101101)}") }
        if (v31) appendLine("HeaderProtectionKey = $key")
        appendLine()
        appendLine("[Peer]")
        appendLine("PublicKey = $key")
        appendLine("AllowedIPs = 0.0.0.0/0")
        appendLine("Endpoint = 192.0.2.7:51820")
        appendLine("PersistentKeepalive = 25")
    }

    @Test fun bothProtocolsRejectWrongRouteKeysOrSettings() {
        listOf(false,true).forEach { v31 ->
            val valid = profile(v31)
            fun verify(text: String) = validateRouter(text, if (v31) "awg31" else "awg2", "192.0.2.7", 51820, "10.1.2.4")
            verify(valid)
            val invalid = listOf(profile(!v31), valid.replace(key, "bad"),
                valid.replace(key, Base64.getEncoder().encodeToString(ByteArray(32))),
                valid.replace("51820", "51821"), valid.replace("192.0.2.7", "192.0.2.8"),
                valid.replace("10.1.2.4", "10.1.2.5"), valid + "Endpoint = 192.0.2.7:51820",
                valid.replace("Jmin = 40", "Jmin = 41"), valid.replace("H2 = ", "H2 = 9"),
                valid.replace("S1 = 32", "S1 = 8"), valid.replace("DNS = 1.1.1.1", ""),
                valid.replace("1280", "1200"), valid.replace("25\n", "0\n"),
                valid.replace("[Peer]", "[Peer]\n[Peer]"), valid + "PostUp = command")
            invalid.forEachIndexed { i, text -> assertTrue("sample $i", runCatching { verify(text) }.isFailure) }
        }
    }

    @Test fun noInventedActivityOrSharedLimit() {
        val row = JSONObject().put("limit", 5).put("sessions", 17).put("effective_limit", 5)
        assertTrue(row.awgCount().startsWith("Сеансов Нет данных / 5"))
        assertTrue(row.put("active", 1.5).awgCount().contains("Нет данных"))
        assertEquals("Сеансов 0 / 5", row.put("active", 0).awgCount())
        assertEquals("Транзитных 1 / 5", row.put("active", 1).put("target_ip", "192.0.2.8").awgCount())
        assertEquals("Транзитных 1 / общий", row.put("limit_mode", "shared").awgCount())
        assertEquals("Транзитных 1 / 5", row.put("limit_mode", "fixed").awgCount())
    }

    @Test fun snapshotAcrossMoreThan64AndMismatchFailsClosed() = runBlocking {
        var n = 0
        val rows = readAccessPages(null, "one") { _, query ->
            assertEquals("one", query.getString("snapshot"))
            val result = JSONObject().put("snapshot", "one")
                .put("rows", JSONArray().put(JSONObject().put("id", (++n).toString()).put("name", "Д".repeat(128))))
            if (n < 71) result.put("next", n.toString()) else result
        }
        assertEquals(71, rows.size)
        assertTrue(runCatching {
            readAccessPages(null, "one") { _, _ -> JSONObject().put("rows", JSONArray()).put("snapshot", "two") }
        }.isFailure)
    }

    @Test fun rejectEmptyPageOrCursorSkippingTheLastRecord() = runBlocking {
        for (records in listOf(JSONArray(), JSONArray().put(JSONObject().put("id", "first")))) {
            var calls = 0
            val failure = runCatching {
                readAccessPages(null) { _, _ ->
                    calls++
                    JSONObject().put("rows", records).put("next", "other")
                }
            }.exceptionOrNull()
            assertTrue(failure is IllegalStateException)
            assertEquals(1, calls)
        }
    }

    @Test fun expiredSnapshotRestartsFromFirstPageWithFreshClientsAndCounters() = runBlocking {
        var attempt = 0
        var pages = 0
        val result = readInvitationSnapshot(true, {
            listOf(JSONObject().put("id", "client${++attempt}"))
        }) { op, query ->
            val token = "token$attempt"
            if (op == "status") JSONObject().put("snapshot_v1", true).put("snapshot", token).put("own", attempt)
            else {
                pages++
                assertEquals(token, query.getString("snapshot"))
                if (query.has("after")) throw AdministrationError("snapshot_expired")
                val response = JSONObject().put("snapshot", token)
                    .put("rows", JSONArray().put(JSONObject().put("id", "route$attempt")))
                if (attempt == 1) response.put("next", "route1") else response
            }
        }
        assertEquals(3, pages)
        assertEquals(listOf("client2", "route2"), result.rows.map { it.getString("id") })
        assertEquals(2, result.status?.getInt("own"))
    }

    @Test fun unavailableStatusKeepsManageableInvitationsWithoutInventingTotals() = runBlocking {
        val result = readInvitationSnapshot(true, { listOf(JSONObject().put("id", "ordinary")) }) { op, query ->
            if (op == "status") throw java.io.IOException()
            assertEquals("list", op)
            assertFalse(query.has("snapshot"))
            JSONObject().put("rows", JSONArray().put(JSONObject().put("id", "route").put("revision", 7)))
        }
        assertNull(result.status)
        assertEquals(listOf("ordinary", "route"), result.rows.map { it.getString("id") })
        assertEquals(7, result.rows.last().getInt("revision"))
    }

    @Test fun repeatedExpiryStopsAndOtherErrorsAreNotRetried() = runBlocking {
        for (code in listOf("snapshot_expired", "permission_denied")) {
            var count = 0
            val failure = runCatching {
                readInvitationSnapshot(true, { emptyList() }) { op, _ ->
                    if (op == "status") JSONObject().put("snapshot_v1", true).put("snapshot", "token")
                    else {
                        count++
                        throw AdministrationError(code)
                    }
                }
            }.exceptionOrNull()
            assertEquals(code, (failure as? AdministrationError)?.code)
            assertEquals(if (code == "snapshot_expired") 2 else 1, count)
        }
    }

    @Test fun lateResultCannotRevealSecretAfterTabChangeOrRevocation() {
        val export = RouterExport("route", "awg2", "192.0.2.7", "owner", "Keenetic", null)
        export.selected = true
        val token = export.generation
        assertTrue(export.accepts(token))
        export.hide()
        export.selected = false
        assertFalse(export.accepts(token))
        export.selected = true
        assertFalse(export.accepts(token))
        export.config = profile(false)
        export.discard("revoked")
        assertNull(export.config)
        assertFalse(export.accepts(export.generation))
    }

    @Test fun lostResponseAndProcessRestartReconcileOnlyTheOriginalDevice() = runBlocking {
        val route = "a".repeat(32)
        val id = "b".repeat(32)
        var attempt: JSONObject? = null
        var mutations = 0
        var request = ""
        var actor = ""
        fun export() = RouterExport(route, "awg2", "192.0.2.7", "owner", "Keenetic", null)
        fun coordinator(state: RouterExport) = RouterCoordinator(state, { "owner" }, { attempt }, { attempt = it }) { op, args, operation ->
            val base = JSONObject().put("protocol", "awg2").put("entry_ip", "192.0.2.7")
                .put("id", route).put("entry_port", 51820).put("issued", true)
            when (op) {
                "status" -> JSONObject().put("server_time", 100).put("export_v1", true)
                "list" -> JSONObject().put("rows", JSONArray().put(base))
                "router" -> {
                    mutations++
                    request = checkNotNull(operation).toString().replace("-", "")
                    actor = args.getString("initiator")
                    assertEquals(request, attempt?.getString("request"))
                    throw AdministrationError("admin_timeout")
                }
                "router_status" -> {
                    assertNull(operation)
                    assertEquals(request, args.getString("request"))
                    assertEquals(actor, args.getString("initiator"))
                    assertEquals(route, args.getString("id"))
                    base.put("device_id", id).put("state", "issued").put("kind", "router")
                }
                "devices" -> JSONObject().put("rows", JSONArray().apply {
                    for (did in listOf("c".repeat(32), id)) put(JSONObject().put("kind", "router")
                        .put("id", did).put("name", "Keenetic"))
                })
                else -> error(op)
            }
        }
        val original = export()
        assertTrue(runCatching { coordinator(original).prepare() }.isFailure)
        assertTrue(original.pending)
        val restored = export()
        coordinator(restored).prepare()
        assertEquals(id, restored.device?.getString("id"))
        assertTrue(restored.lost)
        assertNull(restored.config)
        assertNull(attempt)
        coordinator(restored).prepare()
        assertEquals(1, mutations)
    }

    @Test fun offlineCopyStaysAvailableUntilConfirmedRevocation() = runBlocking {
        val state = RouterExport("route", "awg2", "192.0.2.7", "owner", "Keenetic", null)
        state.device = JSONObject().put("id", "device").put("address", "10.1.2.4")
        state.port = 51820
        state.config = profile(false)
        var online = false
        val coordinator = RouterCoordinator(state, { "owner" }, { null }, { }) { op, _, _ ->
            assertEquals("devices", op)
            if (!online) throw AdministrationError("admin_timeout")
            JSONObject().put("rows", JSONArray().put(JSONObject().put("id", "device").put("revoked", true)))
        }
        coordinator.checkCopy()
        assertNotNull(state.config)
        assertTrue(state.warning.startsWith("Нет связи с сервером"))
        online = true
        coordinator.checkCopy()
        assertNull(state.config)
        assertTrue(state.terminal)
    }

    @Test fun statusSupportedBySshWithoutSecretsOnCommandLine() {
        val cmd = JSONObject().put("scope", "access").put("operation", "router_status")
            .put("params", JSONObject().put("initiator", "hidden"))
        val args = adminCliArguments(UUID.randomUUID(), cmd)
        assertTrue("router_status" in args)
        assertFalse(args.any { it.contains("hidden") })
    }
}
