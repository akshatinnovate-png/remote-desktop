package app.remotedesktop.finder

import android.content.Context
import android.os.Build
import app.remotedesktop.findcore.Crypto
import app.remotedesktop.findcore.FindProtocol
import app.remotedesktop.findcore.PairedPc
import java.security.KeyPair
import java.security.PrivateKey
import kotlinx.coroutines.flow.MutableStateFlow
import org.json.JSONObject

/** Settings and keys, kept in the app's private storage. */
class Store(context: Context) {
    private val prefs = context.getSharedPreferences("finder", Context.MODE_PRIVATE)

    var serverUrl: String
        get() = prefs.getString("server", "") ?: ""
        set(v) = prefs.edit().putString("server", v).apply()

    var enabled: Boolean
        get() = prefs.getBoolean("enabled", false)
        set(v) = prefs.edit().putBoolean("enabled", v).apply()

    var deviceName: String
        get() = prefs.getString("name", null) ?: defaultName()
        set(v) = prefs.edit().putString("name", v.trim().ifEmpty { defaultName() }.take(60)).apply()

    var pc: PairedPc?
        get() {
            val id = prefs.getString("pc.id", null) ?: return null
            return PairedPc(Crypto.unb64(id), prefs.getString("pc.name", "PC") ?: "PC", Crypto.unb64(prefs.getString("pc.box", "")!!))
        }
        set(v) {
            prefs.edit().apply {
                if (v == null) {
                    remove("pc.id"); remove("pc.name"); remove("pc.box")
                } else {
                    putString("pc.id", Crypto.b64(v.idKey)); putString("pc.name", v.name); putString("pc.box", Crypto.b64(v.box))
                }
            }.apply()
        }

    /** Show this phone's notifications on the PC (also needs notification access). */
    var mirrorNotifications: Boolean
        get() = prefs.getBoolean("mirror", false)
        set(v) = prefs.edit().putBoolean("mirror", v).apply()

    /** Copy new photos to the PC while on Wi-Fi. */
    var photoBackup: Boolean
        get() = prefs.getBoolean("backup", false)
        set(v) = prefs.edit().putBoolean("backup", v).apply()

    /** Photos taken after this (ms) still need backing up. */
    var backupSince: Long
        get() = prefs.getLong("backup.since", 0)
        set(v) = prefs.edit().putLong("backup.since", v).apply()

    /** Walk-away lock: the secret from the PC and whether it wants the beacon on. */
    var proxKey: ByteArray?
        get() = prefs.getString("prox.key", null)?.let { Crypto.unb64(it) }
        set(v) = prefs.edit().putString("prox.key", v?.let { Crypto.b64(it) }).apply()

    var proxOn: Boolean
        get() = prefs.getBoolean("prox.on", false)
        set(v) = prefs.edit().putBoolean("prox.on", v).apply()

    var lastFix: JSONObject?
        get() = prefs.getString("fix", null)?.let { JSONObject(it) }
        set(v) = prefs.edit().putString("fix", v?.toString()).apply()

    /** Signing key (identifies this phone to the server) and box key (receives encrypted commands). */
    val signKey: KeyPair get() = keyPair("sign")
    val boxKey: KeyPair get() = keyPair("box")

    val code: String get() = FindProtocol.deviceCode(Crypto.rawPublic(signKey.public))

    @Synchronized
    private fun keyPair(name: String): KeyPair {
        val priv = prefs.getString("$name.priv", null)
        val pub = prefs.getString("$name.pub", null)
        if (priv != null && pub != null) {
            val p: PrivateKey = Crypto.privateFromPkcs8(Crypto.unb64(priv))
            return KeyPair(Crypto.publicFromRaw(Crypto.unb64(pub)), p)
        }
        val kp = Crypto.generateKeyPair()
        prefs.edit()
            .putString("$name.priv", Crypto.b64(kp.private.encoded))
            .putString("$name.pub", Crypto.b64(Crypto.rawPublic(kp.public)))
            .commit()
        return kp
    }

    companion object {
        fun defaultName(): String {
            val maker = Build.MANUFACTURER.replaceFirstChar { it.uppercase() }
            return if (Build.MODEL.startsWith(maker, ignoreCase = true)) Build.MODEL else "$maker ${Build.MODEL}"
        }

        /** "https://x.onrender.com/" -> "wss://x.onrender.com" */
        fun toWebSocket(url: String): String {
            val u = url.trim().trimEnd('/')
            return when {
                u.startsWith("https://", true) -> "wss://" + u.substring(8)
                u.startsWith("http://", true) -> "ws://" + u.substring(7)
                u.startsWith("ws", true) -> u
                else -> "wss://$u"
            }
        }
    }
}

/** Live state shown by the app's screen, updated by the background service. */
object FinderState {
    enum class Link { Off, Connecting, Online, Offline }

    val link = MutableStateFlow(Link.Off)
    val message = MutableStateFlow("")
    val pcName = MutableStateFlow<String?>(null)
    val ringing = MutableStateFlow(false)
}
