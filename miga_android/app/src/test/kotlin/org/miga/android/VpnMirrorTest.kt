package org.miga.android

import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Test
import java.nio.ByteBuffer
import java.util.Base64
import java.util.UUID

class VpnMirrorTest {
    @Test fun saturatedRetiringQueueLeavesRoomForClose() {
        val queue = ArrayDeque(List(128) { byteArrayOf(1) })
        discardRetiredData { queue.removeFirstOrNull() }
        assertTrue(queue.isEmpty())
        queue.addLast(byteArrayOf(2))
        val sent = mutableListOf<Byte>()
        val sender = MirrorSender({ queue.removeFirstOrNull() }, { sent.add(it.single()); true })
        assertTrue(sender.step())
        assertEquals(listOf(2.toByte()), sent)
    }

    private val local = object : SettingsStore {
        var stored = StoredSettings(null)
        override suspend fun read() = stored
        override suspend fun write(document: String, full: FullPreferences) { stored = StoredSettings(document, full) }
    }
    private val secrets = object : SecretStore {
        val values = mutableMapOf<String, InvitationSecret>()
        override suspend fun put(ref: String, keys: InvitationSecret) { values[ref] = keys }
        override suspend fun get(ref: String) = values[ref] ?: throw SecretUnavailable()
        override suspend fun delete(ref: String) { values.remove(ref) }
    }
    private val repository = SettingsRepository(local, secrets) { false }
    private suspend fun add(name: String, host: String): ServerProfile {
        val raw = testInvitation(host)
        val json = org.json.JSONObject(Base64.getUrlDecoder().decode(raw.substring(6)).decodeToString())
        val encoder = Base64.getUrlEncoder().withoutPadding()
        json.put("server_key", encoder.encodeToString(ByteArray(32) { (it + host.first().code).toByte() }))
        val secret = InvitationSecret("miga2:" + encoder.encodeToString(json.toString().toByteArray()))
        return repository.saveProfile(null, name, host, "12000", "12000", secret).profiles.last()
    }

    private fun wireVersion() = ByteBuffer.wrap(Base64.getDecoder().decode(local.stored.document)).int

    @Test fun myServersAdminInvitationUsesOneChoiceForBothNewRoles() = runBlocking {
        val jump = add("Mirror", "9.9.9.9")
        val saved = repository.load()
        fun encode(bytes: ByteArray) = Base64.getUrlEncoder().withoutPadding().encodeToString(bytes)
        val fields = invitationFields(testInvitation()).put("client_id", encode("MIGA16".encodeToByteArray() + ByteArray(10)))
        val pending = parseServerQr("miga2:" + encode(fields.toString().encodeToByteArray()))
        val qr = boundAdminInvitation(pending, javax.crypto.spec.SecretKeySpec(ByteArray(32) { 1 }, "HmacSHA256"))
        val input = ImportInvitation("Target", pending, InvitationOrigin.MY_SERVERS, mirrorId = jump.id)
        val plan = planInvitation(input, qr, saved, emptyMap(), emptySet(), null)
        assertTrue(plan.admin && plan.vpn)
        assertEquals(jump, plan.validateMirrors(saved))
        val committed = repository.commitInvitation(plan, qr, UUID.randomUUID().toString())
        val row = repository.load().profiles.single { it.id == committed.profileId }
        assertEquals(jump.id, row.vpnMirrorId)
        assertEquals(jump.id, row.adminMirrorId)
        assertEquals(jump.address, repository.hiddenAdministrationSession(row.id).outer?.serverAddress)
        assertFalse(row.enabled)
        val full = repository.setServerEnabled(row.id, true).copy(full = FullPreferences(true, row.id))
        assertEquals(jump.address, repository.snapshot(emptySet(), true, full).profiles.getValue(row.id).outer?.serverAddress)
    }

    @Test fun onlyTheRoleBeingAddedChangesItsMirrorRegardlessOfPickerOrigin() = runBlocking {
        val row = add("Target", "8.8.8.8")
        val vpn = add("VPN", "9.9.9.9")
        val management = add("Admin", "1.1.1.1")
        val qr = parseServerQr(secrets.get(row.secretRef).invitation)
        val both = repository.saveMirror(row, vpn.id, false)
        val input = ImportInvitation(row.name, qr, InvitationOrigin.MY_SERVERS, mirrorId = management.id)
        val adminPlan = InvitationPlan(input, both, both.profiles.first(), false, true, false, emptyList())
        val added = repository.commitInvitation(adminPlan, qr, UUID.randomUUID().toString()).settings
        assertEquals(vpn.id, added.profiles.first().vpnMirrorId)
        assertEquals(management.id, added.profiles.first().adminMirrorId)
        val vpnPlan = InvitationPlan(input.copy(administrationMirror = true, mirrorId = null, configureMirror = true),
            added, added.profiles.first(), true, false, false, emptyList())
        val result = repository.commitInvitation(vpnPlan, qr, UUID.randomUUID().toString()).settings
        assertNull(result.profiles.first().vpnMirrorId)
        assertEquals(management.id, result.profiles.first().adminMirrorId)
    }

