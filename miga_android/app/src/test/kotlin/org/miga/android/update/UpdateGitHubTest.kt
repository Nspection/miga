package org.miga.android.update

import androidx.datastore.core.DataStore
import androidx.datastore.preferences.core.PreferenceDataStoreFactory
import androidx.datastore.preferences.core.Preferences
import androidx.datastore.preferences.core.emptyPreferences
import kotlinx.coroutines.flow.MutableStateFlow
import java.io.ByteArrayInputStream
import java.io.File
import java.io.IOException
import java.io.InputStream
import java.net.HttpURLConnection
import java.net.URI
import java.net.SocketException
import java.net.SocketTimeoutException
import java.net.UnknownHostException
import java.security.MessageDigest
import java.security.cert.CertificateException
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import javax.net.ssl.SSLHandshakeException
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.cancelAndJoin
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withContext
import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder

class UpdateGitHubTest {
    @get:Rule val temp = TemporaryFolder()

    private val api = "https://api.github.com/repos/Nspection/miga/releases"
    private val web = "https://github.com/Nspection/miga/releases"
    private val storage = "https://release-assets.githubusercontent.com/github-production-release-asset/111/44444444-3333-2222-1111-123456789abc?sig=fixture"

    private fun release(id: Int, qa: Boolean = true, draft: Boolean = false,
                        names: List<String> = listOf("manifest.json", "MIGA-1.3.19-qa.apk")): JSONObject {
        val tag = "unrelated-tag-$id"
        return JSONObject().put("id", id).put("draft", draft).put("prerelease", qa)
            .put("tag_name", tag).put("url", "$api/$id").put("html_url", "$web/tag/$tag")
            .put("assets", JSONArray(names.mapIndexed { index, name ->
                val assetId = id * 10 + index + 1
                JSONObject().put("id", assetId).put("name", name)
                    .put("url", "$api/assets/$assetId")
                    .put("browser_download_url", "$web/download/$tag/$name")
            }))
    }

    private fun fixture(
        body: ByteArray = byteArrayOf(), status: Int = 200, headers: Map<String, String> = emptyMap(),
    ): (URI) -> HttpURLConnection = { Response(it, body, status, headers) }

    @Test fun catalogFiltersDraftsAndChannelAndBoundsManifestRequests() = runBlocking {
        val log = java.util.Collections.synchronizedList(mutableListOf<String>())
        val items = JSONArray(listOf(release(9, draft = true), release(8, qa = false),
            release(7), release(6), release(5), release(4)) + (10..20).map { release(it) })
        val github = UpdateGitHub { uri ->
            log += uri.toString()
            when {
                uri.host == "api.github.com" -> fixture(items.toString().toByteArray())(uri)
                uri.path.endsWith("/manifest.json") -> fixture(byteArrayOf(1))(uri)
                else -> error("Unexpected request $uri")
            }
        }
        val qa = github.catalog("qa")
        assertEquals(listOf(7L, 6L, 5L), qa.manifests.map { it.release.id })
        assertFalse(qa.incomplete)
        assertTrue(qa.windowLimited)
        assertEquals("$api?per_page=30&page=1", log.first())
        assertEquals(4, log.size)
        assertFalse(log.any { it.contains("unrelated-tag-4") })
        log.clear()
        assertEquals(listOf(8L), github.catalog("stable").manifests.map { it.release.id })
        assertEquals(2, log.size)
    }

    @Test fun pageLimitIsNeutralWhenNoCheckedReleaseMatchesTheChannel() = runBlocking {
        val pages = mutableListOf<String>()
        val github = UpdateGitHub { uri ->
            pages += uri.toString()
            val base = pages.size * 100
            fixture(JSONArray((1..30).map { release(base + it) }).toString().toByteArray(),
                headers = mapOf("Link" to "<https://api.github.com/ignored>; rel=\"next\""))(uri)
        }
        val catalog = github.catalog("stable")
        assertTrue(catalog.manifests.isEmpty())
        assertTrue(catalog.windowLimited)
        assertFalse(catalog.incomplete)
        assertEquals(listOf("$api?per_page=30&page=1", "$api?per_page=30&page=2"), pages)
        val state = UpdateUiState(githubWindowLimited = catalog.windowLimited, partialCheck = catalog.incomplete)
        assertEquals(UpdateLastCheckRecord.OUTCOME_GITHUB_WINDOW, state.noUpdateOutcome)
        val record = UpdateLastCheckRecord(java.time.Instant.EPOCH, state.noUpdateOutcome, null, "1.4.20")
        assertEquals("В проверенных выпусках GitHub обновлений нет.", lastResultText(record))
        assertEquals(UpdateLastCheckRecord.OUTCOME_PARTIAL, state.copy(partialCheck = true).noUpdateOutcome)
    }

    @Test fun missingManifestAfterValidReleaseKeepsItsCandidateAndMarksPartialResult() = runBlocking {
        val signed = ManifestFixture().build()
        val listing = JSONArray(listOf(release(3), release(2, names = listOf("standalone.apk"))))
        val github = UpdateGitHub { uri ->
            if (uri.host == "api.github.com") fixture(listing.toString().toByteArray())(uri) else fixture(signed)(uri)
        }
        val result = github.catalog("qa")
        assertTrue(result.incomplete)
        assertFalse(result.windowLimited)
        val verifier = UpdateVerifier(UpdateFixture.keys(), "qa", allowLocalSource = false)
        val (candidate, authentic) = GitHubSelection.authenticated(result, verifier, UpdateFixture.NOW).single()
        assertEquals(3L, candidate.release.id)
        val stored = StoredUpdateState()
        val selected = verifier.verifyPolicy(authentic, UpdateFixture.installed(), stored)
        assertNotNull(candidate.release.asset(selected.release.url.substringAfterLast('/')))
    }

    @Test fun failedManifestRequestsAfterValidReleaseMarkPartialResult() = runBlocking {
        val listing = JSONArray(listOf(release(3), release(2))).toString().toByteArray()
        val signed = ManifestFixture().build()
        val errors = listOf<(URI) -> HttpURLConnection>(fixture(status = 404), fixture(status = 429), {
            throw java.net.SocketTimeoutException("fixture timeout")
        })
        for (failure in errors) {
            val github = UpdateGitHub { uri ->
                when {
                    uri.host == "api.github.com" -> fixture(listing)(uri)
                    uri.path.contains("unrelated-tag-3") -> fixture(signed)(uri)
                    else -> failure(uri)
                }
            }
            val catalog = github.catalog("qa")
            assertEquals(listOf(3L), catalog.manifests.map { it.release.id })
            assertTrue(catalog.incomplete)
            assertFalse(catalog.windowLimited)
        }
    }

