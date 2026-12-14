package io.lorevpn

import android.Manifest
import android.app.Application
import android.content.pm.PackageManager
import android.net.VpnService
import android.os.Build
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.BackHandler
import androidx.activity.compose.setContent
import androidx.compose.ui.platform.LocalContext
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ColumnScope
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.CheckCircle
import androidx.compose.material.icons.filled.Lock
import androidx.compose.material.icons.filled.Refresh
import androidx.compose.material.icons.filled.Settings
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.Checkbox
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Surface
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.darkColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.unit.dp
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewmodel.compose.viewModel
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

class MainActivity : ComponentActivity() {
    private val controller get() = (application as VpnApp).controller
    private val vpnPermission = registerForActivityResult(ActivityResultContracts.StartActivityForResult()) { result ->
        if (result.resultCode == RESULT_OK) controller.connect() else controller.denied()
    }
    private val notificationPermission = registerForActivityResult(ActivityResultContracts.RequestPermission()) { }

    private fun connect() {
        val intent = VpnService.prepare(this)
        if (intent != null) vpnPermission.launch(intent) else controller.connect()
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        setContent {
            val model: ClientModel = viewModel()
            val state by model.state.collectAsStateWithLifecycle()
            MaterialTheme(colorScheme = clientPalette) {
                Surface(Modifier.fillMaxSize()) {
                    ClientScreen(state, model, ::connect) {
                        if (Build.VERSION.SDK_INT >= 33 &&
                            checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED) {
                            notificationPermission.launch(Manifest.permission.POST_NOTIFICATIONS)
                        }
                    }
                }
            }
        }
    }
}

class ClientModel(application: Application) : AndroidViewModel(application) {
    internal val controller = (application as VpnApp).controller
    internal val state = controller.state
}

private val clientPalette = darkColorScheme(
    primary = Color(0xFFB9D7AA), onPrimary = Color(0xFF192718),
    background = Color(0xFF14121D), surface = Color(0xFF241F32),
    surfaceVariant = Color(0xFF362C45), onSurface = Color(0xFFF4EDF7),
    onSurfaceVariant = Color(0xFFC3BAD0), error = Color(0xFFFFB0BD),
)

