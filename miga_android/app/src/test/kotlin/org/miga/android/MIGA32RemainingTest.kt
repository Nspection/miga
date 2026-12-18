package org.miga.android

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/** JVM coverage for the Android MIGA-32 blocks that do not need an Android framework. */
class MIGA32RemainingTest {
    @Test fun udpWarmupDraftWritesPrefsOnlyOnApplyAndSurvivesCancelOrReopen() {
        var stored = UdpWarmupConfig(0, 1000, 0, 150, 0)
        var writes = 0
        val draft = UdpWarmupDraft({ stored }, { stored = it; writes++ })
        val next = UdpWarmupConfig(6, 1200, 0, 150, 0)

        draft.stage(next)
        assertTrue(draft.hasDraft())
        assertEquals(next, draft.staged())
        assertEquals("staging must not write vpn_diagnostics", 0, writes)
        assertEquals(0, stored.count)

        // Cancel: no write and the saved value is untouched.
        draft.discard()
        assertFalse(draft.hasDraft())
        assertEquals(0, draft.staged().count)
        assertEquals(0, writes)

        // Confirm; a recomposition/screen reopen reads the same held draft and the prefs
        // still hold the saved value until Apply.
        draft.stage(next)
        assertTrue(draft.hasDraft())
        assertEquals(next, draft.staged())
        assertEquals(0, stored.count)

        draft.commit()
        assertEquals(1, writes)
        assertEquals(6, stored.count)
        assertFalse(draft.hasDraft())
        assertEquals(next, stored)

        // A fresh holder (process reopen) reads the committed prefs and has no pending draft.
        val reopened = UdpWarmupDraft({ stored }, { stored = it; writes++ })
        assertEquals(next, reopened.staged())
        assertFalse(reopened.hasDraft())
        // Staging a value equal to the persisted one creates no pending draft and no Apply.
        reopened.stage(next)
        assertFalse(reopened.hasDraft())
        assertEquals(1, writes)
    }

    @Test fun warmupOnlyApplyDoesNotRequireVpnRestart() {
        val base = SavedSettings(protocolLimit = ProtocolLimit.V21)
        // Warmup is not part of SavedSettings: committing only the warmup draft hands the
        // service the same snapshot, so the MainActivity hand-off is skipped (no restart).
        assertFalse("warmup-only Apply must not require a tunnel restart", requiresVpnUpdate(base, base.copy()))
        assertTrue("a real network change still needs the service hand-off",
            requiresVpnUpdate(base, base.copy(protocolLimit = ProtocolLimit.V30)))
        val a = ServerProfile("00000000-0000-0000-0000-000000000001", "A", "8.8.8.8", 12000, 12000,
            "00000000-0000-0000-0000-000000000002", requiresInvitation = false, enabled = false)
        assertFalse("an unused, disabled profile is not a network change",
            requiresVpnUpdate(base.copy(profiles = listOf(a)), base.copy(profiles = listOf(a.copy(name = "B")))))
    }

    @Test fun applyStateHolderSurvivesCollectorRecreation() {
        val holder = ApplySessionState()
        assertTrue(holder.tryBegin())
        assertTrue(holder.isApplying)
        assertFalse("a second Apply cannot start while the first runs", holder.tryBegin())

        // The Activity that started the Apply is recreated: a new collector reads the same
        // long-lived holder and still sees «Применяем…», then the error after the failure.
        assertEquals(true, holder.applying.value)
        holder.fail("Не удалось применить изменения")
        holder.finish()
        val afterRotation = applyActionState(hasNetworkDraft = true, hasAppliedLag = false,
            applying = holder.applying.value, hasError = holder.error.value.isNotBlank())
        assertEquals(ApplyActionKind.RETRY, afterRotation.kind)
        assertEquals("Повторить", afterRotation.label)
        assertTrue(afterRotation.status.contains("Черновик сохранён"))
        assertEquals("Не удалось применить изменения", holder.error.value)

        // Applying again clears the previous error; the busy state blocks parallel Apply.
        assertTrue(holder.tryBegin())
        assertTrue(holder.error.value.isEmpty())
        assertFalse(holder.tryBegin())
        holder.finish()

        // Error without a draft but with saved-not-applied: only «Применить сохранённое».
        val saved = applyActionState(hasNetworkDraft = false, hasAppliedLag = true, applying = false, hasError = true)
        assertEquals(ApplyActionKind.APPLY_SAVED, saved.kind)
        assertFalse(saved.status.contains("Черновик"))
        // After Discard both draft and lag are gone: an old error is never shown.
        assertEquals(ApplyActionKind.HIDDEN,
            applyActionState(false, false, false, holder.error.value.isNotBlank()).kind)
    }

    @Test fun neutralRemovalDialogDoesNotPromiseApply() {
        val neutral = localDeleteMessage(disconnect = false, hide = false, dependencies = emptyList())
        assertTrue(neutral.contains("сразу"))
        assertFalse("neutral removal must not promise «при применении»", neutral.contains("при применении", ignoreCase = true))
        assertFalse(neutral.contains("Применить"))

        val hidden = localDeleteMessage(disconnect = false, hide = true, dependencies = emptyList())
        assertFalse(hidden.contains("при применении", ignoreCase = true))
        assertTrue(hidden.contains("сразу"))

        val affected = localDeleteMessage(disconnect = true, hide = false, dependencies = listOf("правило домена work.example."))
        assertTrue("affected removal lists the concrete dependency", affected.contains("work.example"))
        assertTrue(affected.contains("Зависимости:"))
        assertTrue(affected.contains("отложен"))

        val hideAffected = localDeleteMessage(disconnect = true, hide = true,
            dependencies = listOf("Профиль используется действующим VPN-подключением."))
        assertTrue(hideAffected.contains("VPN-подключением"))
        assertTrue(hideAffected.contains("отложенным"))
    }
}