    @Test fun unavailableOrMalformedSecondPagePreservesVerifiedOffer() = runBlocking {
        val listing = JSONArray(listOf(release(3))).toString().toByteArray()
        val signed = ManifestFixture().build()
        val failures = listOf(fixture(status = 429), fixture("[".toByteArray()),
            fixture("[{\"prerelease\":true}]".toByteArray()))
        for (failure in failures) {
            val github = UpdateGitHub { uri ->
                when {
                    uri.host != "api.github.com" -> fixture(signed)(uri)
                    uri.query.endsWith("page=1") -> fixture(listing,
                        headers = mapOf("Link" to "<https://api.github.com/ignored>; rel=\"next\""))(uri)
                    else -> failure(uri)
                }
            }
            val catalog = github.catalog("qa")
            assertTrue(catalog.incomplete)
            assertFalse(catalog.windowLimited)
            val verifier = verifierForTests()
            val (candidate, authentic) = GitHubSelection.authenticated(catalog, verifier, UpdateFixture.NOW).single()
            assertEquals(3L, candidate.release.id)
            val offer = verifier.verifyPolicy(authentic, UpdateFixture.installed(), StoredUpdateState())
            assertNotNull(candidate.release.asset(offer.release.url.substringAfterLast('/')))
        }
    }

    @Test fun unsafeUrlOnSecondPageStillAbortsCatalog() = runBlocking {
        val listing = JSONArray(listOf(release(3))).toString().toByteArray()
        val invalid = JSONArray(listOf(release(2).put("html_url", "https://wrong.example.org")))
            .toString().toByteArray()
        val signed = ManifestFixture().build()
        val github = UpdateGitHub { uri ->
            when {
                uri.host != "api.github.com" -> fixture(signed)(uri)
                uri.query.endsWith("page=1") -> fixture(listing,
                    headers = mapOf("Link" to "rel=\"next\""))(uri)
                else -> fixture(invalid)(uri)
            }
        }
        val error = runCatching { github.catalog("qa") }.exceptionOrNull()
        assertEquals(UpdateCodes.URL, (error as? UpdateException)?.code)
    }

    @Test fun commonDeadlineKeepsVerifiedManifestAndDisconnectsUnfinishedRequest() = runBlocking {
        val first = JSONArray(listOf(release(2))).toString().toByteArray()
        val second = JSONArray(listOf(release(3))).toString().toByteArray()
        val signed = ManifestFixture().build()
        val disconnected = CountDownLatch(1)
        val stalled = CountDownLatch(1)
        val github = UpdateGitHub { uri ->
            when {
                uri.query?.endsWith("page=1") == true -> {
                    Thread.sleep(75)
                    fixture(first, headers = mapOf("Link" to "rel=\"next\""))(uri)
                }
                uri.query?.endsWith("page=2") == true -> {
                    Thread.sleep(75)
                    fixture(second)(uri)
                }
                uri.path.contains("unrelated-tag-3") -> fixture(signed)(uri)
                else -> object : Response(uri, byteArrayOf(), 200, emptyMap()) {
                    override fun getResponseCode(): Int {
                        stalled.countDown()
                        check(disconnected.await(5, TimeUnit.SECONDS))
                        return 200
                    }
                    override fun disconnect() { disconnected.countDown() }
                }
            }
        }
        val result = github.catalog("qa", budgetMs = 1_000)
        assertTrue(result.incomplete)
        assertEquals(0L, stalled.count)
        assertTrue(withContext(Dispatchers.IO) { disconnected.await(5, TimeUnit.SECONDS) })
        val verifier = verifierForTests()
        val (candidate, authentic) = GitHubSelection.authenticated(result, verifier, UpdateFixture.NOW).single()
        assertEquals(3L, candidate.release.id)
        val offer = verifier.verifyPolicy(authentic, UpdateFixture.installed(), StoredUpdateState())
        assertNotNull(candidate.release.asset(offer.release.url.substringAfterLast('/')))
    }

    @Test fun stalledSecondPageDoesNotHoldUpManifestFromFirstPage() = runBlocking {
        val listing = JSONArray(listOf(release(3))).toString().toByteArray()
        val signed = ManifestFixture().build()
        val disconnected = CountDownLatch(1)
        val github = UpdateGitHub { uri ->
            when {
                uri.query?.endsWith("page=1") == true -> fixture(listing, headers = mapOf("Link" to "rel=\"next\""))(uri)
                uri.host == "api.github.com" -> object : Response(uri, byteArrayOf(), 200, emptyMap()) {
                    override fun getResponseCode(): Int {
                        check(disconnected.await(5, TimeUnit.SECONDS))
                        return 200
                    }
                    override fun disconnect() { disconnected.countDown() }
                }
                else -> fixture(signed)(uri)
            }
        }
        val result = github.catalog("qa", budgetMs = 1_000)
        assertTrue(result.incomplete)
        assertEquals(3L, result.manifests.single().release.id)
        assertTrue(withContext(Dispatchers.IO) { disconnected.await(5, TimeUnit.SECONDS) })
    }

    @Test fun manifestTransportTrustErrorStillAbortsPartialCatalog() = runBlocking {
        val listing = JSONArray(listOf(release(3), release(2))).toString().toByteArray()
        val good = ManifestFixture().build()
        val github = UpdateGitHub { uri ->
            when {
                uri.host == "api.github.com" -> fixture(listing)(uri)
                uri.path.contains("unrelated-tag-3") -> fixture(good)(uri)
                else -> throw SSLHandshakeException("fixture TLS failure")
            }
        }
        val error = runCatching { github.catalog("qa") }.exceptionOrNull()
        assertEquals(UpdateCodes.TLS, (error as? UpdateException)?.code)
    }

