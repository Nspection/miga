package org.miga.android

import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Test
import kotlinx.coroutines.runBlocking
import org.json.JSONArray
import org.json.JSONObject
import java.util.UUID

class VpsDirectoryTest {
    @Test fun sshServiceCommandsStayInOrderWhenAccessChanges() {
        val order = listOf(SshServiceCommand.START, SshServiceCommand.STOP, SshServiceCommand.RESTART)
        val disconnected = sshServiceControls(null, ownerConfirmed = false, blocked = false)
        val stale = sshServiceControls(true, ownerConfirmed = false, blocked = false)
        val unknown = sshServiceControls(null, ownerConfirmed = true, blocked = false)
        val pending = sshServiceControls(true, ownerConfirmed = true, blocked = true)
        val stopped = sshServiceControls(false, ownerConfirmed = true, blocked = false)
        val running = sshServiceControls(true, ownerConfirmed = true, blocked = false)
        for (controls in listOf(disconnected, stale, unknown, pending, stopped, running)) assertEquals(order, controls.keys.toList())
        for (controls in listOf(disconnected, stale, unknown, pending)) assertEquals(listOf(false, false, false), controls.values.toList())
        assertEquals(listOf(true, false, false), stopped.values.toList())
        assertEquals(listOf(false, true, true), running.values.toList())
    }

    @Test fun onlyOriginalCredentialCanRecoverPositiveLegacyGrant() {
        val old = ServerProfile("old", "VPN", "192.0.2.1", 12000, 12001, "stored")
        val cohort = setOf(old.adminCredentialKey)
        val accepted = JSONObject().put("management", 1)
        assertEquals(true, old.hasLegacyAdministrationProof(cohort, emptySet(), accepted))
        assertEquals(false, old.hasLegacyAdministrationProof(cohort, setOf(old.id), accepted))
        assertEquals(false, old.copy(id = "new").hasLegacyAdministrationProof(cohort, emptySet(), accepted))
        assertEquals(false, old.copy(secretRef = "new").hasLegacyAdministrationProof(cohort, emptySet(), accepted))
        assertEquals(false, old.hasLegacyAdministrationProof(cohort, emptySet(), JSONObject().put("management", 0)))
        assertEquals(false, old.hasLegacyAdministrationProof(cohort, emptySet(), JSONObject().put("error", "failed")))
        val target = VpnAdminTarget(old.id, VpnIdentity(old.address, "server-key"), "client-id")
        assertEquals(false, target.profileGrantKey(old) == target.profileGrantKey(old.copy(secretRef = "new")))
    }

    @Test fun sshEditAfterResumedImportPreservesCurrentAdministrationExclusions() {
        val initial = setOf("B", "previous")
        val values = mutableMapOf<String, Any>(removedAdminProfilesKey to initial)
        val directory = object : VpsDirectoryState {
            override fun read() = values.toMap()
            override fun update(change: (MutableMap<String, Any>) -> Unit) = true.also { change(values) }
        }
        val openedRows = listOf(Vps("ssh", "Before", "192.0.2.1", 22, "root"))
        directory.update { it[removedAdminProfilesKey] = removedAfterAdminImport(initial, "B", "A") }
        val edited = openedRows.map { it.copy(name = "After") }
        saveSshDirectory(directory, JSONArray(edited.map { it.json() }).toString())
        assertEquals(setOf("A", "previous"), values[removedAdminProfilesKey])
        assertEquals(edited, readVpsRows(values.getValue("servers") as String))
    }

    @Test fun postUploadGuardPinsInspectedVersionForUpdatesOnly() {
        assertEquals("", postUploadVersionCheck(null))
        assertThrows(IllegalArgumentException::class.java) { postUploadVersionCheck("1.3.0.8-unknown") }
        val guard = postUploadVersionCheck("1.3.0.8")
        assertEquals(true, guard.contains("/usr/local/miga_server"))
        assertEquals(true, guard.contains("""if current != "1.3.0.8": raise ValueError"""))
    }


