package org.miga.android.update

import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.relocation.BringIntoViewRequester
import androidx.compose.foundation.relocation.bringIntoViewRequester
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.runtime.withFrameNanos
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

/** UI texts from DESIGNER-UX.md §5.2 (A-Txx). Versions and sizes are substituted. */
internal object UpdateTexts {
    fun megabytes(bytes: Long): String = "${(bytes + (1 shl 20) - 1) / (1 shl 20)} МБ"

    fun date(epochSeconds: Long): String = try {
        Instant.ofEpochSecond(epochSeconds).atZone(ZoneId.systemDefault())
            .format(DateTimeFormatter.ofPattern("d MMMM yyyy", Locale.forLanguageTag("ru")))
    } catch (_: Exception) {
        ""
    }

    fun installed(versionName: String): String = "Установлена версия $versionName"

    fun available(release: AndroidRelease): String = "Доступна версия ${release.versionName}"

    fun availableDetail(release: AndroidRelease, releaseDate: Long): String {
        val date = date(releaseDate)
        return if (date.isEmpty()) megabytes(release.size) else "${megabytes(release.size)} · $date"
    }

    fun confirmTitle(release: AndroidRelease): String = "Обновить MIGA до ${release.versionName}?"

    fun updateButton(release: AndroidRelease): String = "Обновить до ${release.versionName}"

    fun progress(downloaded: Long, total: Long): String {
        val totalMb = (total + (1 shl 20) - 1) / (1 shl 20)
        val doneMb = downloaded / (1 shl 20)
        return "Скачиваем $doneMb из $totalMb МБ…"
    }

    fun revokedInstalled(versionName: String): String =
        "Установленная версия $versionName отозвана."

    fun revokedInstalledFix(versionName: String, offeredVersion: String): String =
        "Установленная версия $versionName отозвана — предлагается исправленная версия $offeredVersion."

    fun paused(): String =
        "Обновления приостановлены подписанным манифестом. Установка возобновится после нового доверенного манифеста."

    fun installFailureReason(state: UpdateUiState): String? {
        if (state.stage != UpdateStage.FAILED || state.failurePhase != UpdateFailurePhase.INSTALL) return null
        return when (state.errorCode) {
            UpdateCodes.CANCELLED -> null
            UpdateCodes.INSTALL_INVALID -> "Система отклонила файл обновления как недействительный."
            UpdateCodes.INSTALL_INCOMPATIBLE -> "Обновление несовместимо с устройством или установленной MIGA."
            UpdateCodes.STORAGE -> "Системному установщику не хватило места. Освободите место на диске."
            UpdateCodes.INSTALL_BUSY -> "Система заблокировала установку. Проверьте Play Protect и повторите."
            UpdateCodes.INSTALL_CONFLICT -> "Система обнаружила конфликт с установленным приложением."
            else -> "Системный установщик сообщил об ошибке."
        }
    }

