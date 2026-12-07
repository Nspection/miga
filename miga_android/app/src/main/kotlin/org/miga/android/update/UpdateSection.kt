package org.miga.android.update

import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import org.miga.android.VariantPanel
import org.miga.android.VariantPrimaryButton
import org.miga.android.VariantRow
import java.time.Instant
import java.time.ZoneId
import java.time.format.DateTimeFormatter
import java.util.Locale

/** UI texts from DESIGNER-UX.md В§5.2 (A-Txx). Versions and sizes are substituted. */
internal object UpdateTexts {
    fun megabytes(bytes: Long): String = "${(bytes + (1 shl 20) - 1) / (1 shl 20)} РњР‘"

    fun date(epochSeconds: Long): String = try {
        Instant.ofEpochSecond(epochSeconds).atZone(ZoneId.systemDefault())
            .format(DateTimeFormatter.ofPattern("d MMMM yyyy", Locale.forLanguageTag("ru")))
    } catch (_: Exception) {
        ""
    }

    fun installed(versionName: String): String = "РЈСЃС‚Р°РЅРѕРІР»РµРЅР° РІРµСЂСЃРёСЏ $versionName"

    fun available(release: AndroidRelease): String = "Р”РѕСЃС‚СѓРїРЅР° РІРµСЂСЃРёСЏ ${release.versionName}"

    fun availableDetail(release: AndroidRelease, releaseDate: Long): String {
        val date = date(releaseDate)
        return if (date.isEmpty()) megabytes(release.size) else "${megabytes(release.size)} В· $date"
    }

    fun confirmTitle(release: AndroidRelease): String = "РћР±РЅРѕРІРёС‚СЊ MIGA РґРѕ ${release.versionName}?"

    fun updateButton(release: AndroidRelease): String = "РћР±РЅРѕРІРёС‚СЊ РґРѕ ${release.versionName}"

    fun progress(downloaded: Long, total: Long): String {
        val totalMb = (total + (1 shl 20) - 1) / (1 shl 20)
        val doneMb = downloaded / (1 shl 20)
        return "РЎРєР°С‡РёРІР°РµРј $doneMb РёР· $totalMb РњР‘вЂ¦"
    }

