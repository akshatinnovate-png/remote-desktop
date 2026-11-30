package app.remotedesktop.finder

import android.Manifest
import android.app.NotificationManager
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.os.PowerManager
import android.provider.Settings
import android.widget.Toast
import androidx.activity.ComponentActivity
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.compose.setContent
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.background
import androidx.compose.foundation.border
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
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.OutlinedTextFieldDefaults
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.darkColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import app.remotedesktop.findcore.FindProtocol

private val Bg = Color(0xFF0A0B0F)
private val Card = Color(0xFF13151B)
private val Border = Color(0x1FFFFFFF)
private val TextMain = Color(0xFFECEEF3)
private val Muted = Color(0xFF8A92A6)
private val Accent = Color(0xFF7C8CFF)
private val Accent2 = Color(0xFFA77BFF)
private val Ok = Color(0xFF3ECF9A)
private val Warn = Color(0xFFF2B24C)
private val Danger = Color(0xFFF2606B)

class MainActivity : ComponentActivity() {
    private val resumeTick = mutableIntStateOf(0)

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        val store = Store(this)
        if (store.enabled) FinderService.start(this)
        setContent {
            MaterialTheme(colorScheme = darkColorScheme(primary = Accent, background = Bg, surface = Card)) {
                Box(Modifier.fillMaxSize().background(Bg).systemBarsPadding()) {
                    App(store, resumeTick.intValue)
                }
            }
        }
    }

    override fun onResume() {
        super.onResume()
        resumeTick.intValue++ // re-check permissions after returning from Settings
    }
}

@Composable
private fun App(store: Store, tick: Int) {
    var enabled by remember { mutableStateOf(store.enabled) }
    if (!enabled) Setup(store) { enabled = true } else Status(store, tick) { enabled = false }
}

// ---------- first run ----------

@Composable
private fun Setup(store: Store, onDone: () -> Unit) {
    val context = androidx.compose.ui.platform.LocalContext.current
    var server by remember { mutableStateOf(store.serverUrl) }
    var name by remember { mutableStateOf(store.deviceName) }
    var error by remember { mutableStateOf("") }
    val permissions = rememberLauncherForActivityResult(ActivityResultContracts.RequestMultiplePermissions()) {
        store.enabled = true
        FinderService.start(context)
        onDone()
    }

    Column(Modifier.fillMaxSize().verticalScroll(rememberScrollState()).padding(22.dp)) {
        Spacer(Modifier.height(28.dp))
        Logo()
        Spacer(Modifier.height(22.dp))
        Text("Find this phone from your PC", color = TextMain, fontSize = 26.sp, fontWeight = FontWeight.Bold, lineHeight = 32.sp)
        Spacer(Modifier.height(10.dp))
        Text(
            "If you lose it, your Remote Desktop PC app can make it ring loudly (even on silent) and show where it is.",
            color = Muted, fontSize = 15.sp, lineHeight = 22.sp,
        )
        Spacer(Modifier.height(26.dp))
        Field("Server address", server, "https://your-server.onrender.com", KeyboardType.Uri) { server = it.trim() }
        Spacer(Modifier.height(14.dp))
        Field("Name of this phone", name, "", KeyboardType.Text) { name = it }
        if (error.isNotEmpty()) {
            Spacer(Modifier.height(10.dp))
            Text(error, color = Danger, fontSize = 14.sp)
        }
        Spacer(Modifier.height(22.dp))
        Primary("Turn on protection") {
            val ok = Regex("^(https?://)?[\\w.-]+\\.[a-z]{2,}(:\\d+)?/?$", RegexOption.IGNORE_CASE).matches(server)
            if (!ok) {
                error = "Enter the same address you open on your phone for Remote Desktop, e.g. https://my-pc.onrender.com"
                return@Primary
            }
            store.serverUrl = if (server.startsWith("http")) server else "https://$server"
            store.deviceName = name
            val wanted = mutableListOf(Manifest.permission.ACCESS_FINE_LOCATION, Manifest.permission.ACCESS_COARSE_LOCATION)
            if (Build.VERSION.SDK_INT >= 33) wanted += Manifest.permission.POST_NOTIFICATIONS
            permissions.launch(wanted.toTypedArray())
        }
        Spacer(Modifier.height(16.dp))
        Text("Location, notifications and alarm settings come next. You can change them later.", color = Muted, fontSize = 13.sp)
    }
}

// ---------- main screen ----------

