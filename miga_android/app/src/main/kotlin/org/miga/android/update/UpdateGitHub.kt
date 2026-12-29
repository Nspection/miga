package org.miga.android.update

import java.io.File
import java.io.IOException
import java.io.InputStream
import java.net.HttpURLConnection
import java.net.URI
import java.util.concurrent.atomic.AtomicReference
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.joinAll
import kotlinx.coroutines.launch
import kotlinx.coroutines.suspendCancellableCoroutine
import kotlinx.coroutines.withTimeoutOrNull
import kotlin.coroutines.resume
import kotlin.coroutines.resumeWithException
import org.json.JSONArray
import org.json.JSONException
import org.json.JSONObject

internal enum class UpdateDelivery(val found: String, val downloaded: String) {
    GITHUB("Обновление найдено на GitHub.", "Файл скачан с GitHub."),
    SITE("Обновление найдено на выбранном сайте.", "Файл скачан с выбранного сайта."),
}

internal class GitHubUnavailable(message: String) : IOException(message)

internal data class GitHubAsset(val releaseId: Long, val id: Long, val name: String, val url: URI)

internal data class GitHubRelease(val id: Long, val assets: List<GitHubAsset>) {
    fun asset(name: String): GitHubAsset? = assets.singleOrNull { it.name == name }
}

internal data class GitHubManifest(val release: GitHubRelease, val bytes: ByteArray)

internal data class GitHubCatalog(
    val manifests: List<GitHubManifest>,
    val incomplete: Boolean,
    val windowLimited: Boolean = false,
)

