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

    @Test fun repeatedExpiryAndDeniedRouteListPreserveConfirmedInvitations() = runBlocking {
        for (code in listOf("snapshot_expired", "permission_denied")) {
            var count = 0
            val original = JSONObject().put("id", "ordinary")
            val result = readInvitationSnapshot(true, { listOf(original) }) { op, _ ->
                if (op == "status") JSONObject().put("snapshot_v1", true).put("snapshot", "token")
                else {
                    count++
                    throw AdministrationError(code)
                }
            }
            assertEquals(listOf(original), result.rows)
            assertEquals(false, result.complete)
            assertEquals(if (code == "snapshot_expired") 2 else 1, count)
        }
    }

    @Test fun partialSecondPageNeverPublishesUnconfirmedRoutes() = runBlocking {
        val original = JSONObject().put("id", "ordinary")
        val result = readInvitationSnapshot(true, { listOf(original) }) { op, query ->
            when {
                op == "status" -> JSONObject().put("snapshot_v1", true).put("snapshot", "token")
                query.has("after") -> throw AdministrationError("admin_timeout")
                else -> JSONObject().put("snapshot", "token").put("next", "route")
                    .put("rows", org.json.JSONArray().put(JSONObject().put("id", "route")))
            }
        }
        assertEquals(listOf(original), result.rows)
        assertEquals(false, result.complete)
        assertEquals("token", result.status?.getString("snapshot"))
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
                    base.put("device_id", id).put("state", "issued").put("kind", "router").put("address", "10.1.2.4")
                }
                "devices" -> JSONObject().put("rows", JSONArray().apply {
                    for (did in listOf("c".repeat(32), id)) put(JSONObject().put("kind", "router")
                        .put("id", did).put("name", "Keenetic").put("address", "10.1.2.4").put("revoked", 0))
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

    @Test fun rejectOversizedNameAndRecoverOnlyProvablyInvalidJournal() = runBlocking {
        val valid = "я".repeat(128)
        val invalid = valid + "я"
        fun state(name: String) = RouterExport("route", "awg2", "192.0.2.7", "owner", name, null)
        var record: JSONObject? = null
        val requests = mutableSetOf<String>()
        fun coordinator(view: RouterExport) = RouterCoordinator(view, { "owner" }, { record }, { record = it }) { op, args, id ->
            when (op) {
                "status" -> JSONObject().put("server_time", 100).put("export_v1", true)
                "list" -> JSONObject().put("rows", JSONArray().put(JSONObject().put("id", "route").put("protocol", "awg2")
                    .put("issued", true).put("entry_ip", "192.0.2.7").put("entry_port", 51820)))
                "router" -> {
                    assertEquals(valid, args.getString("name"))
                    requests.add(checkNotNull(id).toString())
                    throw AdministrationError("invalid_request")
                }
                "router_status" -> JSONObject().put("id", "route").put("state", "absent")
                else -> error(op)
            }
        }
        val failure = runCatching { coordinator(state(invalid)).prepare() }.exceptionOrNull()
        assertEquals("invalid_router_name", (failure as AdministrationError).code)
        assertNull(record)
        assertTrue(requests.isEmpty())
        record = JSONObject().put("operation", "router").put("modern", true)
            .put("params", JSONObject().put("id", "route").put("name", invalid))
        coordinator(state(valid)).prepare()
        assertNull(record)
        assertTrue(requests.isEmpty())
        assertTrue(runCatching { coordinator(state(valid)).prepare() }.isFailure)
        assertNotNull(record)
        coordinator(state(valid)).prepare()
        assertNull(record)
        assertTrue(runCatching { coordinator(state(valid)).prepare() }.isFailure)
        assertEquals(2, requests.size)
    }

    @Test fun changedBindingAlwaysBlocksCopyAndTimeoutDoesNot() = runBlocking {
        for (code in listOf("identity_changed", "admin_route_changed", "identity_unavailable", "admin_timeout")) {
            val state = RouterExport("route", "awg2", "192.0.2.7", "owner", "Keenetic", null)
            state.config = profile(false)
            state.port = 51820
            state.device = JSONObject().put("id", "device").put("address", "10.1.2.4")
            RouterCoordinator(state, { "owner" }, { null }, { }) { _, _, _ ->
                throw AdministrationPreflightError(code)
            }.checkCopy()
            assertEquals(code == "admin_timeout", state.config != null)
            assertEquals(code == "admin_timeout", state.warning.startsWith("Нет связи"))
        }
    }

    @Test fun reissueChecksBothIdsRevocationFlagsAndExactName() = runBlocking {
        val old = "a".repeat(32)
        val new = "b".repeat(32)
        val name = " Keenetic "
        for (mode in listOf("success", "lost", "wrongId", "oldActive", "oldRowActive", "newRevoked")) {
            val view = RouterExport("route", "awg2", "192.0.2.7", "owner", name, "192.0.2.7", old,
                title = "Дом", targetLabel = "NewYork (192.0.2.8)", mirrorLabel = "Finland (192.0.2.7)")
            assertEquals("Finland (192.0.2.7) → NewYork (192.0.2.8)", view.routeLabel)
            var journal: JSONObject? = null
            var writes = 0
            fun device(id: String, revoked: Boolean) = JSONObject().put("kind", "router").put("name", name)
                .put("id", id).put("revoked", if (revoked) 1 else 0).put("address", "10.1.2.4")
            val coordinator = RouterCoordinator(view, { "owner" }, { journal }, { journal = it }) { op, args, _ ->
                val base = JSONObject().put("protocol", "awg2").put("entry_ip", view.host)
                    .put("id", view.route).put("mirror_ip", view.host).put("entry_port", 51820)
                    .put("issued", true).put("address", "10.1.2.4").put("device_id", new)
                when (op) {
                    "status" -> JSONObject().put("server_time", 100).put("export_v1", true)
                    "list" -> JSONObject().put("rows", JSONArray().put(base))
                    "devices" -> JSONObject().put("rows", JSONArray()
                        .put(device("c".repeat(32), false)).put(device(old, writes > 0 && mode != "oldRowActive"))
                        .put(device(new, mode == "newRevoked")))
                    "reissue" -> {
                        assertEquals(old, args.getString("device_id"))
                        assertFalse(args.has("name"))
                        writes++
                        if (mode != "success") throw AdministrationError("admin_timeout")
                        base.put("config", profile(false))
                    }
                    "router_status" -> base.put("kind", "router").put("state", "issued")
                        .put("old_device_id", if (mode == "wrongId") new else old).put("old_revoked", mode != "oldActive")
                    else -> error(op)
                }
            }
            val first = runCatching { coordinator.prepare() }
            if (mode == "success") {
                first.getOrThrow()
                assertNotNull(view.config)
                coordinator.finish()
            } else {
                assertTrue(first.isFailure)
                val recovery = runCatching { coordinator.prepare() }
                assertNull(view.config)
                if (mode == "lost") recovery.getOrThrow() else {
                    assertTrue(recovery.isFailure)
                    assertTrue(view.pending)
                    assertNotNull(journal)
                }
            }
            assertEquals(1, writes)
            if (mode == "success" || mode == "lost") {
                assertNull(journal)
                assertEquals(new, view.device?.getString("id"))
                assertEquals(name, view.device?.getString("name"))
                assertTrue(view.previousKey.contains(old) && view.previousKey.contains("отозван"))
            }
        }
    }

    @Test fun transportDisappearingDuringCheckKeepsOnlyTheSameBoundCopy() = runBlocking {
        val identity = VpnIdentity("192.0.2.7", "key")
        val endpoint = Vps("ssh", "node", identity.host, 22, "user", identity, pin = "trusted", credentialRef = null)
        val grant = ServerProfile("profile", "test", identity.host, 2000, 2001, "secret")
        val target = VpnAdminTarget(grant.id, identity, "admin")
        val vpn = RouterAdminBinding(identity.cardId, target = target, profile = grant)
        for (binding in listOf(RouterAdminBinding(identity.cardId, ssh = endpoint), vpn, vpn.copy(direct = true))) {
            var connected = true
            val transport = Any()
            fun choose(): String? {
                val ssh = administrationSsh(listOf(endpoint), endpoint.id,
                    { transport.takeIf { connected } }, { false })
                val current = if (binding.ssh == null) binding else binding.copy(ssh = ssh.endpoint)
                return binding.selectOwner(current, true, if (binding.ssh == null) connected else ssh.permits(transport), binding)
            }
            val view = RouterExport("route", "awg2", identity.host, checkNotNull(choose()), "Keenetic", null, binding = binding)
            view.config = profile(false)
            view.port = 51820
            view.device = JSONObject().put("id", "device").put("address", "10.1.2.4")
            var interrupt = true
            var revoked = false
            var calls = 0
            val coordinator = RouterCoordinator(view, ::choose, { null }, { error("mutation") }) { op, args, uuid ->
                assertNull(uuid)
                calls++
                when (op) {
                    "devices" -> {
                        assertEquals("route", args.getString("id"))
                        if (interrupt) {
                            connected = false
                            if (binding == vpn) verifyAdministrationTransport(transport, null, true)
                            else requireAdministrationRoute { connected }
                        }
                        JSONObject().put("rows", JSONArray().put(JSONObject().put("id", "device").put("kind", "router")
                            .put("address", "10.1.2.4").put("revoked", revoked)))
                    }
                    "list" -> JSONObject().put("rows", JSONArray().put(JSONObject().put("id", "route")
                        .put("protocol", "awg2").put("entry_ip", identity.host).put("entry_port", 51820)))
                    "status" -> JSONObject().put("server_time", 100)
                    else -> error(op)
                }
            }
            coordinator.checkCopy()
            repeat(3) {
                coordinator.checkCopy()
                assertNotNull(view.config)
                assertEquals("Нет связи с сервером. Актуальность конфигурации не проверена", view.warning)
            }
            assertEquals(1, calls)
            connected = true
            interrupt = false
            coordinator.checkCopy()
            assertEquals("", view.warning)
            assertNotNull(view.config)
            revoked = true
            coordinator.checkCopy()
            connected = false
            coordinator.checkCopy()
            assertTrue(view.terminal)
            assertNull(view.config)
        }
    }

    @Test fun conflictingBindingDuringLossNeverAllowsOfflineExport() = runBlocking {
        val identity = VpnIdentity("192.0.2.7", "key")
        val grant = ServerProfile("profile", "test", identity.host, 2000, 2001, "secret")
        val target = VpnAdminTarget(grant.id, identity, "admin")
        val original = RouterAdminBinding(identity.cardId, target = target, profile = grant)
        for (mode in listOf("key", "route", "user", "denied", "unverified", "replaced", "session_changed", "admin_route_changed")) {
            var current = original
            var connected = true
            fun choose() = original.selectOwner(current, connected || mode != "denied", connected, original)
            val view = RouterExport("route", "awg2", identity.host, checkNotNull(choose()), "Keenetic", null, binding = original)
            view.config = profile(false)
            view.port = 51820
            view.device = JSONObject().put("id", "device").put("address", "10.1.2.4")
            RouterCoordinator(view, ::choose, { null }, { error("mutation") }) { _, _, _ ->
                connected = false
                when (mode) {
                    "key" -> current = original.copy(target = target.copy(identity = identity.copy(publicKey = "other")))
                    "route" -> current = original.copy(profile = grant.copy(adminMirrorId = "other"))
                    "user" -> current = original.copy(target = target.copy(clientId = "other"))
                    "unverified" -> verifyAdministrationTransport(Any(), null, false)
                    "replaced" -> verifyAdministrationTransport(Any(), Any(), true)
                    "session_changed", "admin_route_changed" -> throw AdministrationError(mode)
                }
                throw AdministrationTransportLost()
            }.checkCopy()
            assertTrue(mode, view.terminal)
            assertNull(view.config)
            assertTrue(view.warning.isEmpty())
        }
    }

    @Test fun installedVpnIdentityIsCheckedEvenWhenTransportIsMissing() {
        val grant = ServerProfile("profile", "test", "192.0.2.7", 2000, 2001, "secret")
        val target = VpnAdminTarget(grant.id, VpnIdentity(grant.address, "key"), "admin")
        fun session(login: String) = ServerSession(grant.address, 0, 2000, 2001, "", login)
        requireMatchingAdminSession(session("profile/key/admin"), grant, target)
        for (login in listOf("other/key/admin", "profile/other/admin", "profile/key/other")) {
            assertTrue(runCatching { requireMatchingAdminSession(session(login), grant, target) }.isFailure)
        }
        assertTrue(runCatching {
            requireMatchingAdminSession(session("profile/key/admin"), grant.copy(adminMirrorId = "mirror"), target)
        }.isFailure)
    }

    @Test fun receivedRevocationSurvivesInterruptedReadOnlyForExactDeviceOrRoute() = runBlocking {
        for (stage in listOf("page", "owner", "vpn")) for (scope in listOf("devices", "list")) {
            for (matching in listOf(true, false)) {
                var connected = true
                var pages = 0
                val view = RouterExport("route", "awg2", "192.0.2.7", "owner", "Keenetic", null)
                view.config = profile(false)
                view.port = 51820
                view.device = JSONObject().put("id", "device").put("address", "10.1.2.4")
                view.selected = true
                val token = view.generation
                val coordinator = RouterCoordinator(view, { if (connected) "owner" else null },
                    { null }, { error("mutation") }) { op, args, uuid ->
                    assertNull(uuid)
                    if (op != scope) {
                        assertEquals("devices", op)
                        JSONObject().put("rows", JSONArray().put(JSONObject().put("id", "device")
                            .put("kind", "router").put("address", "10.1.2.4")))
                    } else {
                        pages++
                        if (args.has("after")) {
                            connected = false
                            throw java.net.SocketTimeoutException()
                        }
                        val id = if (!matching) "other" else if (op == "devices") "device" else "route"
                        val row = JSONObject().put("id", id).put("name", "Keenetic").put("revoked", 1)
                        val response = JSONObject().put("rows", JSONArray().put(row)).put("next", id)
                        if (stage != "page") connected = false
                        if (stage == "vpn") verifyAdministrationTransport(Any(), null, true,
                            JSONObject().put("scope", "access").put("operation", op).put("params", args), response)
                        response
                    }
                }
                repeat(3) { coordinator.checkCopy() }
                val case = "$stage $scope $matching"
                assertEquals(case, matching, view.terminal)
                assertEquals(case, matching, view.config == null)
                assertEquals(case, !matching, view.accepts(token))
                assertEquals(case, if (!matching && stage == "page") 2 else 1, pages)
                assertEquals(case, if (matching) "" else "Нет связи с сервером. Актуальность конфигурации не проверена", view.warning)
            }
        }
    }

    @Test fun lostVpnChannelKeepsOnlyScopedNegativeEvidence() {
        fun lost(op: String, response: JSONObject): AdministrationTransportLost {
            val command = JSONObject().put("scope", "access").put("operation", op)
                .put("params", JSONObject().put("id", "route").put("device_id", "device"))
            return runCatching { verifyAdministrationTransport(Any(), null, true, command, response) }
                .exceptionOrNull() as AdministrationTransportLost
        }
        assertEquals(setOf(RevokedAccess("route", "device")),
            lost("revoke_device", JSONObject().put("ok", true)).revoked)
        assertTrue(lost("router", JSONObject().put("ok", true).put("config", "private")).revoked.isEmpty())
        assertEquals("permission_denied", lost("devices", JSONObject().put("error", "permission_denied")).denial)
        assertNull(lost("devices", JSONObject().put("error", "untrusted")).denial)
    }

    @Test fun acknowledgedRevokeReleasesOnlyItsOwnJournalOnTransportLoss() = runBlocking {
        val registry = AdminOperationIds()
        val command = JSONObject().put("scope", "access").put("operation", "revoke_device")
            .put("params", JSONObject().put("id", "route").put("device_id", "device"))
        val lost = AdministrationTransportLost(setOf(RevokedAccess("route", "device")))
        val result = registry.send("access/revoke_device/route", { "" }, "admin", command.toString()) {
            lost.revokeReceipt(command)
        }
        assertTrue(result.getBoolean("ok"))
        command.getJSONObject("params").put("device_id", "other")
        val failure = runCatching {
            registry.send("access/revoke_device/route", { "" }, "admin", command.toString()) {
                lost.revokeReceipt(command)
            }
        }.exceptionOrNull()
        assertSame(lost, failure)
        command.getJSONObject("params").put("device_id", "device")
        command.put("operation", "reissue")
        assertSame(lost, runCatching { lost.revokeReceipt(command) }.exceptionOrNull())
    }

    @Test fun statusSupportedBySshWithoutSecretsOnCommandLine() {
        val cmd = JSONObject().put("scope", "access").put("operation", "router_status")
            .put("params", JSONObject().put("initiator", "hidden"))
        val args = adminCliArguments(UUID.randomUUID(), cmd)
        assertTrue("router_status" in args)
        assertFalse(args.any { it.contains("hidden") })
    }
}
