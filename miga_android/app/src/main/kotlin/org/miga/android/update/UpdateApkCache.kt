package org.miga.android.update

import java.io.File
import java.nio.file.Files
import java.nio.file.LinkOption.NOFOLLOW_LINKS
import java.nio.file.StandardCopyOption.ATOMIC_MOVE
import java.nio.file.StandardCopyOption.REPLACE_EXISTING
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext

/** Only the app process runs the updater. Share the lock across recreated view models,
 * including revalidation and streaming to PackageInstaller (which then owns its copy). */
internal class UpdateApkCache(
    private val directory: File,
    private val ownsLegacy: (File) -> Boolean,
    private val warn: (String) -> Unit,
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
        return if (legacy.matches(old.name) && regular(old) && !regular(current)) old else current
    }

    /** Legacy pending records contain absolute paths. Keep their path stable until
     * superseded. An interrupted first promotion leaves both files; verified.apk wins. */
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
        val keep = when {
            pending in old -> pending
            regular(current) -> current
            else -> old.maxByOrNull { it.lastModified() }
        }
        old.filterNot { it == keep }.forEach(::remove)
    }

    private fun remove(file: File) {
        if (regular(file) && !file.delete()) warn("Deferred APK cache cleanup: ${file.name}")
    }

    inner class Transaction {
        private var temporary: File? = null

        suspend fun stage(): File = withContext(Dispatchers.IO) {
            check(temporary == null)
            directory.mkdirs()
            if (!safeDirectory()) updateFailure(UpdateCodes.STORAGE, "unsafe APK cache")
            File.createTempFile("incoming-", ".tmp.apk", directory).also { temporary = it }
        }

        /** Called only after signed manifest, bytes and APK identity have passed. */
        fun promote(file: File): File {
            if (file != temporary) return file
            if (!regular(file) || (Files.exists(current.toPath(), NOFOLLOW_LINKS) && !regular(current))) {
                updateFailure(UpdateCodes.STORAGE, "unsafe APK path")
            }
            try {
                Files.move(file.toPath(), current.toPath(), ATOMIC_MOVE, REPLACE_EXISTING)
            } catch (error: Exception) {
                updateFailure(UpdateCodes.STORAGE, error.message ?: "cannot store APK")
            }
            temporary = null
            return current
        }

        fun finish() { temporary?.let(::remove) }
    }

    suspend fun <T> serialized(pending: () -> File?, block: suspend Transaction.() -> T): T = lock.withLock {
        val transaction = Transaction()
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
