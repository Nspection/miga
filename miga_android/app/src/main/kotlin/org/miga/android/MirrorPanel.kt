package org.miga.android

import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.ui.platform.LocalUriHandler
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.relocation.BringIntoViewRequester
import androidx.compose.foundation.relocation.bringIntoViewRequester
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.unit.dp
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.foundation.text.selection.SelectionContainer
import kotlinx.coroutines.*
import org.json.JSONObject
import org.miga.android.update.UpdateDefaults
import org.miga.android.update.UpdateOrigin

internal fun siteArguments(origin: String, mode: String?, lightCheck: Boolean = false,
                           channel: String? = null, replaceLegacy: Boolean = false,
                           folder: String? = null): List<String> {
    val url = requireNotNull(UpdateOrigin.normalizeOrNull(origin))
    require(mode == null || mode == "light" || mode == "full")
    require(!lightCheck || mode == null)
    require(channel == null || mode != null && channel in setOf("qa", "stable"))
    require(!replaceLegacy || mode != null)
    require(folder == null || channel != null && validSiteStage(folder))
    return if (mode == null) listOf("site-preflight", "--origin", url, "--json") +
        (if (lightCheck) listOf("--mode", "light") else emptyList())
        else listOf("site-mode", "--origin", url, "--mode", mode, "--json") +
            (if (channel != null) listOf("--channel", channel) else emptyList()) +
            (if (replaceLegacy) listOf("--replace-legacy") else emptyList()) +
            (if (folder != null) listOf("--folder", folder) else emptyList())
}

internal fun mirrorArguments(body: JSONObject): List<String> {
    val origin = requireNotNull(UpdateOrigin.normalizeOrNull(body.getString("origin")))
    val channel = body.getString("channel")
    require(channel == "qa" || channel == "stable")
    return listOf("sync", "--origin", origin, "--channel", channel, "--upstream", UpdateDefaults.OFFICIAL_ORIGIN)
}

