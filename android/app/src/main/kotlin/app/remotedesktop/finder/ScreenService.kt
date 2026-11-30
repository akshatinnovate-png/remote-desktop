package app.remotedesktop.finder

import android.accessibilityservice.AccessibilityService
import android.accessibilityservice.GestureDescription
import android.app.KeyguardManager
import android.os.PowerManager
import android.graphics.Bitmap
import android.graphics.Path
import android.os.Build
import android.os.Handler
import android.os.HandlerThread
import android.view.Display
import android.view.WindowManager
import android.content.Intent
import android.graphics.Rect
import android.os.Bundle
import android.view.accessibility.AccessibilityEvent
import android.view.accessibility.AccessibilityNodeInfo
import org.json.JSONArray
import org.json.JSONObject
import androidx.annotation.RequiresApi
import java.io.ByteArrayOutputStream
import java.util.concurrent.Executor

/**
 * Screen sharing without the "Start now" prompt: an accessibility service (switched on once
 * by the user in Settings) can take screenshots and perform taps. Android rate-limits
 * accessibility screenshots, so this is a live view of a few frames a second, not video.
 * Nothing is captured until the paired PC starts a session, and a notification shows while it runs.
 */
class ScreenService : AccessibilityService() {
    private val thread = HandlerThread("screen").apply { start() }
    private val handler = Handler(thread.looper)
    private val executor = Executor { handler.post(it) }
    private var onFrame: ((Int, Int, ByteArray) -> Unit)? = null
    private var onStatus: ((String) -> Unit)? = null
    private var lastStatus = ""
    private var locked = false
    private var last: Bitmap? = null
    private var lastSentAt = 0L

    override fun onServiceConnected() {
        instance = this
    }

    override fun onAccessibilityEvent(event: AccessibilityEvent?) {}

    override fun onInterrupt() {}

    override fun onDestroy() {
        stopCapture()
        if (instance === this) instance = null
        thread.quitSafely()
        super.onDestroy()
    }

    // ---------- capture ----------

    fun startCapture(onFrame: (Int, Int, ByteArray) -> Unit, onStatus: (String) -> Unit): Boolean {
        if (Build.VERSION.SDK_INT < 30) return false
        this.onFrame = onFrame
        this.onStatus = onStatus
        lastStatus = ""
        locked = false
        last = null
        lastSentAt = 0
        handler.removeCallbacksAndMessages(null)
        handler.post { shoot() }
        return true
    }

    fun stopCapture() {
        onFrame = null
        onStatus = null
        handler.removeCallbacksAndMessages(null)
        // The capture thread owns the last bitmap: let it clean up.
        handler.post {
            last?.recycle()
            last = null
        }
    }

    val isCapturing get() = onFrame != null

    // Tell the PC why there's no new picture (sent only when it changes).
    private fun status(s: String) {
        if (s == lastStatus) return
        lastStatus = s
        if (s.isNotEmpty()) onStatus?.invoke(s)
    }

    @RequiresApi(30)
    private fun shoot() {
        if (onFrame == null) return
        // A sleeping screen photographs as black: say so instead.
        if (!getSystemService(PowerManager::class.java).isInteractive) {
            status("screen-off")
            next(1000)
            return
        }
        // Lock state is a lasting banner on the PC, so report both directions.
        val nowLocked = getSystemService(KeyguardManager::class.java).isKeyguardLocked
        if (nowLocked != locked) {
            locked = nowLocked
            onStatus?.invoke(if (nowLocked) "locked" else "unlocked")
        }
        takeScreenshot(Display.DEFAULT_DISPLAY, executor, object : TakeScreenshotCallback {
            override fun onSuccess(result: ScreenshotResult) {
                try {
                    val hw = Bitmap.wrapHardwareBuffer(result.hardwareBuffer, result.colorSpace)
                    result.hardwareBuffer.close()
                    if (hw != null) send(hw)
                } catch (e: Exception) {
                    // a frame lost is fine
                }
                next(FRAME_MS)
            }

            override fun onFailure(errorCode: Int) {
                when (errorCode) {
                    ERROR_TAKE_SCREENSHOT_INTERVAL_TIME_SHORT -> {}
                    5 -> status("secure") // ERROR_TAKE_SCREENSHOT_SECURE_WINDOW (Android 14+)
                    else -> status("error:$errorCode")
                }
                next(if (errorCode == ERROR_TAKE_SCREENSHOT_INTERVAL_TIME_SHORT) 300 else 1500)
            }
        })
    }