@Composable
private fun ClientScreen(state: VpnState, model: ClientModel, connect: () -> Unit, notifications: () -> Unit) {
    val controller = model.controller
    var screen by rememberSaveable { mutableStateOf("home") }
    var selectedDetails by rememberSaveable { mutableStateOf<String?>(null) }
    var legal by rememberSaveable { mutableStateOf<String?>(null) }
    LaunchedEffect(state.login) {
        if (state.login == null) screen = "home"
        else while (true) {
            delay(30_000)
            controller.refresh()
        }
    }
    UpdatePrompt()
    BackHandler(enabled = screen in listOf("author", "split", "report")) { screen = "settings" }
    if (legal != null) AlertDialog(
        onDismissRequest = { legal = null },
        title = { Text(legal.orEmpty()) },
        text = { Text(when (legal) {
            "Условия использования" -> "Используйте VPN только с разрешённым аккаунтом. Соблюдайте законы, применимые в вашей стране и стране узла. Спам и вмешательство в чужие системы запрещены. За условиями обслуживания обращайтесь к администратору."
            "Конфиденциальность" -> "Сервис хранит данные аккаунта, устройства и события подключения для работы VPN. Содержимое трафика не сохраняется. Приватный ключ устройства защищён Android Keystore."
            else -> "L0reVPN ${BuildConfig.VERSION_NAME}. Протокол WireGuard. За помощью обращайтесь к администратору сервиса."
        }) },
        confirmButton = { TextButton(onClick = { legal = null }) { Text("Закрыть") } },
    )
    val details = state.nodes.find { it.id == selectedDetails }
    if (details != null) AlertDialog(
        onDismissRequest = { selectedDetails = null },
        title = { Text(details.name) },
        text = { Text(nodeDetails(details)) },
        confirmButton = {
            TextButton(onClick = { controller.select(details.id); selectedDetails = null }) { Text("Выбрать") }
        },
        dismissButton = { TextButton(onClick = { selectedDetails = null }) { Text("Закрыть") } },
    )
    Scaffold(
        containerColor = MaterialTheme.colorScheme.background,
        topBar = {
            Row(Modifier.fillMaxWidth().padding(horizontal = 20.dp, vertical = 13.dp),
                horizontalArrangement = Arrangement.SpaceBetween, verticalAlignment = Alignment.CenterVertically) {
                Row(horizontalArrangement = Arrangement.spacedBy(9.dp), verticalAlignment = Alignment.CenterVertically) {
                    Icon(Icons.Default.Lock, contentDescription = null, tint = MaterialTheme.colorScheme.primary)
                    Text("L0reVPN", style = MaterialTheme.typography.titleLarge, fontWeight = FontWeight.Bold)
                }
                if (state.login != null) IconButton(onClick = { screen = if (screen == "settings") "home" else "settings" }) {
                    Icon(Icons.Default.Settings, contentDescription = "Настройки")
                }
            }
        },
    ) { padding ->
        val content = Modifier.fillMaxSize().padding(padding).padding(horizontal = 20.dp)
        when {
            state.loading -> Box(content, contentAlignment = Alignment.Center) { CircularProgressIndicator() }
            state.login == null -> AuthScreen(content, state, controller)
            screen == "settings" -> LazyColumn(content, verticalArrangement = Arrangement.spacedBy(11.dp)) {
                item {
                    Text("Настройки", style = MaterialTheme.typography.headlineMedium)
                    Text(state.login, color = MaterialTheme.colorScheme.onSurfaceVariant)
                }
                item {
                    Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween,
                        verticalAlignment = Alignment.CenterVertically) {
                        Column(Modifier.weight(1f)) {
                            Text("Автопереподключение")
                            Text("Восстанавливать VPN после обрыва и смены сети",
                                color = MaterialTheme.colorScheme.onSurfaceVariant, style = MaterialTheme.typography.bodySmall)
                        }
                        Switch(checked = state.autoReconnect, onCheckedChange = { controller.setAutoReconnect(it) })
                    }
                }
                item {
                    OutlinedButton(onClick = { screen = "split" }) {
                        Text(if (state.excludedApps == 0) "Раздельный туннель" else "Раздельный туннель · ${state.excludedApps}")
                    }
                }
                item { OutlinedButton(onClick = { controller.clearReportStatus(); screen = "report" }) { Text("Сообщить о проблеме") } }
                item { OutlinedButton(onClick = { controller.devices(); screen = "devices" }) { Text("Устройства") } }
                item { OutlinedButton(onClick = notifications) { Text("Уведомления") } }
                item { TextButton(onClick = { screen = "author" }) { Text("От автора") } }
                items(listOf("О приложении", "Условия использования", "Конфиденциальность", "Поддержка")) { item ->
                    TextButton(onClick = { legal = item }) { Text(item) }
                }
                item { OutlinedButton(onClick = { controller.logout() }) { Text("Выйти") } }
            }
            screen == "split" -> SplitTunnelScreen(content, state, controller) { screen = "settings" }
            screen == "report" -> ReportScreen(content, state, controller) { screen = "settings" }
            screen == "author" -> {
                val resources = LocalContext.current.resources
                val paragraphs = androidx.compose.runtime.remember(resources) {
                    resources.openRawResource(R.raw.author_note).bufferedReader().use { reader ->
                        reader.readLines().filter { it.isNotBlank() }
                    }
                }
                LazyColumn(content, verticalArrangement = Arrangement.spacedBy(14.dp)) {
                    item { TextButton(onClick = { screen = "settings" }) { Text("← Настройки") } }
                    item { Text("От автора", style = MaterialTheme.typography.headlineMedium) }
                    items(paragraphs) { Text(it, style = MaterialTheme.typography.bodyLarge) }
                    item { Text("— Emptyroom", color = MaterialTheme.colorScheme.primary) }
                }
            }
            screen == "devices" -> LazyColumn(content, verticalArrangement = Arrangement.spacedBy(11.dp)) {
                item {
                    TextButton(onClick = { screen = "settings" }) { Text("← Настройки") }
                    Text("Устройства", style = MaterialTheme.typography.headlineMedium)
                    Feedback(state)
                    if (state.devices.isEmpty()) Text("Устройств пока нет.")
                }
                items(state.devices, key = Device::id) { device ->
                    Card(Modifier.fillMaxWidth(), colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surface)) {
                        Row(Modifier.fillMaxWidth().padding(15.dp), horizontalArrangement = Arrangement.SpaceBetween,
                            verticalAlignment = Alignment.CenterVertically) {
                            Text(device.name)
                            if (device.revoked) Text("Отозвано")
                            else TextButton(onClick = { controller.removeDevice(device.id) }) { Text("Отозвать") }
                        }
                    }
                }
            }
            else -> Home(content, state, controller, connect) { selectedDetails = it }
        }
    }
}