    fun error(code: String, release: AndroidRelease?): String = when (code) {
        // P2: a failed source check is not an installation error — it has its own texts.
        UpdateCodes.SOURCE_UNREACHABLE -> UpdateSourceTexts.UNREACHABLE
        UpdateCodes.NO_MANIFEST -> UpdateSourceTexts.NO_MANIFEST
        UpdateCodes.TLS -> "Не удалось подтвердить защищённое соединение с источником обновлений."
        UpdateCodes.URL -> "Адрес файла обновления не прошёл проверку."
        UpdateCodes.FETCH -> "Не удалось получить данные обновления. Проверьте сеть и повторите."
        UpdateCodes.FALLBACK_MISMATCH -> "На выбранном сайте другой пакет. Загрузка остановлена."
        UpdateCodes.STORAGE -> "Не удалось сохранить данные обновления. Повторите обновление."
        UpdateCodes.STORAGE_SPACE -> if (release != null) {
            "Недостаточно места. Для обновления нужно ${megabytes(requiredUpdateDownloadSpace(release.size))} свободного места."
        } else "Недостаточно места. Освободите место на диске и повторите обновление."
        UpdateCodes.CANCELLED -> "Установка отменена. MIGA работает в прежней версии."
        UpdateCodes.INSTALL_BUSY -> "Система заблокировала установку. Проверьте Play Protect и повторите."
        UpdateCodes.NOT_ALLOWED -> "Установка не началась: MIGA не разрешено устанавливать приложения."
        UpdateCodes.INSTALL -> "Установка не началась. Системный установщик не принял файл обновления."
        UpdateCodes.LOCAL_SOURCE -> "Не удалось прочитать выбранный файл. Повторите выбор."
        UpdateCodes.REVOKED -> "Обновления отозваны. Установка не начата."
        UpdateCodes.KEY_REVOKED -> "Ключ подписи отозван. Установка не начата."
        UpdateCodes.REVOKED_OFFERED ->
            "Предлагаемая версия отозвана. Если отозвана и установленная версия, обновление недоступно — обратитесь в поддержку."
        UpdateCodes.VERIFICATION_STALE -> "Данные об обновлении устарели. Проверьте обновления ещё раз."
        UpdateCodes.SEQUENCE_CONFLICT ->
            "Манифест изменён без увеличения версии. Обновление отменено по требованию безопасности."
        UpdateCodes.SEQUENCE -> "Данные об обновлении устарели. Установка не начата."
        UpdateCodes.APPLICABILITY, UpdateCodes.DOWNGRADE, UpdateCodes.PLATFORM, UpdateCodes.APK_IDENTITY ->
            "Файл обновления не подходит для этого приложения. Установка не начата."
        UpdateCodes.ENVELOPE, UpdateCodes.BASE64, UpdateCodes.CANONICAL, UpdateCodes.SIG_INVALID,
        UpdateCodes.KEY_UNKNOWN, UpdateCodes.SCHEMA ->
            "Подпись данных об обновлении не подтверждена. Установка не началась."
        UpdateCodes.MISSING_APK -> "Скачанный файл обновления отсутствует. Проверьте обновления и скачайте его снова."
        UpdateCodes.HASH, UpdateCodes.SIZE -> "Файл обновления повреждён. Установка не начата."
        UpdateCodes.EXPIRED, UpdateCodes.NOT_YET, UpdateCodes.CHANNEL, UpdateCodes.STATE ->
            "Файл обновления повреждён или данные об обновлении устарели. Установка не начата."
        else -> "Установка не завершилась. MIGA осталась прежней версии. Повторите обновление."
    }
}

