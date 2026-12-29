package org.miga.android.update

import android.util.Log
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.suspendCancellableCoroutine
import kotlinx.coroutines.withTimeoutOrNull
import java.util.concurrent.atomic.AtomicReference
import kotlin.coroutines.resume
import kotlin.coroutines.resumeWithException
import java.io.File
import java.io.IOException
import java.net.HttpURLConnection
import java.net.URI
import java.net.URL
import java.nio.channels.Channels
import java.nio.channels.FileChannel
import java.nio.file.StandardOpenOption.TRUNCATE_EXISTING
import java.nio.file.StandardOpenOption.WRITE
import javax.net.ssl.SSLException
import java.security.MessageDigest
import java.security.cert.CertificateException
import java.util.IdentityHashMap

/**
 * HTTPS-only transport for the manifest and the artifact: host allowlist, no redirects,
 * bounded responses and timeouts (ARCH-A-SECURITY.md §6.1). TLS chain and host name are
 * validated by the platform default trust manager.
 */
internal object UpdateNetwork {
    /** Clean HTTPS URL rules; the artifact must additionally stay on the manifest origin (D1). */
    fun requireAllowedUrl(url: String) {
        val uri = try {
            URI(url)
        } catch (_: Exception) {
            updateFailure(UpdateCodes.URL, "URL is not a URI")
        }
        if (!uri.scheme.equals("https", ignoreCase = true)) updateFailure(UpdateCodes.TLS, "only HTTPS is allowed")
        uri.host?.lowercase() ?: updateFailure(UpdateCodes.URL, "URL has no host")
        val localPort = BuildConfigBinding.localSourceEnabled() && uri.port == 18443
        if (uri.port != -1 && uri.port != 443 && !localPort) updateFailure(UpdateCodes.URL, "port 443 is required")
        if (!uri.userInfo.isNullOrEmpty() || !uri.fragment.isNullOrEmpty()) {
            updateFailure(UpdateCodes.URL, "URL must not carry user info or a fragment")
        }
    }

    /** Same-origin check: an artifact can only be downloaded from the origin of its manifest. */
    fun requireSameOrigin(url: String, origin: String) {
        requireAllowedUrl(url)
        if (!UpdateOrigin.sameOrigin(url, origin)) updateFailure(UpdateCodes.URL, "artifact origin differs from the manifest origin")
    }

    /**
     * Fetches the schema-2 manifest of the effective source from its fixed path.
     * HTTP 404/410 means "no update data at this address" (UPD_NO_MANIFEST), a connection,
     * DNS or timeout failure is UPD_SOURCE_UNREACHABLE, and only a real TLS failure is UPD_TLS.
     */
    suspend fun fetchManifestAsync(origin: String): ByteArray =
        withTimeoutOrNull(UpdateDefaults.MANIFEST_TIMEOUT_MS.toLong() * 2) {
            cancellableHttp { attach, check -> fetchManifest(origin, attach, check) }
        } ?: updateFailure(UpdateCodes.SOURCE_UNREACHABLE, "site manifest request timed out")

    private fun fetchManifest(origin: String, attach: (HttpURLConnection) -> Unit, check: () -> Unit): ByteArray {
        val url = UpdateOrigin.trim(origin) + UpdateDefaults.MANIFEST_PATH
        val connection = open(url, attach = attach)
        try {
            val code = try {
                connection.responseCode
            } catch (exception: IOException) {
                updateFailure(UpdateCodes.SOURCE_UNREACHABLE, exception.message ?: "connection failed")
            }
            if (code == HttpURLConnection.HTTP_NOT_FOUND || code == HttpURLConnection.HTTP_GONE) {
                updateFailure(UpdateCodes.NO_MANIFEST, "the site has no update manifest")
            }
            if (code != HttpURLConnection.HTTP_OK) {
                throw UpdateException(UpdateCodes.SOURCE_UNREACHABLE, "HTTP $code", httpStatus = code)
            }
            val length = connection.contentLengthLong
            if (length > UpdateDefaults.MAX_RESPONSE_BYTES) {
                updateFailure(UpdateCodes.ENVELOPE, "manifest response is too large")
            }
            val bytes = connection.inputStream.use { stream -> stream.readLimited(UpdateDefaults.MAX_RESPONSE_BYTES, check) }
            if (bytes.isEmpty()) updateFailure(UpdateCodes.NO_MANIFEST, "manifest response is empty")
            return bytes
        } catch (_: SSLException) {
            updateFailure(UpdateCodes.TLS, "TLS failure while receiving site manifest")
        } catch (_: IOException) {
            updateFailure(UpdateCodes.SOURCE_UNREACHABLE, "site manifest transfer failed")
        } finally {
            connection.disconnect()
        }
    }

