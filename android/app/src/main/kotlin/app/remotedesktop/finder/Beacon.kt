package app.remotedesktop.finder

import android.Manifest
import android.bluetooth.BluetoothManager
import android.bluetooth.le.AdvertiseCallback
import android.bluetooth.le.AdvertiseData
import android.bluetooth.le.AdvertiseSettings
import android.content.Context
import android.content.pm.PackageManager
import android.os.Build
import android.os.Handler
import android.os.Looper
import app.remotedesktop.findcore.FindProtocol

/**
 * Walk-away lock, phone side: a short Bluetooth broadcast that only the paired PC can
 * recognise. It carries an 8-byte code made from a secret the PC sent, changing every
 * 30 seconds, so nobody else can follow the phone with it. No name, not connectable.
 */
class Beacon(private val context: Context, private val store: Store) {
    private val handler = Handler(Looper.getMainLooper())
    private var running = false
    private var callback: AdvertiseCallback? = null

    fun canRun() = Build.VERSION.SDK_INT < 31 || context.checkSelfPermission(Manifest.permission.BLUETOOTH_ADVERTISE) == PackageManager.PERMISSION_GRANTED

    fun update() {
        val want = store.proxOn && store.proxKey != null && store.pc != null && canRun()
        if (want && !running) {
            running = true
            cycle()
        } else if (!want && running) {
            running = false
            handler.removeCallbacksAndMessages(null)
            stopAdvert()
        }
    }

    fun stop() {
        running = false
        handler.removeCallbacksAndMessages(null)
        stopAdvert()
    }

    private val tick = Runnable { cycle() }

    private fun cycle() {
        if (!running) return
        stopAdvert()
        val key = store.proxKey ?: return
        val window = System.currentTimeMillis() / 1000 / 30
        startAdvert(FindProtocol.proximityToken(key, window))
        // Change the code at the start of the next 30-second window.
        val next = (window + 1) * 30_000 - System.currentTimeMillis() + 200
        handler.postDelayed(tick, next)
    }

    @Suppress("MissingPermission")
    private fun startAdvert(token: ByteArray) {
        val adv = context.getSystemService(BluetoothManager::class.java)?.adapter?.bluetoothLeAdvertiser ?: return
        val settings = AdvertiseSettings.Builder()
            .setAdvertiseMode(AdvertiseSettings.ADVERTISE_MODE_LOW_POWER)
            .setTxPowerLevel(AdvertiseSettings.ADVERTISE_TX_POWER_MEDIUM)
            .setConnectable(false)
            .build()
        val data = AdvertiseData.Builder().setIncludeDeviceName(false).addManufacturerData(0xFFFF, token).build()
        val cb = object : AdvertiseCallback() {}
        callback = cb
        runCatching { adv.startAdvertising(settings, data, cb) }
    }

    @Suppress("MissingPermission")
    private fun stopAdvert() {
        val cb = callback ?: return
        callback = null
        runCatching { context.getSystemService(BluetoothManager::class.java)?.adapter?.bluetoothLeAdvertiser?.stopAdvertising(cb) }
    }
}
