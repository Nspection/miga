package org.miga.android

import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.launch

@Composable
internal fun InvitationImportDialog(
    source: ImportInvitation, model: MigaViewModel, locked: Boolean,
    onClose: () -> Unit, onSaved: (Boolean) -> Unit, recovery: ContinuingInvitation? = null,
    onMirrorChange: ((String?) -> Unit)? = null,
) {
    var input by remember(source) { mutableStateOf(source) }
    var choice by remember(input.id) { mutableStateOf(recovery?.choice) }
    val directory by model.vpnDirectoryProfiles.collectAsState()
    var plan by remember(input) { mutableStateOf<InvitationPlan?>(null) }
    var choicesOpen by remember(input) { mutableStateOf(false) }
    var working by remember(input) { mutableStateOf(false) }
    var error by remember(input) { mutableStateOf<String?>(null) }
    var storageUnavailable by remember(input) { mutableStateOf(false) }
    var previewAttempt by remember(input) { mutableIntStateOf(0) }
    var uncertain by remember(input) { mutableStateOf(false) }
    var agreed by remember(input) { mutableStateOf(recovery?.effects) }
    val scope = rememberCoroutineScope()
    LaunchedEffect(input, choice, previewAttempt) {
        try {
            plan = model.prepareInvitation(input, choice)
        } catch (cancelled: CancellationException) { throw cancelled }
        catch (failure: AdministrationExclusionsUnavailable) {
            storageUnavailable = true
            error = failure.message
        }
        catch (failure: Exception) { error = failure.message ?: "Не удалось проверить приглашение." }
    }
    val current = plan
    val hasChoice = current == null || current.choices.isEmpty() || current.choices.any { it.id == choice }
    val continuing = recovery != null && current?.effects == agreed
    AlertDialog(
        onDismissRequest = { if (!working) onClose() },
        title = { Text(when {
            error != null && agreed != null -> "Незавершённый импорт"
            continuing -> "Продолжить импорт"
            current?.empty == true -> "Доступ уже добавлен"
            !hasChoice -> "Выберите профиль"
            else -> "Импорт приглашения"
        }) },
        text = {
            Column(Modifier.verticalScroll(rememberScrollState())) {
                when {
                    current == null -> Text(error ?: "Проверяем приглашение…")
                    current.empty -> Text("${input.name}\n${input.qr.address}")
                    else -> {
                        Text(current.description)
                        if (current.choices.isNotEmpty()) {
                            current.conflict?.let { Text(it) }
                            OutlinedButton({ choicesOpen = true }, Modifier.heightIn(min = 48.dp), enabled = !working) {
                                Text(current.choices.firstOrNull { it.id == choice }?.label ?: "Выбрать профиль")
                            }
                            DropdownMenu(choicesOpen, { choicesOpen = false }) {
                                current.choices.forEach { item ->
                                    DropdownMenuItem(text = { Text(item.label) }, onClick = {
                                        if (choice != item.id) {
                                            plan = null
                                            choice = item.id
                                        }
                                        choicesOpen = false
                                        error = null
                                    })
                                }
                            }
                        }
                        if (!input.qr.fixedRoute && (error != null || input.mirrorId != null || input.origin == InvitationOrigin.EXTERNAL || recovery != null))
                            MirrorPicker(current.before.vpnMirrorOptions(current.target?.id, input.qr.address,
                                current.admin, directory.identities, input.qr.publicKey),
                                input.mirrorId, enabled = !working && !uncertain) { id ->
                                if (onMirrorChange != null) onMirrorChange(id)
                                else input = input.copy(mirrorId = id, configureMirror = true)
                            }
                        if (working) Text("Сохраняем доступ…")
                        error?.let { Text(it, color = MaterialTheme.colorScheme.error) }
                    }
                }
            }
        },
        confirmButton = {
            if (uncertain) {
                TextButton({
                    scope.launch {
                        working = true
                        try {
                            model.closeInvitationRecovery(input.id)
                            onClose()
                        } catch (cancelled: CancellationException) { throw cancelled }
                        catch (failure: Exception) { error = failure.message ?: "Не удалось закрыть импорт." }
                        finally { working = false }
                    }
                }, Modifier.heightIn(min = 48.dp), enabled = !working) { Text("Закрыть импорт") }
            } else if (current == null && storageUnavailable) {
                TextButton({
                    error = null
                    storageUnavailable = false
                    previewAttempt++
                }, Modifier.heightIn(min = 48.dp)) { Text("Повторить") }
            } else if (current?.empty == true || current == null && error != null) {
                TextButton({
                    if (recovery == null || current == null) onClose()
                    else scope.launch {
                        working = true
                        try {
                            val latest = model.confirmInvitation(current, choice)
                            if (latest?.empty == true) onClose() else plan = latest
                        } catch (cancelled: CancellationException) { throw cancelled }
                        catch (failure: Exception) { error = failure.message ?: "Не удалось завершить импорт." }
                        finally { working = false }
                    }
                }, Modifier.heightIn(min = 48.dp), enabled = !working) { Text("Закрыть") }
            } else TextButton(enabled = current != null && hasChoice && !working && !locked && (input.qr.fixedRoute || input.mirrorId != ""),
                modifier = Modifier.heightIn(min = 48.dp), onClick = {
                    val confirmed = current ?: return@TextButton
                    agreed = confirmed.effects
                    working = true
                    error = null
                    scope.launch {
                        try {
                            val changed = model.confirmInvitation(confirmed, choice)
                            if (changed == null) onSaved(confirmed.deferredVpnReplacement) else {
                                plan = changed
                                agreed = null
                            }
                        } catch (cancelled: CancellationException) { throw cancelled }
                        catch (failure: UnconfirmedInvitationClaim) {
                            error = failure.message
                            uncertain = true
                        }
                        catch (failure: Exception) {
                            error = failure.message ?: "Не удалось сохранить приглашение."
                        } finally { working = false }
                    }
                }) { Text(if (error != null) "Повторить" else if (continuing) "Продолжить" else "Импортировать") }
        },
        dismissButton = {
            if (current?.empty != true && (current != null || error == null || storageUnavailable)) {
                TextButton(onClose, Modifier.heightIn(min = 48.dp), enabled = !working) {
                    Text(if (error != null && agreed != null) "Позже" else "Отмена")
                }
            }
        },
    )
}
