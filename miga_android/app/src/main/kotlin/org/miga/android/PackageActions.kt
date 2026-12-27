package org.miga.android

import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.content.pm.PackageManager
import android.graphics.Bitmap
import android.os.PersistableBundle
import androidx.compose.foundation.Image
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.ui.text.input.KeyboardType
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.runtime.saveable.LocalSaveableStateRegistry
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.FilterQuality
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.unit.dp
import com.google.zxing.BarcodeFormat
import com.google.zxing.qrcode.QRCodeWriter
import com.journeyapps.barcodescanner.ScanContract
import com.journeyapps.barcodescanner.ScanOptions
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

private class SharedAccess(val invitation: String) {
    val qr = runCatching { invitationQrBitmap(invitation) }.getOrNull()
}

internal fun copyInvitationToClipboard(context: Context, invitation: String) {
    val clip = ClipData.newPlainText("MIGA", invitation)
    clip.description.extras = PersistableBundle().apply {
        putBoolean("android.content.extra.IS_SENSITIVE", true)
    }
    checkNotNull(context.getSystemService(ClipboardManager::class.java)).setPrimaryClip(clip)
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
internal fun PackageActions(saved: SavedSettings, locked: Boolean, model: MigaViewModel,
    adding: Boolean = false, replacing: ServerProfile? = null, sharing: ServerProfile? = null,
    importingAdmin: Boolean = false,
    issuedInvitation: String? = null, issuedForAdmin: Boolean = false,
    router: RouterExport? = null, coordinator: RouterCoordinator? = null, controller: ProfileAdministration? = null,
    externalFile: android.net.Uri? = null, onNewServer: ((String?) -> Unit)? = null,
    onFinish: () -> Unit = {}, onFileConsumed: () -> Unit = {}) {
    val context = LocalContext.current
    val resolver = context.contentResolver
    val scope = rememberCoroutineScope()
    var message by remember { mutableStateOf("") }
    var tab by remember { mutableIntStateOf(0) }
    var busy by remember { mutableStateOf(false) }
    var pack by remember { mutableStateOf<UserPackage?>(null) }
    var invitation by remember { mutableStateOf<ImportInvitation?>(null) }
    val directory by model.vpnDirectoryProfiles.collectAsState()
    val existingMirror = replacing?.mirrorId(importingAdmin)
    var mirrorId by rememberSaveable(replacing?.id, importingAdmin, existingMirror) { mutableStateOf(existingMirror) }
    val origin = when {
        replacing != null -> InvitationOrigin.REPLACEMENT
        importingAdmin -> InvitationOrigin.ADMINISTRATION
        adding -> InvitationOrigin.MY_SERVERS
        else -> InvitationOrigin.EXCHANGE
    }
    var pastedInput by remember(importingAdmin, replacing?.id) { mutableStateOf<String?>(null) }
    var pasteError by remember { mutableStateOf("") }
    fun enterText(value: String) {
        val tooLong = value.length > UserPackageCodec.MAX_BYTES
        pastedInput = if (tooLong) "" else value
        pasteError = if (tooLong) "Текст больше 1 МиБ. Вставьте одно приглашение целиком." else ""
    }
    fun openText() {
        pack = null
        message = ""
        enterText("")
    }
    var accessQr by remember { mutableStateOf<SharedAccess?>(null) }
    val theme by model.theme.collectAsState()
    fun finishAccess() {
        if (coordinator != null) {
            if (busy) return
            busy = true
            scope.launch {
                try { coordinator.finish(); onFinish() }
                catch (e: CancellationException) { throw e }
                catch (_: Exception) { router?.message = "Не удалось завершить сверку. Повторите закрытие." }
                finally { busy = false }
            }
        } else {
            accessQr = null
            onFinish()
        }
    }
    fun closeAccess() {
        if (busy || router?.busy == true || router?.picker != null) return
        when {
            router?.closing == true -> router.closing = false
            router?.config != null && !router.saved -> { router.hide(); router.closing = true }
            else -> finishAccess()
        }
    }
    fun showAccess(profile: ServerProfile) {
        scope.launch {
            busy = true
            try {
                accessQr = withContext(Dispatchers.IO) {
                    val invitation = model.exportInvitation(profile.id, profile.secretRef.takeIf { profile.hiddenFromRoutes })
                    SharedAccess(invitation)
                }
                message = ""
            } catch (ex: CancellationException) { throw ex }
            catch (ex: BoundInvitation) { message = ex.message.orEmpty() }
            catch (_: Exception) { message = "Не удалось показать QR текущего доступа" }
            finally { busy = false }
        }
    }
    LaunchedEffect(issuedInvitation) {
        if (issuedInvitation != null) {
            try {
                accessQr = withContext(Dispatchers.Default) {
                    SharedAccess(issuedInvitation)
                }
            } catch (e: CancellationException) { throw e }
            catch (_: Exception) { message = "Не удалось показать QR. Скопируйте приглашение текстом." }
        }
    }
    LaunchedEffect(sharing?.id) { sharing?.let(::showAccess) }
    var imageOwner by rememberSaveable { mutableStateOf<String?>(null) }
    var packageOwner by rememberSaveable { mutableStateOf<String?>(null) }
    fun fingerprint(value: String) = java.util.Base64.getEncoder().encodeToString(
        java.security.MessageDigest.getInstance("SHA-256").digest(value.encodeToByteArray()))
    val saveQr = rememberLauncherForActivityResult(ActivityResultContracts.CreateDocument("image/png")) { uri ->
        val image = accessQr?.takeIf { imageOwner == fingerprint(it.invitation) }?.qr
        imageOwner = null
        if (uri != null && image == null) message = "Откройте QR ещё раз, чтобы сохранить изображение"
        if (uri != null && image != null) scope.launch {
            busy = true
            try {
                withContext(Dispatchers.IO) {
                    requireNotNull(resolver.openOutputStream(uri, "wt")).use {
                        check(image.compress(Bitmap.CompressFormat.PNG, 100, it))
                    }
                }
                message = "Изображение QR сохранено"
            } catch (ex: CancellationException) { throw ex }
            catch (_: Exception) { message = "Не удалось сохранить изображение QR" }
            finally { busy = false }
        }
    }
    val save = rememberLauncherForActivityResult(ActivityResultContracts.CreateDocument("application/octet-stream")) { uri ->
        val bytes = model.pendingPackageExport?.takeIf { data ->
            packageOwner == fingerprint(data.decodeToString()) &&
                (sharing == null && issuedInvitation == null || (issuedInvitation ?: accessQr?.invitation)?.let(::fingerprint) == packageOwner)
        }
        packageOwner = null
        model.pendingPackageExport = null
        if (uri != null && bytes == null) message = "Повторите экспорт после перезапуска приложения"
        if (uri != null && bytes != null) scope.launch {
            busy = true
            try {
                withContext(Dispatchers.IO) { requireNotNull(resolver.openOutputStream(uri, "wt")).use { it.write(bytes) } }
                message = "Пакет сохранён"
            } catch (ex: CancellationException) { throw ex }
            catch (_: Exception) { message = "Не удалось записать файл целиком. Повторите экспорт." }
            finally { busy = false }
        }
    }
    suspend fun recognize(text: String, qr: Boolean = false, source: InvitationOrigin = origin) {
        require(!qr || protocols.recognizes(text))
        val incoming = withContext(Dispatchers.IO) { UserPackageCodec.parse(text) }
        val personal = incoming.personalInvitation
        if (personal != null) {
            pack = null
            invitation = ImportInvitation(personal.name, parseServerQr(checkNotNull(personal.invitation)), source,
                replacing?.id.takeIf { source == InvitationOrigin.REPLACEMENT }, mirrorId,
                administrationMirror = importingAdmin, configureMirror = adding && (mirrorId != null || replacing != null))
        } else {
            invitation = null
            pack = incoming
        }
        message = ""
    }
    suspend fun read(uri: android.net.Uri, source: InvitationOrigin = origin) {
        pack = null
        invitation = null
        busy = true
        try {
            val (text, image) = withContext(Dispatchers.IO) {
                require(uri.scheme == "content")
                requireNotNull(resolver.openInputStream(uri)).buffered().use { stream ->
                    val isImage = resolver.getType(uri)?.startsWith("image/") == true || hasQrImageHeader(stream)
                    if (isImage) readInvitationQrImage(stream).trim() to true
                    else UserPackageCodec.readText(stream) to false
                }
            }
            recognize(text, qr = image, source = source)
        } catch (ex: CancellationException) { throw ex }
        catch (_: com.google.zxing.ReaderException) { message = "На изображении не найден QR-код MIGA." }
        catch (_: Exception) { message = "Не удалось распознать данные MIGA. Проверьте содержимое файла." }
        finally { busy = false }
    }
    fun showCameraProblem(text: String) {
        message = text
    }
    fun readQr(decode: suspend () -> String) {
        scope.launch {
            busy = true
            try {
                recognize(withContext(Dispatchers.IO) { decode() }.trim(), qr = true)
            } catch (ex: CancellationException) { throw ex }
            catch (_: Exception) { showCameraProblem("QR-код VPN-приглашения не распознан.") }
            finally { busy = false }
        }
    }
    val camera = rememberLauncherForActivityResult(ScanContract()) { result ->
        val text = result.contents
        if (text != null) readQr { text }
        else showCameraProblem("Камера не считала код. Можно открыть изображение.")
    }
    val cameraUnavailable = "Камера недоступна. Используйте файл, текст или изображение QR."
    val permission = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { granted ->
        if (!granted) showCameraProblem(cameraUnavailable)
        else try {
            camera.launch(ScanOptions().setDesiredBarcodeFormats(ScanOptions.QR_CODE)
                .setBeepEnabled(false).setOrientationLocked(false))
        } catch (_: android.content.ActivityNotFoundException) {
            showCameraProblem(cameraUnavailable)
        } catch (_: SecurityException) {
            showCameraProblem(cameraUnavailable)
        }
    }
    fun scanFromCamera() {
        message = ""
        if (!context.packageManager.hasSystemFeature(PackageManager.FEATURE_CAMERA_ANY))
            showCameraProblem(cameraUnavailable)
        else permission.launch(android.Manifest.permission.CAMERA)
    }
    val qrImage = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocument()) { uri ->
        if (uri != null) readQr { readInvitationQrImage(resolver, uri) }
    }
    fun saveSettings(outgoing: UserPackage, access: ServerProfile?) {
        scope.launch {
            busy = true
            try {
                model.pendingPackageExport = withContext(Dispatchers.IO) {
                    val selected = if (access == null) outgoing else model.includeAccess(outgoing, access)
                    UserPackageCodec.encode(selected).also { UserPackageCodec.read(it.inputStream()) }
                }
                packageOwner = fingerprint(checkNotNull(model.pendingPackageExport).decodeToString())
                save.launch("miga-user.miga")
            } catch (ex: CancellationException) { throw ex }
            catch (ex: Exception) {
                model.pendingPackageExport = null
                message = (ex as? BoundInvitation)?.message ?: "Не удалось подготовить выбранные данные"
            }
            finally { busy = false }
        }
    }
    val open = rememberLauncherForActivityResult(OpenMigaDocument()) { uri ->
        if (uri != null) scope.launch { read(uri) }
    }
    LaunchedEffect(externalFile) {
        if (externalFile != null) {
            read(externalFile, InvitationOrigin.EXTERNAL)
            onFileConsumed()
        }
    }
    if (sharing != null || issuedInvitation != null || router != null) {
        if (router == null && !busy && accessQr == null && message.isNotEmpty()) AlertDialog(onDismissRequest = ::closeAccess,
            title = { Text("Поделиться доступом") }, text = { Text(message) },
            dismissButton = { if (issuedInvitation != null) TextButton({ copyInvitationToClipboard(context, issuedInvitation) }) { Text("Скопировать") } },
            confirmButton = { TextButton(::closeAccess) { Text("Закрыть") } })
    } else if (adding) {
        val action = Modifier.fillMaxWidth()
        val enabled = !busy && !locked
        VpsPanel {
            val kind = if (importingAdmin) "Администратор" else "VPN"
            VpsTitle(if (replacing == null) kind else "Замена · $kind")
            VpsButton({ open.launch(arrayOf("*/*")) }, enabled, action) { Text("Открыть файл") }
            VpsButton(::openText, enabled, action) { Text("Ввести текст") }
            VpsButton(::scanFromCamera, enabled, action) { Text("Сканировать QR") }
            VpsButton({ message = ""; qrImage.launch(arrayOf("image/*")) }, enabled, action) {
                Text("Выбрать изображение QR")
            }
        }
        if (onNewServer != null) VpsButton({
            if (mirrorId == "") message = "Выберите зеркало." else onNewServer(mirrorId)
        }, enabled, action) { Text("Новый сервер") }
        if (replacing?.pinned != true && replacing?.awg != true) MirrorPicker(saved.vpnMirrorOptions(replacing?.id, replacing?.address, importingAdmin, directory.identities),
            mirrorId, enabled = enabled) {
            mirrorId = it
            message = ""
        }
        if (replacing != null && existingMirror != mirrorId) VpsButton({
            busy = true
            scope.launch {
                try {
                    model.saveProfileMirror(replacing, mirrorId, importingAdmin)
                    onFinish()
                } catch (cancelled: CancellationException) { throw cancelled }
                catch (error: Exception) { message = error.message ?: "Не удалось сохранить зеркало." }
                finally { busy = false }
            }
        }, enabled && mirrorId != "", action) { Text("Сохранить") }
    } else {
        PrimaryTabRow(selectedTabIndex = tab, indicator = {
            TabRowDefaults.PrimaryIndicator(Modifier.tabIndicatorOffset(tab, matchContentSize = true),
                color = MaterialTheme.colorScheme.primary)
        }) {
            Tab(tab == 0, { tab = 0; message = "" }, text = { Text("Импорт") })
            Tab(tab == 1, { tab = 1; message = "" }, text = { Text("Экспорт") })
        }
        if (tab == 0) {
            Button(onClick = { open.launch(arrayOf("*/*")) }, enabled = !busy && !locked) { Text("Выбрать файл…") }
            OutlinedButton(onClick = ::openText, enabled = !busy && !locked) { Text("Ввести текст") }
            PortUpdateImport(model, local = true, locked = busy || locked)
        } else {
            val plan = remember(saved) { RoutePlan(saved) }
            if (plan.conflicts.isNotEmpty()) Text("Перед экспортом устраните конфликты маршрутов.", color = MaterialTheme.colorScheme.error)
            if (plan.sections.isNotEmpty() || saved.library.decisions.isNotEmpty())
                Text("Выбор серверов для пересечений хранится только на этом устройстве. В miga-user войдут рабочие правила. При импорте пересечения нужно будет проверить заново.")
            if (plan.ips.any { ':' in it.expression } || saved.library.dormantIpv6.isNotEmpty())
                Text("IPv6 не войдут в совместимый файл miga-user. Исходные правила останутся на устройстве.")
            if (saved.library.lists.isNotEmpty() || model.routing.collectAsState().value.draft.routing != null)
                Text("В файл попадут только выбранные правила текущего режима. Сами списки и второй набор правил останутся на устройстве.")
            val available = remember(saved, theme) { saved.exportablePackage(theme) }
            var selection by remember(available) { mutableStateOf(available.allSelected()) }
            ExchangeOptions(available, selection, !busy && !locked) { selection = it }
            val outgoing = available.select(selection)
            var access by remember(saved, selection.servers) { mutableStateOf<ServerProfile?>(null) }
            var confirmAccess by remember(outgoing, access) { mutableStateOf(false) }
            val eligible = saved.vpnProfiles.filter { it.id in selection.servers && !it.hiddenFromRoutes }
            if (eligible.isNotEmpty()) {
                Text("Копия доступа · по умолчанию ключи не передаются")
                eligible.forEach { profile ->
                    Option(profile.name, access == profile, !busy && !locked) { checked ->
                        access = if (checked) profile else null
                    }
                }
                if (access != null) Text("В файл попадёт одно действующее приглашение. Получатель сможет использовать этот доступ.")
            }
            if (confirmAccess) AlertDialog(onDismissRequest = { confirmAccess = false },
                title = { Text("Передать доступ «" + access?.name.orEmpty() + "»?") },
                text = { Text("Сохраните файл в защищённом месте. Это копия существующего доступа с теми же правами.") },
                confirmButton = { TextButton({ confirmAccess = false; saveSettings(outgoing, access) },
                    enabled = !busy && !locked && access != null) { Text("Сохранить с доступом") } },
                dismissButton = { TextButton({ confirmAccess = false }) { Text("Отмена") } })
            val v1 = outgoing.servers.isNotEmpty() && outgoing.servers.none { it.routesOnly || it.first < 1024 }
            Text(if (v1 && outgoing.settings == null) "Формат miga-user 1 · Совместим с прежними версиями"
                else "Формат miga-user 2 · Для старых версий выберите серверы с портами от 1024 вместе с их правилами и снимите настройки.")
            Button(onClick = { if (access == null) saveSettings(outgoing, null) else confirmAccess = true },
                enabled = plan.conflicts.isEmpty() && !selection.isEmpty && !busy && !locked) { Text("Выгрузить") }
        }
    }

    pastedInput?.let { text ->
        AlertDialog(onDismissRequest = { if (!busy) pastedInput = null },
            shape = androidx.compose.foundation.shape.RoundedCornerShape(12.dp),
            containerColor = MaterialTheme.colorScheme.surface,
            title = { VpsTitle("Ввести текст") },
            text = { Column(Modifier.verticalScroll(rememberScrollState())) {
                // Keep the invitation out of Compose's saved text-field state.
                CompositionLocalProvider(LocalSaveableStateRegistry provides null) {
                    OutlinedTextField(text, ::enterText, enabled = !busy,
                        label = { Text("Текст приглашения") }, minLines = 3, maxLines = 5,
                        keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Password, autoCorrectEnabled = false),
                        visualTransformation = PasswordVisualTransformation(), modifier = Modifier.fillMaxWidth())
                }
                TextButton(onClick = {
                    val clipboard = context.getSystemService(ClipboardManager::class.java)
                    val value = clipboard.primaryClip?.takeIf { it.itemCount > 0 }?.getItemAt(0)?.text?.toString()
                    if (value.isNullOrBlank()) pasteError = "В буфере обмена нет текста"
                    else enterText(value)
                }, enabled = !busy) { Text("Вставить из буфера") }
                if (pasteError.isNotEmpty()) Text(pasteError, color = MaterialTheme.colorScheme.error)
            } },
            confirmButton = { TextButton(enabled = !busy && !locked && text.isNotBlank(), onClick = {
                busy = true
                scope.launch {
                    try {
                        val input = withContext(Dispatchers.Default) { UserPackageCodec.readEnteredText(text) }
                        recognize(input)
                        pastedInput = null
                    } catch (ex: CancellationException) { throw ex }
                    catch (_: Exception) { pasteError = "Не удалось распознать данные MIGA. Проверьте текст приглашения." }
                    finally { busy = false }
                }
            }) { Text("Продолжить") } },
            dismissButton = { TextButton(enabled = !busy, onClick = { pastedInput = null }) { Text("Отмена") } })
    }
    if (accessQr != null || router != null) {
        val shared = accessQr
        AlertDialog(onDismissRequest = { if (!busy) closeAccess() },
            properties = androidx.compose.ui.window.DialogProperties(
                securePolicy = androidx.compose.ui.window.SecureFlagPolicy.SecureOn),
            title = { Row(verticalAlignment = Alignment.CenterVertically) {
                Text(if (router == null) "Поделиться доступом" else "Приглашение", Modifier.weight(1f))
                IconButton(::closeAccess) { Text("×") }
            } },
            text = { Column(Modifier.verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                if (router != null) {
                    if (issuedInvitation != null && !router.closing) SingleChoiceSegmentedButtonRow(Modifier.fillMaxWidth()) {
                        listOf("MIGA", "AmneziaWG").forEachIndexed { index, label ->
                            SegmentedButton(index == (if (router.selected) 1 else 0), {
                                router.hide()
                                router.selected = index == 1
                            }, SegmentedButtonDefaults.itemShape(index, 2), Modifier.heightIn(min = 48.dp),
                                enabled = router.picker == null, icon = {}) { Text(label) }
                        }
                    }
                    RouterPane(router, checkNotNull(coordinator), checkNotNull(controller), ::finishAccess)
                    if (router.selected || router.closing) return@Column
                }
                if (shared == null) return@Column
                if (shared.qr == null) Text("QR недоступен. Используйте текст или файл.")
                else Image(shared.qr.asImageBitmap(), "QR-код приглашения",
                    modifier = Modifier.fillMaxWidth().aspectRatio(1f), filterQuality = FilterQuality.None)
                if (issuedInvitation == null) Text("Копия использует тот же лимит подключений и действует до отзыва общего доступа.")
                else Text(if (issuedForAdmin) "Одноразовое приглашение администратора. Доступ получит первое устройство, которое его активирует." else "Выдано приглашение для VPN.")
                if (message.isNotEmpty()) Text(message)
                TextButton(enabled = !busy, onClick = {
                    message = try { copyInvitationToClipboard(context, shared.invitation); "Приглашение скопировано" }
                    catch (_: Exception) { "Буфер недоступен." }
                }) { Text("Копировать текст") }
                TextButton(enabled = !busy, onClick = {
                    model.pendingPackageExport = shared.invitation.encodeToByteArray()
                    packageOwner = fingerprint(shared.invitation)
                    save.launch("miga-vpn.miga")
                }) { Text("Сохранить файл .miga") }
                TextButton(enabled = !busy && shared.qr != null, onClick = { imageOwner = fingerprint(shared.invitation); saveQr.launch("miga-vpn-qr.png") }) {
                    Text("Сохранить изображение")
                }
                TextButton(enabled = !busy, onClick = {
                    val intent = android.content.Intent(android.content.Intent.ACTION_SEND).apply {
                        type = "text/plain"
                        putExtra(android.content.Intent.EXTRA_TEXT, shared.invitation)
                    }
                    try { context.startActivity(android.content.Intent.createChooser(intent, "Отправить приглашение")) }
                    catch (_: android.content.ActivityNotFoundException) { message = "Нет приложения для отправки" }
                }) { Text("Отправить") }
                TextButton(enabled = !busy, onClick = ::closeAccess) { Text("Закрыть") }
            } },
            confirmButton = {})
    }
    if (sharing == null && message.isNotEmpty()) Text(message)
    invitation?.let { input ->
        InvitationImportDialog(input, model, locked,
            onClose = { invitation = null },
            onMirrorChange = { id ->
                mirrorId = id
                invitation = input.copy(mirrorId = id, configureMirror = true)
            },
            onSaved = { deferred ->
                invitation = null
                message = if (deferred) "Замена VPN ожидает применения." else "Доступ сохранён."
                onFinish()
            })
    }
    if (adding || tab == 0) pack?.let { incoming ->
        ImportOptions(incoming, saved, theme, model, busy || locked, embedded = !adding, mirrorId = mirrorId,
            onSaved = { pack = null; message = "Данные добавлены к изменениям"; onFinish() },
            onDismiss = { pack = null })
    }
}