    @Test fun confirmedInstallationSurvivesDirectoryReopenAndFullRemovalClearsTheBinding() {
        val endpoint = Vps("ssh", "VPS", "192.0.2.1", 22, "root", pin = "accepted")
        val identity = VpnIdentity(endpoint.host, "key")
        val original = listOf(endpoint)
        fun reopen(rows: List<Vps>) = readVpsRows(JSONArray(rows.map { it.json() }).toString())
        val confirmed = endpoint.copy(identity = identity, verified = true)
        val installed = reopen(original.withServiceStatus(confirmed, identity, endpoint.pin))
        assertEquals(identity, installed.single().confirmedIdentity)
        val profile = ServerProfile("vpn", "VPS", endpoint.host, 1024, 1027, "secret")
        val identities = mapOf(profile.id to identity)
        val card = administrationCards(installed, listOf(profile), identities, emptySet(), identities.keys).single()
        assertEquals(confirmed, card.ssh.single())
        assertEquals(profile, card.grants.single())
        val removed = confirmed.copy(identity = null, verified = false)
        assertEquals(null, reopen(installed.withServiceStatus(removed, null, endpoint.pin)).single().identity)
    }

    @Test fun capabilitiesKeepTheLinux1308ReadOnlySyntax() {
        val probe = JSONObject().put("operation", "capabilities")
        assertEquals(listOf("client", "capabilities", "--json"), adminCliArguments(UUID.randomUUID(), probe))
        val old = JSONObject().put("add_request_id", true)
        assertEquals(true, legacyCapabilities(old))
        assertEquals(false, legacyCapabilities(old.put("management", 1)))
        assertEquals(false, legacyCapabilities(JSONObject()))
        for (code in listOf("permission_denied", "server_not_running", "admin_connection_unavailable",
            "admin_response_unavailable", "admin_socket_unavailable", "admin_timeout", "identity_changed")) {
            assertEquals(false, legacyCapabilities(JSONObject().put("error", code).put("add_request_id", true)))
        }
    }

    @Test fun onlyOfferAnIdentifiedNewerServiceBundle() {
        assertEquals(true, newerService("1.3.0.8", "1.4.4"))
        assertEquals(true, newerService("1.4.9", "1.4.10"))
        assertEquals(false, newerService("1.4.4.0", "1.4.4"))
        assertEquals(false, newerService("1.4.4", "1.3.0.8"))
        assertEquals(false, newerService("1.3.0.8", ""))
        assertEquals(false, newerService(null, "1.4.4"))
        assertEquals(false, newerService("1.3.0.8-unknown", "1.4.4"))
    }

    @Test fun invitationCredentialsAreSeparateFromTheConnectionForm() {
        assertEquals(listOf(InvitationSshField.LOGIN, InvitationSshField.MASKED_PASSWORD,
            InvitationSshField.KEEP_PASSWORD), InvitationSshForm.EDIT.fields)
        assertEquals("Изменить", InvitationSshForm.EDIT.action)
        assertEquals(listOf(InvitationSshField.SERVER, InvitationSshField.LOGIN, InvitationSshField.PORT,
            InvitationSshField.MASKED_PASSWORD, InvitationSshField.KEEP_PASSWORD), InvitationSshForm.CONNECT.fields)
        assertEquals("Подключиться", InvitationSshForm.CONNECT.action)
    }

    @Test fun incompleteMirrorChoiceBlocksCardRetryAndOtherInvitationsUntilResolved() {
        val choice = CardMirrorChoice()
        assertEquals(true, choice.canConnect)
        choice.set("ssh", true)
        assertEquals(false, choice.canConnect)
        assertEquals(true, choice.canChoose("ssh"))
        assertEquals(false, choice.canChoose("grant"))
        choice.set("grant", false)
        assertEquals(false, choice.canConnect)
        val restored = CardMirrorChoice(choice.owner)
        assertEquals(false, restored.canConnect)
        restored.set("ssh", false)
        assertEquals(true, restored.canConnect)
        restored.set("grant", true)
        assertEquals(false, restored.canConnect)
        restored.set("grant", false)
        assertEquals(true, restored.canConnect)
    }

    @Test fun firstOwnerLoginInheritsTheAdministrativeMirrorOnly() {
        val profile = ServerProfile("grant", "VPS", "8.8.8.8", 1024, 1027, "secret",
            adminMirrorId = "mirror-b", vpnMirrorId = "vpn-only")
        val identity = VpnIdentity(profile.address, "key")
        val card = AdministrationCard(identity.cardId, identity, emptyList(), listOf(profile), setOf(profile.id))
        assertEquals("mirror-b", card.newOwnerLogin().adminMirrorId)
        val other = profile.copy(id = "other", adminMirrorId = null)
        val multiple = card.copy(profiles = listOf(profile, other), grantIds = setOf(profile.id, other.id))
        assertEquals("mirror-b", multiple.newOwnerLogin(profile.id).adminMirrorId)
        assertEquals(null, multiple.newOwnerLogin(other.id).adminMirrorId)
        assertEquals("", multiple.newOwnerLogin().adminMirrorId)
        assertEquals(null, card.copy(grantIds = emptySet()).newOwnerLogin().adminMirrorId)
    }

