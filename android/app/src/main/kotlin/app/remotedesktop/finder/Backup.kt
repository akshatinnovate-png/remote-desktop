package app.remotedesktop.finder

import android.Manifest
import android.content.ContentUris
import android.content.Context
import android.content.pm.PackageManager
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import android.os.Build
import android.provider.MediaStore
import app.remotedesktop.findcore.Crypto
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import org.json.JSONObject

/**
 * Photo backup: new photos are copied to the paired PC (Pictures\Phone backup) while the
 * phone is on Wi-Fi and the PC is online, as encrypted events through the server.
 */
class Backup(private val context: Context, private val store: Store, private val send: (JSONObject) -> Boolean) {
    private val done = ConcurrentHashMap<String, CountDownLatch>()
    @Volatile private var running = false

    fun permission() = if (Build.VERSION.SDK_INT >= 33) Manifest.permission.READ_MEDIA_IMAGES else Manifest.permission.READ_EXTERNAL_STORAGE

    fun hasPermission() = context.checkSelfPermission(permission()) == PackageManager.PERMISSION_GRANTED

    private fun onWifi(): Boolean {
        val cm = context.getSystemService(ConnectivityManager::class.java)
        val caps = cm.getNetworkCapabilities(cm.activeNetwork) ?: return false
        return caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_METERED)
    }

    /** The PC confirmed it saved a photo. */
    fun confirmed(id: String) {
        done[id]?.countDown()
    }

    /** Sends photos taken since the last backup (oldest first); stops at the first failure. */
    fun runOnce() {
        if (running || !store.photoBackup || store.pc == null || !hasPermission() || !onWifi()) return
        running = true
        try {
            val since = store.backupSince
            val projection = arrayOf(MediaStore.Images.Media._ID, MediaStore.Images.Media.DISPLAY_NAME, MediaStore.Images.Media.SIZE, MediaStore.Images.Media.DATE_ADDED)
            val cursor = context.contentResolver.query(
                MediaStore.Images.Media.EXTERNAL_CONTENT_URI, projection,
                "${MediaStore.Images.Media.DATE_ADDED} > ?", arrayOf((since / 1000).toString()),
                "${MediaStore.Images.Media.DATE_ADDED} ASC",
            ) ?: return
            cursor.use { c ->
                var count = 0
                while (c.moveToNext() && count < 25) {
                    val id = c.getLong(0)
                    val name = c.getString(1) ?: "photo-$id.jpg"
                    val size = c.getLong(2)
                    val added = c.getLong(3) * 1000
                    if (size <= 0 || size > 100L * 1024 * 1024) {
                        store.backupSince = added
                        continue
                    }
                    if (!sendOne(id, name, size)) return
                    store.backupSince = added
                    count++
                }
            }
        } finally {
            running = false
        }
    }

    private fun sendOne(mediaId: Long, name: String, size: Long): Boolean {
        val uri = ContentUris.withAppendedId(MediaStore.Images.Media.EXTERNAL_CONTENT_URI, mediaId)
        val id = "p$mediaId-${size}"
        val latch = CountDownLatch(1)
        done[id] = latch
        try {
            if (!send(JSONObject().put("type", "backup-start").put("id", id).put("name", name).put("size", size))) return false
            var chunks = 0
            context.contentResolver.openInputStream(uri)?.use { input ->
                val buf = ByteArray(CHUNK)
                while (true) {
                    var n = 0
                    while (n < buf.size) {
                        val r = input.read(buf, n, buf.size - n)
                        if (r < 0) break
                        n += r
                    }
                    if (n == 0) break
                    if (!send(JSONObject().put("type", "backup-chunk").put("id", id).put("idx", chunks).put("data", Crypto.b64(buf.copyOf(n))))) return false
                    chunks++
                    if (n < buf.size) break
                }
            } ?: return false
            if (!send(JSONObject().put("type", "backup-end").put("id", id).put("chunks", chunks))) return false
            return latch.await(60, TimeUnit.SECONDS)
        } catch (e: Exception) {
            return false
        } finally {
            done.remove(id)
        }
    }

    companion object {
        const val CHUNK = 192 * 1024
    }
}
