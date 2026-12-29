package org.miga.android.update

import androidx.datastore.core.DataStore
import androidx.datastore.preferences.core.PreferenceDataStoreFactory
import androidx.datastore.preferences.core.Preferences
import androidx.datastore.preferences.core.emptyPreferences
import kotlinx.coroutines.flow.MutableStateFlow
import java.io.ByteArrayInputStream
import java.io.File
import java.io.InputStream
import java.net.HttpURLConnection
import java.net.URI
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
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

    @Test fun rateLimitOnLaterPagePreservesPreviouslyListedManifest() = runBlocking {
        val listing = JSONArray(listOf(release(3))).toString().toByteArray()
        val github = UpdateGitHub { uri ->
            when {
                uri.host != "api.github.com" -> fixture(ManifestFixture().build())(uri)
                uri.query.endsWith("page=1") -> fixture(listing,
                    headers = mapOf("Link" to "<https://api.github.com/ignored>; rel=\"next\""))(uri)
                else -> fixture(status = 429)(uri)
            }
        }
        val catalog = github.catalog("qa")
        assertEquals(listOf(3L), catalog.manifests.map { it.release.id })
        assertTrue(catalog.incomplete)
        assertFalse(catalog.windowLimited)
    }

    @Test fun fallbackSignalsAreDistinctFromTrustFailures() = runBlocking {
        for (status in listOf(403, 404, 429)) {
            assertTrue(runCatching { UpdateGitHub(fixture(status = status)).catalog("qa") }
                .exceptionOrNull() is GitHubUnavailable)
        }
        val missing = JSONArray(listOf(release(1, names = listOf("MIGA-1.3.19-qa.apk"))))
        val catalog = UpdateGitHub(fixture(missing.toString().toByteArray())).catalog("qa")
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
            val error = runCatching { UpdateGitHub(fixture(apiBody)).catalog("qa") }.exceptionOrNull()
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
