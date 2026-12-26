package io.lorevpn

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Intent
import android.graphics.drawable.Icon
import android.os.IBinder
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.cancel
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.launch

class VpnMonitor : Service() {
    private val scope = CoroutineScope(Dispatchers.Main)
    private var updates: Job? = null
    private val channel = "lorevpn.connection"
    private val controller get() = (application as VpnApp).controller
    private val manager get() = getSystemService(NotificationManager::class.java)
    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        if (intent?.action == "io.lorevpn.DISCONNECT") {
            controller.emergencyDisconnect()
            return START_NOT_STICKY
        }
        manager.createNotificationChannel(NotificationChannel(channel, "VPN-соединение", NotificationManager.IMPORTANCE_LOW))
        startForeground(80, notification("Подключаемся…"))
        if (updates == null) updates = scope.launch {
            controller.state.map { it.stage }.distinctUntilChanged().collect { stage ->
                val status = when (stage) {
                    Stage.Connected -> "VPN подключён"
                    Stage.Reconnecting -> "Переподключение…"
                    Stage.Disconnecting -> "Отключаемся…"
                    else -> "Подключаемся…"
                }
                manager.notify(80, notification(status))
            }
        }
        return START_NOT_STICKY
    }

    private fun notification(status: String): Notification {
        val launch = PendingIntent.getActivity(this, 0, Intent(this, MainActivity::class.java), PendingIntent.FLAG_IMMUTABLE)
        val stop = PendingIntent.getService(this, 1, Intent(this, VpnMonitor::class.java).setAction("io.lorevpn.DISCONNECT"),
            PendingIntent.FLAG_IMMUTABLE)
        return Notification.Builder(this, channel)
            .setSmallIcon(android.R.drawable.ic_lock_lock)
            .setContentTitle("L0reVPN")
            .setContentText(status)
            .setContentIntent(launch)
            .setOngoing(true)
            .addAction(Notification.Action.Builder(Icon.createWithResource(this, android.R.drawable.ic_menu_close_clear_cancel),
                "Отключить", stop).build())
            .build()
    }

    override fun onDestroy() {
        scope.cancel()
        super.onDestroy()
    }
}