    @Test fun reverseChainIsRejectedBeforeDraftInvitationPackageOrCredentialsChange() = runBlocking {
        val a = add("First", "8.8.8.8")
        val b = add("Middle", "9.9.9.9")
        val c = add("Last", "1.1.1.1")
        val saved = repository.saveMirror(a, b.id, false)
        val before = local.read()
        val credentials = secrets.values.toMap()
        val editor = SettingsEditor(secrets)
        editor.load(before)
        val qr = parseServerQr(secrets.get(b.secretRef).invitation)
        val ref = UUID.randomUUID().toString()
        val plan = InvitationPlan(ImportInvitation(b.name, qr, InvitationOrigin.LOCAL_ISSUE, mirrorId = c.id),
            saved, b, true, false, false, emptyList())
        val invalid = saved.copy(profiles = saved.profiles.map { if (it.id == b.id) b.copy(vpnMirrorId = c.id, secretRef = ref) else it })
        val preview = PackagePreview(saved, invalid, emptyList(), mapOf(ref to InvitationSecret(qr.invitation)), setOf(b.secretRef))
        val journal = object : AccessJournalStore {
            override fun readAll() = emptyList<AccessJournalEntry>()
            override fun save(entry: AccessJournalEntry) = fail("Unexpected journal write")
            override fun remove(operationId: String) = fail("Unexpected journal removal")
        }
        suspend fun rejected(action: suspend () -> Unit) {
            val error = runCatching { action() }.exceptionOrNull()
            assertTrue(error?.message.orEmpty(), error?.message?.contains("First") == true)
        }
        rejected { saved.withMirror(b.id, c.id, false) }
        rejected { saved.withMirror(b.id, a.id, false) }
        rejected { repository.saveMirror(b, c.id, false) }
        rejected { editor.stageVpnReplacement(b, qr, c.id) }
        rejected { repository.commitInvitation(plan, qr, ref) }
        rejected { repository.applyPackage(preview) }
        rejected { repository.commitPackageAccess(invalid, preview.secrets, preview.replacedRefs, journal) }
        assertEquals(before, local.read())
        assertEquals(before, editor.read())
        assertEquals(credentials, secrets.values)
        val cleared = repository.saveMirror(saved.profiles.first(), null, false)
        assertEquals(c.id, repository.saveMirror(cleared.profiles[1], c.id, false).profiles[1].vpnMirrorId)
    }

    @Test fun protectsManagementAndSshDependentsAndListsTheirNames() = runBlocking {
        val a = add("Admin target", "8.8.8.8")
        val b = add("Mirror", "9.9.9.9")
        val c = add("Last", "1.1.1.1")
        val saved = repository.saveMirror(a, b.id, true)
        val ssh = Vps("owner", "SSH target", "8.8.4.4", 22, "root", adminMirrorId = b.id)
        for (admin in listOf(false, true)) {
            val next = saved.copy(profiles = saved.profiles.map { if (it.id == b.id) it.withMirror(c.id, admin) else it })
            val error = assertThrows(IllegalStateException::class.java) {
                next.checkMirrorChangesFrom(saved) { listOf(ssh) }
            }
            assertTrue(error.message.orEmpty().contains("Admin target"))
            assertTrue(error.message.orEmpty().contains("SSH target"))
        }
    }

