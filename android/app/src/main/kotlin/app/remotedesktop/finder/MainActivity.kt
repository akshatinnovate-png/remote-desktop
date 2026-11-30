package app.remotedesktop.finder

import android.Manifest
import android.annotation.SuppressLint
import android.app.NotificationManager
import android.content.ClipData
import android.content.ClipboardManager
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.os.PowerManager
import android.provider.Settings
import android.webkit.PermissionRequest
import android.webkit.ValueCallback
import android.webkit.WebChromeClient
import android.webkit.WebResourceRequest
import android.webkit.WebView
import android.webkit.WebViewClient
import android.widget.Toast
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.systemBarsPadding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.runtime.Composable
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.viewinterop.AndroidView
import app.remotedesktop.findcore.FindProtocol

/**
 * Remote Desktop for Android: one app for everything.
 *   My PC     the remote-desktop page from your server (control the PC)
 *   Find      this phone's find-my-phone protection and pairing with the PC
 *   Settings  notifications on the PC, photo backup, walk-away lock, screen sharing
 */
class MainActivity : ComponentActivity() {
    private val resumeTick = mutableIntStateOf(0)
    private val tab = mutableIntStateOf(0)
    private val viewing = mutableStateOf(false)
    private lateinit var store: Store
    private var web: WebView? = null
    private lateinit var bridge: WebBridge
    private var fileCallback: ValueCallback<Array<Uri>>? = null
    private var pendingMic: PermissionRequest? = null

    private val fileChooser = registerForActivityResult(ActivityResultContracts.StartActivityForResult()) { r ->
        fileCallback?.onReceiveValue(WebChromeClient.FileChooserParams.parseResult(r.resultCode, r.data))
        fileCallback = null
    }

    private val micPermission = registerForActivityResult(ActivityResultContracts.RequestPermission()) { ok ->
        val req = pendingMic ?: return@registerForActivityResult
        pendingMic = null
        if (ok) req.grant(arrayOf(PermissionRequest.RESOURCE_AUDIO_CAPTURE)) else req.deny()
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        store = Store(this)
        bridge = WebBridge(this, store, ::onOurPage, { viewing.value = it }, { tab.intValue = it })
        if (store.enabled) FinderService.start(this)
        handleIntent(intent)
        setContent {
            Box(Modifier.fillMaxSize().background(Ds.Ink).systemBarsPadding()) {
                App()
            }
        }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        handleIntent(intent)
    }

    override fun onResume() {
        super.onResume()
        resumeTick.intValue++ // re-check permissions after returning from Settings
    }

    private fun handleIntent(intent: Intent?) {
        intent ?: return
        if (intent.hasExtra(EXTRA_TAB)) tab.intValue = intent.getIntExtra(EXTRA_TAB, 0)
        if (intent.action != Intent.ACTION_SEND) return
        val uri = if (Build.VERSION.SDK_INT >= 33) intent.getParcelableExtra(Intent.EXTRA_STREAM, Uri::class.java) else @Suppress("DEPRECATION") intent.getParcelableExtra(Intent.EXTRA_STREAM)
        val text = intent.getStringExtra(Intent.EXTRA_TEXT)
        bridge.pendingShare = when {
            uri != null -> WebBridge.describe(this, uri, intent.type)
            !text.isNullOrBlank() -> WebBridge.Share(text, null, "text", "text/plain", text.length.toLong())
            else -> null
        }
        tab.intValue = 0
        // The page picks it up when connected; tell it now if it already is.
        web?.evaluateJavascript("window.rdShared && window.rdShared()", null)
    }

    // ---------- My PC: the remote-desktop page ----------

    @Volatile
    private var pageHost: String? = null

    private fun serverHost() = runCatching { Uri.parse(store.serverUrl).host }.getOrNull()

    /** The bridge only answers our own server's page. */
    private fun onOurPage() = pageHost != null && pageHost.equals(serverHost(), ignoreCase = true)