    fun error(code: String, release: AndroidRelease?): String = when (code) {
        UpdateCodes.TLS, UpdateCodes.FETCH -> "РќРµС‚ РїРѕРґРєР»СЋС‡РµРЅРёСЏ Рє РёРЅС‚РµСЂРЅРµС‚Сѓ. РџСЂРѕРІРµСЂСЊС‚Рµ СЃРµС‚СЊ Рё РїРѕРІС‚РѕСЂРёС‚Рµ."
        UpdateCodes.HASH, UpdateCodes.SIZE, UpdateCodes.ENVELOPE, UpdateCodes.BASE64,
        UpdateCodes.CANONICAL, UpdateCodes.SIG_INVALID, UpdateCodes.KEY_UNKNOWN, UpdateCodes.SCHEMA,
        UpdateCodes.SEQUENCE, UpdateCodes.EXPIRED, UpdateCodes.NOT_YET, UpdateCodes.REVOKED,
        UpdateCodes.KEY_REVOKED, UpdateCodes.CHANNEL, UpdateCodes.STATE ->
            "Р¤Р°Р№Р» РѕР±РЅРѕРІР»РµРЅРёСЏ РїРѕРІСЂРµР¶РґС‘РЅ РёР»Рё РґР°РЅРЅС‹Рµ РѕР± РѕР±РЅРѕРІР»РµРЅРёРё СѓСЃС‚Р°СЂРµР»Рё. РЈСЃС‚Р°РЅРѕРІРєР° РЅРµ РЅР°С‡Р°С‚Р°."
        UpdateCodes.STORAGE -> "РќРµРґРѕСЃС‚Р°С‚РѕС‡РЅРѕ РјРµСЃС‚Р°. РќСѓР¶РЅРѕ ${megabytes(release?.size ?: 0L)} РЅР° РґРёСЃРєРµ."
        UpdateCodes.APPLICABILITY, UpdateCodes.DOWNGRADE, UpdateCodes.PLATFORM ->
            "Р¤Р°Р№Р» РѕР±РЅРѕРІР»РµРЅРёСЏ РЅРµ РїРѕРґС…РѕРґРёС‚ РґР»СЏ СЌС‚РѕРіРѕ РїСЂРёР»РѕР¶РµРЅРёСЏ. РЈСЃС‚Р°РЅРѕРІРєР° РЅРµ РЅР°С‡Р°С‚Р°."
        UpdateCodes.APK_IDENTITY -> "Р¤Р°Р№Р» РѕР±РЅРѕРІР»РµРЅРёСЏ РЅРµ РїРѕРґС…РѕРґРёС‚ РґР»СЏ СЌС‚РѕРіРѕ РїСЂРёР»РѕР¶РµРЅРёСЏ. РЈСЃС‚Р°РЅРѕРІРєР° РЅРµ РЅР°С‡Р°С‚Р°."
        UpdateCodes.CANCELLED -> "РЈСЃС‚Р°РЅРѕРІРєР° РѕС‚РјРµРЅРµРЅР°. MIGA СЂР°Р±РѕС‚Р°РµС‚ РІ РїСЂРµР¶РЅРµР№ РІРµСЂСЃРёРё."
        UpdateCodes.INSTALL_BUSY -> "РЎРёСЃС‚РµРјР° Р·Р°Р±Р»РѕРєРёСЂРѕРІР°Р»Р° СѓСЃС‚Р°РЅРѕРІРєСѓ. РџСЂРѕРІРµСЂСЊС‚Рµ Play Protect Рё РїРѕРІС‚РѕСЂРёС‚Рµ."
        UpdateCodes.NOT_ALLOWED -> "РЈСЃС‚Р°РЅРѕРІРєР° РЅРµ РЅР°С‡Р°Р»Р°СЃСЊ: MIGA РЅРµ СЂР°Р·СЂРµС€РµРЅРѕ СѓСЃС‚Р°РЅР°РІР»РёРІР°С‚СЊ РїСЂРёР»РѕР¶РµРЅРёСЏ."
        UpdateCodes.LOCAL_SOURCE -> "РќРµ СѓРґР°Р»РѕСЃСЊ РїСЂРѕС‡РёС‚Р°С‚СЊ РІС‹Р±СЂР°РЅРЅС‹Р№ С„Р°Р№Р». РџРѕРІС‚РѕСЂРёС‚Рµ РІС‹Р±РѕСЂ."
        else -> "РЈСЃС‚Р°РЅРѕРІРєР° РЅРµ Р·Р°РІРµСЂС€РёР»Р°СЃСЊ. MIGA РѕСЃС‚Р°Р»Р°СЃСЊ РїСЂРµР¶РЅРµР№ РІРµСЂСЃРёРё. РџРѕРІС‚РѕСЂРёС‚Рµ РѕР±РЅРѕРІР»РµРЅРёРµ."
    }
}

