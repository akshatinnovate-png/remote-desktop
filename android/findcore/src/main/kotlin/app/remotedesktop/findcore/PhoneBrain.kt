package app.remotedesktop.findcore

import java.security.PrivateKey
import org.json.JSONObject

/** The PC this phone is paired with. */
data class PairedPc(val idKey: ByteArray, val name: String, val box: ByteArray) {
    override fun equals(other: Any?) = other is PairedPc && idKey.contentEquals(other.idKey)
    override fun hashCode() = idKey.contentHashCode()
}

/** What the phone can do; implemented by the Android service (and fakes in tests). */
interface PhoneActions {
    /** Loud alarm; message (may be empty) is shown on screen for whoever finds the phone. */
    fun ring(message: String)
    fun stopRinging()
    /** Current position etc. as JSON: lat, lon, acc, at, locOn, battery, charging, provider. */
    fun locate(): JSONObject
    fun deviceName(): String
    fun model(): String
    fun onPaired(pc: PairedPc?)

    /** Start sending screen frames (encrypted with screenKey). Returns [w, h], or null if it can't. */
    fun startScreen(screenKey: ByteArray): IntArray?
    fun stopScreen()
    /** x, y are 0..1 of the screen. Each returns false if Android refused it. */
    fun tap(x: Double, y: Double): Boolean
    fun swipe(x1: Double, y1: Double, x2: Double, y2: Double, ms: Int): Boolean
    /** key: back, home, recents, notifications, lock. */
    fun global(key: String): Boolean
    /** Turn the screen on (it stays on for a short while). */
    fun wake(): Boolean

    /** A security alert from the PC (wrong password, intruder photo ...): show a notification. */
    fun alert(title: String, body: String, photo: ByteArray?)
    /** Reply to a mirrored notification (its key) with text. False if it can't be answered any more. */
    fun notifReply(key: String, text: String): Boolean
    /** The PC saved a backed-up photo. */
    fun backupDone(id: String)
    /** Walk-away lock: the secret to broadcast with, and whether the PC wants it on. */
    fun proximity(key: ByteArray, on: Boolean)
    /** What's on the screen, for the PC's assistant ("AI drives the phone"); null if screen sharing is off. */
    fun uiTree(): JSONObject?
    /** One assistant action on the screen: click/type/scroll by node id, or open an app. */
    fun uiAct(action: JSONObject): Boolean
}

/**
 * Decides what to do with each command from the server: decrypt, check it is from the
 * paired PC (or a first pairing), reject replays, run it, and encrypt the answer.
 * Mirrors tools/fake-phone.js.
 */
class PhoneBrain(
    private val boxPrivate: PrivateKey,
    private val actions: PhoneActions,
    initialPc: PairedPc?,
    private val clock: () -> Long = System::currentTimeMillis,
) {
    var pc: PairedPc? = initialPc
        private set
    private val seen = LinkedHashSet<String>()

    companion object {
        const val MAX_SKEW_MS = 10 * 60 * 1000L
    }

    /** Returns the encrypted reply, or null when the command wasn't for us (ignore it). */
    fun handle(blob: ByteArray, sig: ByteArray, idKey: ByteArray): ByteArray? {
        val opened = try {
            FindProtocol.openCommand(boxPrivate, blob)
        } catch (e: Exception) {
            return null
        }
        val reply = decide(opened.command, blob, sig, idKey, opened.screenKey)
        return FindProtocol.sealReply(opened.replyKey, reply)
    }

    private fun fail(error: String) = JSONObject().put("ok", false).put("error", error)

    private fun done(ok: Boolean) = if (ok) JSONObject().put("ok", true) else fail("refused")

    private fun decide(cmd: JSONObject, blob: ByteArray, sig: ByteArray, idKey: ByteArray, screenKey: ByteArray): JSONObject {
        if (!FindProtocol.verifyCommand(idKey, blob, sig)) return fail("bad-signature")
        val nonce = cmd.optString("nonce")
        if (Math.abs(clock() - cmd.optLong("ts")) > MAX_SKEW_MS || nonce.isEmpty() || nonce in seen) return fail("stale")
        seen.add(nonce)
        if (seen.size > 500) seen.remove(seen.first())

        val current = pc
        val op = cmd.optString("op")
        if (current != null && !current.idKey.contentEquals(idKey)) return fail("not-paired")
        if (current == null && op != "pair") return fail("not-paired")

        return when (op) {
            "pair" -> {
                val paired = PairedPc(idKey, cmd.optString("pcName", "PC"), Crypto.unb64(cmd.getString("pcBox")))
                pc = paired
                actions.onPaired(paired)
                JSONObject().put("ok", true).put("name", actions.deviceName()).put("model", actions.model())
            }
            "ring" -> {
                actions.ring(cmd.optString("message").take(200))
                JSONObject().put("ok", true)
            }
            "stop" -> {
                actions.stopRinging()
                JSONObject().put("ok", true)
            }
            "locate" -> actions.locate().put("ok", true)
            "screen" -> {
                if (cmd.optString("action") == "stop") {
                    actions.stopScreen()
                    JSONObject().put("ok", true)
                } else {
                    val size = actions.startScreen(screenKey) ?: return fail("no-screen")
                    JSONObject().put("ok", true).put("w", size[0]).put("h", size[1])
                }
            }
            "tap" -> done(actions.tap(cmd.optDouble("x"), cmd.optDouble("y")))
            "swipe" -> done(actions.swipe(cmd.optDouble("x1"), cmd.optDouble("y1"), cmd.optDouble("x2"), cmd.optDouble("y2"), cmd.optInt("ms", 250)))
            "global" -> done(actions.global(cmd.optString("key")))
            "wake" -> done(actions.wake())
            "alert" -> {
                val photo = cmd.optString("photo").takeIf { it.isNotEmpty() }?.let { runCatching { Crypto.unb64(it) }.getOrNull() }
                actions.alert(cmd.optString("title").take(120), cmd.optString("body").take(600), photo)
                JSONObject().put("ok", true)
            }
            "notif-reply" -> done(actions.notifReply(cmd.optString("key"), cmd.optString("text").take(2000)))
            "backup-done" -> {
                actions.backupDone(cmd.optString("id"))
                JSONObject().put("ok", true)
            }
            "prox" -> {
                val key = runCatching { Crypto.unb64(cmd.optString("key")) }.getOrNull()
                if (key == null || key.size != 16) fail("bad-key") else {
                    actions.proximity(key, cmd.optBoolean("on"))
                    JSONObject().put("ok", true)
                }
            }
            "ui-tree" -> actions.uiTree()?.put("ok", true) ?: fail("no-screen")
            "ui-act" -> done(actions.uiAct(cmd))
            "unpair" -> {
                pc = null
                actions.onPaired(null)
                JSONObject().put("ok", true)
            }
            else -> fail("unknown-op")
        }
    }

    /** The user unpaired on the phone itself. */
    fun forgetPc() {
        pc = null
        actions.onPaired(null)
    }

    /** Last-seen report for the paired PC, or null if not paired. */
    fun report(fix: JSONObject): ByteArray? = pc?.let { FindProtocol.sealReport(it.box, fix) }
}