@Composable
private fun AuthScreen(modifier: Modifier, state: VpnState, controller: VpnController) {
    var address by rememberSaveable { mutableStateOf(controller.address) }
    var login by rememberSaveable { mutableStateOf("") }
    var password by androidx.compose.runtime.remember { mutableStateOf("") }
    LazyColumn(modifier, verticalArrangement = Arrangement.spacedBy(12.dp)) {
        item {
            Spacer(Modifier.height(8.dp))
            TaiHeader {
                Text("Вход в VPN", style = MaterialTheme.typography.headlineSmall, fontWeight = FontWeight.SemiBold)
            }
        }
        item { Feedback(state) }
        if (BuildConfig.API_URL.isBlank()) item {
            Input(address, { address = it }, "Адрес API (HTTPS)", KeyboardType.Uri)
        }
        item { Input(login, { login = it }, "Логин", KeyboardType.Text) }
        item {
            OutlinedTextField(password, { password = it }, Modifier.fillMaxWidth(), label = { Text("Пароль") },
                singleLine = true, visualTransformation = PasswordVisualTransformation(), keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Password))
        }
        item {
            Button(onClick = { controller.authenticate(address, login, password) },
                enabled = address.isNotBlank() && login.isNotBlank() && password.isNotBlank(),
                modifier = Modifier.fillMaxWidth().height(52.dp)) {
                Text("Войти")
            }
        }
    }
}

@Composable
private fun Input(value: String, onChange: (String) -> Unit, label: String, keyboard: KeyboardType) {
    OutlinedTextField(value, onChange, Modifier.fillMaxWidth(), label = { Text(label) }, singleLine = true,
        keyboardOptions = KeyboardOptions(keyboardType = keyboard))
}

@Composable
private fun TaiHeader(content: @Composable ColumnScope.() -> Unit) {
    Row(
        modifier = Modifier.fillMaxWidth().background(
            Brush.horizontalGradient(listOf(Color(0xFF30263C), Color(0xFF403449))),
            RoundedCornerShape(18.dp),
        ).padding(start = 16.dp, end = 5.dp, top = 7.dp, bottom = 7.dp),
        horizontalArrangement = Arrangement.spacedBy(4.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(5.dp), content = content)
        Image(
            painter = painterResource(R.drawable.tai),
            contentDescription = null,
            modifier = Modifier.size(112.dp),
        )
    }
}

@Composable
private fun Feedback(state: VpnState) {
    if (state.error != null) Text(state.error, color = MaterialTheme.colorScheme.error)
}

private fun nodeDetails(node: Node): String {
    val protocol = if (node.protocol == "amneziawg") "AmneziaWG" else "WireGuard"
    val ping = node.ping?.let { "$it мс" } ?: "—"
    val traffic = when (val rate = if (node.connectedUsers == 0) 0L else node.vpnTrafficBps) {
        null -> "—"
        0L -> "0 Мбит/с"
        in 1L until 1_000L -> "$rate бит/с"
        in 1_000L until 1_000_000L -> "%.1f Кбит/с".format(rate / 1_000.0)
        else -> "%.2f Мбит/с".format(rate / 1_000_000.0)
    }
    return "${node.city}, ${node.country} · $protocol · Пинг $ping\n" +
        "Трафик VPN $traffic · Пользователи ${node.connectedUsers ?: "—"}"
}