@Composable
internal fun UpdateSection(
    coordinator: UpdateCoordinator,
    tunnelActive: Boolean,
    onStartTunnel: () -> Unit,
    onStopTunnel: () -> Unit,
    onMessage: (String) -> Unit,
) {
    val state by coordinator.state.collectAsStateWithLifecycle()
    val currentStart by rememberUpdatedState(onStartTunnel)
    val currentStop by rememberUpdatedState(onStopTunnel)
    val currentActive by rememberUpdatedState(tunnelActive)
    DisposableEffect(Unit) {
        coordinator.tunnel = object : TunnelControl {
            override fun isActive(): Boolean = currentActive
            override fun stop() = currentStop()
            override fun start() = currentStart()
        }
        onDispose { coordinator.tunnel = null }
    }

    var showConfirm by remember { mutableStateOf(false) }
    var showPermission by remember { mutableStateOf(false) }
    var showSigner by remember { mutableStateOf(false) }

    LaunchedEffect(state.stage) {
        if (state.stage == UpdateStage.NEEDS_PERMISSION) showPermission = true
    }
    LaunchedEffect(state.errorCode, state.stage) {
        val code = state.errorCode ?: return@LaunchedEffect
        when (code) {
            UpdateCodes.APK_SIGNER -> showSigner = true
            UpdateCodes.PLATFORM -> Unit
            else -> onMessage(UpdateTexts.error(code, state.release))
        }
    }

    val manifestPicker = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocument()) { uri ->
        if (uri != null) coordinator.selectLocalManifest(uri, uri.lastPathSegment)
    }
    val apkPicker = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocument()) { uri ->
        if (uri != null) coordinator.selectLocalApk(uri, uri.lastPathSegment)
    }

    VariantPanel {
        Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
            Text("РћР±РЅРѕРІР»РµРЅРёСЏ", style = MaterialTheme.typography.titleMedium)
            VariantRow(
                label = "РџСЂРѕРІРµСЂРёС‚СЊ РѕР±РЅРѕРІР»РµРЅРёСЏ",
                detail = when (state.stage) {
                    UpdateStage.CHECKING -> "РџСЂРѕРІРµСЂСЏРµРј РѕР±РЅРѕРІР»РµРЅРёСЏвЂ¦"
                    else -> if (state.installedVersionName.isEmpty()) null
                    else UpdateTexts.installed(state.installedVersionName)
                },
                enabled = state.stage != UpdateStage.CHECKING && !state.busy,
                onClick = { coordinator.check() },
            )
            if (coordinator.allowLocalSource()) {
                HorizontalDivider()
                Text("РЎС‚РµРЅРґ: Р»РѕРєР°Р»СЊРЅС‹Рµ С„Р°Р№Р»С‹", style = MaterialTheme.typography.labelMedium)
                VariantRow(
                    label = "Р’С‹Р±СЂР°С‚СЊ РјР°РЅРёС„РµСЃС‚ РёР· С„Р°Р№Р»Р°",
                    detail = state.localManifestName ?: "РїРѕРґРїРёСЃР°РЅРЅС‹Р№ manifest.json",
                    onClick = { manifestPicker.launch(arrayOf("application/json", "application/octet-stream", "text/plain")) },
                )
                VariantRow(
                    label = "Р’С‹Р±СЂР°С‚СЊ APK РёР· С„Р°Р№Р»Р°",
                    detail = state.localApkName ?: "РїСЂРѕРІРµСЂСЏРµС‚СЃСЏ SHA-256, РІРµСЂСЃРёСЏ Рё РїРѕРґРїРёСЃСЊ",
                    onClick = { apkPicker.launch(arrayOf("application/vnd.android.package-archive", "application/octet-stream")) },
                )
            }
            HorizontalDivider()
            when (state.stage) {
                UpdateStage.AVAILABLE -> {
                    val release = state.release ?: return@Column
                    Text(UpdateTexts.available(release), style = MaterialTheme.typography.bodyLarge)
                    Text(UpdateTexts.availableDetail(release, state.releaseDate), style = MaterialTheme.typography.bodyMedium)
                    if (release.notesRu.isNotBlank()) {
                        Text(release.notesRu, style = MaterialTheme.typography.bodySmall)
                    }
                    if (tunnelActive) {
                        Text("РўСѓРЅРЅРµР»СЊ СЂР°Р±РѕС‚Р°РµС‚ вЂ” РѕРЅ РѕС‚РєР»СЋС‡РёС‚СЃСЏ РІРѕ РІСЂРµРјСЏ СѓСЃС‚Р°РЅРѕРІРєРё.", style = MaterialTheme.typography.bodySmall)
                    }
                    VariantPrimaryButton(UpdateTexts.updateButton(release), onClick = { showConfirm = true })
                }
                UpdateStage.DOWNLOADING -> {
                    Text(UpdateTexts.progress(state.downloaded, state.total), style = MaterialTheme.typography.bodyMedium)
                    val fraction = if (state.total > 0) state.downloaded.toFloat() / state.total else 0f
                    LinearProgressIndicator(progress = { fraction }, modifier = Modifier.fillMaxWidth())
                    TextButton(onClick = { coordinator.cancelDownload() }) { Text("РћС‚РјРµРЅРёС‚СЊ Р·Р°РіСЂСѓР·РєСѓ") }
                }
                UpdateStage.VERIFYING -> {
                    Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                        CircularProgressIndicator(Modifier.size(18.dp), strokeWidth = 2.dp)
                        Text("РџСЂРѕРІРµСЂСЏРµРј С„Р°Р№Р»вЂ¦", style = MaterialTheme.typography.bodyMedium)
                    }
                }
                UpdateStage.INSTALLING, UpdateStage.WAITING_USER -> {
                    Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                        CircularProgressIndicator(Modifier.size(18.dp), strokeWidth = 2.dp)
                        Text("РџРѕРґС‚РІРµСЂРґРёС‚Рµ СѓСЃС‚Р°РЅРѕРІРєСѓ РІ СЃРёСЃС‚РµРјРЅРѕРј РѕРєРЅРµ.", style = MaterialTheme.typography.bodyMedium)
                    }
                }
                UpdateStage.NEEDS_PERMISSION -> {
                    Text("РЈСЃС‚Р°РЅРѕРІРєР° РЅРµ РЅР°С‡Р°Р»Р°СЃСЊ: MIGA РЅРµ СЂР°Р·СЂРµС€РµРЅРѕ СѓСЃС‚Р°РЅР°РІР»РёРІР°С‚СЊ РїСЂРёР»РѕР¶РµРЅРёСЏ. РћР±РЅРѕРІР»РµРЅРёРµ СѓР¶Рµ СЃРєР°С‡Р°РЅРѕ вЂ” РµРіРѕ РјРѕР¶РЅРѕ СѓСЃС‚Р°РЅРѕРІРёС‚СЊ РїРѕР·Р¶Рµ.",
                        style = MaterialTheme.typography.bodyMedium)
                    Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        TextButton(onClick = { coordinator.openInstallPermissionSettings() }) { Text("РћС‚РєСЂС‹С‚СЊ РЅР°СЃС‚СЂРѕР№РєРё") }
                        TextButton(onClick = { showPermission = false; coordinator.dismiss() }) { Text("РџРѕР·Р¶Рµ") }
                    }
                }
                UpdateStage.SUCCEEDED -> {
                    Text("MIGA РѕР±РЅРѕРІР»РµРЅР° РґРѕ ${state.successVersionName.orEmpty()}", style = MaterialTheme.typography.bodyLarge)
                    if (state.tunnelWasActive) {
                        Text("РўСѓРЅРЅРµР»СЊ Р±С‹Р» РѕС‚РєР»СЋС‡С‘РЅ РІРѕ РІСЂРµРјСЏ РѕР±РЅРѕРІР»РµРЅРёСЏ.", style = MaterialTheme.typography.bodySmall)
                        VariantPrimaryButton("РџРѕРґРєР»СЋС‡РёС‚СЊ", onClick = { coordinator.consumeSuccess(); coordinator.tunnel?.start() })
                    }
                    TextButton(onClick = { coordinator.consumeSuccess() }) { Text("Р—Р°РєСЂС‹С‚СЊ") }
                }
                UpdateStage.NO_UPDATE -> {
                Text("Обновлений нет. Установлена последняя версия.")
            }
            UpdateStage.FAILED -> {
                    if (state.errorCode == UpdateCodes.PLATFORM) {
                        Text("РћР±РЅРѕРІР»РµРЅРёР№ РЅРµС‚. РЈСЃС‚Р°РЅРѕРІР»РµРЅР° РїРѕСЃР»РµРґРЅСЏСЏ РІРµСЂСЃРёСЏ ${state.installedVersionName}.",
                            style = MaterialTheme.typography.bodyMedium)
                    } else {
                        Text(UpdateTexts.error(state.errorCode.orEmpty(), state.release), style = MaterialTheme.typography.bodyMedium)
                    }
                    Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        TextButton(onClick = { coordinator.retry() }) { Text("РџРѕРІС‚РѕСЂРёС‚СЊ") }
                        TextButton(onClick = { coordinator.dismiss() }) { Text("РџРѕР·Р¶Рµ") }
                    }
                }
                else -> Unit
            }
        }
    }

    if (showConfirm) {
        val release = state.release
        if (release != null) {
            AlertDialog(
                onDismissRequest = { showConfirm = false },
                title = { Text(UpdateTexts.confirmTitle(release)) },
                text = {
                    Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                        Text("Р¤Р°Р№Р» ${UpdateTexts.megabytes(release.size)}. MIGA Р·Р°РєСЂРѕРµС‚СЃСЏ РЅР° РІСЂРµРјСЏ СѓСЃС‚Р°РЅРѕРІРєРё.")
                        if (tunnelActive) Text("РўСѓРЅРЅРµР»СЊ РѕС‚РєР»СЋС‡РёС‚СЃСЏ.")
                        Text("РќР°СЃС‚СЂРѕР№РєРё, РїСЂР°РІРёР»Р° Рё СЃРїРёСЃРєРё СЃРѕС…СЂР°РЅСЏС‚СЃСЏ.")
                    }
                },
                confirmButton = {
                    TextButton(onClick = { showConfirm = false; coordinator.confirmDownload() }) { Text("РЎРєР°С‡Р°С‚СЊ Рё СѓСЃС‚Р°РЅРѕРІРёС‚СЊ") }
                },
                dismissButton = { TextButton(onClick = { showConfirm = false }) { Text("РћС‚РјРµРЅР°") } },
            )
        }
    }

    if (showPermission) {
        AlertDialog(
            onDismissRequest = { showPermission = false },
            title = { Text("РќСѓР¶РЅРѕ СЂР°Р·СЂРµС€РµРЅРёРµ") },
            text = { Text("РћС‚РєСЂРѕРµС‚СЃСЏ СЃРёСЃС‚РµРјРЅС‹Р№ СЌРєСЂР°РЅ. Р’РєР»СЋС‡РёС‚Рµ В«Р Р°Р·СЂРµС€РёС‚СЊ СѓСЃС‚Р°РЅРѕРІРєСѓ РёР· СЌС‚РѕРіРѕ РёСЃС‚РѕС‡РЅРёРєР°В» Рё РІРµСЂРЅРёС‚РµСЃСЊ РІ MIGA.") },
            confirmButton = { TextButton(onClick = { showPermission = false; coordinator.openInstallPermissionSettings() }) { Text("РћС‚РєСЂС‹С‚СЊ РЅР°СЃС‚СЂРѕР№РєРё") } },
            dismissButton = { TextButton(onClick = { showPermission = false }) { Text("РћС‚РјРµРЅР°") } },
        )
    }

    if (showSigner) {
        AlertDialog(
            onDismissRequest = { showSigner = false; coordinator.dismiss() },
            title = { Text("Р”СЂСѓРіРѕР№ РєР»СЋС‡ РїРѕРґРїРёСЃРё") },
            text = {
                Text("Р­С‚РѕС‚ С„Р°Р№Р» РїРѕРґРїРёСЃР°РЅ РґСЂСѓРіРёРј РєР»СЋС‡РѕРј, РїРѕСЌС‚РѕРјСѓ Android РЅРµ Р·Р°РјРµРЅРёС‚ РїСЂРёР»РѕР¶РµРЅРёРµ. Р§С‚РѕР±С‹ РїРµСЂРµР№С‚Рё РЅР° РЅРѕРІСѓСЋ РІРµСЂСЃРёСЋ, " +
                    "СѓРґР°Р»РёС‚Рµ MIGA Рё СѓСЃС‚Р°РЅРѕРІРёС‚Рµ РµС‘ Р·Р°РЅРѕРІРѕ вЂ” РЅР°СЃС‚СЂРѕР№РєРё, РїСЂР°РІРёР»Р° Рё СЃРїРёСЃРєРё Р±СѓРґСѓС‚ РїРѕС‚РµСЂСЏРЅС‹. РџСЂРѕС„РёР»Рё РјРѕР¶РЅРѕ СЃРѕС…СЂР°РЅРёС‚СЊ " +
                    "РІ В«РћР±РјРµРЅРµВ», РµСЃР»Рё РІРєР»СЋС‡С‘РЅ РѕР±С‹С‡РЅС‹Р№ СЂРµР¶РёРј; СЃРїРёСЃРєРё РЅРµ СЌРєСЃРїРѕСЂС‚РёСЂСѓСЋС‚СЃСЏ.")
            },
            confirmButton = { TextButton(onClick = { showSigner = false; coordinator.dismiss() }) { Text("Р—Р°РєСЂС‹С‚СЊ") } },
        )
    }
}
