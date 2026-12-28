package org.miga.android.update

import java.util.concurrent.TimeUnit

internal class UpdateDownloadMetrics(private val nanoTime: () -> Long = System::nanoTime) {
    enum class Outcome { OK, FAILED, CANCELLED }

    private val start = nanoTime()
    private var headersMs: Long? = null
    private var firstByteMs: Long? = null
    private var firstProgressMs: Long? = null
    private var bytes = 0L

    private fun elapsedMs() = TimeUnit.NANOSECONDS.toMillis(nanoTime() - start)

    fun headers() {
        headersMs = elapsedMs()
    }

    fun received(total: Long) {
        bytes = total
        if (firstByteMs == null && total > 0) firstByteMs = elapsedMs()
    }

    fun progressPublished() {
        if (firstProgressMs == null && bytes > 0) firstProgressMs = elapsedMs()
    }

    fun summary(outcome: Outcome): String =
        "update_download headers_ms=${headersMs ?: -1} first_byte_ms=${firstByteMs ?: -1} " +
            "first_progress_ms=${firstProgressMs ?: -1} duration_ms=${elapsedMs()} bytes=$bytes outcome=${outcome.name}"
}
