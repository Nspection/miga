package org.miga.android.update

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.selection.toggleable
import androidx.compose.material3.Checkbox
import androidx.compose.ui.semantics.Role
import androidx.compose.material3.Button
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.saveable.listSaver
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.liveRegion
import androidx.compose.ui.semantics.LiveRegionMode
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import org.miga.android.VariantRow
import java.net.HttpURLConnection
import java.net.URL
import java.time.Instant
import java.time.format.DateTimeFormatter
import java.util.Locale
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

private enum class PreflightStatus { WAITING, RUNNING, DONE, FAILED }

private data class PreflightStep(val title: String, val status: PreflightStatus)

/**
 * «Источник обновлений» block of the Android «Настройки → Обновления» page (04-UX §3.2).
 * The block never changes the source by itself: «Изменить источник…» opens the preflight
 * screen, «Вернуть по умолчанию» asks for confirmation and writes an explicit official choice.
 */
@Composable
internal fun UpdateSourcePanel(
    coordinator: UpdateCoordinator,
    onMessage: (String) -> Unit,
    onOpenChange: () -> Unit,
) {
    var source by remember { mutableStateOf<UpdateSource?>(null) }
    var history by remember { mutableStateOf(UpdateCheckHistory()) }
    var confirmReset by remember { mutableStateOf(false) }
    var resetting by remember { mutableStateOf(false) }
    var savingGitHub by remember { mutableStateOf(false) }
    var readFailed by remember { mutableStateOf(false) }
    val scope = rememberCoroutineScope()

    suspend fun reload() {
        val snapshot = coordinator.sourceAndCheckHistory()
        source = snapshot?.first
        history = snapshot?.second ?: UpdateCheckHistory()
        readFailed = snapshot == null
    }
    // Re-read the source and the last result when entering and after each check.
    val state by coordinator.state.collectAsStateWithLifecycle()
    LaunchedEffect(state.stage, state.checkId, state.checkOrigin) { reload() }

    val current = source
    Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(4.dp)) {
        Text("Источник обновлений", style = MaterialTheme.typography.titleMedium)
        if (readFailed) {
            Text("Не удалось прочитать источник обновлений.", color = MaterialTheme.colorScheme.error)
            TextButton(onClick = { scope.launch { reload() } }) { Text("Повторить чтение") }
            return@Column
        }
        if (current == null) {
            Text(UpdateSourceTexts.NOT_RUN, style = MaterialTheme.typography.bodySmall)
        } else {
            Text(
                if (current.isOfficial) "Сайт обновлений" else "Сайт владельца: ${current.host}",
                style = MaterialTheme.typography.bodyLarge,
            )
            Text(current.manifestUrl, style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant)
            Text("Канал ${current.channel.uppercase()} (из сборки приложения)",
                style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
            Text(
                current.kindText,
                style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant,
            )
            val enabled = !resetting && !savingGitHub
            Row(
                Modifier.fillMaxWidth().heightIn(min = 48.dp).toggleable(
                    value = current.preferGitHub, enabled = enabled, role = Role.Checkbox,
                    onValueChange = { checked ->
                        if (savingGitHub) return@toggleable
                        savingGitHub = true
                        scope.launch {
                            try {
                                val result = coordinator.saveGitHubPreference(current.origin, checked)
                                currentCoroutineContext().ensureActive()
                                reload()
                                if (!result.saved) onMessage("Не удалось сохранить настройку GitHub. Повторите попытку.")
                            } finally {
                                savingGitHub = false
                            }
                        }
                    },
                ),
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(10.dp),
            ) {
                Checkbox(checked = current.preferGitHub, onCheckedChange = null, enabled = enabled)
                Text("Сначала проверять обновления на GitHub", style = MaterialTheme.typography.bodyMedium)
            }
            Text("Снимите галочку, чтобы получать обновления только с выбранного сайта.",
                style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
            Text("Репозиторий: ${UpdateGitHub.REPOSITORY}", style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant)
        }
        val sourceMatches = current != null &&
            (state.checkOrigin?.let { UpdateOrigin.sameOrigin(it, current.origin) } != false)
        val effective = current?.let { state.checkHistory(it, history) } ?: UpdateCheckHistory()
        val displayedCheck = effective.completed.takeIf { sourceMatches }
        Text(lastCheckText(displayedCheck), style = MaterialTheme.typography.bodySmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant)
        val checkFailure = state.stage == UpdateStage.FAILED && state.failurePhase == UpdateFailurePhase.CHECK &&
            current != null && state.checkOrigin?.let { UpdateOrigin.sameOrigin(it, current.origin) } == true
        val cancelled = state.manualCheckCancelled || (sourceMatches && effective.cancelled && !checkFailure)
        val resultText = when {
            cancelled -> UpdateSourceTexts.CANCELLED
            checkFailure && state.errorCode == UpdateCodes.NO_MANIFEST -> UpdateSourceTexts.NO_MANIFEST
            (checkFailure && state.sourceBusy) ||
                (!checkFailure && current != null && displayedCheck?.isSourceBusy(current.origin) == true) -> UpdateSourceTexts.SOURCE_BUSY
            checkFailure && state.errorCode in manifestSignatureCodes -> UpdateSourceTexts.CHECK_SIGNATURE
            else -> lastResultText(displayedCheck, state.installedVersionName, state.installedVersionCode)
        }
        val failed = !cancelled && (checkFailure || displayedCheck?.outcome == UpdateLastCheckRecord.OUTCOME_FAILED)
        Text(resultText, style = MaterialTheme.typography.bodyMedium,
            color = if (failed) MaterialTheme.colorScheme.error else MaterialTheme.colorScheme.onSurface)
        if (failed) {
            Text(UpdateSourceTexts.NOT_CHANGED, style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant)
        }
        Text(UpdateSourceTexts.DAILY_HINT, style = MaterialTheme.typography.bodySmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant, modifier = Modifier.padding(top = 4.dp))
        VariantRow("Изменить источник…", "Проверить адрес и сохранить", enabled = !resetting && !savingGitHub, onClick = onOpenChange)
        if (current != null && !current.isOfficial) {
            VariantRow("Вернуть по умолчанию", "Сайт обновлений",
                enabled = !resetting && !savingGitHub, onClick = { confirmReset = true })
        }
    }

    if (confirmReset) {
        androidx.compose.material3.AlertDialog(
            onDismissRequest = { confirmReset = false },
            title = { Text("Вернуть источник по умолчанию?") },
            text = { Text("Для проверки обновлений снова будет использоваться «Сайт обновлений». Сайт владельца будет забыт. Выбор сохранится после перезапуска.") },
            confirmButton = {
                TextButton(onClick = {
                    if (resetting || !confirmReset) return@TextButton
                    confirmReset = false
                    resetting = true
                    scope.launch {
                        try {
                            val result = coordinator.saveOfficialSource()
                            currentCoroutineContext().ensureActive()
                            reload()
                            onMessage(if (result.saved) "Восстановлен источник обновлений по умолчанию."
                                else result.failureMessage())
                        } finally {
                            resetting = false
                        }
                    }
                }) { Text("Вернуть") }
            },
            dismissButton = { TextButton(onClick = { confirmReset = false }) { Text("Отмена") } },
        )
    }
}

private fun lastCheckText(record: UpdateLastCheckRecord?): String {
    if (record == null) return "Проверка ещё не выполнялась"
    val local = record.checkedAt.atZone(java.time.ZoneId.systemDefault())
    val time = "%02d:%02d".format(local.hour, local.minute)
    // D15: «сегодня» only for the current date; an older check names its date.
    return if (local.toLocalDate() == java.time.LocalDate.now()) {
        "Проверено сегодня в $time"
    } else {
        "Проверено ${local.format(DateTimeFormatter.ofPattern("d MMMM yyyy", Locale.forLanguageTag("ru")))} в $time"
    }
}

internal fun lastResultText(
    record: UpdateLastCheckRecord?, installedVersion: String = "", installedVersionCode: Long = 0,
): String = when (record?.outcome) {
    UpdateLastCheckRecord.OUTCOME_UP_TO_DATE -> "У вас последняя версия ${record.version ?: "MIGA"}."
    UpdateLastCheckRecord.OUTCOME_AVAILABLE -> when {
        record.isOfferAvailable(installedVersion, installedVersionCode) -> "Доступна версия ${record.version}."
        installedVersion.isNotBlank() -> "Установлена версия $installedVersion."
        else -> ""
    }
    UpdateLastCheckRecord.OUTCOME_GITHUB_WINDOW -> UpdateSourceTexts.GITHUB_WINDOW_NO_UPDATE
    UpdateLastCheckRecord.OUTCOME_PARTIAL -> "Проверка завершена частично."
    UpdateLastCheckRecord.OUTCOME_PAUSED -> "Обновления приостановлены."
    UpdateLastCheckRecord.OUTCOME_CANCELLED -> UpdateSourceTexts.CANCELLED
    UpdateLastCheckRecord.OUTCOME_FAILED -> when (record.code) {
        UpdateCodes.SOURCE_UNREACHABLE -> UpdateSourceTexts.UNREACHABLE
        UpdateCodes.NO_MANIFEST -> UpdateSourceTexts.NO_MANIFEST
        UpdateCodes.TLS -> UpdateSourceTexts.TLS
        UpdateCodes.SEQUENCE, UpdateCodes.SEQUENCE_CONFLICT -> UpdateSourceTexts.STALE
        UpdateCodes.CHANNEL -> UpdateSourceTexts.CHANNEL
        UpdateCodes.NOT_YET, UpdateCodes.EXPIRED -> UpdateSourceTexts.WINDOW
        UpdateCodes.REVOKED, UpdateCodes.KEY_REVOKED, UpdateCodes.REVOKED_OFFERED -> UpdateSourceTexts.REVOKED
        else -> if (record.code in manifestSignatureCodes) UpdateSourceTexts.CHECK_SIGNATURE else UpdateSourceTexts.FAILED
    }
    else -> ""
}

private fun SourceSaveResult.failureMessage(): String =
    if (actual == null) "Не удалось подтвердить сохранение источника. Повторите попытку."
    else "Не удалось сохранить источник. Текущий адрес: ${actual.origin}. Повторите попытку."

internal enum class DraftPhase { IDLE, CHECKING, CHECKED, SAVING, INTERRUPTED, UNCONFIRMED }

internal data class SourceDraft(val address: String = "", val phase: DraftPhase = DraftPhase.IDLE) {
    val canSave get() = phase == DraftPhase.CHECKED

    // Never restore a successful preflight or a job that belonged to the previous composition.
    fun restored() = copy(phase = when (phase) {
        DraftPhase.CHECKING, DraftPhase.CHECKED -> DraftPhase.INTERRUPTED
        DraftPhase.SAVING -> DraftPhase.UNCONFIRMED
        else -> phase
    })
}

internal val sourceDraftSaver = listSaver<SourceDraft, String>(
    save = { listOf(it.address, it.phase.name) },
    restore = { SourceDraft(it[0], DraftPhase.valueOf(it[1])).restored() },
)

/**
 * «Изменить источник» screen (DESIGNER §7.3): local validation, five preflight steps and
 * «Сохранить» enabled only after a fully successful check. Nothing is saved on failure or
 * cancellation; the previous source stays in force.
 */
@Composable
internal fun UpdateSourceScreen(
    coordinator: UpdateCoordinator,
    onBack: () -> Unit,
    onSaved: () -> Unit,
) {
    var draft by rememberSaveable(stateSaver = sourceDraftSaver) { mutableStateOf(SourceDraft()) }
    val address = draft.address
    val running = draft.phase == DraftPhase.CHECKING
    val saving = draft.phase == DraftPhase.SAVING
    var inputError by remember { mutableStateOf(inlineValidationError(address)) }
    var steps by remember { mutableStateOf(initialSteps()) }
    var resultText by remember {
        mutableStateOf(when (draft.phase) {
            DraftPhase.INTERRUPTED -> "Проверка прервана. Проверьте адрес ещё раз."
            DraftPhase.UNCONFIRMED -> "Сохранение не подтверждено. Сверьте текущий источник в настройках."
            else -> UpdateSourceTexts.NOT_RUN
        })
    }
    var ipWarning by remember { mutableStateOf(false) }
    var checkJob by remember { mutableStateOf<kotlinx.coroutines.Job?>(null) }
    val scope = rememberCoroutineScope()

    fun validate(): String? {
        var error = UpdateOrigin.validationError(address)
        val normalized = UpdateOrigin.normalizeOrNull(address)
        if (error == null && normalized != null) {
            val current = coordinator.CurrentSourceSnapshot
            if (UpdateOrigin.sameOrigin(current.origin, normalized)) {
                error = UpdateSourceTexts.ALREADY_SELECTED
            } else if (normalized == UpdateOrigin.normalizeOrNull(UpdateDefaults.OFFICIAL_ORIGIN)) {
                error = UpdateSourceTexts.OFFICIAL_VIA_BUTTON
            }
        }
        inputError = error
        draft = SourceDraft(address)
        resultText = UpdateSourceTexts.NOT_RUN
        steps = initialSteps()
        val host = normalized?.let { runCatching { java.net.URI(it).host }.getOrNull() }
        ipWarning = host != null && host.matches(Regex("[0-9]{1,3}(\\.[0-9]{1,3}){3}"))
        return error
    }

    fun startCheck() {
        if (draft.address != address) return
        if (draft.phase == DraftPhase.CHECKING || draft.phase == DraftPhase.SAVING || validate() != null) return
        draft = SourceDraft(address, DraftPhase.CHECKING)
        checkJob = scope.launch {
            try {
                val outcome = preflight(coordinator, address.trim())
                currentCoroutineContext().ensureActive()
                steps = outcome.steps
                resultText = outcome.error ?: UpdateSourceTexts.CHECKED
                draft = SourceDraft(address, if (outcome.error == null) DraftPhase.CHECKED else DraftPhase.IDLE)
            } catch (cancelled: kotlinx.coroutines.CancellationException) {
                steps = initialSteps()
                draft = SourceDraft(address)
                resultText = UpdateSourceTexts.CANCELLED
            } finally {
                checkJob = null
            }
        }
    }

    Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
        Text(UpdateSourceTexts.INTRO, style = MaterialTheme.typography.bodyMedium)
        OutlinedTextField(
            value = address,
            onValueChange = { value ->
                if (draft.phase == DraftPhase.CHECKING || draft.phase == DraftPhase.SAVING) return@OutlinedTextField
                draft = SourceDraft(value)
                // D16: inline validation while typing; an empty field stays without an error
                // (the Windows client shows «Введите адрес сайта.» immediately — see DECISIONS).
                inputError = inlineValidationError(value)
                resultText = UpdateSourceTexts.NOT_RUN
                ipWarning = false
                steps = initialSteps()
            },
            label = { Text("Адрес сайта") },
            supportingText = { Text(inputError ?: UpdateSourceTexts.HINT) },
            isError = inputError != null,
            singleLine = true,
            enabled = !running && !saving,
            keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Uri, imeAction = ImeAction.Done),
            keyboardActions = androidx.compose.foundation.text.KeyboardActions(onDone = { startCheck() }),
            modifier = Modifier.fillMaxWidth().semantics { contentDescription = "Адрес сайта обновлений" },
        )
        if (ipWarning) {
            Text("Для IP-адреса сертификат обычно действует недолго. Попросите владельца настроить домен.",
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant)
        }
        if (running) {
            Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                CircularProgressIndicator(Modifier.heightIn(min = 20.dp, max = 20.dp))
                Text("Проверяем источник…", style = MaterialTheme.typography.bodySmall)
                TextButton(onClick = {
                    // P2/P3: cancelling the preflight cancels the coroutine between steps; the
                    // blocking HttpURLConnection call of the current step cannot be aborted
                    // mid-request, so the UI reports the cancellation when the call returns.
                    // Nothing is saved either way and the previous source stays in force.
                    checkJob?.cancel()
                }) { Text("Отменить проверку") }
            }
        } else {
            Button(enabled = !saving, onClick = { startCheck() }) { Text("Проверить") }
        }
        Text("Проверка источника", style = MaterialTheme.typography.titleSmall)
        steps.forEach { step ->
            val marker = when (step.status) {
                PreflightStatus.DONE -> "✓"
                PreflightStatus.RUNNING -> "⟳"
                PreflightStatus.FAILED -> "!"
                PreflightStatus.WAITING -> "·"
            }
            val status = when (step.status) {
                PreflightStatus.RUNNING -> "проверяем…"
                PreflightStatus.DONE -> "готово"
                PreflightStatus.FAILED -> "ошибка"
                PreflightStatus.WAITING -> "ожидание"
            }
            Text("$marker ${step.title}: $status",
                style = MaterialTheme.typography.bodySmall,
                color = if (step.status == PreflightStatus.FAILED) MaterialTheme.colorScheme.error
                else MaterialTheme.colorScheme.onSurfaceVariant,
                modifier = Modifier.semantics {
                    contentDescription = "${step.title}: $status"
                    liveRegion = LiveRegionMode.Polite
                })
        }
        val resultIsError = resultText != UpdateSourceTexts.NOT_RUN &&
            resultText != UpdateSourceTexts.CHECKED && resultText != UpdateSourceTexts.CANCELLED
        Text(resultText, style = MaterialTheme.typography.bodyMedium,
            color = when {
                resultIsError -> MaterialTheme.colorScheme.error
                draft.canSave -> MaterialTheme.colorScheme.primary
                else -> MaterialTheme.colorScheme.onSurfaceVariant
            },
            modifier = Modifier.semantics {
                liveRegion = if (resultIsError) LiveRegionMode.Assertive else LiveRegionMode.Polite
            })
        Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            Button(enabled = draft.canSave, onClick = {
                if (!draft.canSave || draft.address != address) return@Button
                draft = SourceDraft(address, DraftPhase.SAVING)
                scope.launch {
                    val result = coordinator.saveSiteSource(address.trim())
                    currentCoroutineContext().ensureActive()
                    if (result.saved) {
                        onSaved()
                    } else {
                        draft = SourceDraft(address, DraftPhase.CHECKED)
                        resultText = result.failureMessage()
                    }
                }
            }) { Text(if (saving) "Сохранение…" else "Сохранить") }
            TextButton(enabled = !saving, onClick = onBack) { Text("Отмена") }
        }
    }
}

