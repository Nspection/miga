package org.miga.android.update

import android.content.pm.PackageInstaller
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class UpdateInstallFailureTest {
    @Test fun everyTerminalInstallerErrorHasItsOwnPostCommitReason() {
        val cases = mapOf(
            PackageInstaller.STATUS_FAILURE_INVALID to "недействительный",
            PackageInstaller.STATUS_FAILURE_INCOMPATIBLE to "несовместимо",
            PackageInstaller.STATUS_FAILURE_STORAGE to "не хватило места",
            PackageInstaller.STATUS_FAILURE_BLOCKED to "заблокировала",
            PackageInstaller.STATUS_FAILURE_CONFLICT to "конфликт",
            PackageInstaller.STATUS_FAILURE to "сообщил об ошибке",
        )
        val reasons = cases.map { (status, phrase) ->
            val reason = UpdateTexts.installFailureReason(failure(UpdateInstallReceiver.codeFor(status)))
            assertTrue("status $status: $reason", reason?.contains(phrase) == true)
            reason
        }
        assertEquals(cases.size, reasons.toSet().size)
    }

    @Test fun abortedAndPreCommitErrorsKeepTheirOwnPresentation() {
        val cancelled = UpdateInstallReceiver.codeFor(PackageInstaller.STATUS_FAILURE_ABORTED)
        assertEquals(UpdateCodes.CANCELLED, cancelled)
        assertNull(UpdateTexts.installFailureReason(failure(cancelled)))
        listOf(UpdateCodes.INSTALL, UpdateCodes.APK_IDENTITY, UpdateCodes.HASH).forEach { code ->
            assertNull(UpdateTexts.installFailureReason(failure(code).copy(failurePhase = UpdateFailurePhase.BEFORE_INSTALL)))
            assertTrue(UpdateTexts.error(code, null).contains("Установка не нача"))
        }
    }

    @Test fun storageMessagesDistinguishPreflightWriteAndInstallerFailures() {
        val release = AndroidRelease(11, "1.4.11", "", 10L * 1024 * 1024 + 1, "", 29, 1, "", "")
        assertEquals(
            "Недостаточно места. Для обновления нужно 23 МБ свободного места.",
            UpdateTexts.error(UpdateCodes.STORAGE_SPACE, release),
        )
        assertEquals(
            "Не удалось сохранить данные обновления. Повторите обновление.",
            UpdateTexts.error(UpdateCodes.STORAGE, release),
        )
        assertEquals(
            "Системному установщику не хватило места. Освободите место на диске.",
            UpdateTexts.installFailureReason(failure(UpdateInstallReceiver.codeFor(PackageInstaller.STATUS_FAILURE_STORAGE))),
        )
    }

    private fun failure(code: String) = UpdateUiState(
        stage = UpdateStage.FAILED, failurePhase = UpdateFailurePhase.INSTALL, errorCode = code,
    )
}
