package app.remotedesktop.findcore

import kotlin.test.Test
import kotlin.test.assertContentEquals
import kotlin.test.assertEquals
import kotlin.test.assertFalse
import kotlin.test.assertNotNull
import kotlin.test.assertNull
import kotlin.test.assertTrue
import org.json.JSONObject

/** Checks the Kotlin code against vectors made by the JavaScript reference (tools/gen-phone-vectors.mjs). */
class FindCoreTest {
    private val v = JSONObject(javaClass.getResource("/vectors.json")!!.readText())
    private val device = v.getJSONObject("device")
    private val pc = v.getJSONObject("pc")
    private fun bytes(o: JSONObject, k: String) = Crypto.unb64(o.getString(k))

    @Test
    fun deviceCodeMatchesJavaScript() {
        assertEquals(device.getString("code"), FindProtocol.deviceCode(bytes(device, "signPub")))
        assertEquals(12, device.getString("code").length)
    }

    @Test
    fun publicKeysRoundTrip() {
        val raw = bytes(device, "signPub")
        assertContentEquals(raw, Crypto.rawPublic(Crypto.publicFromRaw(raw)))
    }

    @Test
    fun verifiesJavaScriptSignatures() {
        val reg = v.getJSONObject("register")
        val data = FindProtocol.registerSignedData(bytes(reg, "nonce"), bytes(device, "boxPub"), reg.getString("name"))
        assertTrue(Crypto.verify(bytes(device, "signPub"), bytes(reg, "sig"), data))
        assertFalse(Crypto.verify(bytes(device, "signPub"), bytes(reg, "sig"), data + byteArrayOf(1)))
    }

    @Test
    fun signaturesAreRawAndVerifiable() {
        val key = Crypto.privateFromPkcs8(bytes(device, "signPrivate"))
        repeat(50) {
            val data = Crypto.randomBytes(40)
            val sig = Crypto.sign(key, data)
            assertEquals(64, sig.size)
            assertTrue(Crypto.verify(bytes(device, "signPub"), sig, data))
        }
    }

    @Test
    fun decryptsAndVerifiesJavaScriptCommand() {
        val cmd = v.getJSONObject("command")
        val box = Crypto.privateFromPkcs8(bytes(device, "boxPrivate"))
        val opened = FindProtocol.openCommand(box, bytes(cmd, "blob"))
        assertEquals("pair", opened.command.getString("op"))
        assertEquals(cmd.getJSONObject("plain").getString("pcBox"), opened.command.getString("pcBox"))
        assertTrue(FindProtocol.verifyCommand(bytes(pc, "idKey"), bytes(cmd, "blob"), bytes(cmd, "sig")))
        // The reply key matches: we can read the reply the JS side made with it.
        val reply = FindProtocol.openReply(opened.replyKey, bytes(v.getJSONObject("reply"), "blob"))
        assertEquals("Pixel 8 Pro", reply.getString("model"))
    }

    @Test
    fun readsJavaScriptReportAndWritesReadableOnes() {
        val pcBox = Crypto.privateFromPkcs8(bytes(pc, "boxPrivate"))
        val js = FindProtocol.openReport(pcBox, bytes(v.getJSONObject("report"), "blob"))
        assertEquals(12.9716, js.getDouble("lat"))
        val mine = FindProtocol.sealReport(bytes(pc, "boxPub"), JSONObject().put("lat", 1.5))
        assertEquals(1.5, FindProtocol.openReport(pcBox, mine).getDouble("lat"))
    }

    private class FakeActions(private val canScreen: Boolean = true) : PhoneActions {
        var ringing = false
        var paired: PairedPc? = null
        var screenKey: ByteArray? = null
        val taps = mutableListOf<Pair<Double, Double>>()
        val globals = mutableListOf<String>()
        override fun ring(message: String) { ringing = true }
        override fun stopRinging() { ringing = false }
        override fun locate() = JSONObject().put("lat", 1.0).put("lon", 2.0)
        override fun deviceName() = "Test phone"
        override fun model() = "Model X"
        override fun onPaired(pc: PairedPc?) { paired = pc }
        override fun startScreen(screenKey: ByteArray): IntArray? { this.screenKey = screenKey; return if (canScreen) intArrayOf(360, 760) else null }
        override fun stopScreen() { screenKey = null }
        var refuse = false
        override fun tap(x: Double, y: Double): Boolean { taps.add(x to y); return !refuse }
        override fun swipe(x1: Double, y1: Double, x2: Double, y2: Double, ms: Int) = !refuse
        override fun global(key: String): Boolean { globals.add(key); return !refuse }
        override fun wake() = !refuse
        val alerts = mutableListOf<String>()
        var proxKey: ByteArray? = null
        override fun alert(title: String, body: String, photo: ByteArray?) { alerts.add("$title|${photo?.size ?: 0}") }
        override fun notifReply(key: String, text: String) = key == "k1"
        override fun backupDone(id: String) {}
        override fun proximity(key: ByteArray, on: Boolean) { proxKey = key }
        override fun uiTree(): JSONObject? = JSONObject().put("nodes", 1)
        override fun uiAct(action: JSONObject) = action.optString("act") == "click"
    }

