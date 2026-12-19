package org.miga.android

import org.json.JSONObject

internal data class SitePanelState(
    val reply: JSONObject? = null,
    val statusText: String = "Проверяем состояние сайта…",
    val https: SiteHttpsStatus? = null,
    val syncResult: String? = null,
) {
    fun refreshed(reply: JSONObject): SitePanelState {
        val configured = reply.opt("configured") as? Boolean ?: throw AdminCommandFailure("invalid_response")
        val enabled = reply.opt("enabled") as? Boolean
        if (configured && enabled == null) throw AdminCommandFailure("invalid_response")
        val release = reply.opt("release") as? String
        val status = when {
            !configured && reply.siteOrigin() != null -> "Адрес сайта настроен. Выпуск ещё не опубликован."
            !configured -> "Сайт загрузок не настроен на этом VPS."
            enabled != true -> "Сайт отключён. Клиенты не получают обновления с этого адреса."
            release.isNullOrEmpty() -> "Сайт включён, но выпуск ещё не опубликован."
            else -> "Сайт включён. Опубликована версия " + release +
                ", канал " + reply.optString("channel", "qa").uppercase() + "."
        }
        return copy(reply = reply, statusText = status, https = SiteHttpsStatus.fromReply(reply))
    }

    fun refreshFailed(reason: String): SitePanelState = copy(
        statusText = "Не удалось обновить состояние сайта. $reason",
        https = SiteHttpsStatus.Unknown,
    )
}

/** The last HTTPS observation, shared by the status text and the enable action. */
internal data class SiteHttpsStatus(
    val state: String, val expiresAt: String?, val daysLeft: Int, private val failure: String? = null,
) {
    val canEnable: Boolean get() = state == "working" || state == "expiring"

    val text: String get() = when (state) {
        "working" -> if (expiresAt.isNullOrBlank()) "HTTPS работает."
            else "HTTPS работает. Сертификат действителен до $expiresAt"
        "expiring" -> "Сертификат истекает ${expiryText()}. Обновите сертификат, иначе сайт перестанет работать."
        "missing" -> "HTTPS не настроен. Без действующего сертификата сайт нельзя включить."
        "untrusted" -> "Сертификат не является доверенным. Клиенты не примут этот сайт."
        "expired" -> "Срок действия сертификата истёк. Сайт недоступен клиентам."
        "mismatch" -> "Сайт отдаёт не те файлы, что опубликованы. Проверьте HTTPS и повторите."
        else -> "Не удалось проверить HTTPS. " + (failure ?: "Проверьте сервер и сертификат.")
    }

    private fun expiryText(): String = when {
        daysLeft < 0 -> "в ближайшие дни"
        daysLeft == 0 -> "сегодня"
        daysLeft % 100 in 11..14 -> "через $daysLeft дней"
        daysLeft % 10 == 1 -> "через $daysLeft день"
        daysLeft % 10 in 2..4 -> "через $daysLeft дня"
        else -> "через $daysLeft дней"
    }

    companion object {
        val Unknown = SiteHttpsStatus("", null, -1)

        fun failed(reason: String): SiteHttpsStatus = Unknown.copy(failure = reason)

        fun fromReply(reply: JSONObject): SiteHttpsStatus {
            val https = reply.optJSONObject("https") ?: return Unknown
            return SiteHttpsStatus(https.optString("state"), https.opt("not_after") as? String, https.optInt("days_left", -1))
        }
    }
}

internal class AdminCommandFailure(val reason: String) : Exception(reason)

internal fun confirmedSiteReply(answer: JSONObject): JSONObject {
    val reply = answer.optJSONObject("reply") ?: throw AdminCommandFailure("invalid_response")
    val state = answer.optString("state")
    // Older replies may carry an explicit ok field. Current status and journal return data
    // directly inside the successful operation receipt.
    if ((state != "succeeded" && !(state.isEmpty() && reply.opt("ok") == true)) ||
        (reply.has("ok") && reply.opt("ok") != true)
    ) throw AdminCommandFailure(reply.optString("error", "invalid_response"))
    return reply
}