    @Test fun staleGithubCatalogLeavesRetryAndFreshSiteOffersSubjectToCurrentPolicy() {
        val verifier = verifierForTests()
        val github100 = ManifestFixture(sequence = 100)
        val site101 = ManifestFixture(sequence = 101).build()
        val site102 = ManifestFixture(sequence = 102).build()
        val accepted = verifier.verifyAuthentic(site101, UpdateFixture.NOW)
        val stored = StoredUpdateState(sequence = 101, keyId = UpdateFixture.KEY_ID,
            manifestSha256 = accepted.manifestSha256)
        fun catalog(bytes: ByteArray) = GitHubCatalog(
            listOf(GitHubManifest(GitHubRelease(1, emptyList()), bytes)), incomplete = false,
        )
        val candidates = GitHubSelection.authenticated(catalog(github100.build()), verifier, UpdateFixture.NOW)
        assertTrue(GitHubSelection.eligible(candidates, verifier, stored).isEmpty())
        val original = verifier.verifyPolicy(candidates.single().second, UpdateFixture.installed(), StoredUpdateState())
        val retry = verifier.verify(site101, UpdateFixture.installed(), stored, UpdateFixture.NOW)
        assertTrue(retry.retry)
        assertTrue(UpdateGitHub.exactArtifact(original.release, retry.release))
        assertEquals(102L, verifier.verify(site102, UpdateFixture.installed(), stored, UpdateFixture.NOW).payload.sequence)
        fun reject(expected: String, bytes: ByteArray, state: StoredUpdateState = stored) {
            val error = runCatching {
                verifier.verify(bytes, UpdateFixture.installed(), state, UpdateFixture.NOW)
            }.exceptionOrNull()
            assertEquals(expected, (error as? UpdateException)?.code)
        }
        reject(UpdateCodes.SEQUENCE, github100.build())
        reject(UpdateCodes.SEQUENCE_CONFLICT, ManifestFixture(sequence = 101, versionCode = 26).build())
        reject(UpdateCodes.KEY_REVOKED, site101, stored.copy(revokedKeys = setOf(UpdateFixture.KEY_ID)))
        reject(UpdateCodes.REVOKED_OFFERED, site101, stored.copy(revokedReleases = setOf("25")))
        reject(UpdateCodes.REVOKED, site101, stored.copy(pauseSequence = 101))
        reject(UpdateCodes.SIG_INVALID, ManifestFixture(sequence = 102).envelope(keyPair = UpdateFixture.rotationKeyPair))
        val badGitHub = catalog(github100.envelope(keyPair = UpdateFixture.rotationKeyPair))
        assertEquals(UpdateCodes.SIG_INVALID, (runCatching {
            GitHubSelection.authenticated(badGitHub, verifier, UpdateFixture.NOW)
        }.exceptionOrNull() as? UpdateException)?.code)
        assertEquals(UpdateCodes.KEY_REVOKED, (runCatching {
            GitHubSelection.eligible(candidates, verifier, stored.copy(revokedKeys = setOf(UpdateFixture.KEY_ID)))
        }.exceptionOrNull() as? UpdateException)?.code)
    }

    @Test fun storageFailureAfterSiteFallbackRetriesTheVerifiedApkWithTheNewOfferKey() = runBlocking {
        val verifier = verifierForTests()
        val installed = UpdateFixture.installed()
        val now = UpdateFixture.NOW
        val source = UpdateSource(UpdateSourceKind.SITE, UpdateDefaults.SOURCE_ORIGIN,
            UpdateSourcePriority.SELECTED, preferGitHub = true)
        val apk = byteArrayOf(1, 2, 3)
        val cached = temp.newFile().apply { writeBytes(apk) }
        val hash = UpdateNetwork.hashFile(cached)
        val githubBytes = ManifestFixture(sequence = 100, size = cached.length(), sha256 = hash).build()
        val siteBytes = ManifestFixture(sequence = 101, size = cached.length(), sha256 = hash).build()
        val github = verifier.verify(githubBytes, installed, StoredUpdateState(), now)
        val original = UpdateOffer.from(source, github, installed, source.channel, UpdateDelivery.GITHUB, 1, 10)
        val site = verifier.verifyInstall(siteBytes, installed, StoredUpdateState(), hash, cached.length(), now, now)
        assertTrue(UpdateGitHub.exactArtifact(github.release, site.release))
        val refreshed = UpdateOffer.from(source, site, installed, source.channel)
        val retryKey = refreshed.keyForManifest(site)
        assertNull(original.keyForManifest(site))
        assertNotNull(retryKey)
        assertNotEquals(original.context.key, retryKey)
        assertEquals(UpdateDelivery.SITE, refreshed.context.delivery)
        val failureCode = UpdateInstallReceiver.codeFor(android.content.pm.PackageInstaller.STATUS_FAILURE_STORAGE)
        assertFalse(InstallInvalidation.shouldInvalidate(failureCode))
        val recovery = UpdateRecovery(verified = true, local = false, currentOfferKey = retryKey)
        assertEquals(UpdateRecovery.Retry.IGNORE, recovery.retry(original.context.key, hasArtifact = true))
        assertEquals(UpdateRecovery.Retry.INSTALL_ONLY, recovery.retry(retryKey, hasArtifact = true))
        val candidate = UpdateCachedArtifact.resolve(cached, cached, site.release.size, site.release.sha256,
            UpdateNetwork::hashFile, UpdateConsent.INSTALL_ONLY, retryKey, { refreshed.keyForManifest(site) }) {
            error("retry must reuse the downloaded APK")
        }
        assertEquals(cached, candidate)

        val stored = StoredUpdateState(sequence = 101, keyId = site.payload.keyId, manifestSha256 = site.manifestSha256)
        assertTrue(verifier.verifyInstall(siteBytes, installed, stored, hash, cached.length(), now, now).retry)
        val revoked = runCatching {
            verifier.verifyInstall(siteBytes, installed, stored.copy(revokedReleases = setOf("25")),
                hash, cached.length(), now, now)
        }.exceptionOrNull()
        assertEquals(UpdateCodes.REVOKED_OFFERED, (revoked as? UpdateException)?.code)
    }

    @Test fun failedCachePromotionAfterSiteAcceptanceAllowsImportWithoutAnotherCheck() = runBlocking {
        val verifier = verifierForTests()
        val installed = UpdateFixture.installed()
        val now = UpdateFixture.NOW
        val source = UpdateSource(UpdateSourceKind.SITE, UpdateDefaults.SOURCE_ORIGIN,
            UpdateSourcePriority.SELECTED, preferGitHub = true)
        val apk = byteArrayOf(1, 2, 3)
        val hash = UpdateManifestParser.sha256Hex(apk)
        val size = apk.size.toLong()
        val githubBytes = ManifestFixture(sequence = 100, size = size, sha256 = hash).build()
        val siteBytes = ManifestFixture(sequence = 101, size = size, sha256 = hash).build()
        val github = verifier.verify(githubBytes, installed, StoredUpdateState(), now)
        val oldOffer = UpdateOffer.from(source, github, installed, source.channel, UpdateDelivery.GITHUB, 1, 10)
        val site = verifier.verifyInstall(siteBytes, installed, StoredUpdateState(), hash, size, now, now)
        assertTrue(UpdateGitHub.exactArtifact(github.release, site.release))
        var stored = UpdateStateRules.acceptArtifact(StoredUpdateState(), 100, github.payload.keyId, github.manifestSha256)
        var retainedBytes = githubBytes
        var offer = oldOffer
        val directory = temp.newFolder()
        val blockedSlot = File(directory, "verified.apk")
        assertTrue(blockedSlot.mkdir())
        val cache = UpdateApkCache(directory, { true }, { fail(it) })

        val failure = runCatching {
            cache.serialized({ null }) {
                val downloaded = stage().apply { writeBytes(apk) }
                acceptVerified(downloaded, hash) {
                    stored = UpdateStateRules.acceptArtifact(stored, 101, site.payload.keyId, site.manifestSha256)
                    retainedBytes = siteBytes
                    offer = UpdateOffer.from(source, site, installed, source.channel)
                }
            }
        }.exceptionOrNull()
        assertEquals(UpdateCodes.STORAGE, (failure as? UpdateException)?.code)
        assertFalse(cache.candidate(site.release).isFile)
        assertNotEquals(oldOffer.context.key, offer.context.key)
        val recovery = UpdateRecovery(verified = true, local = false, currentOfferKey = offer.context.key)
        assertEquals(UpdateRecovery.Retry.IGNORE, recovery.retry(oldOffer.context.key, hasArtifact = false))
        assertEquals(UpdateRecovery.Retry.CHECK, recovery.retry(offer.context.key, hasArtifact = false))
        assertTrue(UpdateFallback.canInstall(UpdateUiState(stage = UpdateStage.FAILED,
            failurePhase = UpdateFailurePhase.BEFORE_INSTALL, errorCode = UpdateCodes.STORAGE,
            fallbackManifestAvailable = true)))
        assertTrue(blockedSlot.delete())

        val imported = cache.serialized({ null }) {
            val picked = stage().apply { writeBytes(apk) }
            fun verify(state: StoredUpdateState, selectedHash: String = UpdateNetwork.hashFile(picked)) =
                verifier.verifyInstall(retainedBytes, installed, state, selectedHash, picked.length(), now, now)
            assertEquals(UpdateCodes.REVOKED_OFFERED, assertThrows(UpdateException::class.java) {
                verify(stored.copy(revokedReleases = setOf(site.release.versionCode.toString())))
            }.code)
            assertEquals(UpdateCodes.HASH, assertThrows(UpdateException::class.java) {
                verify(stored, "f".repeat(64))
            }.code)
            val retry = verify(stored)
            assertTrue(retry.retry)
            assertEquals(offer.context.key, offer.keyForManifest(retry))
            acceptVerified(picked, hash) {
                stored = UpdateStateRules.acceptArtifact(stored, retry.payload.sequence, retry.payload.keyId,
                    retry.manifestSha256)
            }
        }
        assertArrayEquals(apk, imported.readBytes())
        assertEquals(101L, stored.sequence)
    }

