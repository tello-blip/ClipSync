package com.crosscopy.clipsync

import android.Manifest
import android.annotation.SuppressLint
import android.app.Activity
import android.app.AlertDialog
import android.bluetooth.BluetoothDevice
import android.bluetooth.BluetoothManager
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.os.PowerManager
import android.provider.Settings
import android.text.InputType
import android.view.View
import android.widget.Button
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.TextView
import android.widget.Toast
import java.io.DataInputStream
import kotlin.concurrent.thread

class MainActivity : Activity() {

    private lateinit var cfg: Config
    private lateinit var statusView: TextView
    private lateinit var messageView: TextView
    private val handler = Handler(Looper.getMainLooper())
    private val refresh = object : Runnable {
        override fun run() { updateStatus(); handler.postDelayed(this, 1_000) }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        cfg = Config(this)
        setContentView(buildLayout())
        requestNeededPermissions()
    }

    override fun onResume() { super.onResume(); handler.post(refresh) }
    override fun onPause() { super.onPause(); handler.removeCallbacks(refresh) }

    // ---------------------------------------------------------------- UI

    private fun buildLayout(): View {
        val pad = (16 * resources.displayMetrics.density).toInt()
        val col = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL; setPadding(pad, pad, pad, pad) }

        fun title(text: String) = col.addView(TextView(this).apply {
            this.text = text; textSize = 18f; setPadding(0, pad, 0, pad / 3)
        })
        fun note(text: String) = col.addView(TextView(this).apply { this.text = text; alpha = 0.7f })
        fun button(text: String, onClick: () -> Unit) = col.addView(Button(this).apply {
            this.text = text; setOnClickListener { onClick() }
        })

        statusView = TextView(this).apply { textSize = 16f }
        col.addView(statusView)
        messageView = TextView(this).apply { setPadding(0, pad / 2, 0, 0) }
        col.addView(messageView)

        button("Avvia") {
            cfg.enabled = true
            if (cfg.key() == null) message("Prima associa il PC.") else ClipService.start(this)
        }
        button("Ferma") { cfg.enabled = false; ClipService.stop(this) }

        title("Associa via Bluetooth (consigliato)")
        note("1. Accoppia telefono e PC nelle impostazioni Bluetooth.\n2. Avvia ClipSync sul PC.\n3. Premi \"Associa\" e conferma sul PC.")
        button("Impostazioni Bluetooth") { startActivity(Intent(Settings.ACTION_BLUETOOTH_SETTINGS)) }
        button("Associa via Bluetooth…") { chooseBluetoothDevice() }

        title("Associa con codice (solo Wi-Fi)")
        note("Sul PC: icona ClipSync → \"Codice di associazione manuale\". Il PC trova poi il tablet da solo sulla rete Wi-Fi.")
        val codeField = EditText(this).apply { hint = "Codice segreto"; inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS or InputType.TYPE_TEXT_FLAG_CAP_CHARACTERS }
        col.addView(codeField)
        button("Associa con codice") { pairWithCode(codeField.text.toString()) }

        title("Batteria")
        note("Per restare connesso a schermo spento, escludi ClipSync dall'ottimizzazione batteria.")
        button("Non ottimizzare la batteria") { askIgnoreBatteryOptimizations() }

        return ScrollView(this).apply { fitsSystemWindows = true; addView(col) }
    }

    private fun updateStatus() {
        val paired = cfg.key() != null
        statusView.text = buildString {
            append(if (paired) "Associato a: ${cfg.pcName ?: "PC"}" else "Non associato")
            if (paired) append("\nBluetooth: ${if (cfg.btAddress != null) "sì" else "no (solo Wi-Fi)"}")
            append("\nStato: ${ClipService.status}")
        }
    }

    private fun message(text: String) = runOnUiThread { messageView.text = text }

    // ---------------------------------------------------------------- pairing

    @SuppressLint("MissingPermission")
    private fun chooseBluetoothDevice() {
        if (Build.VERSION.SDK_INT >= 31 && checkSelfPermission(Manifest.permission.BLUETOOTH_CONNECT) != PackageManager.PERMISSION_GRANTED) {
            requestPermissions(arrayOf(Manifest.permission.BLUETOOTH_CONNECT), 2)
            return
        }
        val adapter = getSystemService(BluetoothManager::class.java)?.adapter
        if (adapter == null || !adapter.isEnabled) { message("Attiva il Bluetooth."); return }
        val devices = adapter.bondedDevices.sortedBy { it.name ?: it.address }
        if (devices.isEmpty()) { message("Nessun dispositivo accoppiato: accoppia prima il PC nelle impostazioni Bluetooth."); return }
        AlertDialog.Builder(this)
            .setTitle("Scegli il tuo PC")
            .setItems(devices.map { it.name ?: it.address }.toTypedArray()) { _, i -> pairBluetooth(devices[i]) }
            .show()
    }

    @SuppressLint("MissingPermission")
    private fun pairBluetooth(device: BluetoothDevice) {
        message("Connessione a ${device.name}… conferma l'associazione sul PC.")
        thread {
            try {
                device.createRfcommSocketToServiceRecord(Protocol.SERVICE_UUID).use { sock ->
                    sock.connect()
                    val out = sock.outputStream
                    synchronized(out) { out.write(Protocol.MODE_PAIR) }
                    Protocol.writeFrame(out, phoneName().toByteArray(Charsets.UTF_8))
                    val body = Protocol.readFrame(DataInputStream(sock.inputStream))
                    if (body.size < 32) throw IllegalStateException("risposta non valida")
                    cfg.setKey(body.copyOfRange(0, 32))
                    cfg.btAddress = device.address
                    cfg.pcName = device.name
                }
                message("Associato a ${device.name}.")
                startAfterPairing()
            } catch (e: Exception) {
                message("Associazione non riuscita. ClipSync è aperto sul PC e hai premuto Sì?\n(${e.message})")
            }
        }
    }

    private fun pairWithCode(code: String) {
        val key = Protocol.decodeCode(code)
        if (key == null) { message("Codice non valido."); return }
        cfg.setKey(key)
        cfg.pcName = "PC (codice)"
        message("Associato con codice. Il PC si collegherà entro un paio di minuti.")
        startAfterPairing()
    }

    private fun startAfterPairing() = runOnUiThread {
        cfg.enabled = true
        ClipService.stop(this)
        ClipService.start(this)
    }

    private fun phoneName(): String =
        Settings.Global.getString(contentResolver, Settings.Global.DEVICE_NAME) ?: "${Build.MANUFACTURER} ${Build.MODEL}"

    // ---------------------------------------------------------------- permissions

    private fun requestNeededPermissions() {
        val wanted = buildList {
            if (Build.VERSION.SDK_INT >= 33) add(Manifest.permission.POST_NOTIFICATIONS)
            if (Build.VERSION.SDK_INT >= 31) add(Manifest.permission.BLUETOOTH_CONNECT)
        }.filter { checkSelfPermission(it) != PackageManager.PERMISSION_GRANTED }
        if (wanted.isNotEmpty()) requestPermissions(wanted.toTypedArray(), 1)
    }

    @SuppressLint("BatteryLife")
    private fun askIgnoreBatteryOptimizations() {
        val pm = getSystemService(PowerManager::class.java)
        if (pm.isIgnoringBatteryOptimizations(packageName)) {
            Toast.makeText(this, "Già escluso dall'ottimizzazione", Toast.LENGTH_SHORT).show()
            return
        }
        startActivity(Intent(Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS, Uri.parse("package:$packageName")))
    }
}
