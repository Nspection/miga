package org.miga.android

import android.content.Context
import android.content.ContextWrapper
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.runBlocking
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertSame
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test
import org.miga.android.update.UpdateMarker
import java.util.UUID

class VpnLaunchCoordinatorTest {
    private val dummyContext: Context = object : ContextWrapper(null) {
        override fun getApplicationContext(): Context = this
        override fun getPackageName(): String = "org.miga.android"
    }

    @Before fun clearQueueBefore() {
        PendingSession.clearAll()
    }

    @After fun clearQueueAfter() {
        PendingSession.clearAll()
    }

    private fun sampleSession(ip: String = "8.8.8.8"): SessionSettings =
        SessionSettings(
            mapOf("p1" to ServerSession(ip, 0x08080808, 5000, 5000, testInvitation(ip))),
            mapOf("com.example.app" to "p1"),
        )

    @Test fun multiSlotPendingSessionSupportsConcurrentSourcesAndClearAll() {
        val s1 = sampleSession("8.8.8.8")
        val s2 = sampleSession("1.1.1.1")

        val id1 = PendingSession.put(VpnLaunchSource.USER, s1)
        val id2 = PendingSession.put(VpnLaunchSource.BOOT, s2)
        assertTrue(id1 >= 1L)
        assertTrue(id2 > id1)
        assertNotEquals(id1, id2)

        val taken1 = PendingSession.take(id1)
        assertNotNull(taken1)
        assertEquals(VpnLaunchSource.USER, taken1!!.source)
        assertSame(s1, taken1.settings)
        assertNull(PendingSession.take(id1))

        val taken2 = PendingSession.take(id2)
        assertNotNull(taken2)
        assertEquals(VpnLaunchSource.BOOT, taken2!!.source)
        assertSame(s2, taken2.settings)

        val id3 = PendingSession.put(VpnLaunchSource.UPDATE_BACKGROUND, s1)
        val id4 = PendingSession.put(VpnLaunchSource.UPDATE_FOREGROUND, s2)
        PendingSession.discard(id3)
        assertNull(PendingSession.take(id3))
        assertNotNull(PendingSession.take(id4))

        val id5 = PendingSession.put(VpnLaunchSource.BOOT, s1)
        PendingSession.clearAll()
        assertNull(PendingSession.take(id5))
    }

    @Test fun bootChecksRejectDuplicateStartsAndEnforceOrder() {
        val recorded = mutableListOf<Pair<String, AutoRestoreFailureReason>>()
        var snapshotCalled = 0
        var startServiceCalled = 0

        // 1. Service running -> rejected silently without failure.
        run {
            var finished = false
            val engine = LaunchCoordinatorEngine(
                LaunchEnvironment(
                    isServiceRunning = { true },
                    isAnotherVpnActive = { true },
                    isVpnPrepared = { false },
                    prepareSnapshot = { snapshotCalled++; sampleSession() },
                    startVpnService = { _, _ -> startServiceCalled++ },
                    recordBootFailure = { _, k, r -> recorded.add(k to r) },
                    mainDispatcher = Dispatchers.Unconfined,
                ),
            )
            engine.launchFromBoot(dummyContext, "bc:1:bid:a") { finished = true }
            assertTrue(finished)
            assertTrue(recorded.isEmpty())
            assertEquals(0, snapshotCalled)
            assertEquals(0, startServiceCalled)
        }

        // 2. Other VPN active checked BEFORE VpnService.prepare().
        run {
            var finished = false
            var prepareChecked = false
            val engine = LaunchCoordinatorEngine(
                LaunchEnvironment(
                    isServiceRunning = { false },
                    isAppliedActive = { false },
                    currentPhase = { Phase.IDLE },
                    isAnotherVpnActive = { true },
                    isVpnPrepared = { prepareChecked = true; false },
                    prepareSnapshot = { snapshotCalled++; sampleSession() },
                    startVpnService = { _, _ -> startServiceCalled++ },
                    recordBootFailure = { _, k, r -> recorded.add(k to r) },
                    mainDispatcher = Dispatchers.Unconfined,
                ),
            )
            engine.launchFromBoot(dummyContext, "bc:1:bid:other") { finished = true }
            assertTrue(finished)
            assertFalse(prepareChecked)
            assertEquals(listOf("bc:1:bid:other" to AutoRestoreFailureReason.OTHER_VPN_ACTIVE), recorded)
            assertEquals(0, snapshotCalled)
        }

        // 3. Permission revoked checked BEFORE prepareSnapshot().
        recorded.clear()
        run {
            var finished = false
            val engine = LaunchCoordinatorEngine(
                LaunchEnvironment(
                    isServiceRunning = { false },
                    isAppliedActive = { false },
                    currentPhase = { Phase.IDLE },
                    isAnotherVpnActive = { false },
                    isVpnPrepared = { false },
                    prepareSnapshot = { snapshotCalled++; sampleSession() },
                    startVpnService = { _, _ -> startServiceCalled++ },
                    recordBootFailure = { _, k, r -> recorded.add(k to r) },
                    mainDispatcher = Dispatchers.Unconfined,
                ),
            )
            engine.launchFromBoot(dummyContext, "bc:1:bid:perm") { finished = true }
            assertTrue(finished)
            assertEquals(listOf("bc:1:bid:perm" to AutoRestoreFailureReason.PERMISSION_REVOKED), recorded)
            assertEquals(0, snapshotCalled)
        }
    }