    @RequiresApi(30)
    private fun next(delayMs: Long) {
        if (onFrame != null) handler.postDelayed({ shoot() }, delayMs)
    }

    private fun send(hardware: Bitmap) {
        val cb = onFrame ?: return
        // Hardware bitmaps can't be compressed: copy, shrink to a phone-sized stream.
        val soft = hardware.copy(Bitmap.Config.ARGB_8888, false)
        hardware.recycle()
        val scale = minOf(1f, MAX_WIDTH.toFloat() / soft.width)
        val w = (soft.width * scale).toInt().coerceAtLeast(1)
        val h = (soft.height * scale).toInt().coerceAtLeast(1)
        val small = if (scale < 1f) Bitmap.createScaledBitmap(soft, w, h, true).also { soft.recycle() } else soft
        // Skip unchanged screens, but send one at least every few seconds.
        val prev = last
        val now = System.currentTimeMillis()
        if (prev != null && prev.sameAs(small) && now - lastSentAt < KEEPALIVE_MS) {
            small.recycle()
            return
        }
        prev?.recycle()
        last = small
        lastSentAt = now
        lastStatus = "" // a picture clears the note on the PC, so a repeat must be sent again
        val out = ByteArrayOutputStream()
        small.compress(Bitmap.CompressFormat.JPEG, QUALITY, out)
        cb(w, h, out.toByteArray())
    }

    // ---------- control ----------

    private fun realSize(): Pair<Int, Int> {
        val wm = getSystemService(WindowManager::class.java)
        return if (Build.VERSION.SDK_INT >= 30) {
            val b = wm.currentWindowMetrics.bounds
            b.width() to b.height()
        } else {
            @Suppress("DEPRECATION")
            val m = android.util.DisplayMetrics().also { wm.defaultDisplay.getRealMetrics(it) }
            m.widthPixels to m.heightPixels
        }
    }

    /** Scaled stream size for the current screen. */
    fun streamSize(): IntArray {
        val (w, h) = realSize()
        val scale = minOf(1f, MAX_WIDTH.toFloat() / w)
        return intArrayOf((w * scale).toInt(), (h * scale).toInt())
    }

    fun tap(x: Double, y: Double): Boolean {
        val (w, h) = realSize()
        val path = Path().apply { moveTo((x.coerceIn(0.0, 1.0) * (w - 1)).toFloat(), (y.coerceIn(0.0, 1.0) * (h - 1)).toFloat()) }
        return dispatchGesture(GestureDescription.Builder().addStroke(GestureDescription.StrokeDescription(path, 0, 60)).build(), null, null)
    }

    fun swipe(x1: Double, y1: Double, x2: Double, y2: Double, ms: Int): Boolean {
        val (w, h) = realSize()
        val path = Path().apply {
            moveTo((x1.coerceIn(0.0, 1.0) * (w - 1)).toFloat(), (y1.coerceIn(0.0, 1.0) * (h - 1)).toFloat())
            lineTo((x2.coerceIn(0.0, 1.0) * (w - 1)).toFloat(), (y2.coerceIn(0.0, 1.0) * (h - 1)).toFloat())
        }
        val duration = ms.toLong().coerceIn(50, 3000)
        return dispatchGesture(GestureDescription.Builder().addStroke(GestureDescription.StrokeDescription(path, 0, duration)).build(), null, null)
    }

    fun global(key: String): Boolean {
        val action = when (key) {
            "back" -> GLOBAL_ACTION_BACK
            "home" -> GLOBAL_ACTION_HOME
            "recents" -> GLOBAL_ACTION_RECENTS
            "notifications" -> GLOBAL_ACTION_NOTIFICATIONS
            "lock" -> if (Build.VERSION.SDK_INT >= 28) GLOBAL_ACTION_LOCK_SCREEN else return false
            else -> return false
        }
        return performGlobalAction(action)
    }

    // ---------- the PC's assistant ("AI drives the phone") ----------

    private val nodes = HashMap<Int, AccessibilityNodeInfo>()

