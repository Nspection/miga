package org.miga.android.update

import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.background
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.foundation.interaction.collectIsPressedAsState
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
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
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.semantics.clearAndSetSemantics
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.compose.LocalLifecycleOwner
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.compose.currentStateAsState
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive

/** Accessible names of the update card actions (MIGA-22 review 5). */
internal object UpdateNoticeTexts {
    const val CARD_LABEL = "Обновление MIGA"
    const val CLOSE_LABEL = "Закрыть карточку обновления"
    const val INSTALL_LABEL = "Установить обновление"
    const val LATER_LABEL = "Напомнить позже"
}

/** Layout constants that are part of the accessibility contract of the card. */
internal object UpdateNoticeDimensions {
    /** Minimum touch target of the × close button (review 5; Material 48 dp guidance). */
    const val CLOSE_TOUCH_TARGET_DP = 48
    const val ICON_TILE_DP = 31
    const val ICON_TILE_CORNER_DP = 7
    /** Delay between reminder-mark read attempts after a failed/corrupt read. */
    const val READ_RETRY_DELAY_MILLIS = 3_000L
}

/**
 * The confirm action of the in-app card (review 4). It closes the card, switches to the
 * standard Updates screen and only then hands this exact offer context to the coordinator,
 * so progress, permission, errors, cancel and retry are visible there with no manual search.
 * Kept as a plain function so the order and the forwarded context are covered by JVM tests.
 */
internal fun confirmUpdateFromCard(
    controller: UpdateNoticeController,
    offerKey: String,
    consent: UpdateConsent,
    onOpenUpdates: () -> Unit,
    confirmDownload: (String?, UpdateConsent) -> Unit,
) {
    controller.dismiss()
    onOpenUpdates()
    confirmDownload(offerKey, consent)
}

/** Accepted v2 mockup palette for the update card (light and dark). */
internal data class UpdateNoticeColors(
    val tint: Color,
    val line: Color,
    val tile: Color,
    val accent: Color,
)

/**
 * Colours of the two card actions from the accepted mockup's `.device.android` CSS:
 * the primary button uses `--accent`/`--on` and `--accent-hover` while pressed, the quiet
 * "Позже" uses `--accent` and `--select` as its pressed background. For Android light the
 * mockup overrides the generic light accent with #1674C5 and select with #E6F3FF.
 */
internal data class UpdateNoticeActionColors(
    val primaryBackground: Color,
    val primaryForeground: Color,
    val primaryPressed: Color,
    val quietForeground: Color,
    val quietPressedBackground: Color,
)

internal object UpdateNoticePalette {
    fun colors(dark: Boolean): UpdateNoticeColors = if (dark) UpdateNoticeColors(
        tint = Color(0xFF1A324A),
        line = Color(0xFF315578),
        tile = Color(0xFF203B53),
        accent = Color(0xFF69BAFF),
    ) else UpdateNoticeColors(
        tint = Color(0xFFEAF4FF),
        line = Color(0xFFC8DFF4),
        tile = Color(0xFFE6F3FF),
        accent = Color(0xFF1674C5),
    )

    fun actions(dark: Boolean): UpdateNoticeActionColors = if (dark) UpdateNoticeActionColors(
        primaryBackground = Color(0xFF69BAFF),
        primaryForeground = Color(0xFF102237),
        primaryPressed = Color(0xFF9ED5FF),
        quietForeground = Color(0xFF69BAFF),
        quietPressedBackground = Color(0xFF203B53),
    ) else UpdateNoticeActionColors(
        primaryBackground = Color(0xFF1674C5),
        primaryForeground = Color(0xFFFFFFFF),
        primaryPressed = Color(0xFF0B62AC),
        quietForeground = Color(0xFF1674C5),
        quietPressedBackground = Color(0xFFE6F3FF),
    )
}

/**
 * Texts of the install confirmation shared by the card and the standard "Обновления" screen
 * (UpdateSection.kt) so both confirmations agree with MIGA-22-v2.html:179, including the
 * warning that an active tunnel is stopped by the installation.
 */
internal object UpdateConfirmTexts {
    const val CACHED = "Пакет уже скачан."
    const val CLOSING = "MIGA закроется на время установки."
    const val TUNNEL = "Туннель отключится."
    const val KEEP = "Настройки, правила и списки сохранятся."
    const val CANCEL = "Отмена"

    fun title(versionName: String): String = "Обновить MIGA до $versionName?"

    fun confirmLabel(cached: Boolean): String = if (cached) "Установить" else "Скачать и установить"

    fun lines(sizeBytes: Long, tunnelActive: Boolean, cached: Boolean): List<String> = buildList {
        if (cached) {
            add(CACHED)
            add(CLOSING)
        } else {
            add("Файл ${UpdateTexts.megabytes(sizeBytes)}. $CLOSING")
        }
        if (tunnelActive) add(TUNNEL)
        add(KEEP)
    }
}

