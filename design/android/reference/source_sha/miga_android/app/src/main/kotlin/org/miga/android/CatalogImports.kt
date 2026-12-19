package org.miga.android

import android.content.Context
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import java.security.MessageDigest

internal class CatalogImports {
    data class Receipt(val source: String, val id: Long, val key: String)

    private val pending = mutableMapOf<String, Receipt>()

    fun stage(list: RuleList, key: String) {
        if (validKey(key) && list.remoteId > 0 && RuleList.validSource(list.source))
            pending[list.id] = Receipt(list.source, list.remoteId, key)
    }

    fun discard() = pending.clear()

    fun committed(lists: List<RuleList>): List<Receipt> {
        val receipts = lists.mapNotNull { list ->
            pending[list.id]?.takeIf { it.id == list.remoteId && it.source == list.source }
        }
        discard()
        return receipts
    }

    suspend fun enqueue(context: Context, receipts: List<Receipt>) = withContext(Dispatchers.IO) {
        val edit = context.getSharedPreferences(STORE, Context.MODE_PRIVATE).edit()
        receipts.forEach { edit.putString(it.key, it.id.toString() + "\n" + it.source) }
        edit.commit()
    }

    companion object {
        private const val STORE = "pending_rule_imports"
        private val keyPattern = Regex("[a-f0-9]{64}")
        fun validKey(value: String) = keyPattern.matches(value)
        fun fingerprint(key: String, device: String): String =
            MessageDigest.getInstance("SHA-256").digest("miga-import-v1:android:$key:$device".toByteArray())
                .joinToString("") { "%02x".format(it) }
    }
}