    @Test fun bootBackgroundStartRestrictionRecordsFailureWithoutRetriesAndPreservesSlotCleanup() {
        val prefs = InMemorySharedPreferences()
        val store = BootRestoreStore(prefs) { 1000L }
        store.markEstablished()

        var phase = Phase.IDLE
        var startAttempts = 0
        var finished = false
        val engine = LaunchCoordinatorEngine(
            LaunchEnvironment(
                isServiceRunning = { false },
                isAppliedActive = { false },
                currentPhase = { phase },
                updatePhase = { p, _ -> phase = p },
                beginVpnState = { phase = Phase.STARTING },
                isAnotherVpnActive = { false },
                isVpnPrepared = { true },
                prepareSnapshot = { sampleSession() },
                startVpnService = { _, _ ->
                    startAttempts++
                    throw SecurityException("Background start restricted")
                },
                recordBootFailure = { _, k, r -> store.recordBootFailure(k, r) },
                mainDispatcher = Dispatchers.Unconfined,
            ),
        )

        engine.launchFromBoot(dummyContext, "bc:2:bid:bg") { finished = true }
        assertTrue(finished)
        assertEquals(1, startAttempts)
        assertEquals(AutoRestoreFailureReason.BACKGROUND_START_RESTRICTED, store.failure.value)
        assertTrue(store.desiredOn)
        assertEquals(Phase.IDLE, phase)
    }

    @Test fun mutualExclusionBetweenBootAndUpdateBackgroundAndCancelAll() = runBlocking {
        val gate = CompletableDeferred<SessionSettings>()
        val startedIds = mutableListOf<Long>()
        var phase = Phase.IDLE
        var cancelledMarker = false
        var stoppedByUser = false
        val bootFailures = mutableListOf<AutoRestoreFailureReason>()
        var bootFinished = false
        var updateFinished = false

        val engine = LaunchCoordinatorEngine(
            LaunchEnvironment(
                isServiceRunning = { false },
                isAppliedActive = { false },
                currentPhase = { phase },
                updatePhase = { p, _ -> phase = p },
                beginVpnState = { phase = Phase.STARTING },
                isAnotherVpnActive = { false },
                isVpnPrepared = { true },
                prepareSnapshot = { gate.await() },
                startVpnService = { _, id -> startedIds.add(id) },
                cancelUpdateMarker = { cancelledMarker = true },
                readUpdateMarker = {
                    UpdateMarker.Marker(48, 49, "1.4.18", true, UpdateMarker.STAGE_SUCCEEDED, 0, null, 1L, 7, false)
                },
                markStoppedByUser = { stoppedByUser = true },
                recordBootFailure = { _, _, r -> bootFailures.add(r) },
                mainDispatcher = Dispatchers.Unconfined,
            ),
        )

        engine.launchFromBoot(dummyContext, "bc:3:bid:boot") { bootFinished = true }
        assertTrue(engine.isBackgroundLaunchActive())
        assertFalse(engine.canAcceptAutoLaunch())

        // Duplicate UpdateVpnReceiver launch while BOOT is preparing must be rejected immediately.
        engine.launchFromUpdate(
            dummyContext,
            UpdateMarker.Marker(48, 49, "1.4.18", true, UpdateMarker.STAGE_SUCCEEDED, 0, null, 1L, 7, false),
        ) { updateFinished = true }
        assertTrue(updateFinished)
        assertFalse(bootFinished)

        // Cancel everything mid-flight.
        engine.cancelAll(dummyContext)
        assertTrue(cancelledMarker)
        assertTrue(stoppedByUser)
        assertFalse(engine.isBackgroundLaunchActive())

        gate.complete(sampleSession())
        assertTrue(bootFinished)
        assertTrue("Cancelled boot must not start service", startedIds.isEmpty())
        assertTrue("Cancelled boot must not record failure", bootFailures.isEmpty())
    }