internal class UpdateGitHub(
    private val nanoTime: () -> Long = System::nanoTime,
    private val connect: (URI) -> HttpURLConnection = { it.toURL().openConnection() as HttpURLConnection },
) {
    companion object {
        const val REPOSITORY = "Nspection/miga"
        private const val API = "https://api.github.com/repos/$REPOSITORY"
        private const val WEB = "https://github.com/$REPOSITORY/releases"
        private const val MAX_PAGES = 2
        private const val PAGE_SIZE = 30
        private const val MAX_MANIFESTS = 3
        private const val MAX_PAGE_BYTES = 2 * 1024 * 1024
        private const val MAX_ASSETS = 100
        private const val MAX_REDIRECTS = 1
        private const val REQUEST_TIMEOUT_MS = 5_000
        private const val CHECK_BUDGET_MS = 15_000L
        private const val DOWNLOAD_BUDGET_MS = 180_000L
        private val retryablePackageStatuses = setOf(404, 408, 410, 429, 500, 502, 503, 504)
        private val segment = Regex("[A-Za-z0-9][A-Za-z0-9._+~-]{0,179}")
        private val storagePath = Regex("/github-production-release-asset(?:-[a-z0-9]+)?/[0-9]+/[a-fA-F0-9-]{36}")
        private val storageHosts = setOf("release-assets.githubusercontent.com", "objects.githubusercontent.com")

        fun requireStorageRedirect(location: String?): URI {
            val uri = runCatching { URI(location.orEmpty()) }.getOrNull()
            if (uri == null || !uri.scheme.equals("https", true) || uri.host?.lowercase() !in storageHosts ||
                uri.rawUserInfo != null || uri.rawFragment != null || uri.port !in setOf(-1, 443) ||
                !storagePath.matches(uri.rawPath.orEmpty()) || uri.toString().length > 8192) {
                updateFailure(UpdateCodes.URL, "unexpected GitHub release file redirect")
            }
            return uri
        }

        fun exactArtifact(release: AndroidRelease, site: AndroidRelease): Boolean =
            release.versionCode == site.versionCode && release.versionName == site.versionName &&
                release.signerSha256 == site.signerSha256 && release.size == site.size &&
                release.sha256 == site.sha256
    }

    suspend fun catalog(channel: String, budgetMs: Long = CHECK_BUDGET_MS): GitHubCatalog {
        val manifests = arrayOfNulls<GitHubManifest>(MAX_MANIFESTS)
        val catalog = withTimeoutOrNull(budgetMs) { collectCatalog(channel, manifests) }
        currentCoroutineContext().ensureActive()
        if (catalog != null) return catalog
        val completed = manifests.filterNotNull()
        if (completed.isEmpty()) throw GitHubUnavailable("Истекло время проверки GitHub.")
        return GitHubCatalog(completed, incomplete = true)
    }

    private suspend fun collectCatalog(
        channel: String, manifests: Array<GitHubManifest?>,
    ): GitHubCatalog = coroutineScope {
        val requests = mutableListOf<Job>()
        val releaseIds = mutableSetOf<Long>()
        var incomplete = false
        var windowLimited = false
        scan@ for (page in 1..MAX_PAGES) {
            try {
                val (bytes, hasNext) = request(URI("$API/releases?per_page=$PAGE_SIZE&page=$page"), asset = false) { response, read, _ ->
                    val list = readLimited(response.inputStream, MAX_PAGE_BYTES, read) {
                        throw GitHubUnavailable("Ответ GitHub API превышает допустимый размер.")
                    }
                    list to response.getHeaderField("Link").orEmpty().contains("rel=\"next\"")
                }
                val entries = try { JSONArray(bytes.toString(Charsets.UTF_8)) }
                catch (_: JSONException) { throw GitHubUnavailable("GitHub вернул некорректный список выпусков.") }
                if (entries.length() > PAGE_SIZE) throw GitHubUnavailable("Превышен лимит выпусков GitHub.")
                for (index in 0 until entries.length()) {
                    val item = entries.optJSONObject(index) ?: throw GitHubUnavailable("Некорректный выпуск GitHub.")
                    val draft = item.opt("draft") as? Boolean ?: throw GitHubUnavailable("Некорректный выпуск GitHub.")
                    val prerelease = item.opt("prerelease") as? Boolean ?: throw GitHubUnavailable("Некорректный выпуск GitHub.")
                    if (draft || prerelease != (channel == "qa")) continue
                    val release = parseRelease(item)
                    if (!releaseIds.add(release.id)) updateFailure(UpdateCodes.URL, "duplicate GitHub release")
                    val manifest = release.asset("manifest.json")
                    if (manifest == null) {
                        incomplete = true
                        continue
                    }
                    val slot = requests.size
                    requests += launch {
                        try {
                            val body = request(manifest.url, asset = true) { response, read, _ ->
                                readLimited(response.inputStream, UpdateManifestParser.MAX_ENVELOPE_BYTES, read)
                            }
                            if (body.isNotEmpty()) manifests[slot] = GitHubManifest(release, body)
                        } catch (_: GitHubUnavailable) {
                            // An unavailable manifest leaves this catalog entry incomplete.
                        }
                    }
                    if (requests.size == MAX_MANIFESTS) {
                        windowLimited = index + 1 < entries.length() || hasNext
                        break@scan
                    }
                }
                if (!hasNext) break
                if (page == MAX_PAGES) windowLimited = true
            } catch (unavailable: GitHubUnavailable) {
                if (page == 1) throw unavailable
                incomplete = true
                break
            }
        }
        requests.joinAll()
        val completed = manifests.filterNotNull()
        GitHubCatalog(completed, incomplete || completed.size != requests.size, windowLimited)
    }

    private fun parseRelease(item: JSONObject): GitHubRelease {
        val id = item.optLong("id", 0)
        val tag = item.optString("tag_name")
        if (id <= 0 || !segment.matches(tag) || item.optString("url") != "$API/releases/$id" ||
            item.optString("html_url") != "$WEB/tag/$tag") {
            updateFailure(UpdateCodes.URL, "unexpected GitHub release identity")
        }
        val entries = item.optJSONArray("assets") ?: throw GitHubUnavailable("Нет списка файлов GitHub.")
        if (entries.length() > MAX_ASSETS) throw GitHubUnavailable("Превышен лимит файлов GitHub.")
        val ids = mutableSetOf<Long>()
        val names = mutableSetOf<String>()
        val assets = List(entries.length()) { index ->
            val asset = entries.optJSONObject(index) ?: updateFailure(UpdateCodes.URL, "invalid GitHub file")
            val assetId = asset.optLong("id", 0)
            val name = asset.optString("name")
            val canonical = "$WEB/download/$tag/$name"
            if (assetId <= 0 || !segment.matches(name) || asset.optString("url") != "$API/releases/assets/$assetId" ||
                asset.optString("browser_download_url") != canonical ||
                !ids.add(assetId) || !names.add(name.lowercase())) {
                updateFailure(UpdateCodes.URL, "unexpected or ambiguous GitHub file identity")
            }
            GitHubAsset(id, assetId, name, URI(canonical))
        }
        return GitHubRelease(id, assets)
    }

    suspend fun download(
        asset: GitHubAsset?,
        release: AndroidRelease,
        destination: File,
        onProgress: (Long, Long) -> Unit,
    ): File {
        val chosen = asset ?: throw GitHubUnavailable("Файл обновления отсутствует на GitHub.")
        val deadline = nanoTime() + DOWNLOAD_BUDGET_MS * 1_000_000
        return request(chosen.url, asset = true, packageFile = true, deadline = deadline) { response, checkActive, checkDeadline ->
            UpdateNetwork.copyArtifact(response, release, destination, checkActive, onProgress, checkDeadline) {
                throw GitHubUnavailable("Загрузка файла с GitHub прервалась.")
            }
        }
    }

    private suspend fun <T> request(
        startingUri: URI, asset: Boolean, packageFile: Boolean = false, deadline: Long? = null,
        consume: (HttpURLConnection, () -> Unit, () -> Unit) -> T,
    ): T = suspendCancellableCoroutine { result ->
        val active = AtomicReference<HttpURLConnection?>()
        result.invokeOnCancellation {
            active.getAndSet(null)?.let { connection ->
                Dispatchers.IO.dispatch(result.context, Runnable { connection.disconnect() })
            }
        }
        Dispatchers.IO.dispatch(result.context, Runnable {
            fun checkActive() {
                if (!result.isActive) throw CancellationException()
            }
            fun checkDeadline(packageComplete: Boolean = false) {
                if (deadline != null && nanoTime() - deadline >= 0) {
                    val message = "Истекло время скачивания с GitHub."
                    if (packageComplete) updateFailure(UpdateCodes.SOURCE_UNREACHABLE, message)
                    throw GitHubUnavailable(message)
                }
            }
            fun check() {
                checkActive()
                checkDeadline()
            }
            try {
                var uri = startingUri
                for (hop in 0..MAX_REDIRECTS) {
                    check()
                    val response = connect(uri)
                    active.set(response)
                    val value = try {
                        check()
                        response.instanceFollowRedirects = false
                        response.connectTimeout = REQUEST_TIMEOUT_MS
                        response.readTimeout = REQUEST_TIMEOUT_MS
                        response.useCaches = false
                        response.setRequestProperty("Accept", if (asset) "application/octet-stream" else "application/vnd.github+json")
                        val code = response.responseCode
                        // Only caller cancellation outranks the received status, redirect and signed size.
                        checkActive()
                        if (code in setOf(301, 302, 303, 307, 308)) {
                            if (!asset || hop != 0) updateFailure(UpdateCodes.URL, "unexpected GitHub redirect")
                            uri = requireStorageRedirect(response.getHeaderField("Location"))
                            continue
                        }
                        if (code != HttpURLConnection.HTTP_OK) {
                            if (!packageFile || code in retryablePackageStatuses) {
                                throw GitHubUnavailable("GitHub недоступен (HTTP $code).")
                            }
                            throw UpdateException(UpdateCodes.SOURCE_UNREACHABLE, "GitHub HTTP $code", httpStatus = code)
                        }
                        consume(response, ::checkActive) { checkDeadline() }
                    } finally {
                        if (active.compareAndSet(response, null)) {
                            // Cleanup must not replace a failure that already classified the response.
                            runCatching { response.disconnect() }
                        }
                    }
                    checkActive()
                    checkDeadline(packageComplete = packageFile)
                    result.resume(value)
                    break
                }
            } catch (error: Exception) {
                if (result.isActive) {
                    val failure = when {
                        error is CancellationException || error is UpdateException -> error
                        error.isTlsFailure() -> UpdateException(UpdateCodes.TLS, "GitHub TLS validation failed")
                        error is GitHubUnavailable -> error
                        error is IOException -> GitHubUnavailable("Соединение с GitHub прервалось.")
                        else -> error
                    }
                    result.resumeWithException(failure)
                }
            }
        })
    }

    private fun readLimited(
        input: InputStream, limit: Int, check: () -> Unit,
        onLimit: () -> Nothing = { updateFailure(UpdateCodes.ENVELOPE, "GitHub response is too large") },
    ): ByteArray = input.use {
        val bytes = java.io.ByteArrayOutputStream()
        val buffer = ByteArray(8192)
        while (true) {
            check()
            val count = it.read(buffer)
            if (count < 0) break
            if (bytes.size() + count > limit) onLimit()
            bytes.write(buffer, 0, count)
        }
        bytes.toByteArray()
    }
}