    @Test fun staleCatalogWithSignedPauseOrUnresolvedRevocationBlocksSiteCheck() {
        val verifier = verifierForTests()
        val stored = StoredUpdateState(sequence = 101, revocationSequence = 2, revokedReleases = setOf("25"))
        val releases = listOf(
            ManifestFixture(sequence = 100, revoked = true, includeAndroid = false),
            ManifestFixture(sequence = 100, revocationSequence = 3),
            ManifestFixture(sequence = 100, revocationSequence = 2, revokedKeys = listOf(UpdateFixture.ROTATION_KEY_ID)),
            ManifestFixture(sequence = 100, revocationSequence = 2, revokedReleases = listOf("24")),
            ManifestFixture(sequence = 100, revocationSequence = 2, revokedReleases = listOf("25")),
        )
        for (release in releases) {
            val catalog = GitHubCatalog(listOf(GitHubManifest(GitHubRelease(1, emptyList()), release.build())), false)
            val candidates = GitHubSelection.authenticated(catalog, verifier, UpdateFixture.NOW)
            val error = runCatching { GitHubSelection.eligible(candidates, verifier, stored) }.exceptionOrNull()
            assertEquals(UpdateCodes.REVOKED, (error as? UpdateException)?.code)
        }
    }

    @Test fun interruptedSiteTransferCanRetryWhenOnlyRevocationStateAdvanced() = runBlocking {
        val verifier = verifierForTests()
        val apk = byteArrayOf(1, 2, 3)
        val hash = MessageDigest.getInstance("SHA-256").digest(apk).joinToString("") { "%02x".format(it) }
        val githubBytes = ManifestFixture(sequence = 100, size = apk.size.toLong(), sha256 = hash).build()
        val siteBytes = ManifestFixture(sequence = 101, size = apk.size.toLong(), sha256 = hash,
            revocationSequence = 1, revokedReleases = listOf("23")).build()
        val catalog = GitHubCatalog(listOf(GitHubManifest(GitHubRelease(1, emptyList()), githubBytes)), false)
        val github = GitHubSelection.authenticated(catalog, verifier, UpdateFixture.NOW).single().second
        val original = verifier.verifyPolicy(github, UpdateFixture.installed(), StoredUpdateState())
        val destination = temp.newFile()
        val asset = GitHubAsset(1, 10, "MIGA-1.3.19-qa.apk",
            URI("$web/download/unrelated-tag-1/MIGA-1.3.19-qa.apk"))
        assertTrue(runCatching {
            UpdateGitHub(connect = fixture(status = 503)).download(asset, original.release, destination) { _, _ -> }
        }.exceptionOrNull() is GitHubUnavailable)

        val site = verifier.verifyAuthentic(siteBytes, UpdateFixture.NOW)
        GitHubSelection.verifySequence(site, github.payload.sequence, github.manifestSha256)
        val siteUrl = URI(UpdateDefaults.SOURCE_ORIGIN).resolve(site.payload.android!!.url)
        // The authenticated site manifest advances revocations before artifact acceptance.
        val interruptedState = StoredUpdateState(revocationSequence = site.payload.revocationSequence,
            revokedReleases = site.payload.revokedReleases.toSet())
        val interrupted = object : Response(siteUrl, byteArrayOf(), 200, emptyMap()) {
            override fun getInputStream(): InputStream = object : InputStream() {
                override fun read(): Int = throw SocketException("fixture: site transfer interrupted")
            }
        }
        assertTrue(runCatching {
            UpdateNetwork.copyArtifact(interrupted, site.payload.android!!, destination, {}, { _, _ -> }) {
                error("transfer must fail before the complete file")
            }
        }.exceptionOrNull() is SocketException)
        assertEquals(0L, interruptedState.sequence)
        assertNull(interruptedState.manifestSha256)
        assertTrue(GitHubSelection.needsSiteReauthorization(github, verifier, interruptedState))
        val previouslyVerified = interruptedState.copy(sequence = 100, manifestSha256 = github.manifestSha256)
        assertTrue(GitHubSelection.needsSiteReauthorization(github, verifier, previouslyVerified))

        val retry = verifier.verify(siteBytes, UpdateFixture.installed(), interruptedState, UpdateFixture.NOW)
        assertTrue(UpdateGitHub.exactArtifact(original.release, retry.release))
        val originalAuthorization = UpdateManifestAuthorization(githubBytes, original)
        val siteAuthorization = UpdateManifestAuthorization(siteBytes, retry)
        fun recover(candidate: UpdateManifestAuthorization?, stored: StoredUpdateState = previouslyVerified,
                    now: Long = UpdateFixture.NOW) =
            recoverDownloadAuthorization(originalAuthorization, candidate, verifier, UpdateFixture.installed(), stored, now)
        assertSame(originalAuthorization, recover(null, StoredUpdateState()))
        assertNull(recover(null))
        assertSame(siteAuthorization, recover(siteAuthorization))
        assertNull(recover(siteAuthorization.copy(bytes = githubBytes)))
        assertNull(recover(siteAuthorization, previouslyVerified.copy(revokedReleases = setOf("25"))))
        assertNull(recover(siteAuthorization, previouslyVerified.copy(revokedKeys = setOf(UpdateFixture.KEY_ID))))
        assertNull(recover(siteAuthorization, now = UpdateFixture.NOW + UpdateVerifier.MAX_VERIFICATION_AGE_SECONDS + 1))
        val differentBytes = ManifestFixture(sequence = 101, size = apk.size.toLong(),
            sha256 = "f".repeat(64), revocationSequence = 1, revokedReleases = listOf("23")).build()
        val different = verifier.verify(differentBytes, UpdateFixture.installed(), previouslyVerified, UpdateFixture.NOW)
        assertNull(recover(UpdateManifestAuthorization(differentBytes, different)))

        val importAuthorization = requireNotNull(recover(siteAuthorization))
        val verifiedImport = verifier.verifyInstall(importAuthorization.bytes, UpdateFixture.installed(),
            previouslyVerified, hash, apk.size.toLong(), importAuthorization.acceptedAt, UpdateFixture.NOW)
        assertEquals(101L, verifiedImport.payload.sequence)
        assertFalse(verifiedImport.retry)
        assertEquals(100L, previouslyVerified.sequence)

        UpdateNetwork.copyArtifact(fixture(apk)(siteUrl), retry.release, destination, {}, { _, _ -> }) {
            error("complete site artifact expected")
        }
        assertArrayEquals(apk, destination.readBytes())
        assertEquals(101L, verifier.verifyInstall(siteBytes, UpdateFixture.installed(), interruptedState,
            hash, apk.size.toLong(), retry.verifiedAt, UpdateFixture.NOW).payload.sequence)

        for ((sequence, expected) in listOf(99L to UpdateCodes.SEQUENCE, 100L to UpdateCodes.SEQUENCE_CONFLICT)) {
            val replacement = verifier.verifyAuthentic(ManifestFixture(sequence = sequence, revocationSequence = 1,
                revokedReleases = listOf("23")).build(), UpdateFixture.NOW)
            val error = runCatching {
                GitHubSelection.verifySequence(replacement, github.payload.sequence, github.manifestSha256)
            }.exceptionOrNull()
            assertEquals(expected, (error as? UpdateException)?.code)
        }
        val direct = runCatching {
            verifier.verify(githubBytes, UpdateFixture.installed(), interruptedState, UpdateFixture.NOW)
        }.exceptionOrNull()
        assertEquals(UpdateCodes.REVOKED, (direct as? UpdateException)?.code)
    }

