package org.miga.android

internal open class AdministrationError(val code: String) : Exception()
internal class AdministrationPreflightError(code: String, val staleSelection: Boolean = false) : AdministrationError(code)

// Keep the post-dispatch failure distinct from a preflight rejection for mutation journals.
internal class AdministrationTransportLost : AdministrationError("session_changed")

internal fun verifyAdministrationTransport(before: Any, after: Any?, sameBinding: Boolean) {
    if (!sameBinding) throw AdministrationError("session_changed")
    if (after == null) throw AdministrationTransportLost()
    if (after !== before) throw AdministrationError("session_changed")
}
