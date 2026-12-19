package org.miga.android

import org.json.JSONArray
import java.util.UUID

internal interface SshCredentialFiles {
    fun put(ref: String, contextKey: String, value: String, replace: Boolean)
    fun read(ref: String, contextKey: String): String
    fun exists(ref: String): Boolean
    fun delete(ref: String)
}

internal sealed interface SshPasswordChange {
    data object Keep : SshPasswordChange
    data object Forget : SshPasswordChange
    class Remember(val value: String) : SshPasswordChange
}

internal const val retiredSshCredentials = "ssh_credential_cleanup"

internal class SshDirectoryWriteFailed :
    IllegalStateException("Не удалось сохранить данные SSH. Проверьте хранилище администрирования.")

internal class SshDirectoryCredentials(private val directory: VpsDirectoryState, private val passwords: SshCredentialFiles) {
    fun replace(expected: Vps?, edited: Vps, change: SshPasswordChange, clearHostWarning: Boolean = false): List<Vps> =
        synchronized(lock) {
            require(expected == null || expected.id == edited.id)
            val destination = edited.copy(credentialRef = when (change) {
                SshPasswordChange.Keep -> expected?.credentialRef.also {
                    require(it == null || expected?.credentialContext(expected.pin) == edited.credentialContext(edited.pin))
                }
                SshPasswordChange.Forget -> null
                is SshPasswordChange.Remember -> UUID.randomUUID().toString()
            })
            fun requestedRows(state: Map<String, Any>): List<Vps> {
                val old = state.sshRows()
                check(old.singleOrNull { it.id == edited.id } == expected) { "Данные SSH изменились. Откройте редактор заново." }
                check(old.none { it.id != edited.id && it.uri() == edited.uri() }) { "Такое подключение уже есть" }
                return if (expected == null) old + destination else old.map { if (it.id == edited.id) destination else it }
            }
            try {
                if (change is SshPasswordChange.Remember) {
                    val staged = checkNotNull(destination.credentialRef)
                    save {
                        requestedRows(it)
                        it[retiredSshCredentials] = it.cleanupRefs() + staged
                    }
                    passwords.put(staged, destination.credentialContext(destination.pin), change.value, replace = false)
                }
                var rows = emptyList<Vps>()
                save {
                    rows = requestedRows(it)
                    it["servers"] = encodeSshRows(rows)
                    expected?.credentialRef?.takeIf { old -> old != destination.credentialRef }?.let { old ->
                        it[retiredSshCredentials] = it.cleanupRefs() + old
                    }
                    if (clearHostWarning) it.remove("changed:${edited.id}")
                }
                recover()
                rows
            } catch (failure: Exception) {
                recover()
                throw failure
            }
        }

    fun remove(selected: List<Vps>): List<Vps> = synchronized(lock) {
        var remaining = emptyList<Vps>()
        save {
            val rows = it.sshRows()
            check(selected.all(rows::contains)) { "Данные SSH изменились. Откройте карточку заново." }
            remaining = rows - selected.toSet()
            it["servers"] = encodeSshRows(remaining)
            it[retiredSshCredentials] = it.cleanupRefs() + selected.mapNotNull(Vps::credentialRef)
            selected.forEach { row -> it.remove("changed:${row.id}") }
        }
        recover()
        remaining
    }

    fun recover() = synchronized(lock) {
        directory.update { state ->
            if (retiredSshCredentials !in state) return@update
            val referenced = state.sshRows().mapNotNullTo(HashSet(), Vps::credentialRef)
            val retry = state.cleanupRefs().filterTo(HashSet()) { ref ->
                ref !in referenced && runCatching { passwords.delete(ref) }.isFailure
            }
            if (retry.isEmpty()) state.remove(retiredSshCredentials) else state[retiredSshCredentials] = retry
        }
        Unit
    }

    private fun save(change: (MutableMap<String, Any>) -> Unit) {
        if (!directory.update(change)) throw SshDirectoryWriteFailed()
    }

    private fun Map<String, Any>.cleanupRefs(): Set<String> {
        val value = this[retiredSshCredentials] ?: return emptySet()
        check(value is Set<*>)
        return value.mapTo(HashSet()) { readSshCredentialReference(it) }
    }

    private companion object {
        val lock = Any()
    }
}

internal fun Map<String, Any>.sshRows(): List<Vps> =
    this["servers"]?.let { check(it is String); readVpsRows(it) }.orEmpty()

internal fun encodeSshRows(rows: List<Vps>): String = JSONArray(rows.map(Vps::json)).toString()

internal fun readSshCredentialReference(value: Any?): String {
    check(value is String && runCatching { UUID.fromString(value).toString() }.getOrNull() == value)
    return value
}