    @Test fun invitedOwnerUsesSeparateSshPortAndOnlyBindsAfterMatchingHostAndKey() {
        val profile = ServerProfile("vpn", "VPS", "192.0.2.1", 1024, 1027, "secret")
        val identity = VpnIdentity(profile.address, "key")
        val ids = mapOf(profile.id to identity)
        val rows = emptyList<Vps>()
        val card = administrationCards(rows, listOf(profile), ids, emptySet(), ids.keys).single()
        val draft = card.newOwnerLogin()
        assertEquals(22, draft.port)
        assertEquals(profile.address, draft.host)
        assertEquals(null, draft.confirmedIdentity)
        val retry = draft.copy(port = 2222, user = "owner")
        for (wrong in listOf(null, identity.copy(publicKey = "other"))) {
            assertThrows(IllegalStateException::class.java) { card.validateOwnerLogin(retry, wrong, rows) }
        }
        assertEquals(emptyList<Vps>(), rows)
        card.validateOwnerLogin(retry, identity, rows)
        val saved = rows.withNewSshEndpoint(retry, identity, "accepted")
        val merged = administrationCards(saved, listOf(profile), ids, emptySet(), ids.keys).single()
        assertEquals(card.id, merged.id)
        assertEquals(2222, merged.ssh.single().port)
        assertEquals("owner", merged.ssh.single().user)
        assertEquals(listOf(profile), merged.grants)
        assertThrows(IllegalStateException::class.java) { card.validateOwnerLogin(retry, identity, saved) }
    }

    @Test fun sshFailureReflectsCurrentInvitationAccess() {
        val failure = "SSH недоступен · тайм-аут"
        assertEquals("$failure. Нет действующего приглашения.", sshFailureMessage(failure, false, false))
        assertEquals(failure, sshFailureMessage(failure, true, false))
        assertEquals("$failure. Подключились по приглашению администратора.", sshFailureMessage(failure, true, true))
    }

    @Test fun explicitAdminReimportRestoresOnlyTheMatchingVisibleVpnProfile() {
        val profile = ServerProfile("vpn", "VPN", "192.0.2.1", 1024, 1027, "secret")
        val other = profile.copy(id = "other", secretRef = "other-secret")
        val profiles = listOf(profile, other)
        val identities = profiles.associate { it.id to VpnIdentity(it.address, "key") }
        val grants = identities.keys
        val removed = setOf(profile.id, other.id)
        assertEquals(emptyList<AdministrationCard>(), administrationCards(emptyList(), profiles, identities, removed, grants))
        val restored = removedAfterAdminImport(removed, profile.id, null)
        val card = administrationCards(emptyList(), profiles, identities, restored, grants).single()
        assertEquals(profiles, card.profiles)
        assertEquals(listOf(profile), card.grants)
        assertEquals(setOf(profile.id), removedAfterAdminImport(restored, other.id, profile.id))
    }

    @Test fun portsFromAnotherVpsCannotBeAppliedInsideThisCard() {
        val local = ServerProfile("a", "A", "192.0.2.1", 1024, 1027, "secret-a")
        val other = local.copy(id = "b", secretRef = "secret-b")
        val card = AdministrationCard("card", null, emptyList(), listOf(local))
        assertEquals(listOf(local), portImportTargets(listOf(local, other), card))
        assertEquals(emptyList<ServerProfile>(), portImportTargets(listOf(other), card))
        assertEquals(emptyList<ServerProfile>(), portImportTargets(listOf(local), card.copy(profiles = emptyList())))
        assertEquals(listOf(other), portImportTargets(listOf(other), null))
    }

    @Test fun newVpsStartsWithStandardPortValue() {
        assertEquals("22", vpsPortDraft(null))
    }

    @Test fun existingVpsOpensWithSavedPort() {
        assertEquals("2222", vpsPortDraft(2222))
        assertEquals("22", vpsPortDraft(22))
    }

