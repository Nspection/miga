package org.miga.android.update

import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.withContext
import java.io.File
import java.io.IOException
import java.net.HttpURLConnection
import java.net.URI
import java.net.URL
import java.security.MessageDigest

/**
 * HTTPS-only transport for the manifest and the artifact: host allowlist, no redirects,
 * bounded responses and timeouts (ARCH-A-SECURITY.md §6.1). TLS chain and host name are
 * validated by the platform default trust manager.
 */
internal object UpdateNetwork {
    fun requireAllowedUrl(url: String) {
        val uri = try {
            URI(url)
        } catch (_: Exception) {
            updateFailure(UpdateCodes.URL, "URL is not a URI")
        }
        if (!uri.scheme.equals("https", ignoreCase = true)) updateFailure(UpdateCodes.TLS, "only HTTPS is allowed")
        val host = uri.host?.lowercase() ?: updateFailure(UpdateCodes.URL, "URL has no host")
        if (host !in UpdateDefaults.ALLOWED_HOSTS) updateFailure(UpdateCodes.URL, "host is not allowed")
        val localPort = org.miga.android.BuildConfig.UPDATE_LOCAL_SOURCE && uri.port == 18443 && host in setOf("localhost", "10.0.2.2")
        if (uri.port != -1 && uri.port != 443 && !localPort) updateFailure(UpdateCodes.URL, "port 443 is required")
        if (!uri.userInfo.isNullOrEmpty() || !uri.fragment.isNullOrEmpty()) {
            updateFailure(UpdateCodes.URL, "URL must not carry user info or a fragment")
        }
    }

    fun fetchManifest(url: String): ByteArray {
        val connection = open(url)
        try {
            val length = connection.contentLengthLong
            if (length > UpdateDefaults.MAX_RESPONSE_BYTES) {
                updateFailure(UpdateCodes.ENVELOPE, "manifest response is too large")
            }
            val bytes = connection.inputStream.use { stream -> stream.readLimited(UpdateDefaults.MAX_RESPONSE_BYTES) }
            if (bytes.isEmpty()) updateFailure(UpdateCodes.ENVELOPE, "manifest response is empty")
            return bytes
        } finally {
            connection.disconnect()
        }
    }

    suspend fun download(
        release: AndroidRelease,
        destination: File,
        onProgress: (downloaded: Long, total: Long) -> Unit,
    ): File = withContext(Dispatchers.IO) {
        requireAllowedUrl(release.url)
        if (release.size > UpdateDefaults.MAX_ARTIFACT_BYTES) updateFailure(UpdateCodes.SIZE, "artifact size is out of range")
        destination.parentFile?.mkdirs()
        val temporary = File.createTempFile(destination.name + "-", ".part", destination.parentFile)
        try {
            val connection = open(release.url, UpdateDefaults.DOWNLOAD_TIMEOUT_MS)
            try {
                val announced = connection.contentLengthLong
                if (announced > 0 && announced != release.size) {
                    updateFailure(UpdateCodes.SIZE, "server size does not match the manifest")
                }
                val digest = MessageDigest.getInstance("SHA-256")
                var total = 0L
                connection.inputStream.use { input ->
                    temporary.outputStream().use { output ->
                        val buffer = ByteArray(64 * 1024)
                        while (true) {
                            ensureActive()
                            val read = input.read(buffer)
                            if (read < 0) break
                            total += read
                            if (total > release.size) {
                                throw UpdateException(UpdateCodes.SIZE, "artifact is larger than the manifest")
                            }
                            digest.update(buffer, 0, read)
                            output.write(buffer, 0, read)
                            onProgress(total, release.size)
                        }
                    }
                }
                if (total != release.size) updateFailure(UpdateCodes.SIZE, "downloaded size does not match the manifest")
                val actual = digest.digest().joinToString("") { "%02x".format(it) }
                if (actual != release.sha256) updateFailure(UpdateCodes.HASH, "downloaded SHA-256 does not match the manifest")
            } finally {
                connection.disconnect()
            }
            ensureActive()
            if (destination.exists() && !destination.delete()) updateFailure(UpdateCodes.STORAGE, "previous artifact is locked")
            if (!temporary.renameTo(destination)) updateFailure(UpdateCodes.STORAGE, "artifact could not be stored")
            destination
        } catch (exception: CancellationException) {
            throw exception
        } catch (exception: UpdateException) {
            throw exception
        } catch (exception: Exception) {
            updateFailure(UpdateCodes.FETCH, exception.message ?: "artifact download failed")
        } finally {
            temporary.delete()
        }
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

    private fun open(url: String, timeout: Int = UpdateDefaults.MANIFEST_TIMEOUT_MS): HttpURLConnection {
        requireAllowedUrl(url)
        val connection = try {
            URL(url).openConnection() as HttpURLConnection
        } catch (exception: IOException) {
            updateFailure(UpdateCodes.FETCH, exception.message ?: "connection failed")
        }
        connection.instanceFollowRedirects = false
        connection.connectTimeout = timeout
        connection.readTimeout = timeout
        connection.useCaches = false
        connection.setRequestProperty("Accept", "application/json")
        val code = try {
            connection.responseCode
        } catch (exception: IOException) {
            connection.disconnect()
            updateFailure(UpdateCodes.FETCH, exception.message ?: "connection failed")
        }
        if (code in 300..399) {
            connection.disconnect()
            updateFailure(UpdateCodes.TLS, "redirects are not followed")
        }
        if (code != 200) {
            connection.disconnect()
            updateFailure(UpdateCodes.FETCH, "server answered $code")
        }
        return connection
    }

    private fun java.io.InputStream.readLimited(limit: Int): ByteArray {
        val buffer = ByteArray(8 * 1024)
        val output = java.io.ByteArrayOutputStream()
        while (true) {
            val read = read(buffer)
            if (read < 0) break
            output.write(buffer, 0, read)
            if (output.size() > limit) updateFailure(UpdateCodes.ENVELOPE, "response is too large")
        }
        return output.toByteArray()
    }
}