@Composable
private fun Status(store: Store, tick: Int, onOff: () -> Unit) {
    val context = androidx.compose.ui.platform.LocalContext.current
    val link by FinderState.link.collectAsState()
    val message by FinderState.message.collectAsState()
    val pcName by FinderState.pcName.collectAsState()
    val ringing by FinderState.ringing.collectAsState()
    val bgLocation = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) {}
    val runtime = rememberLauncherForActivityResult(ActivityResultContracts.RequestMultiplePermissions()) {}

    Column(Modifier.fillMaxSize().verticalScroll(rememberScrollState()).padding(20.dp)) {
        Row(verticalAlignment = Alignment.CenterVertically) {
            Logo(44)
            Spacer(Modifier.width(12.dp))
            Column {
                Text("Phone Finder", color = TextMain, fontSize = 20.sp, fontWeight = FontWeight.Bold)
                Text(store.deviceName, color = Muted, fontSize = 13.sp)
            }
        }
        Spacer(Modifier.height(20.dp))

        // Connection
        val (dot, title, sub) = when (link) {
            FinderState.Link.Online -> Triple(Ok, if (pcName != null) "Protected" else "Ready to pair", store.serverUrl.removePrefix("https://"))
            FinderState.Link.Connecting -> Triple(Warn, "Connecting…", store.serverUrl.removePrefix("https://"))
            FinderState.Link.Offline -> Triple(Danger, "Can't reach your server", message.ifEmpty { "Retrying…" })
            FinderState.Link.Off -> Triple(Muted, "Starting…", "")
        }
        CardBox {
            Row(verticalAlignment = Alignment.CenterVertically) {
                Box(Modifier.size(12.dp).background(dot, CircleShape))
                Spacer(Modifier.width(12.dp))
                Column {
                    Text(title, color = TextMain, fontSize = 17.sp, fontWeight = FontWeight.SemiBold)
                    if (sub.isNotEmpty()) Text(sub, color = Muted, fontSize = 13.sp)
                }
            }
        }
        Spacer(Modifier.height(12.dp))

        // Pairing
        if (pcName == null) {
            CardBox {
                Text("Pair with your PC", color = TextMain, fontSize = 17.sp, fontWeight = FontWeight.SemiBold)
                Spacer(Modifier.height(6.dp))
                Text("On your PC, open Remote Desktop → Find my phone → Pair a phone, and type this code:", color = Muted, fontSize = 14.sp, lineHeight = 20.sp)
                Spacer(Modifier.height(14.dp))
                val code = FindProtocol.formatCode(store.code)
                Text(code, color = TextMain, fontSize = 30.sp, fontWeight = FontWeight.Bold, fontFamily = FontFamily.Monospace, letterSpacing = 2.sp)
                Spacer(Modifier.height(8.dp))
                TextButton(onClick = {
                    context.getSystemService(ClipboardManager::class.java).setPrimaryClip(ClipData.newPlainText("Pairing code", code))
                    Toast.makeText(context, "Copied", Toast.LENGTH_SHORT).show()
                }) { Text("Copy code", color = Accent) }
            }
        } else {
            CardBox {
                Text("Paired with $pcName", color = TextMain, fontSize = 17.sp, fontWeight = FontWeight.SemiBold)
                Spacer(Modifier.height(6.dp))
                Text("That PC can ring this phone and see where it is. Nobody else can.", color = Muted, fontSize = 14.sp, lineHeight = 20.sp)
                Spacer(Modifier.height(8.dp))
                TextButton(onClick = { FinderService.send(context, FinderService.ACTION_UNPAIR) }) { Text("Unpair", color = Danger) }
            }
        }
        Spacer(Modifier.height(20.dp))

        // Checklist
        Text("Make sure it works when lost", color = Muted, fontSize = 13.sp, fontWeight = FontWeight.SemiBold)
        Spacer(Modifier.height(10.dp))
        val checks = remember(tick, link) { checks(context) }
        CardBox(padding = 6) {
            for (c in checks) {
                Row(Modifier.fillMaxWidth().padding(horizontal = 10.dp, vertical = 10.dp), verticalAlignment = Alignment.CenterVertically) {
                    Box(Modifier.size(10.dp).background(if (c.ok) Ok else if (c.required) Danger else Warn, CircleShape))
                    Spacer(Modifier.width(12.dp))
                    Column(Modifier.weight(1f)) {
                        Text(c.title, color = TextMain, fontSize = 15.sp, fontWeight = FontWeight.Medium)
                        Text(c.why, color = Muted, fontSize = 12.5.sp, lineHeight = 17.sp)
                    }
                    if (!c.ok) TextButton(onClick = {
                        when (c.fix) {
                            Fix.Runtime -> runtime.launch(c.permissions.toTypedArray())
                            Fix.Background -> bgLocation.launch(Manifest.permission.ACCESS_BACKGROUND_LOCATION)
                            Fix.Settings -> runCatching { context.startActivity(c.intent) }
                        }
                    }) { Text("Fix", color = Accent, fontWeight = FontWeight.SemiBold) }
                }
            }
        }
        Spacer(Modifier.height(20.dp))

        if (ringing) {
            Primary("Stop alarm", danger = true) { FinderService.send(context, FinderService.ACTION_STOP_ALARM) }
        } else {
            OutlinedButton(
                onClick = { FinderService.send(context, FinderService.ACTION_TEST_ALARM) },
                modifier = Modifier.fillMaxWidth().height(52.dp),
                shape = RoundedCornerShape(14.dp),
            ) { Text("Test the alarm (5 seconds)", color = TextMain) }
        }
        Spacer(Modifier.height(10.dp))
        TextButton(onClick = {
            store.enabled = false
            FinderService.stop(context)
            onOff()
        }, modifier = Modifier.fillMaxWidth()) { Text("Turn off protection", color = Muted) }
    }
}