    @Test fun updateLaunchEnqueuesUpdateBackgroundSource() {
        var phase = Phase.IDLE
        val launched = mutableListOf<Long>()
        var finished = false
        val marker = UpdateMarker.Marker(48, 49, "1.4.18", true, UpdateMarker.STAGE_SUCCEEDED, 0, null, 1L, 99, false)
        val expected = sampleSession()

        val engine = LaunchCoordinatorEngine(
            LaunchEnvironment(
                isServiceRunning = { false },
                isAppliedActive = { false },
                currentPhase = { phase },
                updatePhase = { p, _ -> phase = p },
                beginVpnState = { phase = Phase.STARTING },
                isVpnPrepared = { true },
                prepareSnapshot = { expected },
                startVpnService = { _, id -> launched.add(id) },
                readUpdateMarker = { marker },
                mainDispatcher = Dispatchers.Unconfined,
            ),
        )

        engine.launchFromUpdate(dummyContext, marker) { finished = true }
        assertTrue(finished)
        assertEquals(1, launched.size)
        val queued = PendingSession.take(launched.single())
        assertNotNull(queued)
        assertEquals(VpnLaunchSource.UPDATE_BACKGROUND, queued!!.source)
        assertSame(expected, queued.settings)
    }

    @Test fun snapshotPreservesSelectedProfileModeRulesAndVpnMirror() = runBlocking {
        val mirrorId = UUID.randomUUID().toString()
        val targetId = UUID.randomUUID().toString()
        val mirrorRef = UUID.randomUUID().toString()
        val targetRef = UUID.randomUUID().toString()
        val listId = UUID.randomUUID().toString()
        val mirrorProfile = ServerProfile(mirrorId, "Mirror", "9.9.9.9", 12000, 12010, mirrorRef, enabled = true)
        val targetProfile = ServerProfile(
            targetId, "Target", "8.8.8.8", 13000, 13010, targetRef,
            enabled = true, vpnMirrorId = mirrorId,
        )
        val saved = SavedSettings(
            profiles = listOf(mirrorProfile, targetProfile),
            activeProfileId = targetId,
            assignments = mapOf("com.example.app" to targetId),
            full = FullPreferences(enabled = false, profileId = targetId),
            library = RuleLibrary(
                lists = listOf(RuleList(listId, "Apps", apps = listOf("com.example.app"))),
                assignments = mapOf(targetId to mapOf(listId to true)),
                mode = RoutesMode.ORDINARY,
            ),
        )
        fun distinctInvitation(host: String, first: Int, last: Int): InvitationSecret {
            val raw = testInvitation(host, first = first, last = last)
            val json = org.json.JSONObject(java.util.Base64.getUrlDecoder().decode(raw.substring(6)).decodeToString())
            val encoder = java.util.Base64.getUrlEncoder().withoutPadding()
            json.put("server_key", encoder.encodeToString(ByteArray(32) { (it + host.first().code).toByte() }))
            return InvitationSecret("miga2:" + encoder.encodeToString(json.toString().toByteArray()))
        }
        val store = object : SettingsStore {
            override suspend fun read() = StoredSettings(SettingsCodec.encode(saved), saved.full)
            override suspend fun write(document: String, full: FullPreferences) {}
        }
        val secrets = object : SecretStore {
            private val values = mapOf(
                mirrorRef to distinctInvitation("9.9.9.9", first = 12000, last = 12010),
                targetRef to distinctInvitation("8.8.8.8", first = 13000, last = 13010),
            )
            override suspend fun put(ref: String, keys: InvitationSecret) {}
            override suspend fun get(ref: String) = values.getValue(ref)
            override suspend fun delete(ref: String) {}
        }

        val repo = SettingsRepository(store, secrets) { false }
        val snap = repo.snapshot(setOf("com.example.app"), directAvailable = true, source = routingDefaults(saved))
        assertEquals(CaptureMode.ASSIGNED_APPS, snap.captureMode)
        assertEquals(mapOf("com.example.app" to targetId), snap.assignments)
        assertEquals("9.9.9.9", snap.profiles.getValue(targetId).outer?.serverAddress)
    }

    @Test fun anotherVpnDetectorIgnoresOwnServiceAndChecksTransportVpn() {
        val dummyNetwork = android.net.Network::class.java
            .let { null as android.net.Network? }
        assertFalse(VpnLaunchCoordinator.isAnotherVpnActive(serviceRunning = true, activeNetwork = dummyNetwork) { true })
        assertFalse(VpnLaunchCoordinator.isAnotherVpnActive(serviceRunning = false, activeNetwork = null) { true })
    }
}