    @Test fun newSshEndpointNeedsAnAcceptedHostKeyAndCannotReplaceAnExistingRow() {
        val old = Vps("earlier", "Старый", "192.0.2.1", 22, "root")
        val draft = Vps("new", "Новый", "192.0.2.2", 22, "root")
        val saved = listOf(old)
        assertThrows(IllegalArgumentException::class.java) { saved.withNewSshEndpoint(draft, null, "") }
        val next = saved.withNewSshEndpoint(draft, null, "SHA256:accepted")
        assertEquals(listOf(old), saved)
        assertEquals(old, next.first())
        assertEquals("SHA256:accepted", next.last().pin)
        assertEquals(null, next.last().confirmedIdentity)
        assertThrows(IllegalArgumentException::class.java) {
            next.withNewSshEndpoint(draft.copy(id = "other"), null, "SHA256:accepted")
        }
    }

    @Test fun authenticatedSshCreatesOneSelectableCardWithOrWithoutMigaInstalled() {
        val draft = Vps("new", "Новый", "192.0.2.2", 22, "root")
        for (identity in listOf(null, VpnIdentity(draft.host, "key"))) {
            val rows = emptyList<Vps>().withNewSshEndpoint(draft, identity, "SHA256:accepted")
            val card = administrationCards(rows, emptyList(), emptyMap()).single()
            assertEquals(draft.id, card.ssh.single().id)
            assertEquals(identity, card.identity)
        }
    }

    @Test fun onlyConfirmedIdentityMergesSshEndpointsAndVpnProfiles() {
        val host = "192.0.2.1"
        val primary = VpnIdentity(host, "primary")
        val other = VpnIdentity(host, "other")
        val endpoint = Vps("ssh-1", "VPS", host, 22, "operator", primary, pin = "pinned")
        val extra = endpoint.copy(id = "ssh-2", port = 2222)
        val unverified = endpoint.copy(id = "ssh-3", verified = false)
        val primaryProfile = ServerProfile("profile-1", "VPS", host, 1024, 1027, "local-1")
        val otherProfile = primaryProfile.copy(id = "profile-2", secretRef = "local-2")
        val cards = administrationCards(listOf(endpoint, extra, unverified), listOf(primaryProfile, otherProfile),
            mapOf(primaryProfile.id to primary, otherProfile.id to other), grantIds = setOf(otherProfile.id))

        assertEquals(3, cards.size)
        assertEquals(listOf(endpoint, extra), cards.single { it.identity == primary }.ssh)
        assertEquals(listOf(primaryProfile), cards.single { it.identity == primary }.profiles)
        assertEquals(emptyList<Vps>(), cards.single { it.identity == other }.ssh)
        assertEquals(listOf(otherProfile), cards.single { it.identity == other }.profiles)
        assertEquals(listOf(unverified), cards.single { it.identity == null }.ssh)
    }

    @Test fun onlyActiveSelectedGrantCanReachDeviceSave() = runBlocking {
        val now = System.currentTimeMillis() / 1000L
        val saved = mutableListOf<String>()
        suspend fun attempt(name: String, expiry: Any?, pending: Any?) {
            val row = JSONObject().put("id", "selected").put("role", "admin")
            if (expiry != null) row.put("expires_at", expiry)
            if (pending != null) row.put("one_time", pending)
            val page = JSONObject().put("clients", JSONArray()
                .put(JSONObject().put("id", "other").put("role", "admin")).put(row))
            if (isAdminClient("selected", requireActive = true) { page }) saved.add(name)
        }
        attempt("expired", now - 1, false)
        attempt("boundary", now, false)
        attempt("pending", now + 3600, true)
        attempt("malformed", "0", false)
        attempt("null", JSONObject.NULL, false)
        attempt("unconfirmed", 0, "false")
        assertEquals(emptyList<String>(), saved)
        attempt("active", now + 3600, false)
        attempt("unlimited", 0, false)
        attempt("legacy", null, null)
        assertEquals(listOf("active", "unlimited", "legacy"), saved)
    }

    @Test fun roleProofRequiresTheSameClientAcrossPages() = runBlocking {
        suspend fun pages(command: JSONObject): JSONObject = if (command.has("after")) {
            assertEquals("next", command.getString("after"))
            JSONObject("""{"clients":[{"id":"admin-id","role":"admin"}],"next":null}""")
        } else JSONObject("""{"clients":[{"id":"regular-id","role":"user"}],"next":"next"}""")
        assertEquals(true, isAdminClient("admin-id", request = ::pages))
        assertEquals(false, isAdminClient("regular-id", request = ::pages))
        assertEquals(false, isAdminClient("unlisted-id", request = ::pages))
    }

