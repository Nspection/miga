package org.miga.android.update

import org.junit.Assert.assertEquals
import org.junit.Test
import org.junit.Assert.assertThrows

class ApkIdentityTest {
    private val installed = UpdateFixture.installed()
    private val release = ManifestFixture().androidObject().let { UpdateManifestParser.androidRelease(it) }

    private fun apk(
        packageName: String = UpdateFixture.PACKAGE,
        versionCode: Long = 25,
        versionName: String = "1.3.19-qa",
        signers: List<String> = listOf(UpdateFixture.SIGNER),
        minSdk: Int = 29,
        debuggable: Boolean = false,
    ) = ApkIdentity(packageName, versionCode, versionName, signers, minSdk, debuggable)

    private fun expect(code: String, block: () -> Unit) {
        val error = assertThrows(UpdateException::class.java) { block() }
        assertEquals(code, error.code)
    }

    @Test
    fun acceptsMatchingPackage() {
        ApkIdentityCheck.check(apk(), installed, release, UpdateDefaults.PACKAGE_NAME)
    }

    @Test
    fun rejectsForeignPackage() {
        expect(UpdateCodes.APK_IDENTITY) {
            ApkIdentityCheck.check(apk(packageName = "org.example.other"), installed, release, UpdateDefaults.PACKAGE_NAME)
        }
    }

    @Test
    fun rejectsVersionCodeMismatch() {
        expect(UpdateCodes.APK_IDENTITY) { ApkIdentityCheck.check(apk(versionCode = 24), installed, release, UpdateDefaults.PACKAGE_NAME) }
    }

    @Test
    fun rejectsVersionNameMismatch() {
        expect(UpdateCodes.APK_IDENTITY) {
            ApkIdentityCheck.check(apk(versionName = "1.3.18-qa"), installed, release, UpdateDefaults.PACKAGE_NAME)
        }
    }

    @Test
    fun rejectsMultipleSigners() {
        expect(UpdateCodes.APK_SIGNER) {
            ApkIdentityCheck.check(apk(signers = listOf(UpdateFixture.SIGNER, UpdateFixture.OTHER_SIGNER)), installed, release, UpdateDefaults.PACKAGE_NAME)
        }
    }

    @Test
    fun rejectsSignerThatDiffersFromManifest() {
        expect(UpdateCodes.APK_SIGNER) {
            ApkIdentityCheck.check(apk(signers = listOf(UpdateFixture.OTHER_SIGNER)), installed, release, UpdateDefaults.PACKAGE_NAME)
        }
    }

    @Test
    fun rejectsSignerThatDiffersFromInstalledApp() {
        expect(UpdateCodes.APK_SIGNER) {
            ApkIdentityCheck.check(apk(signers = listOf(UpdateFixture.OTHER_SIGNER)), installed,
                ManifestFixture(signerSha256 = UpdateFixture.OTHER_SIGNER).androidObject().let { UpdateManifestParser.androidRelease(it) },
                UpdateDefaults.PACKAGE_NAME)
        }
    }

    @Test
    fun rejectsDebuggableApk() {
        expect(UpdateCodes.APK_IDENTITY) { ApkIdentityCheck.check(apk(debuggable = true), installed, release, UpdateDefaults.PACKAGE_NAME) }
    }

    @Test
    fun rejectsApkThatNeedsNewerSdk() {
        expect(UpdateCodes.APPLICABILITY) { ApkIdentityCheck.check(apk(minSdk = 35), installed, release, UpdateDefaults.PACKAGE_NAME) }
    }

    @Test
    fun rejectsDowngradeAgainstInstalledVersion() {
        val newerInstalled = installed.copy(versionCode = 26)
        expect(UpdateCodes.DOWNGRADE) { ApkIdentityCheck.check(apk(), newerInstalled, release, UpdateDefaults.PACKAGE_NAME) }
    }
}

class UpdateSequenceTest {
    @Test
    fun witnessWinsOnDivergence() {
        assertEquals(7, UpdateStateRules.effective(7, 3))
        assertEquals(9, UpdateStateRules.effective(3, 9))
        expectDivergence(true, 3, 5)
        expectDivergence(false, 5, 5)
        expectDivergence(false, null, 5)
    }

    private fun expectDivergence(expected: Boolean, primary: Long?, witness: Long?) {
        assertEquals(expected, UpdateStateRules.diverges(primary, witness))
    }
}
