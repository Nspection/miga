package org.miga.android

import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Test

class AutoRestoreClassifierTest {
    @Test fun classifiesAllExpectedExceptions() {
        assertEquals(
            AutoRestoreFailureReason.NO_PROFILE,
            VpnLaunchCoordinator.classifyAutoRestoreFailure(
                AutoRestoreException(AutoRestoreFailureReason.NO_PROFILE, "missing"),
            ),
        )
        assertEquals(
            AutoRestoreFailureReason.INVITATION_REQUIRED,
            VpnLaunchCoordinator.classifyAutoRestoreFailure(SecretUnavailable()),
        )
        assertEquals(
            AutoRestoreFailureReason.INVITATION_REQUIRED,
            VpnLaunchCoordinator.classifyAutoRestoreFailure(
                IllegalStateException("wrapped", SecretUnavailable()),
            ),
        )
        assertEquals(
            AutoRestoreFailureReason.INVITATION_REQUIRED,
            VpnLaunchCoordinator.classifyAutoRestoreFailure(
                IllegalArgumentException("Введите новое приглашение MIGA для серверов: Fin. Правила сохранены."),
            ),
        )
        assertEquals(
            AutoRestoreFailureReason.INVITATION_REQUIRED,
            VpnLaunchCoordinator.classifyAutoRestoreFailure(
                IllegalArgumentException("Invitation endpoint mismatch"),
            ),
        )
        assertEquals(
            AutoRestoreFailureReason.NO_PROFILE,
            VpnLaunchCoordinator.classifyAutoRestoreFailure(
                IllegalArgumentException("Выберите сервер"),
            ),
        )
        assertEquals(
            AutoRestoreFailureReason.NO_PROFILE,
            VpnLaunchCoordinator.classifyAutoRestoreFailure(
                IllegalArgumentException("Правила ссылаются на неактивный сервер: Fin. Сначала переназначьте или удалите эти правила."),
            ),
        )
        assertEquals(
            AutoRestoreFailureReason.INVALID_ROUTING,
            VpnLaunchCoordinator.classifyAutoRestoreFailure(
                IllegalArgumentException("Устраните конфликты маршрутов. com.example"),
            ),
        )
        assertEquals(
            AutoRestoreFailureReason.INVALID_ROUTING,
            VpnLaunchCoordinator.classifyAutoRestoreFailure(
                IllegalArgumentException("Choose at least one application"),
            ),
        )
        assertEquals(
            AutoRestoreFailureReason.INVALID_ROUTING,
            VpnLaunchCoordinator.classifyAutoRestoreFailure(
                IllegalArgumentException("Choose an application or add an IPv4 or domain rule before public capture"),
            ),
        )
        assertEquals(
            AutoRestoreFailureReason.INVALID_ROUTING,
            VpnLaunchCoordinator.classifyAutoRestoreFailure(
                IllegalArgumentException("Ни одно из выбранных приложений не установлено. Правила сохранены."),
            ),
        )
        assertEquals(
            AutoRestoreFailureReason.START_FAILED,
            VpnLaunchCoordinator.classifyAutoRestoreFailure(SettingsCorrupt("bad bytes")),
        )
        assertEquals(
            AutoRestoreFailureReason.START_FAILED,
            VpnLaunchCoordinator.classifyAutoRestoreFailure(RuntimeException("unexpected")),
        )
    }

    @Test fun validateAutoRestoreSourceDetectsMissingProfileAndInvitationBeforeRoutingDefaults() {
        val empty = SavedSettings()
        val exEmpty = assertThrows(AutoRestoreException::class.java) {
            VpnLaunchCoordinator.validateAutoRestoreSource(empty)
        }
        assertEquals(AutoRestoreFailureReason.NO_PROFILE, exEmpty.reason)

        val disabledFull = SavedSettings(
            profiles = listOf(ServerProfile("p1", "Fin", "1.1.1.1", 1000, 1010, "r1", enabled = false)),
            full = FullPreferences(enabled = true, profileId = "p1"),
        )
        val exDisabled = assertThrows(AutoRestoreException::class.java) {
            VpnLaunchCoordinator.validateAutoRestoreSource(disabledFull)
        }
        assertEquals(AutoRestoreFailureReason.NO_PROFILE, exDisabled.reason)

        val inviteFull = SavedSettings(
            profiles = listOf(
                ServerProfile("p1", "Fin", "1.1.1.1", 1000, 1010, "r1", requiresInvitation = true, enabled = true),
            ),
            full = FullPreferences(enabled = true, profileId = "p1"),
        )
        val exInvite = assertThrows(AutoRestoreException::class.java) {
            VpnLaunchCoordinator.validateAutoRestoreSource(inviteFull)
        }
        assertEquals(AutoRestoreFailureReason.INVITATION_REQUIRED, exInvite.reason)

        val inviteSplit = SavedSettings(
            profiles = listOf(
                ServerProfile("p1", "Fin", "1.1.1.1", 1000, 1010, "r1", requiresInvitation = true, enabled = true),
            ),
            assignments = mapOf("com.example.app" to "p1"),
            full = FullPreferences(enabled = false),
        )
        val exInviteSplit = assertThrows(AutoRestoreException::class.java) {
            VpnLaunchCoordinator.validateAutoRestoreSource(inviteSplit)
        }
        assertEquals(AutoRestoreFailureReason.INVITATION_REQUIRED, exInviteSplit.reason)
    }
}