internal object GitHubSelection {
    fun needsSiteReauthorization(
        authentic: AuthenticManifest, verifier: UpdateVerifier, stored: StoredUpdateState,
    ): Boolean {
        if (authentic.payload.revocationSequence >= stored.revocationSequence) return false
        verifier.verifySignerAuthority(authentic, stored)
        requireKnownRevocations(authentic, stored)
        verifySequence(authentic, stored.sequence, stored.manifestSha256)
        return true
    }

    fun verifySequence(authentic: AuthenticManifest, sequence: Long, manifestSha256: String?) {
        if (authentic.payload.sequence < sequence) {
            updateFailure(UpdateCodes.SEQUENCE, "manifest predates the previous signed manifest")
        }
        if (authentic.payload.sequence == sequence && authentic.manifestSha256 != manifestSha256) {
            updateFailure(UpdateCodes.SEQUENCE_CONFLICT, "signed manifests conflict at the same sequence")
        }
    }

    private fun requireKnownRevocations(authentic: AuthenticManifest, stored: StoredUpdateState) {
        val payload = authentic.payload
        val revokesOffer = payload.android?.let { release ->
            UpdateStateRules.isReleaseRevoked(payload.revokedReleases.toSet(), release.versionCode, release.versionName)
        } == true
        // A stale snapshot must not hide a signed pause or unresolved revocation data.
        if (payload.revoked || revokesOffer || payload.revocationSequence > stored.revocationSequence ||
            !stored.revokedKeys.containsAll(payload.revokedKeys) ||
            !stored.revokedReleases.containsAll(payload.revokedReleases)) {
            updateFailure(UpdateCodes.REVOKED, "stale GitHub catalog carries a revocation")
        }
    }

