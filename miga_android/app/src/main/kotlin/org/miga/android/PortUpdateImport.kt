package org.miga.android

import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.layout.Column
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.*
import androidx.compose.ui.platform.LocalContext
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

internal fun portImportTargets(targets: List<ServerProfile>, card: AdministrationCard?): List<ServerProfile> =
    if (card == null) targets else targets.filter { it in card.profiles && !it.requiresInvitation }

@Composable
internal fun PortUpdateImport(model: MigaViewModel, directory: Boolean = false, local: Boolean = false,
                              card: AdministrationCard? = null, menuOpen: Boolean = false) {
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    var busy by remember { mutableStateOf(false) }
    var message by remember { mutableStateOf("") }
    var portsImport by remember { mutableStateOf<Pair<PortUpdate, List<ServerProfile>>?>(null) }
    val choose = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocument()) { uri ->
        if (uri != null) scope.launch {
            try {
                val bytes = withContext(Dispatchers.IO) {
                    context.contentResolver.openInputStream(uri)?.use { stream ->
                        val bytes = ByteArray(4097)
                        var size = 0
                        while (size < bytes.size) {
                            val n = stream.read(bytes, size, bytes.size - size)
                            if (n < 0) break
                            size += n
                        }
                        require(size in 1..4096)
                        bytes.copyOf(size)
                    }
                }
                val content = checkNotNull(bytes).decodeToString(throwOnInvalidSequence = true).trim()
                val update = withContext(Dispatchers.IO) { PortUpdate.parse(content) }
                val targets = portImportTargets(model.portTargets(update), card)
                require(targets.isNotEmpty()) { "Нет профиля с прежним диапазоном и ключом VPS" }
                portsImport = update to targets
            } catch (error: CancellationException) { throw error }
            catch (_: Exception) {
                message = if (card == null) "Файл портов не подходит ни одному VPN-профилю"
                    else "Файл портов не подходит профилям этого VPS"
            }
        }
    }
    fun chooseUpdate() {
        if (card != null && card.profiles.none { !it.requiresInvitation }) {
            message = "Для этого VPS на устройстве нет VPN-профиля. Сначала добавьте приглашение."
            return
        }
        message = ""
        choose.launch(arrayOf("*/*"))
    }
    if (directory) VpsItem("Импорт обновления портов", "Подписанный пакет .miga-ports", "↓", green = !menuOpen, enabled = !busy) {
        chooseUpdate()
    } else if (local) VpsButton(::chooseUpdate, enabled = !busy) {
        Text("Импорт обновления портов")
    } else TextButton(enabled = !busy, onClick = ::chooseUpdate) { Text("Импорт обновления портов") }
    if (message.isNotEmpty()) Text(message)
    portsImport?.let { (update, targets) ->
        AlertDialog(onDismissRequest = { portsImport = null }, title = { Text("Подписанное обновление портов") },
            text = { Text(update.host + " · UDP " + update.oldFirst + "–" + update.oldLast + " → " + update.first + "–" + update.last) },
            confirmButton = { Column {
                portImportTargets(targets, card).forEach { target ->
                    TextButton(enabled = !busy, onClick = {
                        busy = true
                        scope.launch {
                            try {
                                model.applyPorts(target.id, update)
                                message = "Порты VPN-профиля обновлены"
                                portsImport = null
                            } catch (error: CancellationException) { throw error }
                            catch (_: Exception) { message = "Остановите VPN и проверьте, что профиль ещё использует прежние порты" }
                            finally { busy = false }
                        }
                    }) { Text("Применить к «" + target.name + "»") }
                }
            } }, dismissButton = { TextButton(onClick = { portsImport = null }) { Text("Отмена") } })
    }
}
