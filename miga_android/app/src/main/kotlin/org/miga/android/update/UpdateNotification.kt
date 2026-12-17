package org.miga.android.update

import android.content.Context
import androidx.datastore.preferences.core.edit
import androidx.datastore.preferences.core.longPreferencesKey
import androidx.datastore.preferences.preferencesDataStore
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.flow.first
import java.security.MessageDigest

/** Separate private DataStore for the installation-wide reminder mark (not update trust state). */
private val Context.updateNotificationDataStore by preferencesDataStore(name = "miga_update_notification")

/**
 * Android-side persistence of lastShownAtUtc. It is deliberately in its own DataStore and
 * outside miga_update (trusted counters/witnesses) and the last-check record.
 *
 * A failure to read is not the same thing as "there is no mark": [read] returns
 * [UpdateLastShownRead.Failed] for any error (e.g. a corrupt preferences file) and only a
 * successful read can allow the card to be admitted. Cancellation is never swallowed.
 * The read/write lambdas are constructor parameters so JVM tests can exercise the error
 * paths without an Android Context or a real DataStore file.
 */
internal class UpdateLastShownStore(
    private val readMark: suspend () -> Long?,
    private val writeMark: suspend (Long) -> Boolean,
    private val clock: () -> Long = { System.currentTimeMillis() },
) {
    constructor(context: Context) : this(
        readMark = { context.readUpdateNotificationMark() },
        writeMark = { atUtcMillis -> context.writeUpdateNotificationMark(atUtcMillis) },
    )

    suspend fun read(): UpdateLastShownRead {
        return try {
            UpdateLastShownRead.Known(readMark()?.takeIf { it > 0 })
        } catch (cancelled: CancellationException) {
            throw cancelled
        } catch (error: Exception) {
            logUpdateWarning("last-shown read failed: ${error.message}")
            UpdateLastShownRead.Failed
        }
    }

    suspend fun recordShown(atUtcMillis: Long): Boolean {
        return try {
            writeMark(atUtcMillis)
        } catch (cancelled: CancellationException) {
            throw cancelled
        } catch (error: Exception) {
            logUpdateWarning("last-shown write failed: ${error.message}")
            false
        }
    }

    fun now(): Long = clock()
}

/**
 * Logging must never change the outcome of a store operation. `android.util.Log` is a stub
 * that throws in plain JVM unit tests, so a failed diagnostic call is ignored there.
 */
private fun logUpdateWarning(message: String) {
    try {
        android.util.Log.w("MigaUpdate", message)
    } catch (_: RuntimeException) {
        // JVM unit tests have no Android logging backend; the error state is still returned.
    }
}

/** A successful DataStore read: [atUtcMillis] is null when no show has been persisted yet. */
internal sealed interface UpdateLastShownRead {
    data class Known(val atUtcMillis: Long?) : UpdateLastShownRead

    /** The reminder mark could not be read. Never treat this as an empty history. */
    data object Failed : UpdateLastShownRead
}

private suspend fun Context.readUpdateNotificationMark(): Long? =
    updateNotificationDataStore.data.first()[longPreferencesKey("last_shown_at_utc_ms")]

private suspend fun Context.writeUpdateNotificationMark(atUtcMillis: Long): Boolean {
    updateNotificationDataStore.edit { preferences ->
        preferences[longPreferencesKey("last_shown_at_utc_ms")] = atUtcMillis
    }
    return true
}

/**
 * Outcome of the single reservation attempt made after the card really rendered its first
 * frames. The controller must be able to tell a competing show (a persisted mark that makes
 * this presentation not due) apart from a write/read failure where no mark won the race:
 * in the latter case the visible frame is remembered in memory so the same offer is not
 * admitted again on the next 500 ms tick.
 */
internal sealed interface UpdateShownReservation {
    /** This presentation won and its timestamp was persisted. */
    data object Granted : UpdateShownReservation

    /** Another show already persisted a mark that makes this presentation not due. */
    data class AlreadyShown(val atUtcMillis: Long) : UpdateShownReservation