    @SuppressLint("SetJavaScriptEnabled")
    private fun webView(context: Context): WebView = web ?: WebView(context).apply {
        settings.javaScriptEnabled = true
        settings.domStorageEnabled = true
        settings.mediaPlaybackRequiresUserGesture = false
        settings.allowFileAccess = false
        settings.allowContentAccess = false
        setBackgroundColor(0xFFF3879F.toInt())
        addJavascriptInterface(bridge, "RDNative")
        webViewClient = object : WebViewClient() {
            override fun shouldOverrideUrlLoading(view: WebView, request: WebResourceRequest): Boolean {
                val host = request.url.host
                if (host != null && host.equals(serverHost(), ignoreCase = true)) return false
                // Anything else (a map, a help page) opens in the browser.
                runCatching { startActivity(Intent(Intent.ACTION_VIEW, request.url)) }
                return true
            }

            override fun onPageStarted(view: WebView, url: String?, favicon: android.graphics.Bitmap?) {
                pageHost = url?.let { Uri.parse(it).host }
            }
        }
        webChromeClient = object : WebChromeClient() {
            override fun onShowFileChooser(view: WebView, callback: ValueCallback<Array<Uri>>, params: FileChooserParams): Boolean {
                fileCallback?.onReceiveValue(null)
                fileCallback = callback
                return runCatching { fileChooser.launch(params.createIntent()) }.isSuccess.also { if (!it) fileCallback = null }
            }

            override fun onPermissionRequest(request: PermissionRequest) {
                if (!onOurPage() || !request.resources.contains(PermissionRequest.RESOURCE_AUDIO_CAPTURE)) return request.deny()
                if (checkSelfPermission(Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED) {
                    request.grant(arrayOf(PermissionRequest.RESOURCE_AUDIO_CAPTURE))
                } else {
                    pendingMic = request
                    micPermission.launch(Manifest.permission.RECORD_AUDIO)
                }
            }
        }
        loadUrl(store.serverUrl.trimEnd('/') + "/")
        web = this
    }

    @Deprecated("Deprecated in Java")
    override fun onBackPressed() {
        val w = web
        if (tab.intValue == 0 && w != null && viewing.value) {
            // Leave the full-screen remote screen first.
            w.evaluateJavascript("document.getElementById('btn-back')?.click()", null)
            return
        }
        @Suppress("DEPRECATION")
        super.onBackPressed()
    }

    // ---------- UI ----------

    @Composable
    private fun App() {
        var ready by remember { mutableStateOf(store.serverUrl.isNotEmpty()) }
        if (!ready) {
            Setup { ready = true }
            return
        }
        val t = tab.intValue
        Column(Modifier.fillMaxSize()) {
            if (!(t == 0 && viewing.value)) TabStrip(t) { tab.intValue = it }
            Box(Modifier.weight(1f).fillMaxWidth()) {
                // The page stays alive while other tabs are open (keeps the connection).
                AndroidView(factory = { webView(it) }, modifier = Modifier.fillMaxSize())
                if (t != 0) {
                    Box(Modifier.fillMaxSize()) {
                        Desk()
                        Column(Modifier.fillMaxSize().verticalScroll(rememberScrollState()).padding(16.dp), verticalArrangement = Arrangement.spacedBy(16.dp)) {
                            if (t == 1) FindTab(resumeTick.intValue) else SettingsTab(resumeTick.intValue)
                            Spacer(Modifier.height(24.dp))
                        }
                    }
                }
            }
        }
    }

    @Composable
    private fun TabStrip(selected: Int, onSelect: (Int) -> Unit) {
        val items = listOf("MY PC" to R.drawable.px_screen, "FIND" to R.drawable.px_pin, "SETTINGS" to R.drawable.px_tools)
        Row(Modifier.fillMaxWidth().background(Ds.Ink).padding(start = 8.dp, end = 8.dp, top = 6.dp)) {
            items.forEachIndexed { i, (label, icon) ->
                val on = i == selected
                Row(
                    Modifier.weight(1f).padding(horizontal = 2.dp).background(if (on) Ds.Pink2 else Ds.Win2).border(2.dp, Ds.Ink).clickable { onSelect(i) }.padding(vertical = 7.dp),
                    horizontalArrangement = Arrangement.Center,
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    PixelIcon(icon, 18.dp)
                    Spacer(Modifier.width(6.dp))
                    T(label, 12.sp, weight = if (on) FontWeight.Bold else FontWeight.Normal, family = Ds.Mono)
                }
            }
        }
    }

    // ---------- first run ----------

    @Composable
    private fun Setup(onDone: () -> Unit) {
        val context = LocalContext.current
        var server by remember { mutableStateOf(store.serverUrl) }
        var name by remember { mutableStateOf(store.deviceName) }
        var error by remember { mutableStateOf("") }
        val permissions = androidx.activity.compose.rememberLauncherForActivityResult(ActivityResultContracts.RequestMultiplePermissions()) {
            store.enabled = true
            FinderService.start(context)
            onDone()
        }
        Box(Modifier.fillMaxSize()) {
            Desk()
            Column(Modifier.fillMaxSize().verticalScroll(rememberScrollState())) {
                PhoneBar("RD.OS") { NetPill("SETUP") }
                Column(Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(16.dp)) {
                    Win("SETUP.EXE", focused = true, tag = "v0.7") {
                        Kicker("Remote Desktop · one app for everything")
                        T("Your PC in your pocket.", 32.sp, weight = FontWeight.ExtraBold, lineHeight = 32.sp, letterSpacing = (-1).sp)
                        T("Control your PC, and let your PC find this phone if you lose it.", 14.sp, Ds.Ink2, lineHeight = 20.sp)
                        Field("Server address", server, "https://your-server.onrender.com", KeyboardType.Uri) { server = it.trim() }
                        Field("Name of this phone", name) { name = it }
                        if (error.isNotEmpty()) T(error, 13.sp, Ds.RedA)
                        Btn("Start ▸", Modifier.fillMaxWidth(), BtnKind.Hot, big = true) {
                            val ok = Regex("^(https?://)?[\\w.-]+\\.[a-z]{2,}(:\\d+)?/?$", RegexOption.IGNORE_CASE).matches(server)
                            if (!ok) {
                                error = "Enter the address you open for Remote Desktop, e.g. https://my-pc.onrender.com"
                                return@Btn
                            }
                            store.serverUrl = if (server.startsWith("http")) server else "https://$server"
                            store.deviceName = name
                            val wanted = mutableListOf(Manifest.permission.ACCESS_FINE_LOCATION, Manifest.permission.ACCESS_COARSE_LOCATION)
                            if (Build.VERSION.SDK_INT >= 33) wanted += Manifest.permission.POST_NOTIFICATIONS
                            permissions.launch(wanted.toTypedArray())
                        }
                    }
                    Win("README.TXT") {
                        Row(verticalAlignment = Alignment.CenterVertically) { Tag("E2E", Ds.Ink, Color.White); Spacer(Modifier.width(8.dp)); T("Encrypted from this phone to your PC.", 13.5.sp) }
                        Row(verticalAlignment = Alignment.CenterVertically) { Tag("FIND", Ds.Pink2); Spacer(Modifier.width(8.dp)); T("Your PC can ring and locate this phone.", 13.5.sp) }
                        Row(verticalAlignment = Alignment.CenterVertically) { Tag("ALERT", Ds.Sky); Spacer(Modifier.width(8.dp)); T("Intruder photos and alerts arrive here.", 13.5.sp) }
                    }
                }
            }
        }
    }

    // ---------- Find ----------

    @Composable
    private fun FindTab(tick: Int) {
        val context = LocalContext.current
        val link by FinderState.link.collectAsState()
        val message by FinderState.message.collectAsState()
        val pcName by FinderState.pcName.collectAsState()
        val ringing by FinderState.ringing.collectAsState()
        val bgLocation = androidx.activity.compose.rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) {}
        val runtime = androidx.activity.compose.rememberLauncherForActivityResult(ActivityResultContracts.RequestMultiplePermissions()) {}

        val (dot, title, sub) = when {
            !store.enabled -> Triple(Ds.Muted, "Protection is off", "Turn it on in Settings")
            link == FinderState.Link.Online -> Triple(Ds.Green, if (pcName != null) "Protected" else "Ready to pair", store.serverUrl.removePrefix("https://"))
            link == FinderState.Link.Connecting -> Triple(Ds.Amber, "Connecting…", store.serverUrl.removePrefix("https://"))
            link == FinderState.Link.Offline -> Triple(Ds.RedA, "Can't reach your server", message.ifEmpty { "Retrying…" })
            else -> Triple(Ds.Muted, "Starting…", "")
        }
        Win("FIND-PHONE.SYS", focused = true, tag = store.deviceName) {
            ListRow(title, sub, dot)
            if (ringing) Btn("■ Stop alarm", Modifier.fillMaxWidth(), BtnKind.Danger, big = true) { FinderService.send(context, FinderService.ACTION_STOP_ALARM) }
            else Btn("Test the alarm (5 seconds)", Modifier.fillMaxWidth(), BtnKind.Ghost) { FinderService.send(context, FinderService.ACTION_TEST_ALARM) }
        }

        if (pcName == null) {
            Win("PAIR.KEY") {
                T("Pair with your PC", 18.sp, weight = FontWeight.Bold)
                T("On your PC, open Remote Desktop → Find my phone → Pair a phone, and type this code:", 13.5.sp, Ds.Ink2, lineHeight = 19.sp)
                val code = FindProtocol.formatCode(store.code)
                Box(Modifier.fillMaxWidth().background(Ds.Paper).border(2.dp, Ds.Ink).padding(12.dp), contentAlignment = Alignment.Center) {
                    T(code, 30.sp, weight = FontWeight.Bold, family = Ds.Mono, letterSpacing = 2.sp)
                }
                Btn("Copy code", Modifier.fillMaxWidth(), BtnKind.Ghost) {
                    context.getSystemService(ClipboardManager::class.java).setPrimaryClip(ClipData.newPlainText("Pairing code", code))
                    Toast.makeText(context, "Copied", Toast.LENGTH_SHORT).show()
                }
            }
        } else {
            Win("PAIRED.LNK") {
                ListRow("Paired with $pcName", "That PC can ring and find this phone and send it alerts. Nobody else can.", Ds.Green)
                Btn("Unpair", Modifier.fillMaxWidth(), BtnKind.Ghost) { FinderService.send(context, FinderService.ACTION_UNPAIR) }
            }
        }

        val checks = remember(tick, link) { checks(context) }
        Win("CHECKLIST.TXT") {
            Kicker("Make sure it works when lost")
            for (c in checks) {
                ListRow(c.title, c.why, if (c.ok) Ds.Green else if (c.required) Ds.RedA else Ds.Amber) {
                    if (!c.ok) Btn("Fix", kind = BtnKind.Hot) {
                        when (c.fix) {
                            Fix.Runtime -> runtime.launch(c.permissions.toTypedArray())
                            Fix.Background -> bgLocation.launch(Manifest.permission.ACCESS_BACKGROUND_LOCATION)
                            Fix.Settings -> runCatching { context.startActivity(c.intent) }
                        }
                    }
                }
            }
        }
    }

