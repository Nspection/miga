package org.miga.android.update

import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableLongStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.runtime.withFrameNanos
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.zIndex
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.compose.currentStateAsState
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.compose.LocalLifecycleOwner
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive

/**
 * The single non-modal update card above the current section (MIGA-22 B1–B3). It exists only
 * while the activity is RESUMED, the verified offer belongs to the current context, no
 * operation/permission/system installer is active, and the installation-wide 24 h reminder
 * interval has elapsed. The presentation timestamp is reserved on the UI coroutine after the
 * card has entered a real Compose frame; a hidden/background detection reserves nothing.
 */
@Composable
internal fun UpdateOfferBanner(coordinator: UpdateCoordinator, pageAllowed: Boolean, modifier: Modifier = Modifier) {
    val offer by coordinator.offer.collectAsStateWithLifecycle()
    val state by coordinator.state.collectAsStateWithLifecycle()
    val lifecycleState = LocalLifecycleOwner.current.lifecycle.currentStateAsState()
    val resumed = lifecycleState.value == Lifecycle.State.RESUMED
    var nowMs by remember { mutableLongStateOf(System.currentTimeMillis()) }
    LaunchedEffect(Unit) {
        while (isActive) {
            nowMs = System.currentTimeMillis()
            delay(500)
        }
    }
    var lastShown by remember { mutableStateOf<Long?>(null) }
    LaunchedEffect(offer?.context?.key) { lastShown = coordinator.lastShownAtUtcMillis() }
    LaunchedEffect(resumed) { if (resumed) lastShown = coordinator.lastShownAtUtcMillis() }

    val activeOffer = offer
    val fresh = activeOffer?.isFreshAt(nowMs / 1000) == true
    val contextAllowed = activeOffer != null && fresh && pageAllowed && resumed &&
        state.stage in setOf(UpdateStage.AVAILABLE, UpdateStage.CHECKING)
    val due = UpdateReminderRules.isDue(nowMs, lastShown)
    var shownOffer by remember { mutableStateOf<UpdateOffer?>(null) }
    var reservedKey by remember { mutableStateOf<String?>(null) }
    val visible = contextAllowed && activeOffer != null &&
        shownOffer?.context?.key == activeOffer?.context?.key

    // A request to start showing: set the card state first, then wait for real frames before
    // reserving the timestamp. Keys change cancels a pending reservation safely.
    LaunchedEffect(activeOffer?.context?.key, contextAllowed, due) {
        val target = activeOffer ?: return@LaunchedEffect
        if (!contextAllowed || !due) return@LaunchedEffect
        if (shownOffer?.context?.key != target.context.key) shownOffer = target
        if (reservedKey == target.context.key) return@LaunchedEffect
        withFrameNanos { }
        withFrameNanos { }
        val now = System.currentTimeMillis()
        if (coordinator.reserveNotificationShown(target.context.key, now)) {
            lastShown = now
            reservedKey = target.context.key
        } else {
            // Do not keep retrying a reservation that lost the race; pick up a persisted mark.
            lastShown = coordinator.lastShownAtUtcMillis()
        }
    }

    if (visible && activeOffer != null) {
        var confirm by remember(activeOffer.context.key) { mutableStateOf(false) }
        val dismiss = {
            shownOffer = null
            reservedKey = null
            // Once the card leaves this presentation, the same offer may only return after
            // the 24 h installation-wide limit.
        }
        Surface(
            modifier = modifier.fillMaxWidth().zIndex(3f),
            shape = RoundedCornerShape(13.dp),
            color = MaterialTheme.colorScheme.surface,
            border = BorderStroke(1.dp, MaterialTheme.colorScheme.outlineVariant),
            shadowElevation = 0.dp,
        ) {
            Column(Modifier.padding(start = 10.dp, top = 8.dp, end = 8.dp, bottom = 7.dp)) {
                Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                    Text("↻", color = MaterialTheme.colorScheme.primary, fontSize = 19.sp)
                    Spacer(Modifier.size(8.dp))
                    Text(
                        "Доступна MIGA ${activeOffer.versionName}",
                        modifier = Modifier.weight(1f),
                        style = MaterialTheme.typography.titleSmall.copy(fontWeight = FontWeight.SemiBold),
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis,
                    )
                    IconButton(onClick = dismiss, modifier = Modifier.size(32.dp)) {
                        Text("×", style = MaterialTheme.typography.titleMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
                    }
                }
                Row(
                    Modifier.padding(start = 27.dp),
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(4.dp),
                ) {
                    Button(
                        onClick = { confirm = true },
                        shape = RoundedCornerShape(18.dp),
                        contentPadding = androidx.compose.foundation.layout.PaddingValues(horizontal = 14.dp, vertical = 4.dp),
                    ) { Text("Установить") }
                    TextButton(onClick = dismiss, contentPadding = androidx.compose.foundation.layout.PaddingValues(horizontal = 11.dp)) {
                        Text("Позже")
                    }
                }
            }
        }
        if (confirm) {
            AlertDialog(
                onDismissRequest = { confirm = false },
                title = { Text("Обновить MIGA до ${activeOffer.versionName}?") },
                text = {
                    Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                        Text("Файл ${UpdateTexts.megabytes(activeOffer.artifactSize)}. MIGA закроется на время установки.")
                        Text("Настройки, правила и списки сохранятся.")
                    }
                },
                confirmButton = {
                    TextButton(onClick = {
                        confirm = false
                        // Consent belongs to this exact offer context; the coordinator refuses
                        // it if the source/version/manifest/artifact context changed in between.
                        shownOffer = null
                        reservedKey = null
                        coordinator.confirmDownload(activeOffer.context.key)
                    }) { Text("Скачать и установить") }
                },
                dismissButton = { TextButton(onClick = { confirm = false }) { Text("Отмена") } },
            )
        }
    }
}