    /** The current screen as a numbered list of what can be read or touched. */
    @Synchronized
    fun uiTree(): JSONObject? {
        nodes.clear()
        val root = rootInActiveWindow ?: return JSONObject().put("app", "").put("nodes", JSONArray()).put("note", "no readable window (locked or screen off)")
        val list = JSONArray()
        val rect = Rect()
        fun walk(n: AccessibilityNodeInfo, depth: Int) {
            if (list.length() >= 200 || depth > 40) return
            if (!n.isVisibleToUser) return
            val text = n.text?.toString()?.trim().orEmpty()
            val desc = n.contentDescription?.toString()?.trim().orEmpty()
            val useful = n.isClickable || n.isEditable || n.isScrollable || n.isCheckable || text.isNotEmpty() || desc.isNotEmpty()
            if (useful) {
                val id = list.length() + 1
                nodes[id] = n
                n.getBoundsInScreen(rect)
                val o = JSONObject().put("id", id).put("cls", n.className?.toString()?.substringAfterLast('.') ?: "")
                if (text.isNotEmpty()) o.put("text", text.take(120))
                if (desc.isNotEmpty() && desc != text) o.put("desc", desc.take(120))
                if (n.isClickable) o.put("click", true)
                if (n.isEditable) o.put("edit", true)
                if (n.isScrollable) o.put("scroll", true)
                if (n.isCheckable) o.put("checked", n.isChecked)
                o.put("b", JSONArray(listOf(rect.left, rect.top, rect.right, rect.bottom)))
                list.put(o)
            }
            for (i in 0 until n.childCount) n.getChild(i)?.let { walk(it, depth + 1) }
        }
        walk(root, 0)
        val (w, h) = realSize()
        return JSONObject().put("app", root.packageName?.toString() ?: "").put("w", w).put("h", h).put("nodes", list)
    }

    /** act: click | type | scroll | back | home | recents | notifications | open (app name). */
    @Synchronized
    fun uiAct(a: JSONObject): Boolean {
        val node = nodes[a.optInt("id", -1)]
        return when (a.optString("act")) {
            "click" -> node != null && (clickable(node)?.performAction(AccessibilityNodeInfo.ACTION_CLICK) == true || tapNode(node))
            "type" -> {
                val target = node ?: findFocus(AccessibilityNodeInfo.FOCUS_INPUT) ?: return false
                val args = Bundle().apply { putCharSequence(AccessibilityNodeInfo.ACTION_ARGUMENT_SET_TEXT_CHARSEQUENCE, a.optString("text")) }
                target.performAction(AccessibilityNodeInfo.ACTION_SET_TEXT, args)
            }
            "scroll" -> {
                val down = a.optString("dir", "down") != "up"
                val target = node ?: return swipe(0.5, if (down) 0.7 else 0.3, 0.5, if (down) 0.3 else 0.7, 300)
                generateSequence(target) { it.parent }.firstOrNull { it.isScrollable }
                    ?.performAction(if (down) AccessibilityNodeInfo.ACTION_SCROLL_FORWARD else AccessibilityNodeInfo.ACTION_SCROLL_BACKWARD) ?: false
            }
            "back", "home", "recents", "notifications" -> global(a.optString("act"))
            "open" -> openApp(a.optString("app"))
            else -> false
        }
    }

    private fun clickable(n: AccessibilityNodeInfo) = generateSequence(n) { it.parent }.firstOrNull { it.isClickable }

    private fun tapNode(n: AccessibilityNodeInfo): Boolean {
        val r = Rect()
        n.getBoundsInScreen(r)
        val (w, h) = realSize()
        if (r.isEmpty || w == 0 || h == 0) return false
        return tap(r.exactCenterX().toDouble() / w, r.exactCenterY().toDouble() / h)
    }

    private fun openApp(name: String): Boolean {
        if (name.isBlank()) return false
        val pm = packageManager
        val launcher = Intent(Intent.ACTION_MAIN).addCategory(Intent.CATEGORY_LAUNCHER)
        val apps = pm.queryIntentActivities(launcher, 0)
        val match = apps.firstOrNull { it.loadLabel(pm).toString().equals(name, true) }
            ?: apps.firstOrNull { it.loadLabel(pm).toString().contains(name, true) }
            ?: apps.firstOrNull { it.activityInfo.packageName.contains(name.replace(" ", ""), true) }
            ?: return false
        val intent = pm.getLaunchIntentForPackage(match.activityInfo.packageName)?.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK) ?: return false
        return runCatching { startActivity(intent) }.isSuccess
    }

    companion object {
        @Volatile
        var instance: ScreenService? = null
            private set

        private const val MAX_WIDTH = 720
        private const val QUALITY = 55
        // Android allows an accessibility screenshot roughly every 333 ms; aim just above that.
        private const val FRAME_MS = 400L
        private const val KEEPALIVE_MS = 5000L
    }
}
