package org.miga.android.update

import org.junit.Assert.assertEquals
import org.junit.Test

class UpdateDownloadMetricsTest {
    @Test fun measuresHeadersTheFirstByteAndTheFirstPublishedProgress() {
        var milliseconds = 100L
        val metrics = UpdateDownloadMetrics { milliseconds * 1_000_000 }
        milliseconds = 120
        metrics.headers()
        milliseconds = 180
        metrics.received(65_536)
        milliseconds = 185
        metrics.progressPublished()
        milliseconds = 215
        metrics.received(131_072)
        metrics.progressPublished()
        milliseconds = 300
        assertEquals("update_download headers_ms=20 first_byte_ms=80 first_progress_ms=85 " +
            "duration_ms=200 bytes=131072 outcome=OK", metrics.summary(UpdateDownloadMetrics.Outcome.OK))
    }

    @Test fun failuresBeforeHeadersReportNoTransferStages() {
        var milliseconds = 1000L
        val metrics = UpdateDownloadMetrics { milliseconds * 1_000_000 }
        milliseconds += 205
        assertEquals("update_download headers_ms=-1 first_byte_ms=-1 first_progress_ms=-1 " +
            "duration_ms=205 bytes=0 outcome=FAILED", metrics.summary(UpdateDownloadMetrics.Outcome.FAILED))
    }

    @Test fun cancellationKeepsReceivedBytesEvenBeforeProgressPublication() {
        var milliseconds = 50L
        val metrics = UpdateDownloadMetrics { milliseconds * 1_000_000 }
        milliseconds += 17
        metrics.headers()
        metrics.received(0)
        metrics.progressPublished()
        milliseconds += 20
        metrics.received(1024)
        milliseconds += 10
        assertEquals("update_download headers_ms=17 first_byte_ms=37 first_progress_ms=-1 " +
            "duration_ms=47 bytes=1024 outcome=CANCELLED", metrics.summary(UpdateDownloadMetrics.Outcome.CANCELLED))
    }
}
