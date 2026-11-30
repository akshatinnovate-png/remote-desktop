package app.remotedesktop.finder

import android.Manifest
import android.annotation.SuppressLint
import android.content.Context
import android.content.pm.PackageManager
import android.location.Location
import android.location.LocationListener
import android.location.LocationManager
import android.os.BatteryManager
import android.os.Build
import android.os.Looper
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import org.json.JSONObject

/**
 * Finds the phone's position. Apps can't switch location on, so when it's off this
 * reports that, plus the last position the phone knew.
 */
class Locator(private val context: Context, private val store: Store) {
    private val lm = context.getSystemService(LocationManager::class.java)
    private val executor = Executors.newSingleThreadExecutor()

    fun hasPermission() =
        context.checkSelfPermission(Manifest.permission.ACCESS_FINE_LOCATION) == PackageManager.PERMISSION_GRANTED ||
            context.checkSelfPermission(Manifest.permission.ACCESS_COARSE_LOCATION) == PackageManager.PERMISSION_GRANTED

    fun isLocationOn(): Boolean =
        if (Build.VERSION.SDK_INT >= 28) lm.isLocationEnabled
        else lm.isProviderEnabled(LocationManager.GPS_PROVIDER) || lm.isProviderEnabled(LocationManager.NETWORK_PROVIDER)

    /** Blocks up to [timeoutMs] for a fresh fix. Never throws. */
    fun locate(timeoutMs: Long = 20_000): JSONObject {
        val out = JSONObject()
        battery(out)
        val on = isLocationOn()
        out.put("locOn", on)
        if (!hasPermission()) return withLast(out.put("error", "no-permission"))
        val fix = if (on) fresh(timeoutMs) ?: lastKnown() else lastKnown()
        if (fix == null) return withLast(out)
        put(out, fix)
        if (on) store.lastFix = JSONObject(out.toString())
        return out
    }

    private fun withLast(out: JSONObject): JSONObject {
        store.lastFix?.let { out.put("last", it) }
        return out
    }

    private fun put(out: JSONObject, l: Location) {
        out.put("lat", l.latitude).put("lon", l.longitude).put("acc", l.accuracy.toDouble()).put("at", l.time).put("provider", l.provider ?: "")
    }

    private fun battery(out: JSONObject) {
        val bm = context.getSystemService(BatteryManager::class.java)
        out.put("battery", bm.getIntProperty(BatteryManager.BATTERY_PROPERTY_CAPACITY))
        out.put("charging", bm.isCharging)
    }

    private fun providers(): List<String> {
        val list = mutableListOf<String>()
        if (Build.VERSION.SDK_INT >= 31 && lm.hasProvider(LocationManager.FUSED_PROVIDER)) list += LocationManager.FUSED_PROVIDER
        for (p in listOf(LocationManager.GPS_PROVIDER, LocationManager.NETWORK_PROVIDER)) if (lm.isProviderEnabled(p)) list += p
        return list
    }

    @SuppressLint("MissingPermission")
    private fun lastKnown(): Location? =
        listOf(LocationManager.GPS_PROVIDER, LocationManager.NETWORK_PROVIDER, LocationManager.PASSIVE_PROVIDER)
            .mapNotNull { runCatching { lm.getLastKnownLocation(it) }.getOrNull() }
            .maxByOrNull { it.time }

    @SuppressLint("MissingPermission")
    private fun fresh(timeoutMs: Long): Location? {
        val providers = providers()
        if (providers.isEmpty()) return null
        val latch = CountDownLatch(1)
        var best: Location? = null
        val take = { l: Location? ->
            if (l != null) synchronized(this) { if (best == null || l.accuracy < best!!.accuracy) best = l }
            latch.countDown()
        }
        if (Build.VERSION.SDK_INT >= 30) {
            for (p in providers) runCatching { lm.getCurrentLocation(p, null, executor) { take(it) } }
        } else {
            val listener = object : LocationListener {
                override fun onLocationChanged(l: Location) = take(l)
                @Deprecated("Deprecated in Java")
                override fun onStatusChanged(provider: String?, status: Int, extras: android.os.Bundle?) {}
                override fun onProviderEnabled(provider: String) {}
                override fun onProviderDisabled(provider: String) {}
            }
            @Suppress("DEPRECATION")
            for (p in providers) runCatching { lm.requestSingleUpdate(p, listener, Looper.getMainLooper()) }
        }
        latch.await(timeoutMs, TimeUnit.MILLISECONDS)
        // Give a more accurate provider (GPS) a moment more if the first answer was coarse.
        if (best != null && best!!.accuracy > 50) Thread.sleep(3000)
        return synchronized(this) { best }
    }
}