    suspend fun download(
        release: AndroidRelease,
        destination: File,
        onProgress: (downloaded: Long, total: Long) -> Unit,
    ): File = cancellableHttp { attach, check ->
        val metrics = UpdateDownloadMetrics()
        var outcome = UpdateDownloadMetrics.Outcome.FAILED
        try {
            requireAllowedUrl(release.url)
            if (release.size > UpdateDefaults.MAX_ARTIFACT_BYTES)
                updateFailure(UpdateCodes.SIZE, "artifact size is out of range")
            val connection = open(release.url, UpdateDefaults.DOWNLOAD_TIMEOUT_MS, metrics::headers, attach)
            try {
                copyArtifact(connection, release, destination, check, { downloaded, total ->
                    metrics.received(downloaded)
                    onProgress(downloaded, total)
                    metrics.progressPublished()
                }) { updateFailure(UpdateCodes.SIZE, "downloaded size does not match the manifest") }
            } finally {
                connection.disconnect()
            }
            check()
            outcome = UpdateDownloadMetrics.Outcome.OK
            destination
        } catch (exception: CancellationException) {
            outcome = UpdateDownloadMetrics.Outcome.CANCELLED
            throw exception
        } catch (exception: UpdateException) {
            throw exception
        } catch (_: SSLException) {
            updateFailure(UpdateCodes.TLS, "TLS failure while downloading site artifact")
        } catch (exception: Exception) {
            updateFailure(UpdateCodes.SOURCE_UNREACHABLE, exception.message ?: "artifact download failed")
        } finally {
            // Diagnostics must not change the download result.
            runCatching { Log.i("MigaUpdate", metrics.summary(outcome)) }
        }
    }

    /** Both transports enforce the signed size and digest while writing one fresh file. */
    fun copyArtifact(
        connection: HttpURLConnection,
        release: AndroidRelease,
        destination: File,
        checkActive: () -> Unit,
        onProgress: (Long, Long) -> Unit,
        checkDeadline: () -> Unit = {},
        onShortRead: () -> Nothing,
    ): File {
        if (release.size !in 1..UpdateDefaults.MAX_ARTIFACT_BYTES) {
            updateFailure(UpdateCodes.SIZE, "artifact size is out of range")
        }
        val announced = connection.contentLengthLong
        if (announced >= 0 && announced != release.size) {
            updateFailure(UpdateCodes.SIZE, "server size does not match the manifest")
        }
        checkActive()
        checkDeadline()
        val digest = MessageDigest.getInstance("SHA-256")
        val actual by lazy { digest.digest().joinToString("") { "%02x".format(it) } }
        fun verifyHash() {
            if (actual != release.sha256) updateFailure(UpdateCodes.HASH, "downloaded SHA-256 does not match the manifest")
        }
        var total = 0L
        try {
            connection.inputStream.use { input ->
                checkActive()
                checkDeadline()
                val channel = writeArtifact { FileChannel.open(destination.toPath(), WRITE, TRUNCATE_EXISTING) }
                val output = Channels.newOutputStream(channel)
                try {
                    val buffer = ByteArray(64 * 1024)
                    while (true) {
                        checkActive()
                        checkDeadline()
                        val read = input.read(buffer)
                        checkActive()
                        if (read < 0) break
                        total += read
                        if (total > release.size) updateFailure(UpdateCodes.SIZE, "artifact is larger than the manifest")
                        // Include bytes received at the deadline in the integrity check before reporting a timeout.
                        digest.update(buffer, 0, read)
                        checkDeadline()
                        writeArtifact { output.write(buffer, 0, read) }
                        onProgress(total, release.size)
                    }
                    if (total != release.size) onShortRead()
                    verifyHash()
                    checkDeadline()
                    writeArtifact { channel.force(true) }
                    checkActive()
                    checkDeadline()
                } finally {
                    writeArtifact { output.close() }
                }
            }
            checkActive()
            checkDeadline()
        } catch (error: IOException) {
            if (total != release.size || error.isTlsFailure()) throw error
            // A full body must pass the signed hash even when its transfer could not finish cleanly.
            verifyHash()
            updateFailure(UpdateCodes.SIZE, "artifact response did not end cleanly")
        }
        return destination
    }