private fun initialSteps(): List<PreflightStep> = listOf(
    PreflightStep("Защищённое соединение (HTTPS)", PreflightStatus.WAITING),
    PreflightStep("Манифест обновлений", PreflightStatus.WAITING),
    PreflightStep("Подпись обновления", PreflightStatus.WAITING),
    PreflightStep("Канал и время публикации", PreflightStatus.WAITING),
    PreflightStep("Файл обновления", PreflightStatus.WAITING),
)

private class PreflightOutcome(val steps: List<PreflightStep>, val error: String?)

/** Five mandatory preflight steps; nothing is downloaded and nothing is saved here. */
private suspend fun preflight(coordinator: UpdateCoordinator, originInput: String): PreflightOutcome {
    val steps = initialSteps().toMutableList()
    fun set(index: Int, status: PreflightStatus) {
        // D12: future steps stay «ожидание»; only the steps actually reached report a status.
        steps[index] = steps[index].copy(status = status)
    }
    val origin = UpdateOrigin.normalizeOrNull(originInput)
        ?: return PreflightOutcome(steps, UpdateSourceTexts.ORIGIN_LOCAL)

    // Step 1-2: TLS connection and the fixed v2 manifest path.
    set(0, PreflightStatus.RUNNING)
    val bytes = try {
        UpdateNetwork.fetchManifestAsync(origin)
    } catch (failure: UpdateException) {
        if (failure.code == UpdateCodes.NO_MANIFEST) {
            // D13: 404/410 is «нет данных», not an HTTPS failure: the connection worked and
            // «Манифест обновлений» is the step that failed.
            set(0, PreflightStatus.DONE)
            set(1, PreflightStatus.FAILED)
            return PreflightOutcome(steps, UpdateSourceTexts.NO_MANIFEST_STEP)
        }
        set(0, PreflightStatus.FAILED)
        return PreflightOutcome(steps, when {
            failure.code == UpdateCodes.TLS -> UpdateSourceTexts.TLS
            failure.httpStatus == HttpURLConnection.HTTP_UNAVAILABLE -> UpdateSourceTexts.SOURCE_BUSY
            else -> UpdateSourceTexts.UNREACHABLE
        })
    }
    set(0, PreflightStatus.DONE)
    set(1, PreflightStatus.DONE)

    // Step 3: envelope, signature, canonical form and the closed schema.
    set(2, PreflightStatus.RUNNING)
    val verifier = UpdateVerifier(origin = origin)
    val authentic = try {
        verifier.verifyAuthentic(bytes, Instant.now().epochSecond)
    } catch (failure: UpdateException) {
        val signatureFailure = failure.code in manifestSignatureCodes
        set(2, if (signatureFailure) PreflightStatus.FAILED else PreflightStatus.DONE)
        if (!signatureFailure) set(3, PreflightStatus.FAILED)
        return PreflightOutcome(steps, if (signatureFailure) UpdateSourceTexts.SIGNATURE else when (failure.code) {
            UpdateCodes.CHANNEL -> UpdateSourceTexts.CHANNEL
            else -> UpdateSourceTexts.WINDOW
        })
    }
    set(2, PreflightStatus.DONE)

    // Step 4: sequence must not roll back, must not reuse a sequence with different bytes,
    // and the revocation state must not regress (DESIGNER §7.3).
    set(3, PreflightStatus.RUNNING)
    val stored = runCatching { coordinator.readStoredState() }.getOrNull()
    val policyError = UpdateSourcePreflightPolicy.evaluate(
        manifestSequence = authentic.payload.sequence,
        manifestSha256 = authentic.manifestSha256,
        revoked = authentic.payload.revoked,
        signatureKeyIds = authentic.signerKeyIds,
        revokedKeys = stored?.revokedKeys ?: emptySet(),
        revocationSequence = authentic.payload.revocationSequence,
        stored = stored,
    )
    if (policyError != null) {
        set(3, PreflightStatus.FAILED)
        return PreflightOutcome(steps, policyError)
    }
    set(3, PreflightStatus.DONE)

    // Step 5: the platform block exists and the artifact answers with the manifest size.
    set(4, PreflightStatus.RUNNING)
    val release = authentic.payload.android
        ?: return PreflightOutcome(steps.apply { set(4, PreflightStatus.FAILED) }, "На сайте нет обновлений для этой платформы.")
    val artifactUrl = origin + release.url
    val reachable = try {
        withContext(Dispatchers.IO) {
            val connection = URL(artifactUrl).openConnection() as HttpURLConnection
            connection.instanceFollowRedirects = false
            connection.requestMethod = "HEAD"
            connection.connectTimeout = 15_000
            connection.readTimeout = 15_000
            try {
                connection.responseCode == HttpURLConnection.HTTP_OK &&
                    (connection.contentLengthLong == -1L || connection.contentLengthLong == release.size)
            } finally {
                connection.disconnect()
            }
        }
    } catch (_: Exception) {
        false
    }
    if (!reachable) {
        set(4, PreflightStatus.FAILED)
        return PreflightOutcome(steps, "Файл обновления на сайте недоступен или не совпадает с подписанным манифестом.")
    }
    set(4, PreflightStatus.DONE)
    return PreflightOutcome(steps, null)
}