@Composable
private fun ImportOptions(incoming: UserPackage, saved: SavedSettings, theme: ThemeChoice, model: MigaViewModel,
                          locked: Boolean, embedded: Boolean, mirrorId: String?, onSaved: () -> Unit, onDismiss: () -> Unit) {
    var selection by remember(incoming) { mutableStateOf(incoming.allSelected()) }
    val selected = remember(incoming, selection) { incoming.select(selection) }
    var manual by remember(incoming) { mutableStateOf(emptyMap<String, ImportTarget>()) }
    var working by remember { mutableStateOf(false) }
    var error by remember(selected, saved) { mutableStateOf("") }
    var suggestions by remember(selected, saved) { mutableStateOf<Map<String, ImportTarget?>?>(null) }
    val targets = suggestions?.mapValues { (id, target) -> manual[id] ?: target }
    var preview by remember(selected, saved, targets) { mutableStateOf<PackagePreview?>(null) }
    LaunchedEffect(selected, saved) {
        if (selection.isEmpty) return@LaunchedEffect
        try { suggestions = withContext(Dispatchers.IO) { model.suggestPackageTargets(selected) } }
        catch (ex: CancellationException) { throw ex }
        catch (ex: Exception) { error = ex.message ?: "Не удалось сопоставить серверы" }
    }
    LaunchedEffect(selected, saved, targets) {
        if (targets == null || targets.values.any { it == null }) return@LaunchedEffect
        error = ""
        try {
            preview = withContext(Dispatchers.IO) {
                val plan = model.previewPackage(selected, false, selection.routing,
                    targets.mapValues { requireNotNull(it.value) }.takeIf {
                        selected.servers.any { row -> row.id in manual }
                    })
                if (mirrorId == null || plan.secrets.isEmpty()) plan else {
                    val updated = plan.after.profiles.filter { it.secretRef in plan.secrets }.fold(plan.after) { state, row ->
                        state.withMirror(row.id, mirrorId, false)
                    }
                    PackagePreview(plan.before, updated, plan.changes, plan.secrets, plan.replacedRefs)
                }
            }
        }
        catch (ex: CancellationException) { throw ex }
        catch (ex: Exception) { error = ex.message ?: "Не удалось проверить файл" }
    }
    val enabled = !locked && !working
    val content: @Composable () -> Unit = {
        if (!incoming.legacy) ExchangeOptions(incoming, selection, enabled) { selection = it }
        if (incoming.platform == "windows" && incoming.servers.any { it.apps.isNotEmpty() })
            Text("Правила для EXE применяются в Windows.")
        if (selection.settings && incoming.platform == "windows")
            Text("Из настроек программы Windows переносится тема.")
        selected.servers.filter { targets?.get(it.id) == null && suggestions != null || it.id in manual }.forEach { row ->
            ImportDestination(row, saved.profiles, targets?.get(row.id), enabled) { target ->
                manual = manual + (row.id to target)
            }
        }
        Text("Предпросмотр изменений", style = MaterialTheme.typography.titleMedium)
        if (error.isNotEmpty()) Text(error, color = MaterialTheme.colorScheme.error)
        else if (selection.isEmpty) Text("Выберите, что импортировать.")
        else if (targets?.values?.any { it == null } == true) Text("Укажите, к каким серверам применить данные.")
        else if (preview == null) Text("Проверяем изменения…")
        else {
            val imported = selected.settings?.theme
            val current = checkNotNull(preview)
            if (imported != null && imported != theme) Text("Тема: ${themeLabel(theme)} → ${themeLabel(imported)}")
            current.changes.forEach { Text(it) }
            if (current.changes.isEmpty() && (imported == null || imported == theme)) Text("Конфигурация не изменится.")
        }
    }
    val save: @Composable () -> Unit = {
        val current = preview
        val imported = selected.settings
        val changed = current != null && (current.before != current.after || imported?.theme?.let { it != theme } == true)
        Button(onClick = {
            val plan = preview ?: return@Button
            working = true
            val applyMode = selected.routing?.let { targets?.get(it.primary) !is ImportTarget.Skip } == true
            model.applyPackage(plan, { working = false; onSaved() }, { working = false; error = it },
                hasImportedMode = applyMode, importedTheme = imported?.theme)
        }, enabled = enabled && changed) { Text("Сохранить") }
    }
    if (embedded) {
        content()
        save()
    } else AlertDialog(onDismissRequest = { if (!working) onDismiss() }, title = { Text("Предпросмотр импорта") },
        text = { Column(Modifier.verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(5.dp)) {
            content()
        } }, confirmButton = save,
        dismissButton = { TextButton(onDismiss, enabled = !working) { Text("Отмена") } })
}