    @Test fun mirrorOnlyEditPreservesCredentialsRulesAndBothModes() = runBlocking {
        val target = add("Target", "8.8.8.8")
        val jump = add("Finland", "9.9.9.9")
        val original = repository.editRules(target.id, RouteTab.DOMAINS, setOf("target.example"), true)
        val access = secrets.values.toMap()
        assertEquals(11, wireVersion())
        val routed = repository.saveMirror(target, jump.id, false)
        assertEquals(12, wireVersion())
        assertEquals(routed, repository.load())
        assertEquals(original.domainRules, routed.domainRules)
        assertEquals(access, secrets.values)
        assertFalse(sameAppliedNetwork(original, routed))
        val row = routed.profiles.first { it.id == target.id }
        assertNull(row.adminMirrorId)
        assertEquals(target, row.copy(vpnMirrorId = null))
        for (full in listOf(false, true)) {
            val source = routed.copy(full = FullPreferences(full, target.id))
            for (limit in ProtocolLimit.entries) {
                val session = repository.snapshot(emptySet(), true, source.copy(protocolLimit = limit)).profiles.getValue(target.id)
                assertEquals(target.address, session.serverAddress)
                assertEquals(limit.transport, session.transport)
                val outer = requireNotNull(session.outer)
                assertEquals(jump.address, outer.serverAddress)
                assertEquals(limit.transport, outer.transport)
                assertNull(outer.outer)
                assertFalse(session.matchesAdminMirror(row))
                assertTrue(session.matchesAdminMirror(row.copy(adminMirrorId = jump.id)))
            }
        }
        val both = repository.saveMirror(row, jump.id, true)
        assertTrue(sameAppliedNetwork(routed, both))
        val adminOnly = repository.saveMirror(both.profiles.first { it.id == target.id }, null, false)
        assertEquals(jump.id, adminOnly.profiles.first().adminMirrorId)
        assertEquals(jump.address, repository.hiddenAdministrationSession(target.id).outer?.serverAddress)
        assertEquals(target.address, repository.snapshot(emptySet(), true,
            adminOnly.copy(full = FullPreferences(true, target.id))).profiles.getValue(target.id).serverAddress)
        assertEquals(original, repository.saveMirror(adminOnly.profiles.first(), null, true))
        assertEquals(11, wireVersion())
    }

    @Test fun invalidMirrorNeverProducesDirectSession() = runBlocking {
        val mirror = add("Finland", "9.9.9.9")
        val target = add("Target", "8.8.8.8")
        val session = SessionValidator.server(target, secrets.get(target.secretRef))
        val same = SessionValidator.server(target, InvitationSecret(testInvitation(target.address)))
        assertTrue(runCatching { VpnMirrorTransport.prepare(mirror, same, InvitationSecret(testInvitation(mirror.address))) }.isFailure)
        assertTrue(runCatching { VpnMirrorTransport.prepare(mirror, session, secrets.get(target.secretRef)) }.isFailure)
        val mirrored = VpnMirrorTransport.prepare(mirror, session, secrets.get(mirror.secretRef))
        assertTrue(runCatching { VpnMirrorTransport.prepare(mirror, mirrored, secrets.get(mirror.secretRef)) }.isFailure)
        repository.saveMirror(target, mirror.id, true)
        secrets.delete(mirror.secretRef)
        assertTrue(runCatching { repository.hiddenAdministrationSession(target.id) }.isFailure)
        assertFalse(repository.load().vpnMirrorOptions(null, "8.8.8.8",
            identities = mapOf(mirror.id to VpnIdentity(mirror.address, "same-key")), key = "same-key").isNotEmpty())
    }

    @Test fun retryRequiresOneAvailableSelectedMirror() {
        val route = MirrorOption("mirror", "Finland", "9.9.9.9")
        val attempts = mutableListOf<String>()
        val retry: (String) -> Unit = { attempts.add(it) }
        for (id in listOf(null, "", "deleted", route.id))
            assertNull(mirrorRetryAction(emptyList(), id, retry))
        for (id in listOf(null, "", "deleted"))
            assertNull(mirrorRetryAction(listOf(route), id, retry))
        assertNull(mirrorRetryAction(listOf(route, route), route.id, retry))
        assertNull(mirrorRetryAction(listOf(route), route.id, null))
        checkNotNull(mirrorRetryAction(listOf(route), route.id, retry)).invoke()
        assertEquals(listOf(route.id), attempts)
    }

    @Test fun v2CloseIgnoresEmptyPollStartedBeforeNativeStop() {
        val polling = java.util.concurrent.CountDownLatch(1)
        var calls = 0
        val events = java.util.concurrent.ConcurrentLinkedQueue<String>()
        lateinit var sender: MirrorSender
        sender = MirrorSender({
            when (++calls) {
                1 -> {
                    polling.countDown()
                    while (!sender.draining) Thread.sleep(1)
                    null
                }
                2 -> byteArrayOf(1)
                3 -> byteArrayOf(2)
                else -> null
            }
        }, {
            if (events.isEmpty()) {
                events.add("rebind")
                false
            } else events.add("sent " + it.single())
        })
        val worker = kotlin.concurrent.thread(isDaemon = true) { while (sender.step()) Unit }
        assertTrue(polling.await(2, java.util.concurrent.TimeUnit.SECONDS))
        sender.drain(worker) { events.add("released") }
        assertFalse(worker.isAlive)
        assertEquals(listOf("rebind", "sent 1", "sent 2", "released"), events.toList())
    }

    @Test fun v2CloseWaitsForSendEvenAfterLastPacketLeavesQueue() {
        val inFlight = java.util.concurrent.CountDownLatch(1)
        val sent = java.util.concurrent.atomic.AtomicBoolean()
        lateinit var sender: MirrorSender
        sender = MirrorSender({ if (sent.get()) null else byteArrayOf(1) }, {
            inFlight.countDown()
            while (!sender.draining) Thread.sleep(1)
            sent.set(true)
            true
        })
        val worker = kotlin.concurrent.thread(isDaemon = true) { while (sender.step()) Unit }
        assertTrue(inFlight.await(2, java.util.concurrent.TimeUnit.SECONDS))
        sender.drain(worker) {
            assertTrue(sent.get())
            assertFalse(worker.isAlive)
        }
    }