    /** The rendered card could not be persisted (read or write error); no competing mark. */
    data object Unavailable : UpdateShownReservation

    /** The offer/context/operation changed: the caller must not show or reserve this card. */
    data object Rejected : UpdateShownReservation
}

/**
 * Identity of one update offer / consent: platform, normalised source, channel, installed
 * and target versionCode, signed manifest key id and SHA-256, artifact kind and size.
 * A change in any field creates a new offer and never inherits the previous consent.
 */
internal data class UpdateOfferContext(
    val platform: String,
    val source: String,
    val channel: String,
    val installedVersionCode: Long,
    val targetVersionCode: Long,
    val manifestKeyId: String,
    val manifestSha256: String,
    val artifactKind: String,
    val artifactSize: Long,
) {
    val key: String
        get() = MessageDigest.getInstance("SHA-256")
            .digest(listOf(platform, source, channel, installedVersionCode.toString(), targetVersionCode.toString(),
                manifestKeyId, manifestSha256, artifactKind, artifactSize.toString()).joinToString("\n").toByteArray())
            .joinToString("") { "%02x".format(it) }

    companion object {
        fun android(source: UpdateSource, verified: VerifiedUpdate, installed: InstalledApp, channel: String) =
            UpdateOfferContext(
                platform = "android",
                source = UpdateOrigin.trim(source.origin).lowercase(),
                channel = channel,
                installedVersionCode = installed.versionCode,
                targetVersionCode = verified.release.versionCode,
                manifestKeyId = verified.payload.keyId,
                manifestSha256 = verified.manifestSha256,
                artifactKind = "apk",
                artifactSize = verified.release.size,
            )
    }
}

/** Verified in-memory proposal; last-check only stores a status and cannot recreate it. */
internal data class UpdateOffer(
    val context: UpdateOfferContext,
    val versionName: String,
    val manifestSha256: String,
    val keyId: String,
    val acceptedAtSeconds: Long,
    val notBeforeSeconds: Long,
    val notAfterSeconds: Long,
    val artifactSize: Long,
) {
    fun isFreshAt(nowSeconds: Long): Boolean {
        if (nowSeconds < acceptedAtSeconds) return false
        if (nowSeconds - acceptedAtSeconds > 24 * 60 * 60L) return false
        return nowSeconds >= notBeforeSeconds - UpdateVerifier.CLOCK_SKEW_SECONDS &&
            nowSeconds <= notAfterSeconds + UpdateVerifier.CLOCK_SKEW_SECONDS
    }

    companion object {
        fun from(source: UpdateSource, verified: VerifiedUpdate, installed: InstalledApp, channel: String) = UpdateOffer(
            context = UpdateOfferContext.android(source, verified, installed, channel),
            versionName = verified.release.versionName,
            manifestSha256 = verified.manifestSha256,
            keyId = verified.payload.keyId,
            acceptedAtSeconds = verified.verifiedAt,
            notBeforeSeconds = verified.payload.notBefore,
            notAfterSeconds = verified.payload.notAfter,
            artifactSize = verified.release.size,
        )
    }
}

internal object UpdateReminderRules {
    const val INTERVAL_MILLIS: Long = 24 * 60 * 60 * 1000L

    /** 24 h from the actual first rendered presentation, never from a background discovery. */
    fun isDue(nowUtcMillis: Long, lastShownAtUtcMillis: Long?): Boolean =
        lastShownAtUtcMillis == null || (nowUtcMillis >= lastShownAtUtcMillis &&
            nowUtcMillis - lastShownAtUtcMillis >= INTERVAL_MILLIS)

    /** Absolute UTC deadline; a clock moved backwards lengthens the wait and never shortens it. */
    fun nextDueAtUtcMillis(lastShownAtUtcMillis: Long?): Long? =
        lastShownAtUtcMillis?.let { it + INTERVAL_MILLIS }

