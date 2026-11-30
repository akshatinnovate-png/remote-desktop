package app.remotedesktop.finder

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.graphics.BitmapFactory
import android.graphics.drawable.Icon
import android.database.ContentObserver
import android.provider.MediaStore
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.CountDownLatch
import android.os.Build
import android.os.Handler
import android.os.HandlerThread
import android.os.IBinder
import android.os.PowerManager
import app.remotedesktop.findcore.Crypto
import app.remotedesktop.findcore.FindProtocol
import app.remotedesktop.findcore.PairedPc
import app.remotedesktop.findcore.PhoneActions
import app.remotedesktop.findcore.PhoneBrain
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import org.json.JSONObject

/**
 * Runs in the background (with a permanent notification) and keeps a connection to the
 * user's Remote Desktop server, so the paired PC can ring and locate this phone.
 */
class FinderService : Service(), PhoneActions {
    private lateinit var store: Store
    private lateinit var alarm: Alarm
    private lateinit var locator: Locator
    private lateinit var brain: PhoneBrain
    private val worker = Executors.newSingleThreadExecutor()
    private val thread = HandlerThread("finder").apply { start() }
    private val handler = Handler(thread.looper)
    private val http = OkHttpClient.Builder().pingInterval(25, TimeUnit.SECONDS).readTimeout(0, TimeUnit.MILLISECONDS).build()
    private var socket: WebSocket? = null
    private var backoffMs = 2000L
    private var stopped = false
    private lateinit var beacon: Beacon
    private lateinit var backup: Backup
    private val eventAcks = ConcurrentHashMap<String, Pair<CountDownLatch, IntArray>>()
    private val backupExec = Executors.newSingleThreadExecutor()
    private var photoObserver: ContentObserver? = null

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        store = Store(this)
        alarm = Alarm(this)
        locator = Locator(this, store)
        brain = PhoneBrain(store.boxKey.private, this, store.pc)
        FinderState.pcName.value = store.pc?.name
        channels(this)
        instance = this
        beacon = Beacon(this, store)
        backup = Backup(this, store) { sendEventAndWait(it) }
        beacon.update()
        // New photos: back them up shortly after they're taken.
        photoObserver = object : ContentObserver(handler) {
            override fun onChange(selfChange: Boolean) {
                handler.removeCallbacks(backupTick)
                handler.postDelayed(backupTick, 20_000)
            }
        }.also { runCatching { contentResolver.registerContentObserver(MediaStore.Images.Media.EXTERNAL_CONTENT_URI, true, it) } }
    }

    private val backupTick = Runnable { backupExec.execute { backup.runOnce() } }

    private val backupLoop = object : Runnable {
        override fun run() {
            backupExec.execute { backup.runOnce() }
            handler.postDelayed(this, 15 * 60 * 1000L)
        }
    }

    /** Settings changed in the app (backup, beacon): apply them. */
    fun settingsChanged() {
        beacon.update()
        handler.post(backupTick)
    }

    // ---------- events to the PC ----------

    /** Sends an encrypted, signed event to the paired PC. False if not connected or not paired. */
    fun sendEvent(event: JSONObject): Boolean {
        val pc = store.pc ?: return false
        val ws = socket ?: return false
        val (blob, sig) = FindProtocol.sealEvent(pc.box, event, store.signKey.private)
        return ws.send(JSONObject().put("t", "event").put("id", java.util.UUID.randomUUID().toString()).put("blob", Crypto.b64(blob)).put("sig", Crypto.b64(sig)).toString())
    }

    /** Like [sendEvent], but waits until the server passed it to the PC (false if the PC is offline). */
    fun sendEventAndWait(event: JSONObject): Boolean {
        val pc = store.pc ?: return false
        val ws = socket ?: return false
        // Don't flood a slow connection with photo pieces.
        while (ws.queueSize() > 1024 * 1024) Thread.sleep(100)
        val (blob, sig) = FindProtocol.sealEvent(pc.box, event, store.signKey.private)
        val id = java.util.UUID.randomUUID().toString()
        val latch = CountDownLatch(1)
        val delivered = IntArray(1)
        eventAcks[id] = latch to delivered
        try {
            if (!ws.send(JSONObject().put("t", "event").put("id", id).put("blob", Crypto.b64(blob)).put("sig", Crypto.b64(sig)).toString())) return false
            return latch.await(30, java.util.concurrent.TimeUnit.SECONDS) && delivered[0] > 0
        } finally {
            eventAcks.remove(id)
        }
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        when (intent?.action) {
            ACTION_STOP_ALARM -> { alarm.stop(); return START_STICKY }
            ACTION_TEST_ALARM -> { ring("This is a test."); handler.postDelayed({ stopRinging() }, 5000); return START_STICKY }
            ACTION_UNPAIR -> { brain.forgetPc(); return START_STICKY }
            ACTION_STOP_SHARING -> { stopScreen(); return START_STICKY }
        }
        val notification = statusNotification()
        if (Build.VERSION.SDK_INT >= 34) startForeground(ID_STATUS, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_SPECIAL_USE)
        else startForeground(ID_STATUS, notification)
        if (socket == null) handler.post { connect() }
        handler.removeCallbacks(reportLoop)
        handler.postDelayed(reportLoop, 60_000)
        handler.removeCallbacks(backupLoop)
        handler.postDelayed(backupLoop, 90_000)
        return START_STICKY
    }

    override fun onDestroy() {
        stopped = true
        if (instance === this) instance = null
        photoObserver?.let { contentResolver.unregisterContentObserver(it) }
        beacon.stop()
        backupExec.shutdownNow()
        socket?.close(1000, null)
        alarm.stop()
        handler.removeCallbacksAndMessages(null)
        thread.quitSafely()
        FinderState.link.value = FinderState.Link.Off
        super.onDestroy()
    }

    // ---------- connection ----------

    private fun connect() {
        if (stopped || store.serverUrl.isEmpty()) return
        FinderState.link.value = FinderState.Link.Connecting
        val request = Request.Builder().url(Store.toWebSocket(store.serverUrl) + "/ws/device").build()
        socket = http.newWebSocket(request, object : WebSocketListener() {
            override fun onMessage(webSocket: WebSocket, text: String) = onServerMessage(webSocket, text)

            override fun onClosed(webSocket: WebSocket, code: Int, reason: String) = retry(webSocket, "Disconnected")

            override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) = retry(webSocket, t.message ?: "Can't reach the server")
        })
    }

    private fun retry(ws: WebSocket, why: String) {
        if (ws != socket) return
        socket = null
        stopScreen() // nobody can be watching any more
        if (stopped) return
        FinderState.link.value = FinderState.Link.Offline
        FinderState.message.value = why
        updateNotification()
        handler.postDelayed({ connect() }, backoffMs)
        backoffMs = (backoffMs * 2).coerceAtMost(60_000)
    }

    private fun onServerMessage(ws: WebSocket, text: String) {
        val msg = runCatching { JSONObject(text) }.getOrNull() ?: return
        when (msg.optString("t")) {
            "challenge" -> {
                val sign = store.signKey
                val box = store.boxKey
                val name = store.deviceName
                val sig = Crypto.sign(sign.private, FindProtocol.registerSignedData(Crypto.unb64(msg.getString("nonce")), Crypto.rawPublic(box.public), name))
                ws.send(
                    JSONObject().put("t", "register")
                        .put("signPub", Crypto.b64(Crypto.rawPublic(sign.public)))
                        .put("boxPub", Crypto.b64(Crypto.rawPublic(box.public)))
                        .put("name", name)
                        .put("sig", Crypto.b64(sig)).toString(),
                )
            }
            "registered" -> {
                backoffMs = 2000
                FinderState.link.value = FinderState.Link.Online
                FinderState.message.value = ""
                updateNotification()
            }
            "register-failed" -> FinderState.message.value = "The server refused this phone: ${msg.optString("reason")}"
            "event-ack" -> eventAcks[msg.optString("id")]?.let { (latch, delivered) ->
                delivered[0] = msg.optInt("delivered")
                latch.countDown()
            }
            "cmd" -> worker.execute {
                // Locating can take a few seconds: answer off the connection thread.
                val reply = runCatching {
                    brain.handle(Crypto.unb64(msg.getString("blob")), Crypto.unb64(msg.getString("sig")), Crypto.unb64(msg.optString("idKey")))
                }.getOrNull() ?: return@execute
                ws.send(JSONObject().put("t", "reply").put("req", msg.getString("req")).put("blob", Crypto.b64(reply)).toString())
            }
        }
    }

    // Every 30 minutes, leave an encrypted "last seen" location with the server.
    private val reportLoop = object : Runnable {
        override fun run() {
            worker.execute { sendReport() }
            handler.postDelayed(this, REPORT_EVERY_MS)
        }
    }

    private fun sendReport() {
        val ws = socket ?: return
        if (store.pc == null || !locator.hasPermission()) return
        val fix = locator.locate(30_000)
        if (!fix.has("lat")) return
        val blob = brain.report(fix) ?: return
        ws.send(JSONObject().put("t", "report").put("blob", Crypto.b64(blob)).toString())
    }

    // ---------- PhoneActions ----------

    override fun ring(message: String) {
        handler.post { alarm.start() }
        val full = Intent(this, AlarmActivity::class.java)
            .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
            .putExtra(AlarmActivity.EXTRA_MESSAGE, message)
            .putExtra(AlarmActivity.EXTRA_PC, store.pc?.name ?: "your PC")
        val pi = PendingIntent.getActivity(this, 1, full, PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE)
        val stop = PendingIntent.getService(this, 2, Intent(this, FinderService::class.java).setAction(ACTION_STOP_ALARM), PendingIntent.FLAG_IMMUTABLE)
        val n = Notification.Builder(this, CH_ALARM)
            .setSmallIcon(R.drawable.ic_notification)
            .setContentTitle("This phone is ringing")
            .setContentText(message.ifEmpty { "Its owner is looking for it." })
            .setCategory(Notification.CATEGORY_ALARM)
            .setFullScreenIntent(pi, true)
            .setContentIntent(pi)
            .addAction(Notification.Action.Builder(Icon.createWithResource(this, R.drawable.ic_notification), "Stop", stop).build())
            .setOngoing(true)
            .build()
        getSystemService(NotificationManager::class.java).notify(ID_ALARM, n)
        // Also try to show the screen directly (works when the app is allowed to start activities).
        runCatching { startActivity(full) }
    }

    override fun stopRinging() {
        handler.post { alarm.stop() }
        getSystemService(NotificationManager::class.java).cancel(ID_ALARM)
        sendBroadcast(Intent(AlarmActivity.ACTION_CLOSE).setPackage(packageName))
    }

    override fun locate(): JSONObject = locator.locate()

    override fun deviceName() = store.deviceName

    override fun model() = Store.defaultName()

    // ---------- screen sharing (see ScreenService) ----------

    @Volatile
    private var screenKey: ByteArray? = null
    private val screenTimeout = Runnable { stopScreen() }

    override fun startScreen(screenKey: ByteArray): IntArray? {
        val svc = ScreenService.instance ?: return null
        this.screenKey = screenKey
        val started = svc.startCapture(
            onFrame = { w, h, jpeg ->
                val key = this.screenKey
                val ws = socket
                // Skip the frame on a slow connection rather than letting them pile up.
                if (key != null && ws != null && ws.queueSize() <= 512 * 1024) {
                    ws.send(JSONObject().put("t", "frame").put("blob", Crypto.b64(FindProtocol.sealFrame(key, w, h, jpeg))).toString())
                }
            },
            onStatus = { note ->
                val key = this.screenKey
                if (key != null) socket?.send(JSONObject().put("t", "frame").put("blob", Crypto.b64(FindProtocol.sealStatus(key, note))).toString())
            },
        )
        if (!started) {
            this.screenKey = null
            return null
        }
        showSharingNotification()
        handler.removeCallbacks(screenTimeout)
        handler.postDelayed(screenTimeout, SCREEN_MAX_MS)
        return svc.streamSize()
    }

    override fun stopScreen() {
        screenKey = null
        ScreenService.instance?.stopCapture()
        handler.removeCallbacks(screenTimeout)
        getSystemService(NotificationManager::class.java).cancel(ID_SHARING)
    }

    override fun tap(x: Double, y: Double) = ScreenService.instance?.tap(x, y) ?: false

    override fun swipe(x1: Double, y1: Double, x2: Double, y2: Double, ms: Int) = ScreenService.instance?.swipe(x1, y1, x2, y2, ms) ?: false

    override fun global(key: String) = ScreenService.instance?.global(key) ?: false

    // Turns the display on for 30 seconds (the lock screen stays; unlock with taps on the PIN pad).
    @Suppress("DEPRECATION")
    override fun wake(): Boolean {
        val wl = getSystemService(PowerManager::class.java).newWakeLock(
            PowerManager.SCREEN_BRIGHT_WAKE_LOCK or PowerManager.ACQUIRE_CAUSES_WAKEUP or PowerManager.ON_AFTER_RELEASE,
            "finder:wake",
        )
        wl.acquire(30_000)
        return true
    }

    private fun showSharingNotification() {
        val stop = PendingIntent.getService(this, 3, Intent(this, FinderService::class.java).setAction(ACTION_STOP_SHARING), PendingIntent.FLAG_IMMUTABLE)
        val n = Notification.Builder(this, CH_SHARING)
            .setSmallIcon(R.drawable.ic_notification)
            .setContentTitle("Screen is being shared")
            .setContentText("${store.pc?.name ?: "Your PC"} can see this screen and tap on it.")
            .setOngoing(true)
            .addAction(Notification.Action.Builder(Icon.createWithResource(this, R.drawable.ic_notification), "Stop sharing", stop).build())
            .build()
        getSystemService(NotificationManager::class.java).notify(ID_SHARING, n)
    }

    override fun onPaired(pc: PairedPc?) {
        store.pc = pc
        FinderState.pcName.value = pc?.name
        if (pc == null) {
            store.proxKey = null
            store.proxOn = false
        }
        beacon.update()
        updateNotification()
    }

    // ---------- PC features: alerts, replies, backup, walk-away lock, assistant ----------

    override fun alert(title: String, body: String, photo: ByteArray?) {
        val open = PendingIntent.getActivity(this, 5, Intent(this, MainActivity::class.java).putExtra(MainActivity.EXTRA_TAB, 0), PendingIntent.FLAG_IMMUTABLE)
        val b = Notification.Builder(this, CH_SECURITY)
            .setSmallIcon(R.drawable.ic_notification)
            .setContentTitle(title.ifEmpty { "Alert from ${store.pc?.name ?: "your PC"}" })
            .setContentText(body)
            .setStyle(Notification.BigTextStyle().bigText(body))
            .setCategory(Notification.CATEGORY_STATUS)
            .setContentIntent(open)
            .setAutoCancel(true)
        val bmp = photo?.let { runCatching { BitmapFactory.decodeByteArray(it, 0, it.size) }.getOrNull() }
        if (bmp != null) b.setLargeIcon(bmp).setStyle(Notification.BigPictureStyle().bigPicture(bmp).setSummaryText(body))
        getSystemService(NotificationManager::class.java).notify(ID_ALERT_BASE + (System.currentTimeMillis() % 1000).toInt(), b.build())
    }

    override fun notifReply(key: String, text: String) = NotifMirror.reply(key, text)

    override fun backupDone(id: String) = backup.confirmed(id)

    override fun proximity(key: ByteArray, on: Boolean) {
        store.proxKey = key
        store.proxOn = on
        handler.post { beacon.update() }
    }

    override fun uiTree(): JSONObject? = ScreenService.instance?.uiTree()

    override fun uiAct(action: JSONObject) = ScreenService.instance?.uiAct(action) ?: false

    // ---------- notifications ----------

    private fun statusNotification(): Notification {
        val open = PendingIntent.getActivity(this, 0, Intent(this, MainActivity::class.java), PendingIntent.FLAG_IMMUTABLE)
        val pcName = store.pc?.name
        val text = when (FinderState.link.value) {
            FinderState.Link.Online -> if (pcName != null) "Protected · $pcName can ring and find this phone" else "Ready to pair · code ${FindProtocol.formatCode(store.code)}"
            FinderState.Link.Offline -> "Reconnecting to your server…"
            else -> "Connecting…"
        }
        return Notification.Builder(this, CH_STATUS)
            .setSmallIcon(R.drawable.ic_notification)
            .setContentTitle("Remote Desktop")
            .setContentText(text)
            .setContentIntent(open)
            .setOngoing(true)
            .build()
    }

    private fun updateNotification() {
        getSystemService(NotificationManager::class.java).notify(ID_STATUS, statusNotification())
    }

    companion object {
        const val ACTION_STOP_ALARM = "app.remotedesktop.finder.STOP_ALARM"
        const val ACTION_TEST_ALARM = "app.remotedesktop.finder.TEST_ALARM"
        const val ACTION_UNPAIR = "app.remotedesktop.finder.UNPAIR"
        const val ACTION_STOP_SHARING = "app.remotedesktop.finder.STOP_SHARING"
        private const val CH_SHARING = "sharing"
        private const val ID_SHARING = 3
        private const val SCREEN_MAX_MS = 15 * 60 * 1000L
        private const val CH_STATUS = "status"
        private const val CH_ALARM = "alarm"
        private const val CH_SECURITY = "security"
        private const val ID_ALERT_BASE = 100

        @Volatile
        var instance: FinderService? = null
            private set
        private const val ID_STATUS = 1
        private const val ID_ALARM = 2
        private const val REPORT_EVERY_MS = 30 * 60 * 1000L

        fun channels(context: Context) {
            val nm = context.getSystemService(NotificationManager::class.java)
            nm.createNotificationChannel(NotificationChannel(CH_STATUS, "Protection status", NotificationManager.IMPORTANCE_LOW).apply { setShowBadge(false) })
            nm.createNotificationChannel(NotificationChannel(CH_SHARING, "Screen sharing", NotificationManager.IMPORTANCE_DEFAULT).apply { setSound(null, null) })
            nm.createNotificationChannel(NotificationChannel(CH_SECURITY, "Alerts from your PC", NotificationManager.IMPORTANCE_HIGH))
            nm.createNotificationChannel(NotificationChannel(CH_ALARM, "Find my phone alarm", NotificationManager.IMPORTANCE_HIGH).apply {
                setBypassDnd(true)
                setSound(null, null) // the alarm sound itself is played separately, at full volume
            })
        }

        fun start(context: Context) {
            context.startForegroundService(Intent(context, FinderService::class.java))
        }

        fun stop(context: Context) {
            context.stopService(Intent(context, FinderService::class.java))
        }

        fun send(context: Context, action: String) {
            context.startService(Intent(context, FinderService::class.java).setAction(action))
        }
    }
}
