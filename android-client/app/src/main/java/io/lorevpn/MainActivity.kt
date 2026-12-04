package io.lorevpn

import android.Manifest
import android.app.Application
import android.content.pm.PackageManager
import android.net.VpnService
import android.os.Build
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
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
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.darkColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.unit.dp
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewmodel.compose.viewModel
import kotlinx.coroutines.delay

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
    primary = Color(0xFF75EAC2), onPrimary = Color(0xFF0A291F),
    background = Color(0xFF0C111A), surface = Color(0xFF111A28),
    surfaceVariant = Color(0xFF1F2C3E), onSurface = Color(0xFFE7EEFB),
    onSurfaceVariant = Color(0xFFAFBED0), error = Color(0xFFFFB0BD),
)

@Composable
private fun ClientScreen(state: VpnState, model: ClientModel, connect: () -> Unit, notifications: () -> Unit) {
    val controller = model.controller
    var screen by rememberSaveable { mutableStateOf("home") }
    var selectedDetails by rememberSaveable { mutableStateOf<String?>(null) }
    var legal by rememberSaveable { mutableStateOf<String?>(null) }
    LaunchedEffect(state.email) {
        if (state.email == null) screen = "home"
        else while (true) {
            delay(60_000)
            controller.refresh()
        }
    }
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
                if (state.email != null) IconButton(onClick = { screen = if (screen == "settings") "home" else "settings" }) {
                    Icon(Icons.Default.Settings, contentDescription = "Настройки")
                }
            }
        },
    ) { padding ->
        val content = Modifier.fillMaxSize().padding(padding).padding(horizontal = 20.dp)
        when {
            state.loading -> Box(content, contentAlignment = Alignment.Center) { CircularProgressIndicator() }
            state.email == null -> AuthScreen(content, state, controller)
            screen == "settings" -> LazyColumn(content, verticalArrangement = Arrangement.spacedBy(11.dp)) {
                item {
                    Text("Настройки", style = MaterialTheme.typography.headlineMedium)
                    Text(state.email, color = MaterialTheme.colorScheme.onSurfaceVariant)
                }
                item { OutlinedButton(onClick = { controller.devices(); screen = "devices" }) { Text("Устройства") } }
                item { OutlinedButton(onClick = notifications) { Text("Уведомления") } }
                items(listOf("О приложении", "Условия использования", "Конфиденциальность", "Поддержка")) { item ->
                    TextButton(onClick = { legal = item }) { Text(item) }
                }
                item { OutlinedButton(onClick = { controller.logout() }) { Text("Выйти") } }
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
    var mode by rememberSaveable { mutableStateOf("login") }
    var address by rememberSaveable { mutableStateOf(controller.address) }
    var email by rememberSaveable { mutableStateOf("") }
    var password by androidx.compose.runtime.remember { mutableStateOf("") }
    var reset by androidx.compose.runtime.remember { mutableStateOf("") }
    var showAddress by rememberSaveable { mutableStateOf(address.isBlank()) }
    val title = when (mode) {
        "register" -> "Регистрация"
        "forgot" -> "Сброс пароля"
        "reset" -> "Новый пароль"
        else -> "Вход"
    }
    LazyColumn(modifier, verticalArrangement = Arrangement.spacedBy(12.dp)) {
        item { Spacer(Modifier.height(20.dp)); Text(title, style = MaterialTheme.typography.headlineLarge) }
        item { Feedback(state) }
        if (showAddress) item {
            Input(address, { address = it }, "Адрес API (HTTPS)", KeyboardType.Uri)
        } else item {
            TextButton(onClick = { showAddress = true }) { Text("Изменить адрес API") }
        }
        if (mode != "reset") item { Input(email, { email = it }, "Email", KeyboardType.Email) }
        if (mode == "reset") item { Input(reset, { reset = it }, "Код восстановления", KeyboardType.Text) }
        if (mode != "forgot") item {
            OutlinedTextField(password, { password = it }, Modifier.fillMaxWidth(), label = { Text("Пароль") },
                singleLine = true, visualTransformation = PasswordVisualTransformation(), keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Password))
        }
        item {
            Button(onClick = { controller.authenticate(address, email, password, mode, reset) },
                enabled = address.isNotBlank() && (if (mode == "reset") reset.isNotBlank() else email.isNotBlank()) &&
                    (mode == "forgot" || password.isNotBlank()), modifier = Modifier.fillMaxWidth().height(52.dp)) {
                Text(when (mode) { "register" -> "Создать аккаунт"; "forgot" -> "Получить код"; "reset" -> "Сменить пароль"; else -> "Войти" })
            }
        }
        item {
            if (mode == "login") {
                Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    TextButton(onClick = { mode = "register" }) { Text("Регистрация") }
                    TextButton(onClick = { mode = "forgot" }) { Text("Забыли пароль?") }
                }
            } else {
                Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    TextButton(onClick = { mode = "login"; password = "" }) { Text("Назад ко входу") }
                    if (mode == "forgot") TextButton(onClick = { mode = "reset" }) { Text("Ввести код") }
                }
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
private fun Feedback(state: VpnState) {
    if (state.error != null) Text(state.error, color = MaterialTheme.colorScheme.error)
    if (state.notice != null) Text(state.notice, color = MaterialTheme.colorScheme.primary)
}

private fun nodeDetails(node: Node): String =
    "${node.city}, ${node.country} · ${node.ping?.let { "$it мс" } ?: "—"} · ${node.load?.let { "$it%" } ?: "—"}"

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
                    Row(horizontalArrangement = Arrangement.spacedBy(9.dp), verticalAlignment = Alignment.CenterVertically) {
                        Icon(if (connected) Icons.Default.CheckCircle else Icons.Default.Lock, null,
                            tint = MaterialTheme.colorScheme.primary)
                        Text(statusText, style = MaterialTheme.typography.headlineSmall)
                    }
                    Text(when (state.vip) {
                        "active" -> "VIP активен" + (state.vipExpiry?.let { " до " + it.take(10) } ?: "")
                        "expired" -> "Срок VIP истёк"
                        "cancelled" -> "VIP отменён"
                        "suspended" -> "VIP приостановлен"
                        else -> "VIP ожидает активации"
                    }, color = MaterialTheme.colorScheme.onSurfaceVariant)
                    if (connected) state.connectedAt?.let { Text("Подключён с " + it.toString().substring(11, 16) + " UTC") }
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
                colors = CardDefaults.cardColors(containerColor = if (node.id == state.selected) Color(0xFF183630) else MaterialTheme.colorScheme.surface)) {
                Row(Modifier.fillMaxWidth().padding(15.dp), horizontalArrangement = Arrangement.SpaceBetween,
                    verticalAlignment = Alignment.CenterVertically) {
                    Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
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
