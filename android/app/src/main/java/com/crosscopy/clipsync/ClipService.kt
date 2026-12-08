package com.crosscopy.clipsync

import android.Manifest
import android.annotation.SuppressLint
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.bluetooth.BluetoothManager
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.content.pm.ServiceInfo
import android.net.wifi.WifiManager
import android.os.Build
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.os.SystemClock
import androidx.core.app.NotificationCompat
import androidx.core.app.ServiceCompat
import androidx.core.content.ContextCompat
import androidx.core.content.FileProvider
import java.io.BufferedInputStream
import java.io.BufferedOutputStream
import java.io.Closeable
import java.io.DataInputStream
import java.io.File
import java.io.InputStream
import java.io.OutputStream
import java.net.Inet4Address
import java.net.NetworkInterface
import java.net.ServerSocket
import java.net.Socket
import java.util.concurrent.atomic.AtomicLong
import kotlin.concurrent.thread

/**
 * Wi-Fi: listens on Protocol.TCP_PORT and the PC connects to us (so the PC needs no open port).
 * Bluetooth: when no Wi-Fi session is active, we connect to the PC's RFCOMM service.
 * Whatever arrives is copied into the Android clipboard.
 */
class ClipService : Service() {

    companion object {
        @Volatile var status: String = "Fermo"
            private set

        fun start(ctx: Context) =
            ContextCompat.startForegroundService(ctx, Intent(ctx, ClipService::class.java))

        fun stop(ctx: Context) {
            ctx.stopService(Intent(ctx, ClipService::class.java))
        }

        private const val CHANNEL = "clipsync"
        private const val NOTIF_ID = 1
        private const val PING_EVERY_MS = 30_000L
        private const val DEAD_AFTER_MS = 100_000L
        /** After Wi-Fi drops, give the PC this long to reconnect before falling back to Bluetooth. */
        private const val WIFI_GRACE_MS = 20_000L
    }