/**
 * The single install confirmation dialog used by the update card and by the standard
 * Updates screen. Only offer an action once the cache probe for this dialog completes.
 */
@Composable
internal fun UpdateInstallConfirmationDialog(
    versionName: String,
    sizeBytes: Long,
    tunnelActive: Boolean,
    coordinator: UpdateCoordinator,
    offerKey: String?,
    localArtifactReady: Boolean = false,
    onConfirm: (UpdateConsent) -> Unit,
    onDismiss: () -> Unit,
) {
    var result by remember(coordinator, offerKey) { mutableStateOf<Boolean?>(null) }
    LaunchedEffect(coordinator, offerKey) {
        // A local manifest has no network path. For a remote offer probe once per dialog.
        result = if (offerKey == null) localArtifactReady else coordinator.hasUsableCachedArtifact(offerKey)
    }
    val cached = result
    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text(UpdateConfirmTexts.title(versionName)) },
        text = {
            Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                if (cached == null) Text("Проверяем файл обновления…")
                else UpdateConfirmTexts.lines(sizeBytes, tunnelActive, cached).forEach { Text(it) }
            }
        },
        confirmButton = {
            if (cached != null) {
                val consent = if (cached || offerKey == null) UpdateConsent.INSTALL_ONLY else UpdateConsent.DOWNLOAD_AND_INSTALL
                TextButton(onClick = { onConfirm(consent) }) { Text(UpdateConfirmTexts.confirmLabel(cached)) }
            }
        },
        dismissButton = { TextButton(onClick = onDismiss) { Text(UpdateConfirmTexts.CANCEL) } },
    )
}

/**
 * The single update card rendered in the content flow below the current page heading
 * (MIGA-22 v2 accept: pageHead → noticeSlot → content, never a fixed overlay).
 *
 * The presentation state lives in [UpdateCoordinator.notice], which belongs to the long-lived
 * coordinator, so a page switch, background or configuration change does not forget an open
 * show or its confirmed in-memory mark. This composable only renders the card at the slot the
 * current page passes in, reads the persisted reminder mark, waits for real frames and asks
 * the coordinator to confirm the show once. From that confirmation on the DataStore write is
 * owned by the coordinator's long-lived scope, independent of this composable's effects.
 */
