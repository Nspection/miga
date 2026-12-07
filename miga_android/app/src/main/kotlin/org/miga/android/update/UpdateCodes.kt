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
    const val STATE = "UPD_STATE"
    const val STORAGE = "UPD_STORAGE"
    const val CANCELLED = "UPD_CANCELLED"
    const val NOT_ALLOWED = "UPD_NOT_ALLOWED"
    const val LOCAL_SOURCE = "UPD_LOCAL_SOURCE"
}

internal class UpdateException(val code: String, message: String) : Exception(message)

internal fun updateFailure(code: String, message: String): Nothing = throw UpdateException(code, message)