    @Test
    fun opensJavaScriptEventsAndMakesReadableOnes() {
        val ev = v.getJSONObject("event")
        val pcBox = Crypto.privateFromPkcs8(bytes(pc, "boxPrivate"))
        val js = FindProtocol.openEvent(pcBox, bytes(device, "signPub"), bytes(ev, "blob"), bytes(ev, "sig"))
        assertEquals("Call me", js.getString("text"))
        val signKey = Crypto.privateFromPkcs8(bytes(device, "signPrivate"))
        val (blob, sig) = FindProtocol.sealEvent(bytes(pc, "boxPub"), JSONObject().put("type", "notif").put("text", "hi"), signKey)
        val mine = FindProtocol.openEvent(pcBox, bytes(device, "signPub"), blob, sig)
        assertEquals("hi", mine.getString("text"))
        assertTrue(mine.getString("nonce").isNotEmpty())
        kotlin.test.assertFailsWith<IllegalArgumentException> { FindProtocol.openEvent(pcBox, bytes(device, "signPub"), blob, ByteArray(64)) }
    }

    @Test
    fun proximityTokenMatchesKnownValue() {
        // Same as the PC (C# PhoneHub.Token): HMAC-SHA256(key, "prd-prox" || window).
        val key = ByteArray(16) { it.toByte() }
        val t = FindProtocol.proximityToken(key, 58_000_000L)
        assertEquals(8, t.size)
        assertContentEquals(t, FindProtocol.proximityToken(key, 58_000_000L))
        assertFalse(t.contentEquals(FindProtocol.proximityToken(key, 58_000_001L)))
        val mac = javax.crypto.Mac.getInstance("HmacSHA256").apply { init(javax.crypto.spec.SecretKeySpec(key, "HmacSHA256")) }
        val msg = "prd-prox".toByteArray() + java.nio.ByteBuffer.allocate(8).putLong(58_000_000L).array()
        assertContentEquals(mac.doFinal(msg).copyOf(8), t)
    }

    @Test
    fun frameRoundTrips() {
        val key = Crypto.randomBytes(32)
        val jpeg = byteArrayOf(0xFF.toByte(), 0xD8.toByte(), 1, 2, 3)
        val sealed = FindProtocol.sealFrame(key, 360, 760, jpeg)
        val plain = Crypto.open(key, sealed)
        assertEquals(360, (plain[0].toInt() and 0xff shl 8) or (plain[1].toInt() and 0xff))
        assertEquals(760, (plain[2].toInt() and 0xff shl 8) or (plain[3].toInt() and 0xff))
        assertContentEquals(jpeg, plain.copyOfRange(4, plain.size))
    }

    @Test
    fun brainStartsScreenTapsAndRejectsWhenUnavailable() {
        val box = Crypto.privateFromPkcs8(bytes(device, "boxPrivate"))
        val idKey = bytes(pc, "idKey")
        fun run(actions: FakeActions, cmd: JSONObject): JSONObject {
            val brain = PhoneBrain(box, actions, PairedPc(idKey, "PC", Crypto.unb64(pc.getString("boxPub"))), clock = { cmd.getLong("ts") })
            val sealed = signedCommand(cmd)
            val reply = brain.handle(sealed.first, sealed.second, idKey)!!
            return FindProtocol.openReply(sealed.third, reply)
        }
        val ok = FakeActions()
        assertEquals(true, run(ok, cmd("screen", JSONObject().put("action", "start"))).getBoolean("ok"))
        assertNotNull(ok.screenKey)
        assertEquals("no-screen", run(FakeActions(canScreen = false), cmd("screen", JSONObject().put("action", "start"))).getString("error"))
        val tapActions = FakeActions()
        run(tapActions, cmd("tap", JSONObject().put("x", 0.4).put("y", 0.6)))
        run(tapActions, cmd("global", JSONObject().put("key", "home")))
        assertEquals(listOf(0.4 to 0.6), tapActions.taps)
        assertEquals(listOf("home"), tapActions.globals)
        assertEquals(true, run(tapActions, cmd("wake", JSONObject())).getBoolean("ok"))
        val alerted = FakeActions()
        assertEquals(true, run(alerted, cmd("alert", JSONObject().put("title", "Intruder").put("body", "x").put("photo", Crypto.b64(ByteArray(300))))).getBoolean("ok"))
        assertEquals(listOf("Intruder|300"), alerted.alerts)
        assertEquals(true, run(alerted, cmd("notif-reply", JSONObject().put("key", "k1").put("text", "ok"))).getBoolean("ok"))
        assertEquals("refused", run(alerted, cmd("notif-reply", JSONObject().put("key", "gone").put("text", "ok"))).getString("error"))
        assertEquals(true, run(alerted, cmd("prox", JSONObject().put("key", Crypto.b64(ByteArray(16))).put("on", true))).getBoolean("ok"))
        assertEquals(16, alerted.proxKey?.size)
        assertEquals(1, run(alerted, cmd("ui-tree", JSONObject())).getInt("nodes"))
        val refusing = FakeActions().apply { refuse = true }
        assertEquals("refused", run(refusing, cmd("tap", JSONObject().put("x", 0.1).put("y", 0.1))).getString("error"))
    }

