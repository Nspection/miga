package org.miga.android.update

import android.content.Context
import android.content.pm.ApplicationInfo
import android.content.pm.PackageManager
import java.io.File
import java.security.MessageDigest

/** Identity of an APK file, extracted without installing it. */
internal data class ApkIdentity(
    val packageName: String,
    val versionCode: Long,
    val versionName: String,
    val signerSha256: List<String>,
    val minSdk: Int,
    val debuggable: Boolean,
)

/**
 * Package identity gate: ARCH-A-SECURITY.md §8. Runs after SHA-256 and before any
 * PackageInstaller session exists, so a rejected package never reaches the system dialog.
 */
internal object ApkIdentityCheck {
    fun check(apk: ApkIdentity, installed: InstalledApp, release: AndroidRelease, expectedPackage: String) {
        if (apk.packageName != expectedPackage || apk.packageName != installed.packageName) {
            updateFailure(UpdateCodes.APK_IDENTITY, "APK package name does not match MIGA")
        }
        if (apk.versionCode != release.versionCode) {
            updateFailure(UpdateCodes.APK_IDENTITY, "APK version code does not match the manifest")
        }
        if (apk.versionName != release.versionName) {
            updateFailure(UpdateCodes.APK_IDENTITY, "APK version name does not match the manifest")
        }
        if (apk.signerSha256.size != 1) {
            updateFailure(UpdateCodes.APK_SIGNER, "APK must have exactly one signer")
        }
        if (apk.signerSha256.single() != release.signerSha256) {
            updateFailure(UpdateCodes.APK_SIGNER, "APK signer does not match the manifest")
        }
        if (apk.signerSha256.single() != installed.signerSha256) {
            updateFailure(UpdateCodes.APK_SIGNER, "APK signer does not match the installed application")
        }
        if (apk.debuggable) {
            updateFailure(UpdateCodes.APK_IDENTITY, "debuggable APK is not accepted as an update")
        }
        if (apk.minSdk > installed.sdkInt) {
            updateFailure(UpdateCodes.APPLICABILITY, "APK minSdk is higher than the device SDK")
        }
        if (apk.versionCode <= installed.versionCode) {
            updateFailure(UpdateCodes.DOWNGRADE, "APK version is not newer than the installed version")
        }
    }
}

/** Reads identities from PackageManager. Android-only; the decision logic above is pure. */
internal class ApkInspector(private val context: Context) {
    fun installedApp(): InstalledApp {
        val manager = context.packageManager
        val info = manager.getPackageInfo(context.packageName, PackageManager.GET_SIGNING_CERTIFICATES)
        val signers = info.signingInfo?.apkContentsSigners.orEmpty()
        if (signers.size != 1) {
            updateFailure(UpdateCodes.APK_SIGNER, "installed application must have exactly one signer")
        }
        return InstalledApp(
            packageName = info.packageName,
            versionCode = info.longVersionCode,
            versionName = info.versionName.orEmpty(),
            signerSha256 = certificateSha256(signers.single().toByteArray()),
            sdkInt = android.os.Build.VERSION.SDK_INT,
            debuggable = (info.applicationInfo?.flags ?: 0) and ApplicationInfo.FLAG_DEBUGGABLE != 0,
        )
    }

    fun inspect(file: File): ApkIdentity {
        val info = context.packageManager.getPackageArchiveInfo(file.absolutePath, PackageManager.GET_SIGNING_CERTIFICATES)
            ?: updateFailure(UpdateCodes.APK_IDENTITY, "APK could not be read")
        val application = info.applicationInfo
            ?: updateFailure(UpdateCodes.APK_IDENTITY, "APK has no application info")
        val signers = info.signingInfo?.apkContentsSigners.orEmpty()
        return ApkIdentity(
            packageName = info.packageName,
            versionCode = info.longVersionCode,
            versionName = info.versionName.orEmpty(),
            signerSha256 = signers.map { certificateSha256(it.toByteArray()) },
            minSdk = if (android.os.Build.VERSION.SDK_INT >= 24) application.minSdkVersion else 0,
            debuggable = application.flags and ApplicationInfo.FLAG_DEBUGGABLE != 0,
        )
    }

    private fun certificateSha256(encoded: ByteArray): String =
        MessageDigest.getInstance("SHA-256").digest(encoded).joinToString("") { "%02x".format(it) }
}
