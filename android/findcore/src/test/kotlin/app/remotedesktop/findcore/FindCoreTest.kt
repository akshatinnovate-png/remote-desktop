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

    private class FakeActions : PhoneActions {
        var ringing = false
        var paired: PairedPc? = null
        override fun ring(message: String) { ringing = true }
        override fun stopRinging() { ringing = false }
        override fun locate() = JSONObject().put("lat", 1.0).put("lon", 2.0)
        override fun deviceName() = "Test phone"
        override fun model() = "Model X"
        override fun onPaired(pc: PairedPc?) { paired = pc }
    }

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