@Composable
internal fun UpdateOfferBanner(
    coordinator: UpdateCoordinator,
    dark: Boolean,
    tunnelActive: Boolean,
    pageAllowed: Boolean,
    onOpenUpdates: () -> Unit,
    modifier: Modifier = Modifier,
) {
    val controller = coordinator.notice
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

    // (1) The reminder mark must be read before anything can be admitted: a slow DataStore
    // read after a restart is not "no mark" (review 3). A failed/corrupt read is returned as
    // Failed (never thrown into this LaunchedEffect, so it cannot crash the main thread); it
    // also is not an empty history, so admission stays blocked and the read is retried with
    // a delay until a successful read happens. Manual update paths do not depend on it.
    LaunchedEffect(coordinator, controller.readComplete) {
        if (controller.readComplete) return@LaunchedEffect
        while (isActive && !controller.readComplete) {
            controller.onStoredMarkRead(coordinator.readLastShownMark(), System.currentTimeMillis())
            if (!controller.readComplete) delay(UpdateNoticeDimensions.READ_RETRY_DELAY_MILLIS)
        }
    }
    // (2) Returning to the foreground re-reads the persisted mark; a late newer mark cancels
    // only a not-yet-reserved show (the controller never hides an already-open one and
    // never lets an older/null observation undo a newer write).
    LaunchedEffect(resumed) {
        if (resumed) {
            controller.onStoredMarkObserved(coordinator.readLastShownMark(), System.currentTimeMillis())
        }
    }

    val activeOffer = offer
    val fresh = activeOffer?.isFreshAt(nowMs / 1000) == true
    val offerKey = if (fresh) activeOffer?.context?.key else null
    val eligible = offerKey != null && pageAllowed && resumed &&
        state.stage in setOf(UpdateStage.AVAILABLE, UpdateStage.CHECKING) && !state.busy

    LaunchedEffect(offerKey, eligible, controller.readComplete, controller.lastShownUtcMillis, nowMs) {
        controller.evaluate(offerKey, eligible, nowMs)
    }

    val pendingKey = controller.pendingKey
    LaunchedEffect(pendingKey, offerKey, eligible) {
        val key = pendingKey ?: return@LaunchedEffect
        if (!eligible || offerKey != key) return@LaunchedEffect
        withFrameNanos { }
        withFrameNanos { }
        val now = System.currentTimeMillis()
        // MIGA-22 D1: confirmNoticeShown synchronously commits openKey + lastShownUtcMillis
        // to memory (no suspension before that) and only then hands the DataStore write to
        // the coordinator's long-lived scope. Dismiss, background, navigation or install
        // confirmation may cancel THIS effect right after this line - the confirmed mark,
        // the write and the no-repeat guarantee stay.
        coordinator.confirmNoticeShown(key, eligible, now)
    }

    val visibleKey = controller.visibleKey
    val visibleOffer = activeOffer?.takeIf { eligible && visibleKey != null && it.context.key == visibleKey }
    if (visibleOffer != null) {
        val key = visibleOffer.context.key
        var confirm by remember(key) { mutableStateOf(false) }
        val dismiss = { controller.dismiss() }
        val palette = UpdateNoticePalette.colors(dark)
        val actions = UpdateNoticePalette.actions(dark)
        Surface(
            modifier = modifier.fillMaxWidth(),
            shape = RoundedCornerShape(13.dp),
            color = palette.tint,
            border = BorderStroke(1.dp, palette.line),
            shadowElevation = 0.dp,
        ) {
            Column(Modifier.padding(start = 10.dp, top = 8.dp, end = 8.dp, bottom = 7.dp)) {
                Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                    Box(
                        Modifier.size(UpdateNoticeDimensions.ICON_TILE_DP.dp)
                            .clip(RoundedCornerShape(UpdateNoticeDimensions.ICON_TILE_CORNER_DP.dp))
                            .background(palette.tile),
                        contentAlignment = Alignment.Center,
                    ) {
                        Text(
                            "↻",
                            color = palette.accent,
                            fontSize = 20.sp,
                            fontWeight = FontWeight.SemiBold,
                            modifier = Modifier.clearAndSetSemantics { },
                        )
                    }
                    Spacer(Modifier.size(9.dp))
                    Text(
                        "Доступна MIGA ${visibleOffer.versionName}",
                        modifier = Modifier.weight(1f),
                        style = MaterialTheme.typography.titleMedium.copy(fontWeight = FontWeight.SemiBold, fontSize = 15.sp),
                        maxLines = 2,
                        overflow = TextOverflow.Ellipsis,
                    )
                    IconButton(
                        onClick = dismiss,
                        modifier = Modifier.size(UpdateNoticeDimensions.CLOSE_TOUCH_TARGET_DP.dp).semantics {
                            contentDescription = UpdateNoticeTexts.CLOSE_LABEL
                        },
                    ) {
                        // The decorative glyph is hidden from accessibility; the button name is
                        // the clear contentDescription above, and the touch target is 48 dp.
                        Text(
                            "×",
                            style = MaterialTheme.typography.titleLarge,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                            modifier = Modifier.clearAndSetSemantics { },
                        )
                    }
                }
                Row(
                    Modifier.padding(start = 40.dp),
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(4.dp),
                ) {
                    // Colours of the actions themselves (review: only tint/glyph were checked
                    // before). The primary action uses the mockup's accent/on pair and the
                    // accent-hover fill while pressed; the quiet action uses accent text and
                    // the mockup's select fill while pressed.
                    val installInteraction = remember(key) { MutableInteractionSource() }
                    val installPressed by installInteraction.collectIsPressedAsState()
                    val laterInteraction = remember(key) { MutableInteractionSource() }
                    val laterPressed by laterInteraction.collectIsPressedAsState()
                    Button(
                        onClick = { confirm = true },
                        interactionSource = installInteraction,
                        colors = ButtonDefaults.buttonColors(
                            containerColor = if (installPressed) actions.primaryPressed else actions.primaryBackground,
                            contentColor = actions.primaryForeground,
                        ),
                        shape = RoundedCornerShape(18.dp),
                        contentPadding = PaddingValues(horizontal = 14.dp, vertical = 4.dp),
                    ) { Text("Установить") }
                    TextButton(
                        onClick = dismiss,
                        interactionSource = laterInteraction,
                        colors = ButtonDefaults.buttonColors(
                            containerColor = if (laterPressed) actions.quietPressedBackground else Color.Transparent,
                            contentColor = actions.quietForeground,
                        ),
                        modifier = Modifier.background(
                            if (laterPressed) actions.quietPressedBackground else Color.Transparent,
                            RoundedCornerShape(18.dp),
                        ),
                        contentPadding = PaddingValues(horizontal = 11.dp),
                    ) { Text("Позже") }
                }
            }
        }
        if (confirm) {
            UpdateInstallConfirmationDialog(
                versionName = visibleOffer.versionName,
                sizeBytes = visibleOffer.artifactSize,
                tunnelActive = tunnelActive,
                coordinator = coordinator,
                offerKey = key,
                onConfirm = { consent ->
                    confirm = false
                    // Consent belongs to this exact offer context; the coordinator refuses it
                    // if the source/version/manifest/artifact context changed in between.
                    // The card is only the entry point: the standard Updates screen opens
                    // before the download state is published (MIGA-22 v2:231–236).
                    confirmUpdateFromCard(controller, key, consent, onOpenUpdates, coordinator::confirmDownload)
                },
                onDismiss = { confirm = false },
            )
        }
    }
}