@Composable
private fun ImportDestination(source: SharedServer, profiles: List<ServerProfile>, target: ImportTarget?,
                              enabled: Boolean, onChange: (ImportTarget) -> Unit) {
    var expanded by remember { mutableStateOf(false) }
    val label = when (target) {
        is ImportTarget.Local -> profiles.firstOrNull { it.id == target.id }?.name ?: "Сервер недоступен"
        is ImportTarget.New -> "Добавить сервер"
        is ImportTarget.Skip -> "Пропустить"
        null -> "Выбрать сервер"
    }
    Text("${source.name} · ${source.host}")
    Box {
        OutlinedButton(onClick = { expanded = true }, enabled = enabled) { Text(label) }
        DropdownMenu(expanded = expanded, onDismissRequest = { expanded = false }) {
            profiles.filterNot { it.hiddenFromRoutes }.forEach { profile ->
                DropdownMenuItem(text = { Text("${profile.name} · ${profile.address}") }, onClick = {
                    onChange(ImportTarget.Local(profile.id))
                    expanded = false
                })
            }
            if (!source.routesOnly && source.invitation == null) DropdownMenuItem(text = { Text("Пропустить") }, onClick = {
                onChange(ImportTarget.Skip(source.id))
                expanded = false
            })
            DropdownMenuItem(text = { Text(if (source.routesOnly) "Пропустить" else "Добавить сервер") }, onClick = {
                onChange(if (source.routesOnly) ImportTarget.Skip(source.id) else ImportTarget.New(source.id))
                expanded = false
            })
        }
    }
}

