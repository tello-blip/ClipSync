package com.crosscopy.clipsync

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent

/** Restarts the service after a reboot or an app update, if the user had started it. */
class BootReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        if (intent.action != Intent.ACTION_BOOT_COMPLETED && intent.action != Intent.ACTION_MY_PACKAGE_REPLACED) return
        val cfg = Config(context)
        // Some vendors refuse background service starts: never crash, the user can start it from the app.
        if (cfg.enabled && cfg.key() != null) try { ClipService.start(context) } catch (_: Exception) {}
    }
}