    @Test fun fallbackSignalsAreDistinctFromTrustFailures() = runBlocking {
        for (status in listOf(403, 404, 429)) {
            assertTrue(runCatching { UpdateGitHub(connect = fixture(status = status)).catalog("qa") }
                .exceptionOrNull() is GitHubUnavailable)
        }
        val missing = JSONArray(listOf(release(1, names = listOf("MIGA-1.3.19-qa.apk"))))
        val catalog = UpdateGitHub(connect = fixture(missing.toString().toByteArray())).catalog("qa")
        assertTrue(catalog.incomplete)
        assertTrue(catalog.manifests.isEmpty())
        val withManifest = JSONArray(listOf(release(1))).toString().toByteArray()
        for (manifestStatus in listOf(200, 403, 503)) {
            val unavailable = UpdateGitHub { uri ->
                if (uri.host == "api.github.com") fixture(withManifest)(uri)
                else fixture(status = manifestStatus)(uri)
            }.catalog("qa")
            assertTrue(unavailable.incomplete)
            assertTrue(unavailable.manifests.isEmpty())
        }
        val foreign = release(1).put("url", "https://api.github.com/repos/other/miga/releases/1")
        val duplicate = release(1, names = listOf("manifest.json", "MANIFEST.JSON"))
        for (release in listOf(foreign, duplicate)) {
            val apiBody = JSONArray(listOf(release)).toString().toByteArray()
            val error = runCatching { UpdateGitHub(connect = fixture(apiBody)).catalog("qa") }.exceptionOrNull()
            assertEquals(UpdateCodes.URL, (error as? UpdateException)?.code)
        }
    }

    @Test fun redirectsAreRestrictedToGitHubReleaseFileStorage() {
        assertEquals(storage, UpdateGitHub.requireStorageRedirect(storage).toString())
        for (destination in listOf(storage.replace("https:", "http:"),
            storage.replace("release-assets.githubusercontent.com", "github.com"),
            storage.replace("release-assets.githubusercontent.com", "release-assets.githubusercontent.com.other.org"),
            storage.replace("release-assets.githubusercontent.com", "user@release-assets.githubusercontent.com"),
            storage.replace("/111/", "/111/%2e%2e/"), "$storage#fragment", "/relative")) {
            val failure = runCatching { UpdateGitHub.requireStorageRedirect(destination) }.exceptionOrNull()
            assertEquals(destination, UpdateCodes.URL, (failure as? UpdateException)?.code)
        }
    }

    @Test fun catalogUsesSignedSequencesAndIgnoresHistoricalExpiration() {
        val verifier = UpdateVerifier(UpdateFixture.keys(), "qa", allowLocalSource = false)
        val manifests = listOf(
            ManifestFixture(sequence = 7),
            ManifestFixture(sequence = 10),
            ManifestFixture(sequence = 2, generatedAt = UpdateFixture.NOW - 100_000,
                notBefore = UpdateFixture.NOW - 110_000, notAfter = UpdateFixture.NOW - 90_000),
        )
        fun catalog(fixtures: List<ManifestFixture>) = GitHubCatalog(
            fixtures.mapIndexed { index, item -> GitHubManifest(GitHubRelease(index.toLong(), emptyList()), item.build()) },
            incomplete = false,
        )
        assertEquals(listOf(10L, 7L), GitHubSelection.authenticated(
            catalog(manifests), verifier, UpdateFixture.NOW).map { it.second.payload.sequence })
        val conflicting = manifests.take(1) + ManifestFixture(sequence = 7, versionCode = 26)
        assertEquals(UpdateCodes.SEQUENCE_CONFLICT, (runCatching {
            GitHubSelection.authenticated(catalog(conflicting), verifier, UpdateFixture.NOW)
        }.exceptionOrNull() as? UpdateException)?.code)
        assertEquals(UpdateCodes.EXPIRED, (runCatching {
            GitHubSelection.authenticated(catalog(manifests.takeLast(1)), verifier, UpdateFixture.NOW)
        }.exceptionOrNull() as? UpdateException)?.code)
    }