    fun eligible(
        candidates: List<Pair<GitHubManifest, AuthenticManifest>>, verifier: UpdateVerifier, stored: StoredUpdateState,
    ): List<Pair<GitHubManifest, AuthenticManifest>> {
        val eligible = candidates.filter { it.second.payload.sequence >= stored.sequence }
        if (eligible.isEmpty()) {
            for ((_, authentic) in candidates) {
                verifier.verifySignerAuthority(authentic, stored)
                requireKnownRevocations(authentic, stored)
            }
        }
        return eligible
    }

    /** Historical expired releases are expected in a catalog containing a current newer signed release. */
    fun authenticated(
        catalog: GitHubCatalog, verifier: UpdateVerifier, now: Long,
    ): List<Pair<GitHubManifest, AuthenticManifest>> {
        val manifests = catalog.manifests.map { it to verifier.verifyAuthentic(it.bytes, now, checkWindow = false) }
            .sortedByDescending { it.second.payload.sequence }
        for ((sequence, group) in manifests.groupBy { it.second.payload.sequence }) {
            if (group.map { it.second.manifestSha256 }.distinct().size > 1) {
                updateFailure(UpdateCodes.SEQUENCE_CONFLICT, "GitHub manifests conflict at sequence $sequence")
            }
        }
        val valid = mutableListOf<Pair<GitHubManifest, AuthenticManifest>>()
        for (candidate in manifests) {
            try {
                verifier.verifyWindow(candidate.second)
            } catch (error: UpdateException) {
                if (error.code == UpdateCodes.EXPIRED &&
                    valid.any { it.second.payload.sequence > candidate.second.payload.sequence }) continue
                throw error
            }
            valid += candidate
        }
        return valid
    }
}