    private inline fun <T> writeArtifact(action: () -> T): T = try {
        action()
    } catch (_: IOException) {
        updateFailure(UpdateCodes.STORAGE, "cannot write update file")
    }

    fun hashFile(file: File): String {
        val digest = MessageDigest.getInstance("SHA-256")
        file.inputStream().use { input ->
            val buffer = ByteArray(64 * 1024)
            while (true) {
                val read = input.read(buffer)
                if (read < 0) break
                digest.update(buffer, 0, read)
            }
        }
        return digest.digest().joinToString("") { "%02x".format(it) }
    }

    fun availableBytes(directory: File): Long = try {
        android.os.StatFs(directory.absolutePath).availableBytes
    } catch (_: Exception) {
        Long.MAX_VALUE
    }

    private fun open(url: String, timeout: Int = UpdateDefaults.MANIFEST_TIMEOUT_MS,
                     onHeaders: (() -> Unit)? = null, attach: (HttpURLConnection) -> Unit): HttpURLConnection {
        requireAllowedUrl(url)
        val connection = try {
            URL(url).openConnection() as HttpURLConnection
        } catch (exception: IOException) {
            updateFailure(UpdateCodes.SOURCE_UNREACHABLE, exception.message ?: "connection failed")
        }
        attach(connection)
        connection.instanceFollowRedirects = false
        connection.connectTimeout = timeout
        connection.readTimeout = timeout
        connection.useCaches = false
        connection.setRequestProperty("Accept", "application/json")
        // TLS and connection failures surface here; the response code is classified by the
        // caller (404/410 is "no manifest", other codes are an unreachable/unusable source).
        try {
            val code = connection.responseCode
            if (code >= 100) onHeaders?.invoke()
            if (code in 300..399) {
                connection.disconnect()
                updateFailure(UpdateCodes.URL, "redirects are not followed")
            }
        } catch (exception: UpdateException) {
            throw exception
        } catch (exception: IOException) {
            connection.disconnect()
            if (exception is javax.net.ssl.SSLException) {
                updateFailure(UpdateCodes.TLS, exception.message ?: "TLS failure")
            }
            updateFailure(UpdateCodes.SOURCE_UNREACHABLE, exception.message ?: "connection failed")
        }
        return connection
    }

    private fun java.io.InputStream.readLimited(limit: Int, check: () -> Unit): ByteArray {
        val buffer = ByteArray(8 * 1024)
        val output = java.io.ByteArrayOutputStream()
        while (true) {
            check()
            val read = read(buffer)
            if (read < 0) break
            output.write(buffer, 0, read)
            if (output.size() > limit) updateFailure(UpdateCodes.ENVELOPE, "response is too large")
        }
        return output.toByteArray()
    }
}

internal fun Throwable.isTlsFailure(): Boolean {
    val pending = ArrayDeque<Throwable>()
    val seen = IdentityHashMap<Throwable, Boolean>()
    pending.addLast(this)
    while (pending.isNotEmpty()) {
        val error = pending.removeLast()
        if (seen.put(error, true) != null) continue
        if (error is SSLException || error is CertificateException) return true
        error.cause?.let(pending::addLast)
        error.suppressed.forEach(pending::addLast)
    }
    return false
}

/** Closes an active blocking HTTPS connection when its owning operation is cancelled. */
internal suspend fun <T> cancellableHttp(
    request: ((HttpURLConnection) -> Unit, () -> Unit) -> T,
): T = suspendCancellableCoroutine { result ->
    val active = AtomicReference<HttpURLConnection?>()
    result.invokeOnCancellation {
        active.getAndSet(null)?.let { connection ->
            Dispatchers.IO.dispatch(result.context, Runnable { connection.disconnect() })
        }
    }
    Dispatchers.IO.dispatch(result.context, Runnable {
        fun check() {
            if (!result.isActive) throw CancellationException()
        }
        try {
            check()
            val value = request({ connection ->
                active.set(connection)
                check()
            }, ::check)
            check()
            result.resume(value)
        } catch (exception: Exception) {
            if (result.isActive) result.resumeWithException(exception)
        } finally {
            active.getAndSet(null)?.disconnect()
        }
    })
}