    @Test
    fun statusNotesAreZeroSizedFrames() {
        val key = Crypto.randomBytes(32)
        val plain = Crypto.open(key, FindProtocol.sealStatus(key, "screen-off"))
        assertContentEquals(byteArrayOf(0, 0, 0, 0), plain.copyOfRange(0, 4))
        assertEquals("screen-off", String(plain.copyOfRange(4, plain.size), Charsets.UTF_8))
    }

    private var nonceCounter = 0
    private fun cmd(op: String, extra: JSONObject) = JSONObject(extra.toString()).put("op", op).put("ts", System.currentTimeMillis()).put("nonce", "n${nonceCounter++}")

    // Signs & encrypts a command to the device, as the PC would. Returns (blob, sig, replyKey).
    private fun signedCommand(command: JSONObject): Triple<ByteArray, ByteArray, ByteArray> {
        val eph = Crypto.generateKeyPair()
        val ephPub = Crypto.rawPublic(eph.public)
        val shared = Crypto.ecdh(eph.private, bytes(device, "boxPub"))
        val key = Crypto.hkdf(shared, ephPub, "prd-cmd-v1")
        val replyKey = Crypto.hkdf(shared, ephPub, "prd-reply-v1")
        val blob = ephPub + Crypto.seal(key, Crypto.utf8(command.toString()))
        val pcPriv = Crypto.privateFromPkcs8(bytes(pcKeys, "idPrivate"))
        val sig = Crypto.sign(pcPriv, Crypto.concat(Crypto.ascii("prd-cmd-sig-v1"), blob))
        return Triple(blob, sig, replyKey)
    }
    private val pcKeys get() = v.getJSONObject("pcKeys")

    @Test
    fun brainPairsChecksAndRefusesReplays() {
        val cmd = v.getJSONObject("command")
        val box = Crypto.privateFromPkcs8(bytes(device, "boxPrivate"))
        val actions = FakeActions()
        val ts = cmd.getJSONObject("plain").getLong("ts")
        val brain = PhoneBrain(box, actions, null, clock = { ts + 1000 })
        val idKey = bytes(pc, "idKey")
        val replyKey = FindProtocol.openCommand(box, bytes(cmd, "blob")).replyKey

        val first = brain.handle(bytes(cmd, "blob"), bytes(cmd, "sig"), idKey)
        assertNotNull(first)
        assertEquals(true, FindProtocol.openReply(replyKey, first).getBoolean("ok"))
        assertNotNull(actions.paired)
        assertEquals("DESKTOP-TEST", brain.pc!!.name)

        val replay = brain.handle(bytes(cmd, "blob"), bytes(cmd, "sig"), idKey)!!
        assertEquals("stale", FindProtocol.openReply(replyKey, replay).getString("error"))

        val wrongSig = brain.handle(bytes(cmd, "blob"), ByteArray(64) { 1 }, idKey)!!
        assertEquals("bad-signature", FindProtocol.openReply(replyKey, wrongSig).getString("error"))

        // Not encrypted for this phone: ignored.
        assertNull(brain.handle(ByteArray(120) { 3 }, bytes(cmd, "sig"), idKey))
    }

    @Test
    fun brainRefusesStaleTimestamps() {
        val cmd = v.getJSONObject("command")
        val box = Crypto.privateFromPkcs8(bytes(device, "boxPrivate"))
        val ts = cmd.getJSONObject("plain").getLong("ts")
        val brain = PhoneBrain(box, FakeActions(), null, clock = { ts + PhoneBrain.MAX_SKEW_MS + 1 })
        val replyKey = FindProtocol.openCommand(box, bytes(cmd, "blob")).replyKey
        val r = brain.handle(bytes(cmd, "blob"), bytes(cmd, "sig"), bytes(pc, "idKey"))!!
        assertEquals("stale", FindProtocol.openReply(replyKey, r).getString("error"))
        assertNull(brain.pc)
    }
}
