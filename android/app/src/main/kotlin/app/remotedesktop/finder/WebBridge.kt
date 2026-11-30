package app.remotedesktop.finder

import android.content.ContentValues
import android.content.Context
import android.net.Uri
import android.os.Build
import android.os.Environment
import android.os.Handler
import android.os.Looper
import android.provider.MediaStore
import android.provider.OpenableColumns
import android.webkit.JavascriptInterface
import android.widget.Toast
import app.remotedesktop.findcore.Crypto
import java.io.File
import java.io.OutputStream
import java.util.concurrent.ConcurrentHashMap
import org.json.JSONObject

/**
 * window.RDNative: what the remote-desktop page (shown in the My PC tab) can ask of the app.
 * Only answers while the page is our own server's (checked by [allowed]).
 */
class WebBridge(
    private val context: Context,
    private val store: Store,
    private val allowed: () -> Boolean,
    private val onViewing: (Boolean) -> Unit,
    private val onOpenTab: (Int) -> Unit,
) {
    private val main = Handler(Looper.getMainLooper())
    private val saves = ConcurrentHashMap<String, Pair<OutputStream, () -> Unit>>()

    /** Something shared into the app (Share → Remote Desktop), waiting for the page to take it. */
    @Volatile
    var pendingShare: Share? = null

    class Share(val text: String?, val uri: Uri?, val name: String, val mime: String, val size: Long)

    /** The phone's pairing code: the PC sends alerts for this phone straight to the app. */
    @JavascriptInterface
    fun deviceCode(): String = if (allowed() && store.enabled) store.code else ""

    @JavascriptInterface
    fun isPaired(): Boolean = allowed() && store.pc != null

    /** The page switched between its dashboard and the full-screen remote screen. */
    @JavascriptInterface
    fun viewing(on: Boolean) {
        if (allowed()) main.post { onViewing(on) }
    }

    @JavascriptInterface
    fun openTab(index: Int) {
        if (allowed()) main.post { onOpenTab(index) }
    }

    // ----- downloads from the PC: saved to the phone's Downloads folder -----

    @JavascriptInterface
    fun saveStart(name: String, mime: String): String {
        if (!allowed()) return ""
        val safe = File(name).name.ifEmpty { "download" }
        val id = Crypto.b64(Crypto.randomBytes(6))
        val (out, done) = if (Build.VERSION.SDK_INT >= 29) {
            val values = ContentValues().apply {
                put(MediaStore.Downloads.DISPLAY_NAME, safe)
                put(MediaStore.Downloads.MIME_TYPE, mime.ifEmpty { "application/octet-stream" })
                put(MediaStore.Downloads.IS_PENDING, 1)
            }
            val uri = context.contentResolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values) ?: return ""
            val stream = context.contentResolver.openOutputStream(uri) ?: return ""
            stream to {
                values.clear()
                values.put(MediaStore.Downloads.IS_PENDING, 0)
                context.contentResolver.update(uri, values, null, null)
                Unit
            }
        } else {
            val dir = context.getExternalFilesDir(Environment.DIRECTORY_DOWNLOADS) ?: context.filesDir
            File(dir, safe).outputStream() to {}
        }
        saves[id] = out to done
        return id
    }

    @JavascriptInterface
    fun saveChunk(id: String, b64: String) {
        saves[id]?.first?.write(Crypto.unb64(b64))
    }

    @JavascriptInterface
    fun saveEnd(id: String) {
        val (out, done) = saves.remove(id) ?: return
        out.close()
        done()
        main.post { Toast.makeText(context, "Saved to Downloads", Toast.LENGTH_SHORT).show() }
    }

    // ----- Share → Remote Desktop -----

    /** JSON {kind: "text"|"file", text?, name, mime, size} or "" when nothing is waiting. */
    @JavascriptInterface
    fun shared(): String {
        val s = pendingShare ?: return ""
        if (!allowed()) return ""
        return JSONObject().put("kind", if (s.uri != null) "file" else "text").put("text", s.text).put("name", s.name).put("mime", s.mime).put("size", s.size).toString()
    }

    /** Base64 of the shared file from [offset], at most [length] bytes. */
    @JavascriptInterface
    fun sharedChunk(offset: Long, length: Int): String {
        val uri = pendingShare?.uri ?: return ""
        if (!allowed()) return ""
        context.contentResolver.openInputStream(uri)?.use { input ->
            var skip = offset
            while (skip > 0) {
                val n = input.skip(skip)
                if (n <= 0) break
                skip -= n
            }
            val buf = ByteArray(length.coerceIn(1, 1024 * 1024))
            var n = 0
            while (n < buf.size) {
                val r = input.read(buf, n, buf.size - n)
                if (r < 0) break
                n += r
            }
            return Crypto.b64(buf.copyOf(n))
        }
        return ""
    }

    @JavascriptInterface
    fun sharedDone() {
        pendingShare = null
    }

    companion object {
        fun describe(context: Context, uri: Uri, mime: String?): Share {
            var name = "shared file"
            var size = -1L
            runCatching {
                context.contentResolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE), null, null, null)?.use { c ->
                    if (c.moveToFirst()) {
                        name = c.getString(0) ?: name
                        size = if (c.isNull(1)) -1 else c.getLong(1)
                    }
                }
            }
            return Share(null, uri, name, mime ?: context.contentResolver.getType(uri) ?: "application/octet-stream", size)
        }
    }
}