    @Test fun downloadFollowsOneAllowedRedirectAndSeparatesTruncationFromTampering() = runBlocking {
        val bytes = byteArrayOf(1, 2, 3)
        val sha = UpdateManifestParser.sha256Hex(bytes)
        val release = AndroidRelease(1, "version", "https://updates.example.org/update/releases/a/a.apk",
            bytes.size.toLong(), sha, 29, 0, UpdateFixture.SIGNER, "")
        val asset = GitHubAsset(1, 2, "a.apk", URI("$web/download/ignored/a.apk"))
        suspend fun download(response: (URI) -> HttpURLConnection, target: File = temp.newFile()): File =
            UpdateGitHub { uri ->
                if (uri == asset.url) fixture(status = 302, headers = mapOf("Location" to storage))(uri)
                else {
                    assertEquals(storage, uri.toString())
                    response(uri)
                }
            }.download(asset, release, target) { _, _ -> }
        assertArrayEquals(bytes, download(fixture(bytes)).readBytes())
        assertTrue(runCatching { download(fixture(bytes.copyOf(2))) }.exceptionOrNull() is GitHubUnavailable)
        assertTrue(runCatching { download(fixture(status = 404)) }.exceptionOrNull() is GitHubUnavailable)
        assertEquals(UpdateCodes.HASH, (runCatching { download(fixture(byteArrayOf(3, 2, 1))) }
            .exceptionOrNull() as? UpdateException)?.code)
        assertEquals(UpdateCodes.SIZE, (runCatching { download(fixture(bytes, headers = mapOf("Content-Length" to "2"))) }
            .exceptionOrNull() as? UpdateException)?.code)
        assertTrue(UpdateGitHub.exactArtifact(release, release.copy(url = "https://mirror.example.org/a.apk")))
        assertFalse(UpdateGitHub.exactArtifact(release, release.copy(versionCode = 2)))
        assertFalse(UpdateGitHub.exactArtifact(release, release.copy(sha256 = UpdateFixture.HASH)))
    }

    @Test fun zeroContentLengthRejectsDirectAndRedirectedPackagesAndPreservesCache() = runBlocking {
        val bytes = byteArrayOf(1, 2, 3)
        val release = AndroidRelease(1, "version", "https://updates.example.org/update/releases/a/a.apk",
            bytes.size.toLong(), UpdateManifestParser.sha256Hex(bytes), 29, 0, UpdateFixture.SIGNER, "")
        val asset = GitHubAsset(1, 2, "a.apk", URI("$web/download/ignored/a.apk"))
        val cdn = URI(storage)

        for (redirect in listOf(false, true)) {
            val directory = temp.newFolder()
            val previousBytes = byteArrayOf(4, 5, 6)
            val previous = directory.resolve("verified.apk").apply { writeBytes(previousBytes) }
            val cache = UpdateApkCache(directory, { true }, { fail(it) })
            val requests = mutableListOf<URI>()
            val github = UpdateGitHub { uri ->
                requests += uri
                when {
                    redirect && uri == asset.url -> fixture(status = 302, headers = mapOf("Location" to storage))(uri)
                    uri == (if (redirect) cdn else asset.url) -> fixture(headers = mapOf("Content-Length" to "0"))(uri)
                    else -> error("Unexpected request $uri")
                }
            }
            val error = runCatching {
                cache.serialized({ null }) { github.download(asset, release, stage()) { _, _ -> } }
            }.exceptionOrNull()

            assertEquals("redirect=$redirect", UpdateCodes.SIZE, (error as? UpdateException)?.code)
            assertEquals(if (redirect) listOf(asset.url, cdn) else listOf(asset.url), requests)
            assertArrayEquals(previousBytes, previous.readBytes())
            assertEquals(listOf(previous.name), directory.list()?.toList())
        }
    }

    @Test fun packageStreamFailureAfterSignedSizeDoesNotAllowSiteFallback() = runBlocking {
        val bytes = byteArrayOf(1, 2, 3)
        val release = AndroidRelease(1, "version", "https://updates.example.org/update/releases/a/a.apk",
            bytes.size.toLong(), UpdateManifestParser.sha256Hex(bytes), 29, 0, UpdateFixture.SIGNER, "")
        val asset = GitHubAsset(1, 2, "a.apk", URI("$web/download/ignored/a.apk"))

        suspend fun failure(
            body: ByteArray,
            readFailure: Exception? = null,
            closeFailure: IOException? = null,
            destination: File = temp.newFile(),
        ): Throwable? = runCatching {
            UpdateGitHub { uri ->
                object : Response(uri, body, 200, emptyMap()) {
                    override fun getInputStream(): InputStream = object : ByteArrayInputStream(body) {
                        override fun read(buffer: ByteArray, offset: Int, length: Int): Int {
                            if (available() == 0 && readFailure != null) throw readFailure
                            return super.read(buffer, offset, minOf(length, release.size.toInt()))
                        }

                        override fun close() {
                            if (closeFailure != null) throw closeFailure
                        }
                    }
                }
            }.download(asset, release, destination) { _, _ -> }
        }.exceptionOrNull()

        val wrongBytes = byteArrayOf(3, 2, 1)
        val tlsFailure = SSLHandshakeException("untrusted site")
        assertEquals(UpdateCodes.HASH,
            (failure(wrongBytes, readFailure = SocketException("reset")) as? UpdateException)?.code)
        assertEquals(UpdateCodes.HASH,
            (failure(wrongBytes, closeFailure = SocketException("reset")) as? UpdateException)?.code)
        assertEquals(UpdateCodes.HASH,
            (failure(wrongBytes, closeFailure = tlsFailure) as? UpdateException)?.code)
        assertEquals(UpdateCodes.STORAGE, (failure(bytes, closeFailure = tlsFailure,
            destination = temp.newFolder()) as? UpdateException)?.code)
        assertEquals(UpdateCodes.SIZE,
            (failure(bytes, readFailure = SocketException("reset")) as? UpdateException)?.code)
        assertEquals(UpdateCodes.SIZE,
            (failure(bytes, closeFailure = SocketException("reset")) as? UpdateException)?.code)
        assertTrue(failure(bytes.copyOf(2), readFailure = SocketException("reset")) is GitHubUnavailable)
        assertTrue(failure(bytes.copyOf(2), closeFailure = SocketException("reset")) is GitHubUnavailable)
        assertEquals(UpdateCodes.TLS,
            (failure(bytes.copyOf(2), closeFailure = tlsFailure) as? UpdateException)?.code)
        assertEquals(UpdateCodes.SIZE, (failure(bytes + 4.toByte()) as? UpdateException)?.code)
        assertEquals(UpdateCodes.TLS, (failure(bytes, readFailure = IOException(
            "wrapped TLS failure", SSLHandshakeException("untrusted site"))) as? UpdateException)?.code)
        assertEquals(UpdateCodes.TLS, (failure(bytes,
            closeFailure = SSLHandshakeException("untrusted site")) as? UpdateException)?.code)
        assertTrue(failure(bytes, readFailure = CancellationException(), closeFailure = tlsFailure) is CancellationException)
    }