@Composable
private fun Home(modifier: Modifier, state: VpnState, controller: VpnController, connect: () -> Unit, details: (String) -> Unit) {
    val connected = state.stage == Stage.Connected
    val inProgress = state.stage in listOf(Stage.Connecting, Stage.Disconnecting, Stage.Reconnecting)
    val statusText = when (state.stage) {
        Stage.Connecting -> "Подключаемся…"
        Stage.Connected -> "Подключён"
        Stage.Disconnecting -> "Отключаемся…"
        Stage.Reconnecting -> "Переподключение…"
        Stage.SubscriptionExpired -> "VIP недоступен"
        Stage.ServerUnavailable -> "Сервер недоступен"
        Stage.Error -> "Ошибка"
        else -> "VPN отключён"
    }
    LazyColumn(modifier, verticalArrangement = Arrangement.spacedBy(12.dp)) {
        item {
            Card(Modifier.fillMaxWidth(), shape = RoundedCornerShape(22.dp),
                colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surface)) {
                Column(Modifier.padding(21.dp), verticalArrangement = Arrangement.spacedBy(11.dp)) {
                    TaiHeader {
                        Icon(if (connected) Icons.Default.CheckCircle else Icons.Default.Lock, null,
                            tint = MaterialTheme.colorScheme.primary)
                        Text(statusText, style = MaterialTheme.typography.titleLarge, fontWeight = FontWeight.SemiBold)
                        Text(when (state.vip) {
                            "active" -> "VIP активен" + (state.vipExpiry?.let { " до " + it.take(10) } ?: "")
                            "expired" -> "Срок VIP истёк"
                            "cancelled" -> "VIP отменён"
                            "suspended" -> "VIP приостановлен"
                            else -> "VIP ожидает активации"
                        }, color = MaterialTheme.colorScheme.onSurfaceVariant)
                        if (connected) state.connectedAt?.let { Text("С " + it.toString().substring(11, 16) + " UTC") }
                        state.retryAt?.let { RetryCountdown(it) }
                    }
                    if (state.retryAt != null && !connected) OutlinedButton(onClick = { controller.disconnect() },
                        modifier = Modifier.fillMaxWidth()) { Text("Остановить автоповтор") }
                    if (state.vip == "active") Button(
                        onClick = { if (connected) controller.disconnect() else connect() },
                        enabled = !inProgress && (connected || state.nodes.any { it.id == state.selected && it.status == "online" }),
                        modifier = Modifier.fillMaxWidth().height(48.dp),
                    ) { Text(if (connected) "Отключиться" else "Подключиться") }
                }
            }
        }
        item { Feedback(state) }
        item {
            Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween, verticalAlignment = Alignment.CenterVertically) {
                Text("Серверы", style = MaterialTheme.typography.titleLarge)
                IconButton(onClick = { controller.refresh() }) { Icon(Icons.Default.Refresh, contentDescription = "Обновить серверы") }
            }
            if (state.nodes.isEmpty()) Text(if (state.vip == "active") "Доступных серверов пока нет." else "Обратитесь к администратору для активации VIP.")
        }
        items(state.nodes, key = Node::id) { node ->
            Card(onClick = {
                if (connected && node.id != state.selected && node.status == "online") {
                    controller.select(node.id)
                    connect()
                } else details(node.id)
            }, enabled = !inProgress, modifier = Modifier.fillMaxWidth(),
                colors = CardDefaults.cardColors(containerColor = if (node.id == state.selected) Color(0xFF343D38) else MaterialTheme.colorScheme.surface)) {
                Row(Modifier.fillMaxWidth().padding(15.dp), horizontalArrangement = Arrangement.SpaceBetween,
                    verticalAlignment = Alignment.CenterVertically) {
                    Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(4.dp)) {
                        Text(node.name, fontWeight = FontWeight.SemiBold)
                        Text(nodeDetails(node), color = MaterialTheme.colorScheme.onSurfaceVariant)
                    }
                    if (node.id == state.selected) Icon(Icons.Default.CheckCircle, "Выбран", tint = MaterialTheme.colorScheme.primary)
                    else if (node.status != "online") Text("Недоступен", color = MaterialTheme.colorScheme.onSurfaceVariant)
                }
            }
        }
    }
}

/** Checks for a new APK at start and every 6 hours; downloading and installing need one tap each. */
@Composable
private fun UpdatePrompt() {
    val context = LocalContext.current
    val updater = remember { AppUpdater(context.applicationContext) }
    val scope = rememberCoroutineScope()
    var release by remember { mutableStateOf<AppRelease?>(null) }
    var postponed by rememberSaveable { mutableStateOf<String?>(null) }
    var status by remember { mutableStateOf<String?>(null) }
    var busy by remember { mutableStateOf(false) }
    LaunchedEffect(Unit) {
        if (!updater.enabled) return@LaunchedEffect
        while (true) {
            runCatching { updater.check() }.onSuccess { if (it != null) release = it }
            delay(6 * 60 * 60 * 1000L)
        }
    }
    val pending = release ?: return
    if (pending.version == postponed) return
    AlertDialog(
        onDismissRequest = { if (!busy) postponed = pending.version },
        title = { Text("Обновление L0reVPN") },
        text = { Text(status ?: "Доступна версия ${pending.version}. Скачать и установить?") },
        confirmButton = {
            TextButton(enabled = !busy, onClick = {
                if (!updater.canInstall()) {
                    status = "Разреши L0reVPN устанавливать приложения, вернись и нажми «Обновить» ещё раз."
                    context.startActivity(updater.allowInstallsIntent())
                    return@TextButton
                }
                busy = true
                status = "Скачиваю обновление…"
                scope.launch {
                    try {
                        val apk = updater.download(pending) { percent -> status = "Загружено $percent %" }
                        status = null
                        postponed = pending.version
                        context.startActivity(updater.installIntent(apk))
                    } catch (failure: UpdateRejected) {
                        status = "Проверка подлинности не пройдена. Установка отменена."
                    } catch (failure: java.io.IOException) {
                        status = "Не удалось скачать обновление. Проверь интернет и повтори."
                    } finally {
                        busy = false
                    }
                }
            }) { Text("Обновить") }
        },
        dismissButton = {
            TextButton(enabled = !busy, onClick = { postponed = pending.version }) { Text("Позже") }
        },
    )
}