    // ---------- Settings ----------

    @Composable
    private fun SettingsTab(tick: Int) {
        val context = LocalContext.current
        val pcName by FinderState.pcName.collectAsState()
        var protection by remember(tick) { mutableStateOf(store.enabled) }
        var mirror by remember(tick) { mutableStateOf(store.mirrorNotifications) }
        var backup by remember(tick) { mutableStateOf(store.photoBackup) }
        var server by remember { mutableStateOf(store.serverUrl) }
        val askBackup = androidx.activity.compose.rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { ok ->
            if (ok) {
                store.photoBackup = true
                if (store.backupSince == 0L) store.backupSince = System.currentTimeMillis()
                backup = true
                FinderService.instance?.settingsChanged()
            }
        }
        val askBluetooth = androidx.activity.compose.rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { FinderService.instance?.settingsChanged() }
        val listenerOn = remember(tick) { notificationAccess(context) }
        val beaconAllowed = Build.VERSION.SDK_INT < 31 || context.checkSelfPermission(Manifest.permission.BLUETOOTH_ADVERTISE) == PackageManager.PERMISSION_GRANTED

        if (pcName == null) Callout("Pair this phone with your PC (Find tab) to use these.")

        Win("PHONE+PC.CFG", focused = true) {
            ToggleRow("Notifications on the PC", "This phone's messages pop up on the PC, and you can reply from its keyboard.", mirror && listenerOn) { on ->
                store.mirrorNotifications = on
                mirror = on
                if (on && !listenerOn) runCatching { context.startActivity(Intent(Settings.ACTION_NOTIFICATION_LISTENER_SETTINGS)) }
            }
            if (mirror && !listenerOn) T("Allow \"Remote Desktop\" in the list that opened, then come back.", 12.5.sp, Ds.RedA)
            ToggleRow("Photo backup", "New photos copy to the PC (Pictures\\Phone backup) while you're on Wi-Fi.", backup) { on ->
                if (on) {
                    val p = if (Build.VERSION.SDK_INT >= 33) Manifest.permission.READ_MEDIA_IMAGES else Manifest.permission.READ_EXTERNAL_STORAGE
                    askBackup.launch(p)
                } else {
                    store.photoBackup = false
                    backup = false
                }
            }
            ListRow(
                "Walk-away lock",
                when {
                    !store.proxOn -> "Off. Switch it on from the PC: Security → Walk-away lock."
                    !beaconAllowed -> "The PC wants it on. Allow nearby devices for this app."
                    else -> "On: your PC locks when this phone leaves."
                },
                if (store.proxOn && beaconAllowed) Ds.Green else Ds.Muted,
            ) {
                if (store.proxOn && !beaconAllowed && Build.VERSION.SDK_INT >= 31) Btn("Allow", kind = BtnKind.Hot) { askBluetooth.launch(Manifest.permission.BLUETOOTH_ADVERTISE) }
            }
            ListRow("Screen sharing and AI control", "Lets your PC see and tap this screen, and its assistant operate it when you ask.", if (screenSharingOn(context)) Ds.Green else Ds.Muted) {
                if (!screenSharingOn(context)) Btn("Turn on", kind = BtnKind.Hot) { runCatching { context.startActivity(Intent(Settings.ACTION_ACCESSIBILITY_SETTINGS)) } }
            }
        }

        Win("SERVER.CFG") {
            Field("Server address", server, "https://…", KeyboardType.Uri) { server = it.trim() }
            Btn("Save and reload", Modifier.fillMaxWidth()) {
                store.serverUrl = if (server.startsWith("http")) server else "https://$server"
                web?.loadUrl(store.serverUrl.trimEnd('/') + "/")
                FinderService.stop(context)
                if (store.enabled) FinderService.start(context)
                Toast.makeText(context, "Saved", Toast.LENGTH_SHORT).show()
            }
        }

        Win("PROTECTION.SYS") {
            ToggleRow("Find-my-phone protection", "Keeps a connection so your PC can ring, locate and alert this phone.", protection) { on ->
                store.enabled = on
                protection = on
                if (on) FinderService.start(context) else FinderService.stop(context)
            }
            T("Version ${runCatching { context.packageManager.getPackageInfo(context.packageName, 0).versionName }.getOrDefault("")}", 11.sp, Ds.Muted, family = Ds.Mono)
        }
    }