    private enum class DownloadBoundary { BODY_READ, PROGRESS, EOF, STREAM_CLOSE, DISCONNECT }

    @Test fun packageDeadlineAllowsFallbackOnlyBeforeReceivingTheSignedSize() = runBlocking {
        val bytes = byteArrayOf(1, 2, 3)
        val wrongBytes = byteArrayOf(3, 2, 1)
        val release = AndroidRelease(1, "version", "https://updates.example.org/update/releases/a/a.apk",
            bytes.size.toLong(), UpdateManifestParser.sha256Hex(bytes), 29, 0, UpdateFixture.SIGNER, "")
        val asset = GitHubAsset(1, 2, "a.apk", URI("$web/download/ignored/a.apk"))
        val progress = mutableListOf<Pair<Long, Long>>()

        suspend fun failure(
            body: ByteArray,
            boundary: DownloadBoundary,
            eofFailure: Exception? = null,
            blockSize: Int = body.size,
            closeFailure: IOException? = null,
        ): Throwable? {
            var now = 0L
            fun expire(at: DownloadBoundary) {
                if (at == boundary) now = TimeUnit.SECONDS.toNanos(180)
            }
            progress.clear()
            return runCatching {
                UpdateGitHub(nanoTime = { now }) { uri ->
                    object : Response(uri, body, 200, emptyMap()) {
                        override fun getInputStream(): InputStream = object : ByteArrayInputStream(body) {
                            override fun read(buffer: ByteArray, offset: Int, length: Int): Int {
                                val count = super.read(buffer, offset, minOf(length, blockSize))
                                if (count < 0) {
                                    expire(DownloadBoundary.EOF)
                                    if (eofFailure != null) throw eofFailure
                                } else if (available() == 0) {
                                    expire(DownloadBoundary.BODY_READ)
                                }
                                return count
                            }

                            override fun close() {
                                expire(DownloadBoundary.STREAM_CLOSE)
                                if (closeFailure != null) throw closeFailure
                            }
                        }

                        override fun disconnect() = expire(DownloadBoundary.DISCONNECT)
                    }
                }.download(asset, release, temp.newFile()) { downloaded, total ->
                    progress += downloaded to total
                    expire(DownloadBoundary.PROGRESS)
                }
            }.exceptionOrNull()
        }

        assertTrue(failure(bytes.copyOf(2), DownloadBoundary.BODY_READ) is GitHubUnavailable)
        assertTrue(progress.isEmpty())
        assertTrue(failure(bytes.copyOf(2), DownloadBoundary.PROGRESS) is GitHubUnavailable)
        assertEquals(listOf(2L to 3L), progress)
        assertEquals(UpdateCodes.TLS, (failure(bytes.copyOf(2), DownloadBoundary.PROGRESS,
            closeFailure = IOException("wrapped close failure", CertificateException("invalid certificate")))
            as? UpdateException)?.code)
        assertEquals(listOf(2L to 3L), progress)
        assertEquals(UpdateCodes.SIZE,
            (failure(bytes + 4.toByte(), DownloadBoundary.BODY_READ) as? UpdateException)?.code)
        assertTrue(progress.isEmpty())
        assertEquals(UpdateCodes.SIZE,
            (failure(bytes + 4.toByte(), DownloadBoundary.BODY_READ, blockSize = bytes.size) as? UpdateException)?.code)
        assertEquals(listOf(3L to 3L), progress)
        for (boundary in listOf(DownloadBoundary.BODY_READ, DownloadBoundary.PROGRESS, DownloadBoundary.EOF,
            DownloadBoundary.STREAM_CLOSE)) {
            assertEquals(boundary.name, UpdateCodes.SIZE, (failure(bytes, boundary) as? UpdateException)?.code)
            assertEquals(boundary.name, UpdateCodes.HASH, (failure(wrongBytes, boundary) as? UpdateException)?.code)
            val expectedProgress = if (boundary == DownloadBoundary.BODY_READ) emptyList() else listOf(3L to 3L)
            assertEquals(boundary.name, expectedProgress, progress)
        }
        assertEquals(UpdateCodes.SOURCE_UNREACHABLE,
            (failure(bytes, DownloadBoundary.DISCONNECT) as? UpdateException)?.code)
        assertEquals(listOf(3L to 3L), progress)
        assertEquals(UpdateCodes.TLS, (failure(bytes, DownloadBoundary.EOF,
            SSLHandshakeException("untrusted site")) as? UpdateException)?.code)
        assertTrue(failure(bytes, DownloadBoundary.EOF, CancellationException()) is CancellationException)
    }

    @Test fun packageHeadersOutrankDeadlineOnGitHubAndCdn() = runBlocking {
        val bytes = byteArrayOf(1, 2, 3)
        val release = AndroidRelease(1, "version", "https://updates.example.org/update/releases/a/a.apk",
            bytes.size.toLong(), UpdateManifestParser.sha256Hex(bytes), 29, 0, UpdateFixture.SIGNER, "")
        val asset = GitHubAsset(1, 2, "a.apk", URI("$web/download/ignored/a.apk"))
        for (redirect in listOf(false, true)) {
            suspend fun failure(status: Int, headers: Map<String, String> = emptyMap()): Throwable? {
                var now = 0L
                return runCatching {
                    UpdateGitHub(nanoTime = { now }) { uri ->
                        if (redirect && uri == asset.url) fixture(status = 302, headers = mapOf("Location" to storage))(uri)
                        else object : Response(uri, bytes, status, headers) {
                            override fun getResponseCode(): Int {
                                now = TimeUnit.SECONDS.toNanos(180)
                                return super.getResponseCode()
                            }
                            override fun getInputStream(): InputStream = error("expired request opened body")
                        }
                    }.download(asset, release, temp.newFile()) { _, _ -> }
                }.exceptionOrNull()
            }
            for (status in listOf(401, 403, 501)) {
                assertEquals(status, (failure(status) as? UpdateException)?.httpStatus)
            }
            assertEquals(UpdateCodes.URL,
                (failure(302, mapOf("Location" to "https://invalid.example/file")) as? UpdateException)?.code)
            for (size in listOf("0", "4")) {
                assertEquals(UpdateCodes.SIZE,
                    (failure(200, mapOf("Content-Length" to size)) as? UpdateException)?.code)
            }
            assertTrue(failure(503) is GitHubUnavailable)
            assertTrue(failure(200, mapOf("Content-Length" to "3")) is GitHubUnavailable)
        }
    }

