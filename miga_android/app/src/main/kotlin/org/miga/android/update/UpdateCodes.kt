package org.miga.android.update

/**
 * Fail-closed error codes for the update pipeline. Every code is stable and is
 * written to the diagnostics log next to the user-facing Russian text.
 */
internal object UpdateCodes {
    const val TLS = "UPD_TLS"
    const val FETCH = "UPD_FETCH"
    const val ENVELOPE = "UPD_ENVELOPE"
    const val BASE64 = "UPD_BASE64"
    const val KEY_UNKNOWN = "UPD_KEY_UNKNOWN"
    const val SIG_INVALID = "UPD_SIG_INVALID"
    const val CANONICAL = "UPD_CANONICAL"
    const val SCHEMA = "UPD_SCHEMA"
    const val CHANNEL = "UPD_CHANNEL"
    const val SEQUENCE = "UPD_SEQUENCE"
    const val SEQUENCE_CONFLICT = "UPD_SEQUENCE_CONFLICT"
    const val NOT_YET = "UPD_NOT_YET"
    const val EXPIRED = "UPD_EXPIRED"
    const val REVOKED = "UPD_REVOKED"
    const val KEY_REVOKED = "UPD_KEY_REVOKED"
    /** R2.2: the version offered for installation is revoked. */
    const val REVOKED_OFFERED = "UPD_REVOKED_OFFERED"
    /** R3.4: cached verification is older than MAX_VERIFICATION_AGE. */
    const val VERIFICATION_STALE = "UPD_VERIFICATION_STALE"
    const val PLATFORM = "UPD_PLATFORM"
    const val APPLICABILITY = "UPD_APPLICABILITY"
    const val DOWNGRADE = "UPD_DOWNGRADE"
    const val URL = "UPD_URL"
    const val SIZE = "UPD_SIZE"
    const val HASH = "UPD_HASH"
    const val APK_IDENTITY = "UPD_APK_IDENTITY"
    const val APK_SIGNER = "UPD_APK_SIGNER"
    const val INSTALL = "UPD_INSTALL"
    const val INSTALL_BUSY = "UPD_INSTALL_BUSY"
    const val INSTALL_INVALID = "UPD_INSTALL_INVALID"
    const val INSTALL_INCOMPATIBLE = "UPD_INSTALL_INCOMPATIBLE"
    const val INSTALL_CONFLICT = "UPD_INSTALL_CONFLICT"
    const val MISSING_APK = "UPD_MISSING_APK"
    const val STATE = "UPD_STATE"
    const val STORAGE = "UPD_STORAGE"
    const val STORAGE_SPACE = "UPD_STORAGE_SPACE"
    const val CANCELLED = "UPD_CANCELLED"
    const val NOT_ALLOWED = "UPD_NOT_ALLOWED"
    const val LOCAL_SOURCE = "UPD_LOCAL_SOURCE"
    /** MIGA-1: DNS/TCP/TLS/timeout to the configured source site (404/410 is NO_MANIFEST). */
    const val SOURCE_UNREACHABLE = "UPD_SOURCE_UNREACHABLE"
    /** MIGA-1: HTTP 404/410 or an empty body at the fixed v2 manifest path. */
    const val NO_MANIFEST = "UPD_NO_MANIFEST"
    const val FALLBACK_MISMATCH = "UPD_FALLBACK_MISMATCH"
}

internal class UpdateException(
    val code: String, message: String, val httpStatus: Int? = null,
    // REVOKED also covers contradictory manifests and revocation rollbacks.
    val signedPause: Boolean = false,
) : Exception(message)

internal val manifestSignatureCodes = setOf(
    UpdateCodes.ENVELOPE, UpdateCodes.BASE64, UpdateCodes.KEY_UNKNOWN, UpdateCodes.SIG_INVALID,
    UpdateCodes.CANONICAL, UpdateCodes.SCHEMA,
)

internal fun updateFailure(code: String, message: String): Nothing = throw UpdateException(code, message)