    @Test fun removedVpsDoesNotReappearFromItsSavedProfiles() {
        val host = "192.0.2.1"
        val identity = VpnIdentity(host, "primary")
        val endpoint = Vps("ssh-1", "VPS", host, 22, "operator", identity, pin = "pinned")
        val invitation = ServerProfile("admin", "VPS", host, 1024, 1027, "local-1", hiddenFromRoutes = true)
        val tunnel = invitation.copy(id = "tunnel", secretRef = "local-2", hiddenFromRoutes = false)
        val other = invitation.copy(id = "other", address = "192.0.2.2", secretRef = "local-3")
        val profiles = listOf(invitation, tunnel, other)
        val identities = mapOf(invitation.id to identity, tunnel.id to identity,
            other.id to VpnIdentity(other.address, "other"))
        val card = administrationCards(listOf(endpoint), profiles, identities).first()
        val removed = card.profiles.map { it.id }.toSet()

        assertEquals(listOf(other), administrationCards(emptyList(), profiles, identities, removed, setOf(invitation.id, other.id)).flatMap { it.profiles })
        assertEquals(emptyList<AdministrationCard>(), administrationCards(emptyList(), profiles, emptyMap(), removed, setOf(other.id)))
        assertEquals(listOf(invitation, tunnel),
            administrationCards(listOf(endpoint), profiles, identities, removed).first().profiles)
    }

    @Test fun sshUsesOnlyCatalogCommandsAndTreatsInvitationNameAsAnArgument() {
        val id = UUID.fromString("00000000-0000-0000-0000-000000000001")
        val name = "O'Brien; --role"
        val invitation = JSONObject().put("operation", "add").put("name", name).put("role", "user")
        assertEquals(listOf("client", "add", "--json", "--request-id", "00000000000000000000000000000001",
            "--name", name, "--role", "user"), adminCliArguments(id, invitation))
        assertThrows(IllegalArgumentException::class.java) {
            adminCliArguments(id, JSONObject().put("scope", "server").put("operation", "stop"))
        }
    }

    @Test fun activeSshRetainsPriorityWhenAuthorizationIsDenied() {
        val first = Vps("ssh-1", "VPS", "192.0.2.1", 22, "operator", pin = "pinned")
        val second = first.copy(id = "ssh-2", port = 2222)
        val chosen = preferredSshEndpoint(listOf(first, second), first.id) { it.id == second.id }
        assertEquals(second, chosen)
        assertEquals(listOf("SSH denied"), administrationCandidates("SSH denied", listOf("MIGA admin")))
        assertEquals(listOf("MIGA admin"), administrationCandidates(null, listOf("MIGA admin")))
    }

    @Test fun authenticatedSshInvalidatesCachedVpnWhileSshPermissionsArePending() {
        val endpoint = Vps("ssh", "VPS", "192.0.2.1", 22, "operator", pin = "pinned")
        var authenticated = false
        fun selection() = administrationSsh<Any>(listOf(endpoint), null, { null }, { authenticated })
        val vpn = AdministrationProbe(selection(), "VPN")
        assertEquals(true, selection().permits(null))
        assertEquals("VPN", vpn.forSource(selection()))

        authenticated = true
        assertEquals(false, selection().permits(null))
        assertEquals(null, vpn.forSource(selection()))
    }

    @Test fun lossOfSudoDoesNotSplitConfirmedCard() {
        val identity = VpnIdentity("192.0.2.1", "key")
        val ssh = Vps("ssh", "VPS", identity.host, 22, "operator", identity, "SHA256:pinned")
        val vpn = ServerProfile("vpn", "VPS", identity.host, 1024, 1027, "local")
        val withoutSudo = ssh.observeIdentity(null, "pinned")
        assertEquals(identity, withoutSudo.confirmedIdentity)
        assertEquals(listOf(withoutSudo), administrationCards(listOf(withoutSudo), listOf(vpn),
            mapOf(vpn.id to identity)).single().ssh)
        assertEquals(null, ssh.observeIdentity(null, "changed").confirmedIdentity)
    }