@Composable
private fun ExchangeOptions(pack: UserPackage, selection: PackageSelection, enabled: Boolean,
                            onChange: (PackageSelection) -> Unit) {
    val all = remember(pack) { pack.allSelected() }
    val rules = remember(pack) { pack.selectableRules().groupBy { it.server } }
    Row(horizontalArrangement = Arrangement.spacedBy(4.dp)) {
        TextButton({ onChange(all) }, enabled = enabled && selection != all) { Text("Выбрать всё") }
        TextButton({ onChange(PackageSelection()) }, enabled = enabled && !selection.isEmpty) { Text("Снять всё") }
    }
    if (all.settings) Option("Настройки программы", selection.settings, enabled) {
        onChange(selection.copy(settings = it))
    }
    if (all.servers.isNotEmpty()) {
        Option("Серверы", selection.servers == all.servers, enabled) {
            onChange(selection.copy(servers = if (it) all.servers else emptySet()))
        }
        Column(Modifier.padding(start = 16.dp)) {
            pack.servers.filterNot { it.routesOnly }.forEach { row ->
                Option("${row.name} · ${row.host}", row.id in selection.servers, enabled) {
                    onChange(selection.copy(servers = if (it) selection.servers + row.id else selection.servers - row.id))
                }
            }
        }
    }
    if (all.routing || all.rules.isNotEmpty()) {
        Option("Маршруты", selection.routing == all.routing && selection.rules == all.rules, enabled) {
            onChange(selection.copy(routing = it && all.routing, rules = if (it) all.rules else emptySet()))
        }
        Column(Modifier.padding(start = 16.dp)) {
            pack.routing?.let {
                Option("Режим маршрутизации (полный/раздельный) и основной сервер", selection.routing, enabled) {
                    onChange(selection.copy(routing = it))
                }
            }
            pack.servers.forEach { row ->
                rules[row.id].orEmpty().forEach { rule ->
                    Option("${rule.value} → ${row.name}", rule in selection.rules, enabled) {
                        onChange(selection.copy(rules = if (it) selection.rules + rule else selection.rules - rule))
                    }
                }
            }
        }
    }
}

private fun themeLabel(theme: ThemeChoice) = when (theme) {
    ThemeChoice.SYSTEM -> "системная"
    ThemeChoice.LIGHT -> "светлая"
    ThemeChoice.DARK -> "тёмная"
}

@Composable private fun Option(label: String, checked: Boolean, enabled: Boolean = true, change: (Boolean) -> Unit) {
    Row(verticalAlignment = Alignment.CenterVertically) {
        Checkbox(checked = checked, onCheckedChange = change, enabled = enabled)
        Text(label)
    }
}

internal fun invitationQrBitmap(value: String): Bitmap {
    val size = 600
    val matrix = QRCodeWriter().encode(value, BarcodeFormat.QR_CODE, size, size)
    val pixels = IntArray(size * size) { index ->
        if (matrix[index % size, index / size]) android.graphics.Color.BLACK else android.graphics.Color.WHITE
    }
    return Bitmap.createBitmap(pixels, size, size, Bitmap.Config.ARGB_8888)
}