    /** The card may be visible only with a real verified offer and no active operation. */
    fun canShow(
        lifecycleResumed: Boolean,
        pageAllowed: Boolean,
        stage: UpdateStage,
        busy: Boolean,
        offerFresh: Boolean,
        lastShownAtUtcMillis: Long?,
        nowUtcMillis: Long,
    ): Boolean = lifecycleResumed && pageAllowed && !busy &&
        stage in setOf(UpdateStage.AVAILABLE, UpdateStage.CHECKING) && offerFresh &&
        isDue(nowUtcMillis, lastShownAtUtcMillis)
}

internal object UpdateAutoCheckRules {
    /** Retry delays after consecutive network failures; the last value repeats. */
    val NETWORK_RETRY_DELAYS_SECONDS: LongArray = longArrayOf(60, 300, 900, 3600)
    const val DAILY_INTERVAL_SECONDS: Long = 24 * 60 * 60L
    const val REMINDER_INTERVAL_SECONDS: Long = 24 * 60 * 60L

    fun isNetworkFailure(code: String?): Boolean =
        code == UpdateCodes.SOURCE_UNREACHABLE || code == UpdateCodes.TLS || code == UpdateCodes.FETCH

    fun retryDelaySeconds(consecutiveFailures: Int): Long =
        NETWORK_RETRY_DELAYS_SECONDS[(consecutiveFailures - 1).coerceIn(0, NETWORK_RETRY_DELAYS_SECONDS.size - 1)]
}

/**
 * Automatic check schedule (MIGA-22 B4). Startup is always due; success anchors the 24 h
 * interval; network failures retry after 1, 5, 15 and then every 60 minutes; Busy changes
 * nothing. The reminder deadline is independent and lives in [UpdateReminderRules].
 */
internal class UpdateAutoCheckPlanner {
    private var dailyAnchorSeconds: Long? = null
    private var retryAtSeconds: Long? = null
    private var initialDue = true

    var consecutiveNetworkFailures: Int = 0
        private set
    var lastWasNetworkFailure: Boolean = false
        private set
    var lastCompletedAtSeconds: Long? = null
        private set
    val dailyAnchor: Long? get() = dailyAnchorSeconds
    val retryAt: Long? get() = retryAtSeconds
    val isInitialDue: Boolean get() = initialDue

    fun observeSuccess(nowSeconds: Long) {
        initialDue = false
        lastCompletedAtSeconds = nowSeconds
        dailyAnchorSeconds = nowSeconds
        retryAtSeconds = null
        consecutiveNetworkFailures = 0
        lastWasNetworkFailure = false
    }

    fun observeFailure(nowSeconds: Long, network: Boolean) {
        initialDue = false
        lastCompletedAtSeconds = nowSeconds
        if (network) {
            consecutiveNetworkFailures++
            lastWasNetworkFailure = true
            retryAtSeconds = nowSeconds + UpdateAutoCheckRules.retryDelaySeconds(consecutiveNetworkFailures)
        } else {
            consecutiveNetworkFailures = 0
            lastWasNetworkFailure = false
            retryAtSeconds = nowSeconds + UpdateAutoCheckRules.DAILY_INTERVAL_SECONDS
        }
    }

    /** Busy is not a result and may never advance any deadline. */
    fun observeBusy() = Unit

    fun nextCheckAtSeconds(nowSeconds: Long): Long {
        if (initialDue) return nowSeconds
        var next = retryAtSeconds
        dailyAnchorSeconds?.let { anchor ->
            val daily = anchor + UpdateAutoCheckRules.DAILY_INTERVAL_SECONDS
            if (daily > nowSeconds && (next == null || daily < next!!)) next = daily
        }
        return next ?: lastCompletedAtSeconds?.plus(UpdateAutoCheckRules.DAILY_INTERVAL_SECONDS) ?: nowSeconds
    }

    fun isDue(nowSeconds: Long): Boolean = nowSeconds >= nextCheckAtSeconds(nowSeconds)
}
