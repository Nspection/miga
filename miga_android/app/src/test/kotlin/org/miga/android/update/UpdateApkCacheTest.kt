package org.miga.android.update

import java.io.File
import java.io.IOException
import java.nio.file.Files
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.async
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.yield
import org.junit.Assert.*
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder

class UpdateApkCacheTest {
    @get:Rule val temp = TemporaryFolder()
    private val root by lazy { temp.newFolder("update") }
    private var digest: String? = null
    private fun cache() = UpdateApkCache(root, { it.readText().startsWith("signed") }, { fail(it) },
        verifiedHash = { digest }, rememberHash = { digest = it })
    private fun UpdateApkCache.Transaction.promote(file: File) = promote(file, UpdateNetwork.hashFile(file))
    private fun file(name: String, value: String) = File(root, name).apply { writeText(value) }

    private fun inventory(expected: String) {
        val files = root.listFiles()!!
        assertEquals(1, files.size)
        assertEquals(expected.length.toLong(), files.sumOf { it.length() })
        assertEquals(expected, files.single().readText())
    }

    @Test fun downloadPreflightRequiresTheRoundedUpSpaceForTheApk() {
        val size = 10L * 1024 * 1024 + 1
        val required = 22L * 1024 * 1024 + 3
        val failure = assertThrows(UpdateException::class.java) { requireUpdateDownloadSpace(size, required - 1) }
        assertEquals(UpdateCodes.STORAGE_SPACE, failure.code)
        assertEquals("needs $required bytes, available ${required - 1}", failure.message)
        requireUpdateDownloadSpace(size, required)
    }

    @Test fun migrateOnlyOwnedAndKeepPending() = runBlocking {
        val pending = file("MIGA-1.4.10.apk", "signed old")
        file("MIGA-1.4.11-qa.apk", "signed latest")
        file("MIGA-1.4.11.apk-12345.part", "partial")
        file("selected.tmp.apk", "selection")
        file("incoming-42.tmp.apk", "interrupted")
        val keep = listOf("MIGA-1.4.12.apk", "user.apk", "pending-manifest.json", "other.part")
        keep.forEach { file(it, "foreign") }
        cache().serialized({ pending }) {}
        assertEquals((keep + pending.name).sorted(), root.list()!!.sorted())
        keep.forEach { assertEquals("foreign", File(root, it).readText()) }
    }

    @Test fun emptyForeignOrDamagedCurrentCannotEvictOrHideVerifiedLegacy() = runBlocking {
        val previous = file("MIGA-1.4.11.apk", "signed previous")
        val release = AndroidRelease(11, "1.4.11", "", previous.length(), UpdateNetwork.hashFile(previous), 29, 1, "", "")
        for (bytes in listOf("", "foreign", "signed damaged")) {
            val current = file("verified.apk", bytes)
            digest = if (bytes == "signed damaged") release.sha256 else UpdateNetwork.hashFile(current)
            cache().serialized({ null }) {}
            assertEquals("signed previous", previous.readText())
            assertEquals(previous, cache().candidate(release))
        }
    }

    @Test fun pendingCurrentCannotBeReplacedByConcurrentImport() = runBlocking {
        val current = cache().serialized({ null }) { promote(stage().apply { writeText("signed pending") }) }
        val failure = runCatching {
            cache().serialized({ current }) { promote(stage().apply { writeText("signed next") }) }
        }.exceptionOrNull()
        assertEquals(UpdateCodes.INSTALL_BUSY, (failure as UpdateException).code)
        inventory("signed pending")
    }

    @Test fun threeUpdatesRepeatRestartAndInterruptedMigration() = runBlocking {
        file("MIGA-1.4.9.apk", "signed oldest").setLastModified(1000)
        file("MIGA-1.4.10.apk", "signed newest")
        cache().serialized({ null }) {}
        inventory("signed newest")
        var downloads = 0
        for (version in listOf(11, 12, 13, 13)) {
            val value = "signed 1.4.$version"
            val sha = UpdateManifestParser.sha256Hex(value.toByteArray())
            val release = AndroidRelease(version.toLong(), "1.4.$version", "", value.length.toLong(), sha, 29, 1, "", "")
            val cache = cache()
            cache.serialized({ null }) {
                val apk = UpdateCachedArtifact.resolve(null, cache.candidate(release), release.size, sha,
                    UpdateNetwork::hashFile, UpdateConsent.DOWNLOAD_AND_INSTALL, "offer", { "offer" }) {
                    downloads++
                    stage().apply { writeText(value) }
                }!!
                assertEquals(sha, UpdateNetwork.hashFile(apk))
                promote(apk)
            }
            inventory(value)
        }
        assertEquals(3, downloads)
        file("MIGA-1.4.8.apk", "signed obsolete")
        cache().serialized({ null }) {}
        inventory("signed 1.4.13")
    }