@Composable
internal fun UpdateSection(
    coordinator: UpdateCoordinator,
    tunnelActive: Boolean,
    onMessage: (String) -> Unit,
    /** Set once for a manual check that finished with AVAILABLE; the card scrolls into view. */
    scrollToResultCheckId: Long? = null,
    onAutoScrollDone: (Long) -> Unit = {},
) {
    val state by coordinator.state.collectAsStateWithLifecycle()

    val offer by coordinator.offer.collectAsStateWithLifecycle()
    val offerKey = if (state.localSource) null else offer?.context?.key
    var showConfirm by remember(coordinator, offerKey, state.stage, state.checkId, state.release) { mutableStateOf(false) }
    var showPermission by remember { mutableStateOf(false) }
    var showSigner by remember { mutableStateOf(false) }

    LaunchedEffect(state.stage) {
        showPermission = state.stage == UpdateStage.NEEDS_PERMISSION && coordinator.needsInstallPermission()
    }
    val signatureCheckFailed = state.stage == UpdateStage.FAILED &&
        state.failurePhase == UpdateFailurePhase.CHECK && state.errorCode in manifestSignatureCodes
    var savedSourceBusy by remember(coordinator) { mutableStateOf(false) }
    LaunchedEffect(coordinator, state.stage, state.checkOrigin) {
        savedSourceBusy = state.stage == UpdateStage.IDLE && coordinator.lastCheckWasBusy()
    }
    val sourceBusy = (state.stage == UpdateStage.FAILED && state.sourceBusy &&
        state.checkOrigin?.let { UpdateOrigin.sameOrigin(it, coordinator.CurrentSourceSnapshot.origin) } == true) ||
        (state.stage == UpdateStage.IDLE && savedSourceBusy)
    LaunchedEffect(state.errorCode, state.stage, state.failurePhase) {
        val code = state.errorCode ?: return@LaunchedEffect
        if (state.stage == UpdateStage.AVAILABLE && code == UpdateCodes.MISSING_APK) return@LaunchedEffect
        if (signatureCheckFailed || sourceBusy || state.failurePhase == UpdateFailurePhase.INSTALL) return@LaunchedEffect
        when (code) {
            UpdateCodes.APK_SIGNER -> showSigner = true
            UpdateCodes.PLATFORM -> Unit
            // P2: source-check failures are reported by the source block, not as failed installs.
            UpdateCodes.SOURCE_UNREACHABLE, UpdateCodes.NO_MANIFEST -> Unit
            else -> onMessage(UpdateTexts.error(code, state.release))
        }
    }

    val manifestPicker = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocument()) { uri ->
        if (uri != null) coordinator.selectLocalManifest(uri, uri.lastPathSegment)
    }
    val standApkPicker = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocument()) { uri ->
        if (uri != null) coordinator.selectLocalApk(uri, uri.lastPathSegment)
    }
    val fallbackApkPicker = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocument()) { uri ->
        if (uri != null) coordinator.selectFallbackApk(uri, uri.lastPathSegment)
    }
    val resultRequester = remember { BringIntoViewRequester() }
    LaunchedEffect(scrollToResultCheckId) {
        val id = scrollToResultCheckId ?: return@LaunchedEffect
        if (state.stage != UpdateStage.AVAILABLE) {
            onAutoScrollDone(id)
            return@LaunchedEffect
        }
        try {
            withFrameNanos { }
            withFrameNanos { }
            resultRequester.bringIntoView()
        } finally {
            onAutoScrollDone(id)
        }
    }

    VariantPanel {
        Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
            Text("Обновления", style = MaterialTheme.typography.titleMedium)
            val revokedWarning = state.revokedWarning
            if (revokedWarning != null) {
                Text(revokedWarning, color = MaterialTheme.colorScheme.error, style = MaterialTheme.typography.bodyMedium)
            }
            val pausedWarning = state.pausedWarning
            if (pausedWarning != null && state.stage != UpdateStage.PAUSED) {
                // A signed pause is a channel state, not an error: no red styling.
                Text(pausedWarning, color = MaterialTheme.colorScheme.onSurfaceVariant, style = MaterialTheme.typography.bodyMedium)
            }
            if (state.stage == UpdateStage.NEEDS_PERMISSION) {
                Text(UpdateTexts.installed(state.installedVersionName), style = MaterialTheme.typography.bodyMedium)
            } else VariantRow(
                label = if (sourceBusy) "Повторить" else "Проверить сейчас",
                detail = when (state.stage) {
                    UpdateStage.CHECKING -> null
                    else -> if (state.installedVersionName.isEmpty()) null
                    else UpdateTexts.installed(state.installedVersionName)
                },
                enabled = state.stage != UpdateStage.CHECKING && !state.busy,
                onClick = { coordinator.check() },
            )
            if (state.stage == UpdateStage.CHECKING) {
                Row(Modifier.fillMaxWidth().padding(horizontal = 12.dp, vertical = 2.dp),
                    verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                    CircularProgressIndicator(Modifier.size(18.dp), strokeWidth = 2.dp)
                    Text(when (state.checkingDelivery) {
                        UpdateDelivery.GITHUB -> "Проверяем GitHub…"
                        UpdateDelivery.SITE -> "Проверяем выбранный сайт…"
                        null -> "Проверяем обновления…"
                    }, style = MaterialTheme.typography.bodyMedium)
                }
                if (state.manualCheck) {
                    TextButton(onClick = { coordinator.cancelCheck(state.checkId) }) {
                        Text("Отменить проверку")
                    }
                }
            }
            if (coordinator.allowLocalSource()) {
                HorizontalDivider()
                Text("Стенд: локальные файлы", style = MaterialTheme.typography.labelMedium)
                VariantRow(
                    label = "Выбрать манифест из файла",
                    detail = state.localManifestName ?: "подписанный manifest.json",
                    onClick = { manifestPicker.launch(arrayOf("application/json", "application/octet-stream", "text/plain")) },
                )
                VariantRow(
                    label = "Выбрать APK из файла",
                    detail = state.localApkName ?: "проверяется SHA-256, версия и подпись",
                    onClick = { standApkPicker.launch(arrayOf("application/vnd.android.package-archive", "application/octet-stream")) },
                )
            }
            HorizontalDivider()
            for (status in state.sourceStatus) {
                Text(status, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
            }
            if (state.stage in setOf(UpdateStage.AVAILABLE, UpdateStage.DOWNLOADING, UpdateStage.VERIFYING,
                    UpdateStage.NEEDS_PERMISSION, UpdateStage.INSTALLING, UpdateStage.WAITING_USER, UpdateStage.SUCCEEDED)) {
                state.foundDelivery?.let { Text(it.found, style = MaterialTheme.typography.bodySmall) }
                state.downloadedDelivery?.let { Text(it.downloaded, style = MaterialTheme.typography.bodySmall) }
            }
            when (state.stage) {
                UpdateStage.AVAILABLE -> {
                    val release = state.release ?: return@Column
                    Column(Modifier.fillMaxWidth(),
                        verticalArrangement = Arrangement.spacedBy(10.dp)) {
                        Text(UpdateTexts.available(release), style = MaterialTheme.typography.bodyLarge)
                        Text(UpdateTexts.availableDetail(release, state.releaseDate), style = MaterialTheme.typography.bodyMedium)
                        if (state.errorCode == UpdateCodes.MISSING_APK) {
                            Text("Файл обновления отсутствует или повреждён. Чтобы скачать его снова, нажмите «${UpdateTexts.updateButton(release)}».",
                                style = MaterialTheme.typography.bodyMedium)
                        }
                        if (release.notesRu.isNotBlank()) {
                            Text(release.notesRu, style = MaterialTheme.typography.bodySmall)
                        }
                        if (tunnelActive) {
                            Text(UpdateConfirmTexts.TUNNEL, style = MaterialTheme.typography.bodySmall)
                        }
                        VariantPrimaryButton(
                            if (state.artifactReady) "Продолжить установку" else UpdateTexts.updateButton(release),
                            onClick = { showConfirm = true },
                            modifier = Modifier.fillMaxWidth().bringIntoViewRequester(resultRequester),
                        )
                    }
                }
                UpdateStage.DOWNLOADING -> {
                    state.transferStatus?.let { Text(it, style = MaterialTheme.typography.bodyMedium) }
                    Text(UpdateTexts.progress(state.downloaded, state.total), style = MaterialTheme.typography.bodyMedium)
                    val fraction = if (state.total > 0) state.downloaded.toFloat() / state.total else 0f
                    LinearProgressIndicator(progress = { fraction }, modifier = Modifier.fillMaxWidth())
                    TextButton(onClick = { coordinator.cancelDownload() }) { Text("Отменить загрузку") }
                }
                UpdateStage.VERIFYING -> {
                    Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                        CircularProgressIndicator(Modifier.size(18.dp), strokeWidth = 2.dp)
                        Text("Проверяем файл…", style = MaterialTheme.typography.bodyMedium)
                    }
                }
                UpdateStage.INSTALLING -> Text("Установка обновления…")
                UpdateStage.WAITING_USER -> Text(
                    if (state.errorCode == UpdateCodes.INSTALL_BUSY) "Не удалось проверить установку. Откройте системный установщик Android."
                    else "Установка передана Android. Проверьте системное окно."
                )
                UpdateStage.NEEDS_PERMISSION -> {
                    val permission = coordinator.needsInstallPermission()
                    Text("Обновление скачано", style = MaterialTheme.typography.titleSmall)
                    Text(if (permission) "Разрешите MIGA установку приложений в настройках Android."
                        else (state.release?.let { "MIGA ${it.versionName} · " }.orEmpty() + "Подпись и файл проверены."),
                        style = MaterialTheme.typography.bodyMedium)
                    if (tunnelActive) Text(UpdateConfirmTexts.TUNNEL, style = MaterialTheme.typography.bodyMedium)
                    VariantPrimaryButton(if (permission) "Открыть настройки" else "Продолжить установку",
                        onClick = { coordinator.continueInstall() })
                    TextButton(onClick = { coordinator.discardPending() }) { Text("Отказаться от обновления") }
                }
                UpdateStage.SUCCEEDED -> {
                    Text("MIGA обновлена до ${state.successVersionName.orEmpty()}", style = MaterialTheme.typography.bodyLarge)
                    if (state.tunnelWasActive) {
                        Text("Туннель был отключён во время обновления.", style = MaterialTheme.typography.bodySmall)
                        VariantPrimaryButton("Подключить", onClick = { coordinator.consumeSuccess(); coordinator.tunnel?.start() })
                    }
                    TextButton(onClick = { coordinator.consumeSuccess() }) { Text("Закрыть") }
                }
                UpdateStage.NO_UPDATE -> if (!state.githubWindowLimited || state.partialCheck) {
                    val version = state.installedVersionName
                    Text(
                        if (state.partialCheck) "Проверка завершена частично."
                        else if (version.isEmpty()) "Обновлений нет. Установлена последняя версия."
                        else "Обновлений нет. Установлена последняя версия $version.",
                        style = MaterialTheme.typography.bodyMedium,
                    )
                }
                UpdateStage.PAUSED -> {
                    Text(UpdateTexts.paused(), style = MaterialTheme.typography.bodyMedium)
                    TextButton(onClick = { coordinator.check() }) { Text("Проверить снова") }
                }
                UpdateStage.FAILED -> {
                    val installFailureReason = UpdateTexts.installFailureReason(state)
                    when {
                        signatureCheckFailed || sourceBusy -> Unit
                        state.failurePhase == UpdateFailurePhase.BEFORE_INSTALL &&
                            state.errorCode in manifestSignatureCodes -> {
                            Text("Подготовка обновления остановлена", style = MaterialTheme.typography.bodyLarge)
                            Text(UpdateTexts.error(state.errorCode.orEmpty(), state.release), style = MaterialTheme.typography.bodyMedium)
                            VariantPrimaryButton("Проверить снова", onClick = { coordinator.check() })
                        }
                        installFailureReason != null -> {
                            Text("Установка не завершилась", style = MaterialTheme.typography.bodyLarge)
                            Text(
                                if (state.installedVersionName.isEmpty()) "MIGA осталась прежней версии."
                                else "MIGA осталась прежней версии ${state.installedVersionName}.",
                                style = MaterialTheme.typography.bodyMedium,
                            )
                            Text(installFailureReason, style = MaterialTheme.typography.bodyMedium)
                            VariantPrimaryButton("Повторить обновление", onClick = { coordinator.retry(offerKey) })
                        }
                        else -> {
                            if (state.errorCode == UpdateCodes.PLATFORM) {
                                Text("Обновлений нет. Установлена последняя версия ${state.installedVersionName}.",
                                    style = MaterialTheme.typography.bodyMedium)
                            } else if (state.errorCode == UpdateCodes.CANCELLED) {
                                Text("Установка отменена. MIGA работает в прежней версии ${state.installedVersionName}.",
                                    style = MaterialTheme.typography.bodyMedium)
                            } else if (state.failurePhase != UpdateFailurePhase.CHECK || state.errorCode != UpdateCodes.NO_MANIFEST) {
                                Text(UpdateTexts.error(state.errorCode.orEmpty(), state.release), style = MaterialTheme.typography.bodyMedium)
                            }
                            if (state.failurePhase == UpdateFailurePhase.CHECK) {
                                Text("Не удалось проверить обновления", style = MaterialTheme.typography.titleMedium)
                            }
                            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                                TextButton(onClick = { coordinator.retry(offerKey) }) { Text("Повторить") }
                                TextButton(onClick = { coordinator.dismiss() }) { Text("Позже") }
                            }
                        }
                    }
                }
                else -> Unit
            }
            if (UpdateFallback.visible(state)) {
                HorizontalDivider()
                VariantRow(
                    label = "Установить из файла",
                    detail = if (state.fallbackManifestAvailable) {
                        val version = state.release?.versionName
                        if (version != null) "APK будет проверен по подписанному манифесту $version"
                        else "APK будет проверен по подписанному манифесту"
                    } else "Проверенный подписанный манифест недоступен — проверьте обновления ещё раз",
                    enabled = UpdateFallback.canInstall(state),
                    onClick = {
                        fallbackApkPicker.launch(arrayOf(
                            "application/vnd.android.package-archive", "application/octet-stream",
                        ))
                    },
                )
            }
        }
    }

    if (showConfirm && state.stage == UpdateStage.AVAILABLE && (state.localSource || offerKey != null)) {
        val release = state.release
        if (release != null) {
            // The same dialog body as the in-app card (MIGA-22 review 5): active-tunnel warning,
            // cached-package wording and button labels come from one shared implementation.
            UpdateInstallConfirmationDialog(
                versionName = release.versionName,
                sizeBytes = release.size,
                tunnelActive = tunnelActive,
                coordinator = coordinator,
                offerKey = offerKey,
                localArtifactReady = state.artifactReady,
                onConfirm = { consent ->
                    showConfirm = false
                    coordinator.confirmDownload(offerKey, consent)
                },
                onDismiss = { showConfirm = false },
            )
        }
    }

    if (showPermission) {
        AlertDialog(
            onDismissRequest = { showPermission = false },
            title = { Text("Нужно разрешение") },
            text = { Text("Откроется системный экран. Включите «Разрешить установку из этого источника» и вернитесь в MIGA.") },
            confirmButton = { TextButton(onClick = { showPermission = false; coordinator.openInstallPermissionSettings() }) { Text("Открыть настройки") } },
            dismissButton = { TextButton(onClick = { showPermission = false }) { Text("Отмена") } },
        )
    }

    if (showSigner) {
        AlertDialog(
            onDismissRequest = { showSigner = false; coordinator.dismiss() },
            title = { Text("Другой ключ подписи") },
            text = {
                Text("Этот файл подписан другим ключом, поэтому Android не заменит приложение. Чтобы перейти на новую версию, " +
                    "удалите MIGA и установите её заново — настройки, правила и списки будут потеряны. Профили можно сохранить " +
                    "в «Обмене», если включён обычный режим; списки не экспортируются.")
            },
            confirmButton = { TextButton(onClick = { showSigner = false; coordinator.dismiss() }) { Text("Закрыть") } },
        )
    }
}