    @Test fun packageRequestsAllowFallbackOnlyForTemporaryTransportAndMissingFiles() = runBlocking {
        val bytes = byteArrayOf(1, 2, 3)
        val release = AndroidRelease(1, "version", "https://updates.example.org/update/releases/a/a.apk",
            bytes.size.toLong(), UpdateManifestParser.sha256Hex(bytes), 29, 0, UpdateFixture.SIGNER, "")
        val asset = GitHubAsset(1, 2, "a.apk", URI("$web/download/ignored/a.apk"))
        suspend fun failure(response: (URI) -> HttpURLConnection, redirect: Boolean = false): Throwable? =
            runCatching {
                UpdateGitHub { uri ->
                    if (redirect && uri == asset.url) fixture(status = 302, headers = mapOf("Location" to storage))(uri)
                    else response(uri)
                }.download(asset, release, temp.newFile()) { _, _ -> }
            }.exceptionOrNull()

        for (redirect in listOf(false, true)) {
            for (status in listOf(404, 408, 410, 429, 500, 502, 503, 504)) {
                assertTrue("HTTP $status after redirect=$redirect",
                    failure(fixture(status = status), redirect) is GitHubUnavailable)
            }
            for (status in listOf(401, 403, 501)) {
                val error = failure(fixture(status = status), redirect) as? UpdateException
                assertEquals(status, error?.httpStatus)
            }
            for (error in listOf(UnknownHostException(), SocketTimeoutException(), SocketException("reset"))) {
                assertTrue(failure({ throw error }, redirect) is GitHubUnavailable)
            }
            assertEquals(UpdateCodes.TLS,
                (failure({ throw SSLHandshakeException("untrusted site") }, redirect) as? UpdateException)?.code)
            assertEquals(UpdateCodes.TLS, (failure({
                throw IOException("fixture wraps TLS failure", SSLHandshakeException("untrusted site"))
            }, redirect) as? UpdateException)?.code)
            val first = IOException("request failed")
            val second = IOException("cleanup failed", first)
            first.addSuppressed(second)
            assertTrue(failure({ throw first }, redirect) is GitHubUnavailable)
            second.addSuppressed(IOException("TLS wrapper", SSLHandshakeException("untrusted site")))
            assertEquals(UpdateCodes.TLS, (failure({ throw first }, redirect) as? UpdateException)?.code)
        }
    }

    @Test fun cancellingAnActiveRequestClosesTheConnection() = runBlocking {
        val entered = CountDownLatch(1)
        val disconnected = CountDownLatch(1)
        val client = UpdateGitHub { uri ->
            object : Response(uri, byteArrayOf(), 200, emptyMap()) {
                override fun getResponseCode(): Int {
                    entered.countDown()
                    check(disconnected.await(5, TimeUnit.SECONDS))
                    return 200
                }
                override fun disconnect() { disconnected.countDown() }
            }
        }
        val job = launch { client.catalog("qa") }
        withContext(Dispatchers.IO) { assertTrue(entered.await(5, TimeUnit.SECONDS)) }
        job.cancelAndJoin()
        withContext(Dispatchers.IO) { assertTrue(disconnected.await(5, TimeUnit.SECONDS)) }
    }

    @Test fun cancellingCatalogWithCompletedSiblingDoesNotReturnPartialOffer() = runBlocking {
        val listing = JSONArray(listOf(release(3), release(2))).toString().toByteArray()
        val completed = CountDownLatch(1)
        val entered = CountDownLatch(1)
        val disconnected = CountDownLatch(1)
        val client = UpdateGitHub { uri ->
            when {
                uri.host == "api.github.com" -> fixture(listing)(uri)
                uri.path.contains("unrelated-tag-3") -> object : Response(uri, byteArrayOf(1), 200, emptyMap()) {
                    override fun disconnect() { completed.countDown() }
                }
                else -> object : Response(uri, byteArrayOf(), 200, emptyMap()) {
                    override fun getResponseCode(): Int {
                        entered.countDown()
                        check(disconnected.await(5, TimeUnit.SECONDS))
                        return 200
                    }
                    override fun disconnect() { disconnected.countDown() }
                }
            }
        }
        val job = launch {
            client.catalog("qa")
            error("cancelled catalog returned an offer")
        }
        withContext(Dispatchers.IO) {
            assertTrue(completed.await(5, TimeUnit.SECONDS))
            assertTrue(entered.await(5, TimeUnit.SECONDS))
        }
        job.cancelAndJoin()
        withContext(Dispatchers.IO) { assertTrue(disconnected.await(5, TimeUnit.SECONDS)) }
    }

    @Test fun sitePreferencesAreIndependentAndPersistAcrossRecreation() = runBlocking {
        val folder = temp.newFolder()
        val site = "https://owner.example.org"
        val official = UpdateDefaults.OFFICIAL_ORIGIN
        val sources = MemoryPreferences()
        val store = UpdateSourceStore(sources, MemoryPreferences(), site)
        assertFalse(store.resolve().preferGitHub)
        store.adoptPackageSource()
        store.saveGitHubPreference("https://foreign.example.org", true)
        assertFalse(store.resolve().preferGitHub)
        store.saveGitHubPreference(site, true)
        assertTrue(store.resolve().preferGitHub)
        store.saveSite("https://other.example.org")
        assertFalse(store.resolve().preferGitHub)
        store.saveOfficial()
        assertTrue(store.resolve().preferGitHub)
        store.saveGitHubPreference(official, false)
        store.saveSite("https://OWNER.example.org:443/")
        assertTrue(store.resolve().preferGitHub)

        suspend fun <T> open(action: suspend (DataStore<Preferences>) -> T): T {
            val job = Job()
            val disk = PreferenceDataStoreFactory.create(scope = CoroutineScope(job + Dispatchers.IO)) {
                folder.resolve("source.preferences_pb")
            }
            try { return action(disk) } finally { job.cancelAndJoin() }
        }
        // Exercise the persisted representation without relying on JVM File.renameTo
        // replacing an existing preferences file on Windows.
        open { it.updateData { sources.data.value } }
        open {
            val restored = UpdateSourceStore(it, MemoryPreferences(), official).resolve()
            assertEquals(site, restored.origin)
            assertTrue(restored.preferGitHub)
            assertTrue(restored.revision > 0)
        }
        store.saveOfficial()
        assertFalse(store.resolve().preferGitHub)
    }

    private class MemoryPreferences : DataStore<Preferences> {
        override val data = MutableStateFlow(emptyPreferences())

        override suspend fun updateData(transform: suspend (Preferences) -> Preferences): Preferences =
            transform(data.value).also { data.value = it }
    }

    private open class Response(uri: URI, val bytes: ByteArray, private val status: Int,
                                private val headers: Map<String, String>) : HttpURLConnection(uri.toURL()) {
        override fun getResponseCode(): Int = status
        override fun disconnect() = Unit
        override fun connect() = Unit
        override fun usingProxy(): Boolean = false
        override fun getInputStream(): InputStream = ByteArrayInputStream(bytes)
        override fun getHeaderField(name: String): String? = headers[name]
        override fun getContentLengthLong(): Long = headers["Content-Length"]?.toLong() ?: -1
    }
}