// ---------- checklist ----------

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

private fun screenSharingOn(context: Context): Boolean {
    val enabled = Settings.Secure.getString(context.contentResolver, Settings.Secure.ENABLED_ACCESSIBILITY_SERVICES) ?: return false
    val me = "${context.packageName}/${ScreenService::class.java.name}"
    return enabled.split(':').any { it.equals(me, ignoreCase = true) || it.equals("${context.packageName}/.ScreenService", ignoreCase = true) }
}

private fun checks(context: Context): List<Check> {
    val pkg = Uri.parse("package:${context.packageName}")
    val nm = context.getSystemService(NotificationManager::class.java)
    val list = mutableListOf<Check>()
    if (Build.VERSION.SDK_INT >= 33) {
        list += Check("Notifications", "Needed to show the alarm and stay running.", granted(context, Manifest.permission.POST_NOTIFICATIONS), true, Fix.Runtime, listOf(Manifest.permission.POST_NOTIFICATIONS))
    }
    val loc = granted(context, Manifest.permission.ACCESS_FINE_LOCATION) || granted(context, Manifest.permission.ACCESS_COARSE_LOCATION)
    list += Check("Location", "So your PC can see where the phone is.", loc, true, Fix.Runtime, listOf(Manifest.permission.ACCESS_FINE_LOCATION, Manifest.permission.ACCESS_COARSE_LOCATION))
    if (Build.VERSION.SDK_INT >= 29) {
        list += Check("Location: Allow all the time", "Lets it answer while the phone is locked in a pocket or bag.", granted(context, Manifest.permission.ACCESS_BACKGROUND_LOCATION), true, if (loc) Fix.Background else Fix.Runtime, listOf(Manifest.permission.ACCESS_FINE_LOCATION))
    }
    val power = context.getSystemService(PowerManager::class.java).isIgnoringBatteryOptimizations(context.packageName)
    list += Check("No battery restrictions", "Stops Android from cutting the connection to save power.", power, true, Fix.Settings,
        intent = Intent(Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS, pkg))
    list += Check("Ring through Do Not Disturb", "Silent and vibrate mode are always overridden; this also covers Do Not Disturb.", nm.isNotificationPolicyAccessGranted, false, Fix.Settings,
        intent = Intent(Settings.ACTION_NOTIFICATION_POLICY_ACCESS_SETTINGS))
    if (Build.VERSION.SDK_INT >= 34) {
        list += Check("Full-screen alarm", "Shows the Stop button over the lock screen.", nm.canUseFullScreenIntent(), false, Fix.Settings,
            intent = Intent(Settings.ACTION_MANAGE_APP_USE_FULL_SCREEN_INTENT, pkg))
    }
    if (Build.VERSION.SDK_INT >= 30) {
        list += Check("Screen sharing with your PC (optional)",
            "Settings → Accessibility → Phone Finder screen sharing → On. Lets your PC see and tap this screen without asking each time.",
            screenSharingOn(context), false, Fix.Settings, intent = Intent(Settings.ACTION_ACCESSIBILITY_SETTINGS))
    }
    return list
}

// ---------- building blocks ----------

@Composable
private fun Logo(size: Int = 64) {
    Box(
        Modifier.size(size.dp).background(Brush.linearGradient(listOf(Accent, Accent2)), RoundedCornerShape((size * 0.28f).dp)),
        contentAlignment = Alignment.Center,
    ) { Text("📍", fontSize = (size * 0.45f).sp) }
}

@Composable
private fun CardBox(padding: Int = 18, content: @Composable () -> Unit) {
    Column(
        Modifier.fillMaxWidth().background(Card, RoundedCornerShape(18.dp)).border(1.dp, Border, RoundedCornerShape(18.dp)).padding(padding.dp),
    ) { content() }
}

@Composable
private fun Field(label: String, value: String, placeholder: String, type: KeyboardType, onChange: (String) -> Unit) {
    OutlinedTextField(
        value = value,
        onValueChange = onChange,
        label = { Text(label) },
        placeholder = { if (placeholder.isNotEmpty()) Text(placeholder, color = Muted) },
        singleLine = true,
        keyboardOptions = KeyboardOptions(keyboardType = type),
        modifier = Modifier.fillMaxWidth(),
        shape = RoundedCornerShape(14.dp),
        colors = OutlinedTextFieldDefaults.colors(focusedBorderColor = Accent, unfocusedBorderColor = Border, focusedTextColor = TextMain, unfocusedTextColor = TextMain),
    )
}

@Composable
private fun Primary(text: String, danger: Boolean = false, onClick: () -> Unit) {
    Button(
        onClick = onClick,
        modifier = Modifier.fillMaxWidth().height(54.dp),
        shape = RoundedCornerShape(14.dp),
        colors = ButtonDefaults.buttonColors(containerColor = if (danger) Danger else Accent, contentColor = Color.White),
    ) { Text(text, fontSize = 16.sp, fontWeight = FontWeight.SemiBold) }
}