@Composable
private fun RetryCountdown(at: java.time.Instant) {
    var now by remember { mutableStateOf(java.time.Instant.now()) }
    LaunchedEffect(at) {
        while (true) {
            now = java.time.Instant.now()
            delay(1_000)
        }
    }
    val left = java.time.Duration.between(now, at).seconds
    Text(if (left > 0) "Автоповтор через $left с" else "Автоповтор…", color = MaterialTheme.colorScheme.primary)
}

@Composable
private fun SplitTunnelScreen(modifier: Modifier, state: VpnState, controller: VpnController, back: () -> Unit) {
    var apps by remember { mutableStateOf<List<InstalledApp>?>(null) }
    var excluded by remember { mutableStateOf(controller.excludedApps()) }
    var filter by rememberSaveable { mutableStateOf("") }
    LaunchedEffect(Unit) { apps = withContext(Dispatchers.IO) { controller.launchableApps() } }
    val shown = apps.orEmpty().filter { filter.isBlank() || it.label.contains(filter, ignoreCase = true) }
        .sortedByDescending { it.packageName in excluded }
    LazyColumn(modifier, verticalArrangement = Arrangement.spacedBy(8.dp)) {
        item { TextButton(onClick = back) { Text("← Настройки") } }
        item {
            Text("Раздельный туннель", style = MaterialTheme.typography.headlineMedium)
            Text("Отмеченные приложения работают напрямую, мимо VPN. Остальные — через VPN.",
                color = MaterialTheme.colorScheme.onSurfaceVariant)
        }
        if (state.stage == Stage.Connected) item {
            OutlinedButton(onClick = { controller.reconnect() }, modifier = Modifier.fillMaxWidth()) {
                Text("Применить сейчас (переподключить)")
            }
        }
        item { Input(filter, { filter = it }, "Поиск приложения", KeyboardType.Text) }
        if (apps == null) item { CircularProgressIndicator() }
        items(shown, key = InstalledApp::packageName) { app ->
            val checked = app.packageName in excluded
            Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                Checkbox(checked = checked, onCheckedChange = { value ->
                    controller.setExcluded(app.packageName, value)
                    excluded = controller.excludedApps()
                })
                Column(Modifier.weight(1f)) {
                    Text(app.label)
                    Text(app.packageName, color = MaterialTheme.colorScheme.onSurfaceVariant,
                        style = MaterialTheme.typography.bodySmall)
                }
            }
        }
    }
}

@Composable
private fun ReportScreen(modifier: Modifier, state: VpnState, controller: VpnController, back: () -> Unit) {
    var comment by rememberSaveable { mutableStateOf("") }
    LazyColumn(modifier, verticalArrangement = Arrangement.spacedBy(12.dp)) {
        item { TextButton(onClick = back) { Text("← Настройки") } }
        item {
            Text("Сообщить о проблеме", style = MaterialTheme.typography.headlineMedium)
            Text("Отчёт уйдёт администратору в Telegram: состояние VPN, версия приложения, серверы и последние " +
                "ошибки. Пароли, ключи и список приложений не отправляются.", color = MaterialTheme.colorScheme.onSurfaceVariant)
        }
        item {
            OutlinedTextField(comment, { if (it.length <= 1000) comment = it }, Modifier.fillMaxWidth().height(140.dp),
                label = { Text("Что случилось?") })
        }
        item {
            Button(onClick = { controller.sendReport(comment) }, enabled = !state.reportBusy,
                modifier = Modifier.fillMaxWidth().height(48.dp)) { Text("Отправить") }
        }
        state.reportStatus?.let { status -> item { Text(status) } }
    }
}