    private lateinit var cfg: Config
    private val main = Handler(Looper.getMainLooper())
    private val wake = Object()
    @Volatile private var running = false
    @Volatile private var wifiConn: Closeable? = null
    @Volatile private var btConn: Closeable? = null
    @Volatile private var wifiLostAt = 0L
    private var server: ServerSocket? = null
    private val threads = mutableListOf<Thread>()
    private var wifiLock: WifiManager.WifiLock? = null

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        cfg = Config(this)
        getSystemService(NotificationManager::class.java)
            .createNotificationChannel(NotificationChannel(CHANNEL, "Connessione al PC", NotificationManager.IMPORTANCE_LOW))
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        ServiceCompat.startForeground(
            this, NOTIF_ID, notification("In attesa del PC…"),
            if (Build.VERSION.SDK_INT >= 34) ServiceInfo.FOREGROUND_SERVICE_TYPE_SPECIAL_USE else 0
        )
        if (!running) {
            if (cfg.key() == null) {
                setStatus("Non associato")
                stopSelf()
                return START_NOT_STICKY
            }
            running = true
            @Suppress("DEPRECATION")
            wifiLock = getSystemService(WifiManager::class.java)
                .createWifiLock(WifiManager.WIFI_MODE_FULL_HIGH_PERF, "clipsync").apply { acquire() }
            wifiLostAt = SystemClock.elapsedRealtime() - WIFI_GRACE_MS + 5_000 // let the PC try Wi-Fi for ~5 s first
            setStatus("In attesa del PC…")
            threads += thread(name = "clipsync-wifi") { wifiServerLoop() }
            threads += thread(name = "clipsync-bt") { bluetoothLoop() }
        }
        return START_STICKY
    }

    override fun onDestroy() {
        running = false
        server?.closeQuietly()
        wifiConn?.closeQuietly()
        btConn?.closeQuietly()
        synchronized(wake) { wake.notifyAll() }
        threads.forEach { it.interrupt() }
        wifiLock?.let { if (it.isHeld) it.release() }
        status = "Fermo"
        super.onDestroy()
    }

    // ---------------------------------------------------------------- Wi-Fi: the PC connects to us

    private fun wifiServerLoop() {
        while (running) {
            try {
                ServerSocket(Protocol.TCP_PORT).use { ss ->
                    server = ss
                    while (running) {
                        val sock = ss.accept()
                        thread(name = "clipsync-wifi-session") { handleWifi(sock) }
                    }
                }
            } catch (e: Exception) {
                if (running) sleep(3_000) // port busy or network change: try again
            }
        }
    }

    private fun handleWifi(sock: Socket) {
        val key = cfg.key() ?: return sock.closeQuietly()
        try {
            sock.tcpNoDelay = true
            sock.soTimeout = 10_000
            val inp = DataInputStream(BufferedInputStream(sock.getInputStream(), 64 * 1024))
            val out = BufferedOutputStream(sock.getOutputStream())
            // Handshake: the PC proves it has the key first.
            if (inp.read() != Protocol.MODE_CONNECT) return sock.closeQuietly()
            val hello = Protocol.open(key, Protocol.readFrame(inp))
            if (hello.type != Protocol.TYPE_HELLO || !hello.payload.contentEquals(Protocol.HELLO)) return sock.closeQuietly()
            Protocol.writeFrame(out, Protocol.seal(key, Protocol.TYPE_HELLO, 0, Protocol.HELLO))
            sock.soTimeout = 0

            wifiConn?.closeQuietly() // only one Wi-Fi session at a time
            wifiConn = sock
            btConn?.closeQuietly()   // Wi-Fi is preferred: drop Bluetooth
            setStatus("Connesso via Wi-Fi")
            runSession(inp, out, sock, key)
        } catch (e: Exception) {
            // wrong key, not a PC, or connection lost
        } finally {
            sock.closeQuietly()
            if (wifiConn === sock) {
                wifiConn = null
                wifiLostAt = SystemClock.elapsedRealtime()
                setStatus("In attesa del PC…")
                synchronized(wake) { wake.notifyAll() }
            }
        }
    }

    // ---------------------------------------------------------------- Bluetooth: we connect to the PC

    private fun bluetoothLoop() {
        var backoff = 3_000L
        while (running) {
            val sinceWifi = SystemClock.elapsedRealtime() - wifiLostAt
            if (wifiConn != null || sinceWifi < WIFI_GRACE_MS) {
                sleep(if (wifiConn != null) 60_000 else WIFI_GRACE_MS - sinceWifi)
                continue
            }
            val key = cfg.key() ?: return
            if (tryBluetooth(key)) backoff = 3_000L
            else {
                if (wifiConn == null) setStatus("In attesa del PC…")
                sleep(backoff)
                backoff = (backoff * 2).coerceAtMost(60_000L)
            }
        }
    }

    @SuppressLint("MissingPermission")
    private fun tryBluetooth(key: ByteArray): Boolean {
        val address = cfg.btAddress ?: return false
        if (Build.VERSION.SDK_INT >= 31 &&
            checkSelfPermission(Manifest.permission.BLUETOOTH_CONNECT) != PackageManager.PERMISSION_GRANTED) return false
        val adapter = getSystemService(BluetoothManager::class.java)?.adapter ?: return false
        if (!adapter.isEnabled) return false
        val sock = try {
            adapter.getRemoteDevice(address).createRfcommSocketToServiceRecord(Protocol.SERVICE_UUID).also { it.connect() }
        } catch (e: Exception) {
            return false
        }
        btConn = sock
        try {
            val inp = DataInputStream(BufferedInputStream(sock.inputStream, 64 * 1024))
            val out = BufferedOutputStream(sock.outputStream)
            synchronized(out) { out.write(Protocol.MODE_CONNECT) }
            Protocol.writeFrame(out, Protocol.seal(key, Protocol.TYPE_HELLO, 0, Protocol.HELLO))
            val hello = Protocol.open(key, Protocol.readFrame(inp))
            if (hello.type != Protocol.TYPE_HELLO || !hello.payload.contentEquals(Protocol.HELLO)) return true
            if (wifiConn != null) return true
            setStatus("Connesso via Bluetooth")
            runSession(inp, out, sock, key)
        } catch (e: Exception) {
            // The PC closes the connection right after our hello when it has a different key.
        } finally {
            sock.closeQuietly()
            btConn = null
            if (wifiConn == null) setStatus("In attesa del PC…")
        }
        return true
    }

    // ---------------------------------------------------------------- common session

    /** After the handshake: tell the PC our Wi-Fi address, ping, and apply what it sends. */
    private fun runSession(inp: DataInputStream, out: OutputStream, conn: Closeable, key: ByteArray) {
        Protocol.writeFrame(out, Protocol.seal(key, Protocol.TYPE_INFO, 0, infoString().toByteArray(Charsets.UTF_8)))
        val lastRx = AtomicLong(SystemClock.elapsedRealtime())
        val alive = java.util.concurrent.atomic.AtomicBoolean(true)
        thread(name = "clipsync-ping") {
            var lastPing = SystemClock.elapsedRealtime()
            while (running && alive.get()) {
                try { Thread.sleep(5_000) } catch (_: InterruptedException) { break }
                val now = SystemClock.elapsedRealtime()
                if (now - lastRx.get() > DEAD_AFTER_MS) { conn.closeQuietly(); break }
                if (now - lastPing > PING_EVERY_MS) {
                    lastPing = now
                    try { Protocol.writeFrame(out, Protocol.seal(key, Protocol.TYPE_PING, 0, ByteArray(0))) }
                    catch (e: Exception) { conn.closeQuietly(); break }
                }
            }
        }
        try {
            while (running) {
                val msg = Protocol.open(key, Protocol.readFrame(inp))
                lastRx.set(SystemClock.elapsedRealtime())
                if (msg.type == Protocol.TYPE_TEXT || msg.type == Protocol.TYPE_PNG) applyClip(msg)
            }
        } finally {
            alive.set(false)
        }
    }

    /** "port|ip1,ip2": where the PC can reach us over Wi-Fi. */
    private fun infoString(): String {
        val ips = try {
            NetworkInterface.getNetworkInterfaces().toList()
                .filter { it.isUp && !it.isLoopback && (it.name.startsWith("wlan") || it.name.startsWith("eth") || it.name.startsWith("ap")) }
                .flatMap { it.inetAddresses.toList() }
                .filterIsInstance<Inet4Address>()
                .map { it.hostAddress!! }
        } catch (e: Exception) { emptyList() }
        return "${Protocol.TCP_PORT}|${ips.joinToString(",")}"
    }

    // ---------------------------------------------------------------- clipboard

    @Synchronized
    private fun applyClip(msg: Protocol.Message) {
        // Ids are the PC's copy timestamps: anything not newer is a duplicate or a replay.
        if (msg.id <= cfg.lastId) return
        cfg.lastId = msg.id
        val clip = when (msg.type) {
            Protocol.TYPE_TEXT -> ClipData.newPlainText("ClipSync", String(msg.payload, Charsets.UTF_8))
            else -> {
                val file = saveImage(msg.payload, msg.id)
                val uri = FileProvider.getUriForFile(this, "$packageName.files", file)
                ClipData.newUri(contentResolver, "Immagine dal PC", uri)
            }
        }
        main.post {
            try { getSystemService(ClipboardManager::class.java).setPrimaryClip(clip) } catch (_: Exception) {}
        }
    }

    private fun saveImage(png: ByteArray, id: Long): File {
        val dir = File(cacheDir, "clip").apply { mkdirs() }
        dir.listFiles()?.sortedByDescending { it.lastModified() }?.drop(4)?.forEach { it.delete() } // keep the last few
        return File(dir, "pc_$id.png").apply { writeBytes(png) }
    }

    // ---------------------------------------------------------------- helpers

    private fun sleep(ms: Long) {
        if (ms <= 0) return
        try { synchronized(wake) { wake.wait(ms) } } catch (_: InterruptedException) {}
    }

    private fun setStatus(s: String) {
        if (status == s) return
        status = s
        try { getSystemService(NotificationManager::class.java).notify(NOTIF_ID, notification(s)) } catch (_: Exception) {}
    }

    private fun notification(text: String): Notification {
        val open = PendingIntent.getActivity(
            this, 0, Intent(this, MainActivity::class.java), PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
        )
        return NotificationCompat.Builder(this, CHANNEL)
            .setSmallIcon(R.drawable.ic_clip)
            .setContentTitle("ClipSync")
            .setContentText(text)
            .setContentIntent(open)
            .setOngoing(true)
            .setSilent(true)
            .build()
    }
}

fun Closeable.closeQuietly() {
    try { close() } catch (_: Exception) {}
}