/** D16: inline error for a non-empty field; an empty field is not an error on Android. */
private fun inlineValidationError(value: String): String? =
    if (value.isBlank()) null else UpdateOrigin.validationError(value)

/**
 * Entry row in «Настройки» (DESIGNER §6.1): the same status model as the Windows entry.
 * D11: an 8 dp dot marks an available update; the text always carries the state as well.
 */
@Composable
internal fun UpdatesSettingsRow(coordinator: UpdateCoordinator, onOpen: () -> Unit) {
    var snapshot by remember(coordinator) { mutableStateOf<Pair<UpdateSource, UpdateCheckHistory>?>(null) }
    val state by coordinator.state.collectAsStateWithLifecycle()
    LaunchedEffect(coordinator, state.stage, state.checkId, state.checkOrigin) {
        snapshot = coordinator.sourceAndCheckHistory()
    }
    val history = snapshot?.let { (source, stored) -> state.checkHistory(source, stored) } ?: UpdateCheckHistory()
    val (detail, available) = updatesSettingsStatus(state, history)
    VariantRow("Обновления", detail, symbol = if (available) "●" else null, onClick = onOpen)
}

internal fun updatesSettingsStatus(state: UpdateUiState, history: UpdateCheckHistory): Pair<String, Boolean> {
    val record = history.completed
    val cancelled = state.manualCheckCancelled || history.cancelled ||
        record?.outcome == UpdateLastCheckRecord.OUTCOME_CANCELLED
    val available = state.stage != UpdateStage.CHECKING && !cancelled &&
        record?.isOfferAvailable(state.installedVersionName, state.installedVersionCode) == true
    val detail = when {
        state.stage == UpdateStage.CHECKING -> "Проверяем обновления…"
        cancelled -> UpdateSourceTexts.CANCELLED
        record == null -> "Проверка ещё не выполнялась"
        record.outcome in setOf(UpdateLastCheckRecord.OUTCOME_PAUSED, UpdateLastCheckRecord.OUTCOME_AVAILABLE, UpdateLastCheckRecord.OUTCOME_PARTIAL,
            UpdateLastCheckRecord.OUTCOME_GITHUB_WINDOW) ->
            lastResultText(record, state.installedVersionName, state.installedVersionCode)
                .trimEnd('.').ifEmpty { lastCheckText(record) }
        record.outcome == UpdateLastCheckRecord.OUTCOME_FAILED -> "Проверка не удалась · источник не изменён"
        else -> lastCheckText(record).replace("Проверено", "Обновлений нет · проверено")
    }
    return detail to available
}