    companion object {
        const val EXTRA_TAB = "tab"
    }
}

// ---------- checks ----------

private enum class Fix { Runtime, Background, Settings }

private class Check(
    val title: String,
    val why: String,
    val ok: Boolean,
    val required: Boolean,
    val fix: Fix,
    val permissions: List<String> = emptyList(),
    val intent: Intent? = null,
)

private fun granted(context: Context, p: String) = context.checkSelfPermission(p) == PackageManager.PERMISSION_GRANTED

internal fun screenSharingOn(context: Context): Boolean {
    val enabled = Settings.Secure.getString(context.contentResolver, Settings.Secure.ENABLED_ACCESSIBILITY_SERVICES) ?: return false
    val me = "${context.packageName}/${ScreenService::class.java.name}"
    return enabled.split(':').any { it.equals(me, ignoreCase = true) || it.equals("${context.packageName}/.ScreenService", ignoreCase = true) }
}

private fun notificationAccess(context: Context): Boolean {
    val flat = Settings.Secure.getString(context.contentResolver, "enabled_notification_listeners") ?: return false
    val me = ComponentName(context, NotifMirror::class.java)
    return flat.split(':').any { ComponentName.unflattenFromString(it) == me }
}

private fun checks(context: Context): List<Check> {
    val pkg = Uri.parse("package:${context.packageName}")
    val nm = context.getSystemService(NotificationManager::class.java)
    val list = mutableListOf<Check>()
    if (Build.VERSION.SDK_INT >= 33) {
        list += Check("Notifications", "Needed for the alarm and alerts from your PC.", granted(context, Manifest.permission.POST_NOTIFICATIONS), true, Fix.Runtime, listOf(Manifest.permission.POST_NOTIFICATIONS))
    }
    val loc = granted(context, Manifest.permission.ACCESS_FINE_LOCATION) || granted(context, Manifest.permission.ACCESS_COARSE_LOCATION)
    list += Check("Location", "So your PC can see where the phone is.", loc, true, Fix.Runtime, listOf(Manifest.permission.ACCESS_FINE_LOCATION, Manifest.permission.ACCESS_COARSE_LOCATION))
    if (Build.VERSION.SDK_INT >= 29) {
        list += Check("Location: allow all the time", "Lets it answer while the phone is locked in a pocket or bag.", granted(context, Manifest.permission.ACCESS_BACKGROUND_LOCATION), true, if (loc) Fix.Background else Fix.Runtime, listOf(Manifest.permission.ACCESS_FINE_LOCATION))
    }
    val power = context.getSystemService(PowerManager::class.java).isIgnoringBatteryOptimizations(context.packageName)
    list += Check("No battery restrictions", "Stops Android from cutting the connection to save power.", power, true, Fix.Settings,
        intent = Intent(Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS, pkg))
    list += Check("Ring through Do Not Disturb", "Silent and vibrate are always overridden; this also covers Do Not Disturb.", nm.isNotificationPolicyAccessGranted, false, Fix.Settings,
        intent = Intent(Settings.ACTION_NOTIFICATION_POLICY_ACCESS_SETTINGS))
    if (Build.VERSION.SDK_INT >= 34) {
        list += Check("Full-screen alarm", "Shows the Stop button over the lock screen.", nm.canUseFullScreenIntent(), false, Fix.Settings,
            intent = Intent(Settings.ACTION_MANAGE_APP_USE_FULL_SCREEN_INTENT, pkg))
    }
    return list
}
