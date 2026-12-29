package org.miga.android.update

import java.io.File
import java.nio.file.Files
import java.nio.file.LinkOption.NOFOLLOW_LINKS
import java.nio.file.StandardCopyOption.ATOMIC_MOVE
import java.nio.file.StandardCopyOption.REPLACE_EXISTING
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext

/** Reserve 2.2 APK sizes for the update, rounded up to a whole byte. */
internal fun requiredUpdateDownloadSpace(apkSize: Long): Long = (apkSize * 11 + 4) / 5

internal fun requireUpdateDownloadSpace(apkSize: Long, availableBytes: Long) {
    val required = requiredUpdateDownloadSpace(apkSize)
    if (availableBytes < required) {
        updateFailure(UpdateCodes.STORAGE_SPACE, "needs $required bytes, available $availableBytes")
    }
}

/** Only the app process runs the updater. Share the lock across recreated view models,
 * including revalidation and streaming to PackageInstaller (which then owns its copy). */
internal class UpdateApkCache(
    private val directory: File,
    private val ownsLegacy: (File) -> Boolean,
    private val warn: (String) -> Unit,
    private val verifiedHash: () -> String? = { null },
    private val rememberHash: (String) -> Unit = {},
) {
    private companion object {
        val lock = Mutex()
        const val VERSION = """[A-Za-z0-9][A-Za-z0-9._+-]{0,63}"""
        val legacy = Regex("""MIGA-$VERSION\.apk""")
        val partial = Regex("""MIGA-$VERSION\.apk--?[0-9]+\.part|incoming--?[0-9]+\.tmp\.apk|selected\.tmp\.apk""")
    }

    private val current = File(directory, "verified.apk")

    private fun safeDirectory() = Files.isDirectory(directory.toPath(), NOFOLLOW_LINKS)
    fun regular(file: File) = file.parentFile == directory && safeDirectory() &&
        Files.isRegularFile(file.toPath(), NOFOLLOW_LINKS)

    fun candidate(release: AndroidRelease): File {
        val old = File(directory, "MIGA-${release.versionName}.apk")
        if (!legacy.matches(old.name) || !regular(old)) return current
        // A damaged slot must not mask a matching legacy package.
        return if (regular(current) && UpdateCachedArtifact.matches(
                current, release.size, release.sha256, UpdateNetwork::hashFile
            )) current else old
    }

    // Only a digest recorded after successful manifest and APK identity checks
    // authorizes eviction. A crash before that record is durable preserves the fallback.
    private fun validCurrent(): Boolean {
        if (!regular(current) || current.length() == 0L) return false
        val expected = verifiedHash() ?: return false
        return UpdateNetwork.hashFile(current) == expected && ownsLegacy(current)
    }

    /** Legacy pending records contain absolute paths. Keep their path stable. */
    private fun sweep(pending: File? = null) {
        if (!safeDirectory()) return
        val files = directory.listFiles() ?: return warn("Cannot enumerate APK cache")
        val old = files.filter { file ->
            if (!regular(file)) return@filter false
            if (partial.matches(file.name)) remove(file)
            legacy.matches(file.name) && runCatching { ownsLegacy(file) }.getOrElse {
                warn("Cannot verify legacy package ${file.name}")
                false
            }
        }
        if (old.isEmpty()) return
        val keep = when {
            pending in old -> pending
            validCurrent() -> current
            else -> old.maxByOrNull { it.lastModified() }
        }
        old.filterNot { it == keep }.forEach(::remove)
    }

    private fun remove(file: File) {
        if (regular(file) && !file.delete()) warn("Deferred APK cache cleanup: ${file.name}")
    }

    inner class Transaction(private val pending: () -> File?) {
        private var temporary: File? = null

        suspend fun stage(): File = withContext(Dispatchers.IO) {
            check(temporary == null)
            directory.mkdirs()
            if (!safeDirectory()) updateFailure(UpdateCodes.STORAGE, "unsafe APK cache")
            File.createTempFile("incoming-", ".tmp.apk", directory).also { temporary = it }
        }

        suspend fun restart(): File {
            withContext(Dispatchers.IO) {
                val previous = temporary
                if (previous != null && regular(previous) && !previous.delete()) {
                    updateFailure(UpdateCodes.STORAGE, "cannot discard incomplete update file")
                }
                temporary = null
            }
            return stage()
        }

        /** Keep the accepted manifest even if moving the verified file into the cache fails. */
        suspend fun acceptVerified(file: File, hash: String, authorize: suspend () -> Unit): File {
            authorize()
            currentCoroutineContext().ensureActive()
            return promote(file, hash)
        }

        /** Called only after signed manifest, bytes and APK identity have passed. */
        fun promote(file: File, manifestHash: String): File {
            if (file != temporary) {
                if (file == current) rememberHash(manifestHash)
                return file
            }
            if (pending() == current && regular(current)) {
                updateFailure(UpdateCodes.INSTALL_BUSY, "saved APK is pending installation")
            }
            if (!regular(file) || (Files.exists(current.toPath(), NOFOLLOW_LINKS) && !regular(current))) {
                updateFailure(UpdateCodes.STORAGE, "unsafe APK path")
            }
            try {
                Files.move(file.toPath(), current.toPath(), ATOMIC_MOVE, REPLACE_EXISTING)
            } catch (error: Exception) {
                updateFailure(UpdateCodes.STORAGE, error.message ?: "cannot store APK")
            }
            temporary = null
            rememberHash(manifestHash)
            return current
        }

        fun finish() { temporary?.let(::remove) }
    }

    suspend fun <T> serialized(pending: () -> File?, block: suspend Transaction.() -> T): T = lock.withLock {
        val transaction = Transaction(pending)
        try {
            transaction.block()
        } finally {
            withContext(NonCancellable + Dispatchers.IO) {
                try {
                    transaction.finish()
                    sweep(pending())
                } catch (error: Exception) {
                    warn("Deferred APK cache cleanup: ${error.message}")
                }
            }
        }
    }
}