    @Test fun closeKeepsOuterSessionUntilAcknowledgementAndRetransmitsAfterTimeout() {
        val events = mutableListOf<String>()
        var attempts = 0
        var acknowledged = false
        finishV3Close(
            prepare = { events.add("take receiver") },
            ready = { !acknowledged },
            request = { events.add("request"); true },
            transmit = { events.add("send") },
            receive = {
                if (++attempts == 1) throw java.net.SocketTimeoutException()
                events.add("closed")
                acknowledged = true
            },
            release = { events.add("release") },
        )
        assertEquals(listOf("take receiver", "request", "send", "send", "closed", "release"), events)
    }

    @Test fun closeReleasesOuterSessionOnMirrorFailure() {
        var releases = 0
        assertThrows(java.net.SocketException::class.java) {
            finishV3Close({}, { true }, { true }, { throw java.net.SocketException() },
                { fail("Receive must not run after a failed send") }, { releases++ })
        }
        assertEquals(1, releases)
    }

    @Test fun independentPhysicalProbesAreRejectedBeforeSending() {
        fun command(scope: String, operation: String) =
            org.json.JSONObject().put("scope", scope).put("operation", operation)
        for (request in listOf(command("udp_probe", "prepare"), command("control_ports", "begin"))) {
            val error = runCatching { requireMirroredAdminCommand(request) }.exceptionOrNull()
            assertEquals("mirror_udp_probe_unavailable", (error as AdministrationPreflightError).code)
        }
        requireMirroredAdminCommand(command("control_ports", "status"))
        requireMirroredAdminCommand(command("client", "capabilities"))
    }

    @Test fun mirrorFrameDecodesUnsignedPortAndRejectsMalformedReplies() {
        val host = java.net.InetAddress.getByAddress(byteArrayOf(8, 8, 8, 8))
        val packet = java.net.DatagramPacket(ByteArray(4), 4)
        unpackMirrorDatagram(byteArrayOf(-1, -2, 7, 8), packet, host)
        assertEquals(host, packet.address)
        assertEquals(65534, packet.port)
        assertArrayEquals(byteArrayOf(7, 8), packet.data.copyOf(packet.length))
        for (bad in listOf(byteArrayOf(1), byteArrayOf(0, 0, 1), byteArrayOf(1, 1, 1, 1, 1)))
            assertTrue(runCatching { unpackMirrorDatagram(bad, packet, host) }.isFailure)
    }

    @Test fun importedAndDeviceIssuedAccessKeepsStableMirrorIdAndRejectsDeletedMirror() = runBlocking {
        val jump = add("Finland", "9.9.9.9")
        val qr = parseServerQr(testInvitation())
        for (origin in listOf(InvitationOrigin.MY_SERVERS, InvitationOrigin.LOCAL_ISSUE)) {
            val before = repository.load()
            val input = ImportInvitation("Target", qr, origin, mirrorId = jump.id)
            val plan = InvitationPlan(input, before, null, true, false, false, emptyList())
            val result = repository.commitInvitation(plan, qr, UUID.randomUUID().toString())
            val target = result.settings.profiles.last()
            assertEquals(jump.id, target.vpnMirrorId)
            assertFalse(target.enabled)
            assertEquals(jump.id, repository.load().profiles.last().vpnMirrorId)
            assertTrue(result.settings.vpnMirrorOptions(jump.id, jump.address).isEmpty())
            assertTrue(runCatching { repository.saveMirror(jump, target.id, false) }.isFailure)
            val editor = SettingsEditor(secrets)
            editor.load(local.read())
            val changed = editor.stageVpnReplacement(target, parseServerQr(testInvitation(first = 12001)))
            assertEquals(jump.id, changed.profiles.last().vpnMirrorId)
        }
        repository.renameProfile(jump.id, "Renamed", jump.address)
        val saved = repository.load()
        val row = saved.profiles.last()
        assertEquals("Renamed", saved.requireMirror(row.vpnMirrorId, row.id, row.address)?.name)
        val missing = saved.copy(profiles = saved.profiles - saved.profiles.first())
        assertTrue(runCatching { missing.requireMirror(row.vpnMirrorId, row.id, row.address) }.isFailure)
        assertTrue(runCatching { saved.withMirror(row.id, row.id, false) }.isFailure)
        assertTrue(runCatching { saved.withMirror(row.id, "", false) }.isFailure)
    }
}