    @Test fun portUpdateKeepsAdminCardButNewKeyChangesIt() = runBlocking {
        val identity = VpnIdentity("192.0.2.1", "key")
        val vpn = ServerProfile("vpn", "VPS", identity.host, 1024, 1027, "local")
        val original = VpnDirectoryProfiles().refresh(listOf(vpn)) { identity }
        val before = administrationCards(emptyList(), original.profiles, original.identities, grantIds = setOf(vpn.id)).single()

        val update = original.refresh(listOf(vpn.copy(firstPort = 1028, lastPort = 1031, secretRef = "ports"))) {
            assertEquals(before.id, administrationCards(emptyList(), original.profiles, original.identities, grantIds = setOf(vpn.id)).single().id)
            identity
        }
        val after = administrationCards(emptyList(), update.profiles, update.identities, grantIds = setOf(vpn.id)).single()
        assertEquals(before.id, after.id)
        assertEquals(1028, after.profile?.firstPort)

        val renewed = update.refresh(listOf(vpn.copy(secretRef = "new key"))) { identity.copy(publicKey = "new") }
        assertEquals(identity.copy(publicKey = "new").cardId,
            administrationCards(emptyList(), renewed.profiles, renewed.identities, grantIds = setOf(vpn.id)).single().id)
    }

    @Test fun ordinaryProfileNeverCreatesManagementAndCannotReplaceADeletedGrant() {
        val identity = VpnIdentity("192.0.2.1", "key")
        val vpn = ServerProfile("vpn", "VPN", identity.host, 1024, 1027, "ordinary")
        val grant = vpn.copy(id = "grant", secretRef = "admin", hiddenFromRoutes = true)
        val ssh = Vps("ssh", "VPS", identity.host, 22, "root", identity, "pinned")
        val keys = mapOf(vpn.id to identity, grant.id to identity)
        for (ordinary in listOf(vpn, vpn.copy(hiddenFromRoutes = true))) {
            assertEquals(emptyList<AdministrationCard>(), administrationCards(emptyList(), listOf(ordinary), keys))
            val owner = administrationCards(listOf(ssh), listOf(ordinary), keys).single()
            assertEquals(emptyList<ServerProfile>(), owner.grants)
            assertEquals(listOf(ordinary), owner.profiles)
            val both = listOf(ordinary, grant)
            val grants = setOf(grant.id)
            val mixed = administrationCards(listOf(ssh), both, keys, grantIds = grants).single()
            assertEquals(listOf(grant), mixed.grants)
            assertEquals(listOf(ssh), mixed.ssh)
            assertEquals(emptyList<ServerProfile>(), administrationCards(listOf(ssh), both, keys, grants, grants).single().grants)
            assertEquals(emptyList<AdministrationCard>(), administrationCards(emptyList(), both, keys, grants, grants))
        }
    }

    @Test fun grantProofIsBoundToPublicKeyHostAndClientButSurvivesPortChanges() {
        val target = VpnAdminTarget("profile", VpnIdentity("192.0.2.1", "key"), "client")
        assertEquals(false, target.grantKey == target.copy(clientId = "ordinary").grantKey)
        assertEquals(false, target.grantKey == target.copy(identity = target.identity.copy(publicKey = "new")).grantKey)
        assertEquals(false, target.grantKey == target.copy(identity = target.identity.copy(host = "192.0.2.2")).grantKey)
    }

    @Test fun credentialEditCanForgetPasswordWithoutTypingAndNeedsPasswordToStoreAgain() {
        val row = Vps("ssh", "VPS", "192.0.2.1", 22, "root")
        assertEquals(true, validSshEdit(row, "root", "", true, false))
        assertEquals(false, validSshEdit(row, "root", "", false, true))
        assertEquals(false, validSshEdit(row, "new", "", true, true))
        assertEquals(true, validSshEdit(row, "new", "DEMO", false, true))
        assertEquals(false, validSshEdit(row, "", "DEMO", false, true))
        assertEquals(true, validSshEdit(row, "root", "DEMO", true, true))
    }

    @Test fun vpnActionDependsOnServerStatusAndKeepsSessionCount() {
        val reply = JSONObject().put("version", "1.4.3").put("sessions", 4).put("vpn_paused", false)
        val running = vpnOverview(reply)
        assertEquals("Остановить VPN", running.command)
        assertEquals("VPN работает · MIGA 1.4.3 · сеансов MIGA 4", running.description)
        assertEquals("Возобновить VPN", vpnOverview(reply.put("vpn_paused", true)).command)
    }
}