@Composable
internal fun MirrorPanel(connection: VpsAccess.Connection, identity: VpnIdentity) {
    val context = LocalContext.current.applicationContext
    val scope = rememberCoroutineScope()
    val journal = remember { SiteSyncJournal(context, identity) }
    val sync = remember {
        MirrorSync(journal, { connection.site(identity, "status") },
            { connection.syncMirror(context, identity, it) },
            { connection.recoverMirror(context, identity, it) })
    }
    var opened by remember { mutableStateOf(false) }
    var state by remember { mutableStateOf(SitePanelState()) }
    var pending by remember { mutableStateOf<PendingSiteSync?>(null) }
    var action by remember { mutableStateOf<String?>(null) }
    var task by remember { mutableStateOf<Job?>(null) }
    var log by remember { mutableStateOf("") }
    var notice by remember { mutableStateOf("") }
    var stableMissing by remember { mutableStateOf(false) }
    var ready by remember { mutableStateOf(false) }
    var domain by remember(identity) { mutableStateOf("") }
    var lightCheck by remember(identity) { mutableStateOf(false) }
    var report by remember(identity) { mutableStateOf<JSONObject?>(null) }
    var owner by remember(identity) { mutableStateOf("") }
    var password by remember(identity) { mutableStateOf("") }
    var missingTool by remember { mutableStateOf(false) }
    var manual by remember { mutableStateOf(false) }
    val sourceSection = remember { BringIntoViewRequester() }
    var showSource by remember { mutableStateOf(false) }
    var sourceFolder by remember { mutableStateOf(false) }
    var folder by remember { mutableStateOf<SiteFolder?>(null) }
    var chosenChannel by remember(identity) { mutableStateOf<String?>(null) }
    var lightSite by remember(identity) { mutableStateOf(false) }
    val selectedChannel = siteChannel(state.reply, chosenChannel, BuildConfig.UPDATE_CHANNEL)
    val modern = state.reply?.opt("site_setup_v2") == true
    val legacy = state.reply?.opt("legacy_site") == true
    var waitingAccess by remember { mutableStateOf<SiteAccess?>(null) }
    var access by remember { mutableStateOf<SiteAccess?>(null) }
    var existingLogin by remember { mutableStateOf("") }
    val uri = LocalUriHandler.current
    val busy = task != null
    val configured = state.reply?.opt("configured") == true
    val enabled = state.reply?.opt("enabled") == true
    val origin = state.reply?.siteOrigin().orEmpty()
    val siteAddress = origin.ifBlank { if (!configured && (state.reply?.opt("origin") as? String).isNullOrBlank()) publicSiteOrigin(identity.host).orEmpty() else "" }
    val installing = !configured || legacy
    val planAddress = UpdateOrigin.normalizeOrNull(domain).orEmpty()
    val supported = state.reply?.opt("github_supported") == true
    val full = state.reply?.opt("site_mode") == "full"
    val source = state.reply?.opt("source") as? String
    val canChange = ready && pending == null
    fun copyValue(value: String, secret: Boolean = false) {
        notice = if (copySiteValue(context, value, secret)) "Скопировано" else "Копирование недоступно."
    }
    fun openSite(path: String) {
        runCatching { uri.openUri(origin + path) }.onFailure { notice = "Не удалось открыть браузер." }
    }
    val channel = (state.reply?.opt("channel") as? String).orEmpty()

    fun changeMode(toSource: Boolean = false) {
        showSource = toSource
        manual = !manual
        if (domain.isBlank()) domain = siteAddress
        report = null
        password = ""
    }

    suspend fun refresh() {
        ready = false
        val saved = withContext(Dispatchers.IO) { journal.read() }
        if (pending != saved) log = ""
        pending = saved
        val status = try {
            connection.site(identity, "status")
        } catch (failure: AdminCommandFailure) {
            if (failure.reason != "missing_tool") throw failure
            missingTool = true
            state = SitePanelState(statusText = "Модуль сайта не установлен на этом VPS.")
            if (domain.isBlank()) domain = publicSiteOrigin(identity.host).orEmpty()
            ready = true
            return
        }
        missingTool = false
        state = state.refreshed(status)
        waitingAccess?.let {
            if (it.confirmedBy(status)) {
                access = it
                waitingAccess = null
            }
        }
        if (domain.isBlank() || status.opt("configured") == true && !manual) {
            domain = status.siteOrigin().orEmpty().ifBlank {
                if (status.opt("configured") == false && (status.opt("origin") as? String).isNullOrBlank())
                    publicSiteOrigin(identity.host).orEmpty() else ""
            }
        }
        if (!manual && status.opt("configured") == true) sourceFolder = status.opt("source") == "folder"
        ready = true
    }
    suspend fun publish(site: String, releaseChannel: String, preview: Boolean = false, pair: SiteFolder? = null) {
        notice = if (pair == null) "Проверяем GitHub и подписи пакетов…" else "Отправляем MSI и APK для проверки подписей…"
        val result = connection.publishSite(context, identity, site, releaseChannel, preview, pair)
        if (preview) {
            notice = "Доступен выпуск ${result.getString("release")}. Публикация после применения."
            return
        }
        refresh()
        val published = checkNotNull(state.reply)
        notice = publicationNotice(result, published, site, releaseChannel, pair != null)
        if (published.opt("source") == "folder" && pair != null) folder = null
    }
    fun run(operation: String) {
        if (task != null) return
        notice = ""
        stableMissing = false
        task = scope.launch {
            try {
                when (operation) {
                    "setup" -> {
                        check(canChange && planAddress.isNotBlank() && installing)
                        val pair = if (sourceFolder) checkNotNull(folder) else null
                        if (!modern) {
                            notice = "Обновляем модуль сайта без перезапуска VPN…"
                            connection.updateSiteTool(context, identity)
                        }
                        notice = "Проверяем сервер, адрес и порты…"
                        val current = connection.site(identity, "status")
                        val replace = confirmSiteTarget(state.reply, current, planAddress)
                        val conditions = connection.manageSite(identity, planAddress, lightCheck = lightSite)
                        if (conditions.opt("ready") != true) {
                            notice = sitePreflightErrors(conditions)
                            refresh()
                            return@launch
                        }
                        val generated = if (!lightSite && conditions.getBoolean("owner_required")) SiteAccess.generate() else null
                        waitingAccess = generated
                        notice = if (pair == null) "Подготавливаем компоненты, проверяем подписи и подключаем сайт…"
                            else "Отправляем MSI и APK, проверяем подписи и подключаем сайт…"
                        val mode = if (lightSite) "light" else "full"
                        val result = connection.setupSite(context, identity, planAddress, mode, selectedChannel,
                            replace, generated, pair)
                        if (result.opt("owner_created") == true) access = checkNotNull(generated)
                        waitingAccess = null
                        notice = "Проверяем HTTPS и загрузки…"
                        refresh()
                        val published = checkNotNull(state.reply)
                        check(published.opt("site_mode") == mode)
                        notice = publicationNotice(result, published, planAddress, selectedChannel, pair != null)
                        if (pair != null && published.opt("source") == "folder") folder = null
                    }
                    "preview" -> publish(if (manual) requireNotNull(UpdateOrigin.normalizeOrNull(domain)) else siteAddress,
                        selectedChannel, preview = true)
                    "check" -> {
                        notice = "Проверяем GitHub и подписи пакетов…"
                        val result = connection.checkActiveSite(identity)
                        refresh()
                        notice = if (result.opt("skipped") == true) "Проверка пропущена. Состояние сайта изменилось."
                            else publicationNotice(result, checkNotNull(state.reply), origin, channel, folder = false)
                    }
                    "github", "folder" -> {
                        if (!modern) {
                            notice = "Обновляем модуль сайта без перезапуска VPN…"
                            connection.updateSiteTool(context, identity)
                            refresh()
                            if (state.reply?.siteOrigin() != origin || state.reply?.opt("site_setup_v2") != true)
                                throw AdminCommandFailure("site_changed")
                        }
                        publish(origin, selectedChannel, pair = if (operation == "folder") checkNotNull(folder) else null)
                    }
                    "owner" -> {
                        existingLogin = connection.siteOwner(identity)
                        action = "reset"
                    }
                    "reset" -> {
                        val generated = SiteAccess.generate(existingLogin)
                        waitingAccess = generated
                        connection.siteOwner(identity, generated)
                        access = generated
                        waitingAccess = null
                        notice = "Пароль владельца изменён."
                    }
                    "remove" -> {
                        val archive = connection.removeSite(identity, origin)
                        access = null
                        waitingAccess = null
                        report = null
                        domain = ""
                        manual = false
                        chosenChannel = null
                        sourceFolder = false
                        folder = null
                        lightSite = false
                        notice = "Сайт снят с публикации. Архив на VPS · $archive"
                        refresh()
                    }
                    "https" -> state = state.copy(https = SiteHttpsStatus.fromReply(connection.site(identity, "check-https")))

                    "preflight", "preflight-light", "full", "light" -> {
                        val site = requireNotNull(UpdateOrigin.normalizeOrNull(domain))
                        val mode = operation.takeUnless { it.startsWith("preflight") }
                        lightCheck = operation == "preflight-light"
                        val credentials = if (mode == "full" && report?.optBoolean("owner_required") == true)
                            JSONObject().put("login", owner.trim()).put("password", password) else null
                        password = ""
                        report = null
                        if (mode != null && !modern) {
                            notice = "Обновляем модуль сайта без перезапуска VPN…"
                            connection.updateSiteTool(context, identity)
                        }
                        val response = connection.manageSite(identity, site, mode, credentials, lightCheck)
                        if (mode == null) report = response
                        else {
                            notice = "Сервер подтвердил изменение. Проверьте публикацию сайта."
                            refresh()
                        }
                    }
                    "journal" -> {
                        val lines = connection.site(identity, "journal").getJSONArray("lines")
                        log = (0 until lines.length()).joinToString("\n") { lines.getString(it) }.ifBlank { "Журнал пуст." }
                    }
                    "sync", "recover" -> {
                        log = ""
                        ready = false
                        val outcome = if (operation == "sync") {
                            check(pending == null)
                            sync.startConfirmed(origin, channel)
                        } else sync.checkResult(checkNotNull(pending))
                        notice = when (outcome) {
                            VpsLifecycleReceipt.SUCCEEDED -> "Синхронизация подтверждена."
                            VpsLifecycleReceipt.FAILED -> "Синхронизация не удалась. Проверьте журнал."
                            VpsLifecycleReceipt.NOT_STARTED -> "Синхронизация не запускалась. Новый запуск требует подтверждения."
                            VpsLifecycleReceipt.BUSY -> "Сервер занят. Проверьте результат позже."
                            VpsLifecycleReceipt.UNKNOWN -> "Результат неизвестен. Проверьте журнал сайта."
                        }
                        refresh()
                    }
                    "ack" -> {
                        val reviewed = checkNotNull(pending)
                        check(log.isNotEmpty())
                        withContext(Dispatchers.IO) { journal.acknowledgeUnknown(reviewed) }
                        notice = "Проверка завершена. Новая синхронизация не запускалась."
                        refresh()
                    }
                    "enable", "disable" -> {
                        ready = false
                        val status = connection.site(identity, "status")
                        check(status.opt("origin") == origin && status.opt("channel") == channel && status.opt("enabled") == enabled)
                        if (operation == "enable") check(SiteHttpsStatus.fromReply(
                            connection.site(identity, "check-https")).canEnable)
                        check(connection.site(identity, operation).opt("enabled") == (operation == "enable"))
                        refresh()
                    }
                    else -> refresh()
                }
            } catch (cancelled: CancellationException) {
                ready = false
                notice = "Ожидание прекращено. Проверьте результат на сервере."
                throw cancelled
            } catch (failure: AdminCommandFailure) {
                stableMissing = failure.reason == "github_release_missing" && selectedChannel == "stable"
                notice = if (stableMissing) "В стабильном канале пока нет подписанного выпуска."
                    else siteFailure(failure.reason)
                if (operation == "status") state = state.refreshFailed("Проверьте версию службы сайта.")
                if (operation !in setOf("preview", "status")) {
                    ready = false
                    runCatching { refresh() }.onFailure { if (it is CancellationException) throw it }
                }
            } catch (_: Exception) {
                ready = false
                if (operation in setOf("full", "light", "setup", "reset", "remove", "check", "github", "folder")) {
                    notice = "Результат неизвестен. Проверьте состояние сайта и журнал перед повтором."
                } else if (operation.startsWith("preflight")) {
                    notice = "Проверка недоступна. Проверьте адрес и версию службы сайта."
                } else if (operation == "sync" || operation == "recover") {
                    notice = "Результат не подтверждён. Обновите состояние и проверьте журнал."
                }
                state = state.refreshFailed("Обновите состояние, проверьте настройки сайта и права SSH.")
            } finally { task = null }
        }
    }

    val picker = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocumentTree()) { tree ->
        if (tree != null && task == null) {
            folder = null
            notice = "Проверяем папку…"
            task = scope.launch {
                try {
                    folder = withContext(Dispatchers.IO) { readSiteFolder(context, tree) }
                    notice = ""
                } catch (e: CancellationException) { throw e }
                catch (e: AdminCommandFailure) { notice = siteFailure(e.reason) }
                catch (_: Exception) { notice = "Не удалось прочитать папку. Выберите её снова." }
                finally { task = null }
            }
        }
    }

    VariantPanel {
        VariantRow("Сайт загрузок", if (opened) "Свернуть" else "Управление через SSH") {
            opened = !opened
            if (opened) run("status")
            else {
                password = ""
                report = null
                manual = false
                access = null
                waitingAccess = null
                task?.cancel()
            }
        }
        if (opened) Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
            Text(if (legacy && ready) "На этом адресе уже есть сайт MIGA." else state.statusText)
            if (origin.isNotBlank()) {
                SelectionContainer { Text("$origin/miga/") }
                state.https?.let { Text(it.text) }
            }
            if (notice.isNotBlank()) Text(notice)
            if (busy) {
                Text("Если прекратить ожидание, сервер может продолжить работу.")
                LinearProgressIndicator(Modifier.fillMaxWidth())
                TextButton({ task?.cancel() }) { Text("Прекратить ожидание") }
            } else {
                if (stableMissing && selectedChannel == "stable" && !sourceFolder) {
                    OutlinedButton({ chosenChannel = "qa"; stableMissing = false; notice = "" }) {
                        Text("Выбрать тестовую версию (qa)")
                    }
                }
                access?.let { credentials ->
                    var visible by remember(credentials) { mutableStateOf(false) }
                    Text("Владелец сайта", style = MaterialTheme.typography.titleMedium)
                    Text(credentials.login)
                    TextButton({ copyValue(credentials.login) }) { Text("Копировать логин") }
                    Text(if (visible) credentials.password else "••••••••••••")
                    TextButton({ visible = !visible }) { Text(if (visible) "Скрыть пароль" else "Показать пароль") }
                    TextButton({ copyValue(credentials.password, true) }) { Text("Копировать пароль") }
                    Text("Сохраните данные сейчас. После закрытия пароль больше не покажем.")
                    if (origin.isNotBlank()) TextButton({ openSite("/?p=login") }) { Text("Войти на сайт") }
                    Button({ access = null }) { Text("Данные сохранены") }
                }
                if (ready && !modern)
                    Text("При применении MIGA автоматически обновит модуль сайта. VPN не перезапустится.")
                if (!manual && installing && ready) {
                    if (legacy || !modern || origin.isNotBlank()) {
                        Text(if (!modern && origin.isBlank()) "Если сайт MIGA уже есть, заменим его главную страницу и загрузки."
                            else "Заменим главную страницу и загрузки.")
                        Text("После успешной проверки удалим прежнюю страницу и пакеты MIGA. VPN продолжит работать.")
                    }
                    SelectionContainer { Text(if (planAddress.isBlank()) "Укажите адрес в полной настройке."
                        else "$planAddress/miga/") }
                    Text(if (lightSite) "Только загрузки" else "Портал с каталогом правил")
                    Text(if (sourceFolder) "Из папки · MSI и APK" else "GitHub · Nspection/miga · обновления каждый час")
                    Text(if (selectedChannel == "qa") "Тестовая версия (qa)" else "Стабильная версия (stable)")
                    Text("Установим компоненты и настроим HTTPS для Windows и Android.")
                    if (!lightSite) Text("Для нового портала создадим владельца и покажем пароль.")
                    var expanded by remember { mutableStateOf(false) }
                    TextButton({ expanded = !expanded }) {
                        Text(if (expanded) "Что изменится на сервере  ▴" else "Что изменится на сервере  ▾")
                    }
                    if (expanded) {
                        Text(if (legacy) "Проверим nginx на портах 80 и 443, сертификат HTTPS и его продление."
                            else "Проверим порты 80 и 443, настроим веб-сервер и сертификат HTTPS.")
                        Text("При выпуске сертификата вы принимаете условия Let's Encrypt (https://letsencrypt.org/repository/).")
                        if (!lightSite) Text("Для портала установим PHP и базу данных.")
                        Text("Проверим подпись выпуска и загрузки. При ошибке подключения вернём прежние настройки сайта.")
                    }
                    Button({ run("setup") }, enabled = canChange && planAddress.isNotBlank() &&
                        (!sourceFolder || folder != null)) { Text(siteSetupLabel(state.reply)) }
                }
                if (!manual && !installing && origin.isNotBlank()) {
                    Button({ openSite("/miga/") }, enabled = enabled) { Text("Открыть сайт ↗") }
                    OutlinedButton({ copyValue("$origin/miga/") }) { Text("Копировать ссылку") }
                    if (supported && full && access == null)
                        OutlinedButton({ run("owner") }, enabled = canChange) { Text("Получить доступ") }
                    OutlinedButton({ action = if (enabled) "disable" else "enable" },
                        enabled = canChange && (enabled || state.https?.canEnable == true)) {
                        Text(if (enabled) "Отключить сайт" else "Включить сайт")
                    }
                    if (supported) OutlinedButton({ action = "remove" }, enabled = canChange) {
                        Text("Удалить сайт", color = MaterialTheme.colorScheme.error)
                    }
                }
                if (supported && !installing) {
                    HorizontalDivider()
                    Text("Обновления", style = MaterialTheme.typography.titleMedium)
                    if (source == "folder") Text("Из папки · автоматическая замена выключена.")
                    else {
                        Text("GitHub Releases · Nspection/miga · ${if (channel == "qa") "QA" else "Стабильный"}")
                        Text(when {
                            source == "github" && !enabled -> "Ежечасные проверки приостановлены до включения сайта."
                            source == "github" -> "Сайт проверяет выпуски каждый час, даже когда телефон выключен."
                            else -> "После применения сайт будет каждый час получать подписанные релизы MIGA."
                        })
                    }
                    (state.reply?.opt("release") as? String)?.let { Text("Windows · MSI $it\nAndroid · APK $it") }
                    (state.reply?.opt("checked_at") as? String)?.let { Text("Последняя проверка · ${localSiteCheckTime(it)}") }
                    (state.reply?.opt("last_error") as? String)?.takeIf { it.isNotBlank() }?.let { Text(siteFailure(it)) }
                    if (!manual && source != "folder") {
                        OutlinedButton({ run(if (source == "github" && enabled) "check" else "preview") },
                            enabled = canChange && siteAddress.isNotBlank()) { Text("Обновить") }
                        if (origin.isNotBlank() && source == null)
                            OutlinedButton({ action = "github" }, enabled = canChange) { Text("Включить обновления с GitHub") }
                    }
                    if (!manual) OutlinedButton({ changeMode(toSource = true) }, enabled = canChange) { Text("Изменить источник") }
                }
                OutlinedButton({ run("status") }) { Text("Проверить состояние") }
                if (!manual || !installing) OutlinedButton({ changeMode() }, enabled = canChange) {
                    Text(if (!manual) "Полная настройка" else "К сайту")
                }
                if (manual && canChange && installing) {
                    OutlinedTextField(domain, { domain = it }, singleLine = true, label = { Text("Адрес HTTPS") })
                    FilterChip(!lightSite, { lightSite = false }, { Text("Портал с каталогом правил") })
                    FilterChip(lightSite, { lightSite = true }, { Text("Только загрузки") })
                }
                if (manual && canChange && !installing) {
                    Text("Лёгкий сайт предлагает загрузки и зеркало. Полный добавляет каталог правил и учётные записи.")
                    OutlinedTextField(domain, { domain = it; report = null; password = "" },
                        singleLine = true, label = { Text("Адрес сайта HTTPS") }, placeholder = { Text("https://example.org") })
                    if (origin.isNotEmpty() && domain != origin) TextButton({ domain = origin; report = null; password = "" }) {
                        Text("Использовать текущий адрес")
                    }
                    TextButton({ run("preflight") }, enabled = UpdateOrigin.normalizeOrNull(domain) != null) {
                        Text("Проверить полный сайт без изменений")
                    }
                    TextButton({ run("preflight-light") }, enabled = UpdateOrigin.normalizeOrNull(domain) != null) {
                        Text("Проверить лёгкий сайт без изменений")
                    }
                    report?.let { result ->
                        Text(if (result.optString("mode") == "full") "Сейчас выбран полный сайт" else "Сейчас выбран лёгкий сайт")
                        val checks = result.optJSONObject("checks")
                        listOf("os" to "ОС", "ports" to "Порты", "domain" to "Домен", "tls" to "HTTPS",
                            "php" to "PHP ≥ 8.2, PDO MySQL, сеансы", "database" to "MySQL 8 или MariaDB 11").filter { !lightCheck || it.first !in setOf("php", "database") }.forEach { (key, name) ->
                            Text(name + " · " + (checks?.optString(key)?.takeIf { it.isNotBlank() } ?: "нет данных"))
                        }
                        val packages = result.optJSONArray("packages")
                        if (packages != null && packages.length() > 0) Text("Пакеты для установки · " + packages.join(", "))
                        val available = result.optBoolean("ready")
                        val needsOwner = result.optBoolean("owner_required")
                        if (!available) Text(sitePreflightErrors(result))
                        if (!lightCheck && available && needsOwner) {
                            OutlinedTextField(owner, { owner = it }, singleLine = true, label = { Text("Логин владельца") })
                            OutlinedTextField(password, { password = it }, singleLine = true,
                                visualTransformation = PasswordVisualTransformation(), label = { Text("Пароль владельца, 12–72 байта") })
                        }
                        if (lightCheck) TextButton({ action = "light" }, enabled = available) { Text("Настроить лёгкий сайт") }
                        else TextButton({ action = "full" }, enabled = available && (!needsOwner ||
                            (owner.trim().length in 3..64 && password.toByteArray().size in 12..72))) { Text("Настроить полный сайт") }
                    }
                }
                if (manual && canChange) {
                    HorizontalDivider()
                    if (showSource) LaunchedEffect(Unit) {
                        withFrameNanos { }
                        sourceSection.bringIntoView()
                        showSource = false
                    }
                    Column(Modifier.fillMaxWidth().bringIntoViewRequester(sourceSection),
                        verticalArrangement = Arrangement.spacedBy(6.dp)) {
                        Text("Источник обновлений", style = MaterialTheme.typography.titleMedium)
                        Row {
                            FilterChip(!sourceFolder, { sourceFolder = false }, { Text("Автоматически") })
                            Spacer(Modifier.width(8.dp))
                            FilterChip(sourceFolder, { sourceFolder = true }, { Text("Из папки") })
                        }
                        Row {
                            FilterChip(selectedChannel == "stable", { chosenChannel = "stable" }, { Text("Стабильный") })
                            Spacer(Modifier.width(8.dp))
                            FilterChip(selectedChannel == "qa", { chosenChannel = "qa" }, { Text("QA") })
                        }
                        val same = origin.isNotBlank() && UpdateOrigin.normalizeOrNull(domain) == origin && canChange
                        if (!installing && !same) Text("Сначала настройте сайт по выбранному адресу и проверьте состояние.")
                        if (sourceFolder) {
                            Text("Выберите папку с одним MSI и одним APK из одного подписанного выпуска MIGA. Сервер проверит подпись выпуска на GitHub и сверит оба файла. После публикации автоматическая замена отключится.")
                            OutlinedButton({ picker.launch(null) }) { Text(if (folder == null) "Выбрать папку…" else "Сменить папку…") }
                            folder?.let { Text("Windows · ${it.msi.name}\nAndroid · ${it.apk.name}") }
                            if (!installing) Button({ action = "folder" }, enabled = same && folder != null) { Text("Опубликовать") }
                        } else {
                            if (supported) OutlinedButton({ run("preview") }, enabled = planAddress.isNotBlank()) {
                                Text("Проверить выпуск без публикации")
                            }
                            if (!installing) Button({ action = "github" }, enabled = same) { Text("Применить источник") }
                        }
                    }
                    if (installing && planAddress.isBlank()) Text("Укажите публичный адрес HTTPS без пути.")
                    if (installing) Button({ changeMode() }) {
                        Text("К плану установки")
                    }
                }
                if (manual && !missingTool || pending != null) {
                    VariantRow("Журнал") { run("journal") }
                    if (origin.isNotBlank()) VariantRow("Проверить HTTPS") { run("https") }
                    if (log.isNotEmpty()) Text(log)
                    if (pending?.legacy == true) {
                        Text("Осталась незавершённая синхронизация прежней версии. Её результат недоступен через SSH. Проверьте журнал сайта.")
                    } else if (pending != null) {
                        VariantRow("Проверить результат синхронизации") { run("recover") }
                    }
                    if (pending?.legacy == true || pending?.unknown == true) {
                        VariantRow("Завершить проверку после просмотра журнала", enabled = log.isNotEmpty()) { action = "ack" }
                    } else if (pending == null && configured && ready) {
                        if (source == null) VariantRow("Синхронизировать", enabled = enabled) { action = "sync" }
                        VariantRow(if (enabled) "Отключить сайт" else "Включить сайт",
                            enabled = enabled || state.https?.canEnable == true) { action = if (enabled) "disable" else "enable" }
                    }
                }
            }
        }
    }
    action?.let { operation ->
        var confirmation by remember(operation, origin) { mutableStateOf("") }
        AlertDialog(onDismissRequest = { action = null }, title = { Text("Сайт загрузки") },
            text = { Column {
                Text(when (operation) {
                "reset" -> "Сбросить пароль владельца $existingLogin на $origin? Прежний пароль перестанет действовать."
                "remove" -> "Удалить сайт $origin? Сайт будет снят с публикации, данные архивированы на VPS. VPN не изменится."
                "github" -> "Получить выпуск $selectedChannel из Nspection/miga для $origin и включить ежечасную проверку? Сборки из папки могут быть заменены."
                "folder" -> "Опубликовать выбранные MSI и APK на $origin ($selectedChannel)? Автоматическая замена отключится."
                "light" -> "Настроить лёгкий сайт $domain? Публичный доступ к порталу будет отключён. Сервер повторно проверит условия."
                "full" -> "Установить перечисленные пакеты и настроить портал, HTTPS и базу данных на $domain?"
                "sync" -> "Обновить зеркало $origin с официального источника? Канал $channel."
                "ack" -> "Результат остался неизвестным. Снять блокировку повтора после проверки журнала?"
                "disable" -> "Отключить сайт $origin? VPN продолжит работать."
                else -> "Включить сайт $origin?"
                })
                if (operation == "remove") OutlinedTextField(confirmation, { confirmation = it },
                    singleLine = true, label = { Text("Для подтверждения введите адрес сайта") })
            } },
            confirmButton = { TextButton({ action = null; run(operation) },
                enabled = operation != "remove" || origin.isNotEmpty() && confirmation.trim() == origin) {
                Text(if (operation == "remove") "Удалить сайт" else "Подтвердить")
            } },
            dismissButton = { TextButton({ action = null }) { Text("Отмена") } })
    }
}