    @Test fun failedCopyVerificationAndCancellationLeaveLastPackage() = runBlocking {
        cache().serialized({ null }) { promote(stage().apply { writeText("good") }) }
        for (failure in listOf(IOException("ENOSPC"), IOException("EOF"), CancellationException(),
                UpdateException(UpdateCodes.HASH, "hash"), UpdateException(UpdateCodes.APK_SIGNER, "signature"))) {
            val result = runCatching {
                cache().serialized({ null }) {
                    stage().writeText("partial")
                    throw failure
                }
            }
            assertSame(failure, result.exceptionOrNull())
            inventory("good")
        }
    }

    @Test fun failedAuthorizationNeverPromotesEvenWhenItsWriteMayHaveCommitted() = runBlocking {
        val cache = cache()
        val previous = cache.serialized({ null }) { promote(stage().apply { writeText("signed previous") }) }
        val previousDigest = digest
        for (writeCommitted in listOf(false, true)) {
            var storedSequence = 100
            val failure = IOException("artifact authorization could not be confirmed")
            val error = runCatching {
                cache.serialized({ null }) {
                    val candidate = stage().apply { writeText("signed next") }
                    acceptVerified(candidate, UpdateNetwork.hashFile(candidate)) {
                        if (writeCommitted) storedSequence = 101
                        throw failure
                    }
                }
            }.exceptionOrNull()
            assertSame(failure, error)
            assertEquals(if (writeCommitted) 101 else 100, storedSequence)
            assertEquals(previousDigest, digest)
            assertEquals("signed previous", previous.readText())
            inventory("signed previous")
        }
    }

    @Test fun manualImportRejectsShortOrOversizedStreamAndKeepsOldBytes() = runBlocking {
        val previous = file("MIGA-1.4.11.apk", "signed previous")
        for (size in listOf(2, 4)) {
            val failure = runCatching {
                cache().serialized({ previous }) {
                    val selected = stage()
                    selected.outputStream().use { copySelectedApk(ByteArray(size).inputStream(), it, 3) }
                    promote(selected)
                }
            }.exceptionOrNull()
            assertEquals(UpdateCodes.SIZE, (failure as UpdateException).code)
            inventory("signed previous")
        }
    }

    @Test fun occupiedDestinationDoesNotDestroyLegacyOrUnrelatedData() = runBlocking {
        val previous = file("MIGA-1.4.11.apk", "signed previous")
        val occupied = File(root, "verified.apk").apply { mkdir() }
        val unrelated = File(occupied, "settings").apply { writeText("user") }
        val failure = runCatching {
            cache().serialized({ null }) { promote(stage().apply { writeText("signed next") }) }
        }.exceptionOrNull()
        assertEquals(UpdateCodes.STORAGE, (failure as UpdateException).code)
        assertEquals("user", unrelated.readText())
        assertEquals("signed previous", previous.readText())
        assertEquals(2, root.list()!!.size)
    }

    @Test fun deferredLegacyRemovalRetriesAfterPendingInstall() = runBlocking {
        val previous = file("MIGA-1.4.11.apk", "signed previous")
        cache().serialized({ previous }) { promote(stage().apply { writeText("signed next") }) }
        assertEquals("signed previous", previous.readText())
        cache().serialized({ null }) {}
        inventory("signed next")
    }

    @Test fun concurrentRestartWaitsForInstallHandoff() = runBlocking {
        val ready = CompletableDeferred<Unit>()
        val resume = CompletableDeferred<Unit>()
        val install = async {
            cache().serialized({ null }) {
                val apk = promote(stage().apply { writeText("first") })
                ready.complete(Unit)
                resume.await()
                assertEquals("first", apk.readText())
            }
        }
        ready.await()
        val next = async {
            cache().serialized({ null }) { promote(stage().apply { writeText("second") }) }
        }
        yield()
        assertFalse(next.isCompleted)
        resume.complete(Unit)
        install.await()
        next.await()
        inventory("second")
    }

    @Test fun linkedCacheDirectoryIsNeverFollowed() = runBlocking {
        val link = File(temp.root, "link")
        val supported = runCatching { Files.createSymbolicLink(link.toPath(), root.toPath()) }.isSuccess
        org.junit.Assume.assumeTrue(supported)
        try {
            val victim = file("selected.tmp.apk", "user")
            val unsafe = UpdateApkCache(link, { true }, { fail(it) })
            val failure = runCatching { unsafe.serialized({ null }) { stage() } }.exceptionOrNull()
            assertEquals(UpdateCodes.STORAGE, (failure as UpdateException).code)
            assertEquals("user", victim.readText())
        } finally {
            Files.delete(link.toPath())
        }
    }
}
