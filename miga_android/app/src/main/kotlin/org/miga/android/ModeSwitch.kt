package org.miga.android

import kotlinx.coroutines.CancellationException

/**
 * Identity of one successfully published service session. A settings reference alone is not an
 * identity: installs and snapshots create new objects, so a stale object must never roll back a
 * session that has already been replaced or stopped.
 */
internal data class SessionHandle(val settings: SessionSettings, val generation: Long)

internal data class ReplaceResult(val previous: SessionSettings, val installed: SessionHandle)

/** Factual service state after a failed rollback; the UI must not claim the old configuration. */
internal data class TunnelState(
    val connected: Boolean,
    val full: Boolean,
    val listsEnabled: Boolean,
    val activeLists: Int,
    val totalLists: Int,
)

internal sealed interface RollbackResult {
    data class Restored(val installed: SessionHandle) : RollbackResult
    data object Stale : RollbackResult
    data class Failed(val actual: TunnelState, val error: Exception) : RollbackResult
}

/** Result of persisting the new mode. A failure alone does not prove the write was not committed. */
internal sealed interface ModeCommit {
    data class Committed(val settings: SavedSettings?) : ModeCommit
    data class NotCommitted(val error: Exception) : ModeCommit
    data class Unknown(val error: Exception) : ModeCommit
}

/** The mode switch never throws on storage errors: it reports how the transaction ended. */
internal sealed interface ModeSwitchOutcome {
    data object Committed : ModeSwitchOutcome
    data class RolledBack(val error: Exception) : ModeSwitchOutcome
    data class RollbackFailed(val error: Exception, val actual: TunnelState) : ModeSwitchOutcome
    data class CommitUnknown(val error: Exception, val actual: TunnelState) : ModeSwitchOutcome
}

internal interface SessionInstaller {
    fun replace(expected: SavedSettings, next: SessionSettings): ReplaceResult
    fun rollback(handle: SessionHandle, previous: SessionSettings, prior: AppliedState): RollbackResult
    fun observedTunnel(): TunnelState
}

/**
 * The regular rollback path: verify the handle still names the installed session, reinstall the
 * previous snapshot through the same replace path ([replace] receives the source of the installed
 * session, never an older object), then restore the prior AppliedState with its original time.
 */
internal fun rollbackSession(
    installed: SessionSettings?,
    installedHandle: SessionHandle?,
    tunPresent: Boolean,
    handle: SessionHandle,
    previous: SessionSettings,
    prior: AppliedState,
    replace: (SavedSettings, SessionSettings) -> ReplaceResult,
    restoreApplied: (AppliedState) -> Unit,
    observed: () -> TunnelState,
): RollbackResult {
    if (installed !== handle.settings || installedHandle?.generation != handle.generation || !tunPresent)
        return RollbackResult.Stale
    return try {
        val source = requireNotNull(handle.settings.source) { "Установленная сессия без исходных настроек" }
        val replaced = replace(source, previous)
        restoreApplied(prior)
        RollbackResult.Restored(replaced.installed)
    } catch (ex: Exception) {
        RollbackResult.Failed(observed(), ex)
    }
}

/**
 * Read the written mode without repairing the document. `load()` may rewrite settings and refuses
 * to do that during a session, so it cannot classify a failed acknowledgement while the VPN runs.
 */
internal suspend fun storedMode(repository: SettingsRepository): FullPreferences? = try {
    repository.storedFull()
} catch (ex: CancellationException) {
    throw ex
} catch (_: Exception) {
    null
}

internal suspend fun confirmModeCommit(repository: SettingsRepository, mode: FullPreferences): ModeCommit = try {
    ModeCommit.Committed(repository.confirmMode(mode))
} catch (ex: CancellationException) {
    throw ex
} catch (ex: Exception) {
    when (storedMode(repository)) {
        null -> ModeCommit.Unknown(ex)
        mode -> ModeCommit.Committed(loadAfterCommit(repository) ?: storedSettingsAfterCommit(repository))
        else -> ModeCommit.NotCommitted(ex)
    }
}

private suspend fun storedSettingsAfterCommit(repository: SettingsRepository): SavedSettings? = try {
    repository.storedSettings()
} catch (ex: CancellationException) {
    throw ex
} catch (_: Exception) {
    null
}

private suspend fun loadAfterCommit(repository: SettingsRepository): SavedSettings? = try {
    repository.load()
} catch (ex: CancellationException) {
    throw ex
} catch (_: Exception) {
    null
}

/**
 * One mode switch: install the new snapshot, persist the mode, and on a failed write roll back
 * through the service's regular replace path. The rollback uses the handle returned by the
 * install, never the pre-install settings object.
 */
internal class ModeSwitchCoordinator(private val installer: SessionInstaller) {
    suspend fun switch(
        expected: SavedSettings,
        next: SessionSettings,
        mode: FullPreferences,
        prior: AppliedState,
        confirm: suspend (FullPreferences) -> ModeCommit,
    ): ModeSwitchOutcome {
        val replaced = installer.replace(expected, next)
        return when (val commit = confirm(mode)) {
            is ModeCommit.Committed -> ModeSwitchOutcome.Committed
            is ModeCommit.Unknown ->
                ModeSwitchOutcome.CommitUnknown(commit.error, installer.observedTunnel())
            is ModeCommit.NotCommitted -> when (
                val rollback = installer.rollback(replaced.installed, replaced.previous, prior)
            ) {
                is RollbackResult.Restored -> ModeSwitchOutcome.RolledBack(commit.error)
                RollbackResult.Stale ->
                    ModeSwitchOutcome.RollbackFailed(commit.error, installer.observedTunnel())
                is RollbackResult.Failed ->
                    ModeSwitchOutcome.RollbackFailed(commit.error, rollback.actual)
            }
        }
    }
}

internal fun TunnelState.describe(): String = when {
    !connected -> "VPN отключён"
    full -> "полный режим"
    listsEnabled -> "раздельный режим, списки — $activeLists из $totalLists действует"
    else -> "раздельный режим, обычные правила"
}

internal val ModeSwitchOutcome.cause: Exception?
    get() = when (this) {
        ModeSwitchOutcome.Committed -> null
        is ModeSwitchOutcome.RolledBack -> error
        is ModeSwitchOutcome.RollbackFailed -> error
        is ModeSwitchOutcome.CommitUnknown -> error
    }

/** The message shown next to the tunnel action; null means the switch needs no user attention. */
internal fun ModeSwitchOutcome.applyMessage(): String? = when (this) {
    ModeSwitchOutcome.Committed -> null
    is ModeSwitchOutcome.RolledBack ->
        "Не удалось сохранить режим: ${error.message ?: "ошибка записи"}. Прежний режим восстановлен."
    is ModeSwitchOutcome.RollbackFailed ->
        "Не удалось сохранить режим: ${error.message ?: "ошибка записи"}. " +
            "Откат не удался, текущее состояние: ${actual.describe()}."
    is ModeSwitchOutcome.CommitUnknown ->
        "Не удалось подтвердить сохранение режима: ${error.message ?: "ошибка записи"}. " +
            "Текущее состояние: ${actual.describe()}. Перезапустите MIGA."
}
