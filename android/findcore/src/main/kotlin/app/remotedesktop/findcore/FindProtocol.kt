package app.remotedesktop.findcore

import java.security.PrivateKey
import org.json.JSONObject

/** Find-my-phone protocol, phone side (see docs/FIND-MY-PHONE.md). */
object FindProtocol {
    private const val CROCKFORD = "0123456789ABCDEFGHJKMNPQRSTVWXYZ"
    private const val LABEL_DEVICE = "prd-device-v1"
    private const val LABEL_CMD_SIG = "prd-cmd-sig-v1"

    /** First 60 bits of SHA-256(signPub) as 12 Crockford base32 characters. */
    fun deviceCode(signPub: ByteArray): String {
        val h = Crypto.sha256(signPub)
        var bits = 0L
        for (i in 0 until 8) bits = (bits shl 8) or (h[i].toLong() and 0xff)
        bits = bits ushr 4
        return buildString { for (i in 11 downTo 0) append(CROCKFORD[((bits ushr (i * 5)) and 31).toInt()]) }
    }

    fun formatCode(c: String) = if (c.length == 12) "${c.substring(0, 4)}-${c.substring(4, 8)}-${c.substring(8)}" else c

    fun registerSignedData(nonce: ByteArray, boxPub: ByteArray, name: String) =
        Crypto.concat(Crypto.ascii(LABEL_DEVICE), nonce, boxPub, Crypto.utf8(name))

    class OpenedCommand(val command: JSONObject, val replyKey: ByteArray, val screenKey: ByteArray)

    /** Decrypts a command sent to this phone. Throws if it wasn't encrypted for our box key. */
    fun openCommand(boxPrivate: PrivateKey, blob: ByteArray): OpenedCommand {
        val ephPub = blob.copyOfRange(0, 65)
        val shared = Crypto.ecdh(boxPrivate, ephPub)
        val key = Crypto.hkdf(shared, ephPub, "prd-cmd-v1")
        val replyKey = Crypto.hkdf(shared, ephPub, "prd-reply-v1")
        val screenKey = Crypto.hkdf(shared, ephPub, "prd-screen-v1")
        val plain = Crypto.open(key, blob.copyOfRange(65, blob.size))
        return OpenedCommand(JSONObject(String(plain, Charsets.UTF_8)), replyKey, screenKey)
    }

    /**
     * A status note instead of a picture (w = h = 0, then UTF-8 text):
     * "screen-off", "locked", "unlocked", "secure", or "error:<code>".
     */
    fun sealStatus(screenKey: ByteArray, status: String) = Crypto.seal(screenKey, byteArrayOf(0, 0, 0, 0) + Crypto.utf8(status))

    /** Encrypts one screen frame for the PC: [w u16-be, h u16-be, jpeg]. */
    fun sealFrame(screenKey: ByteArray, w: Int, h: Int, jpeg: ByteArray): ByteArray {
        val head = byteArrayOf((w shr 8).toByte(), w.toByte(), (h shr 8).toByte(), h.toByte())
        return Crypto.seal(screenKey, head + jpeg)
    }

    fun verifyCommand(pcIdKey: ByteArray, blob: ByteArray, sig: ByteArray) =
        Crypto.verify(pcIdKey, sig, Crypto.concat(Crypto.ascii(LABEL_CMD_SIG), blob))

    fun sealReply(replyKey: ByteArray, reply: JSONObject, iv: ByteArray = Crypto.randomBytes(12)) =
        Crypto.seal(replyKey, Crypto.utf8(reply.toString()), iv)

    fun openReply(replyKey: ByteArray, blob: ByteArray) = JSONObject(String(Crypto.open(replyKey, blob), Charsets.UTF_8))

    /** A location report only the paired PC can read (stored by the server as "last seen"). */
    fun sealReport(pcBoxPub: ByteArray, report: JSONObject): ByteArray {
        val eph = Crypto.generateKeyPair()
        val ephPub = Crypto.rawPublic(eph.public)
        val key = Crypto.hkdf(Crypto.ecdh(eph.private, pcBoxPub), ephPub, "prd-report-v1")
        return ephPub + Crypto.seal(key, Crypto.utf8(report.toString()))
    }

    /**
     * An event for the paired PC (a notification, a photo-backup piece): encrypted to the PC's
     * box key and signed by this phone, so the server can't read or forge it. Adds ts and nonce.
     * Returns (blob, sig).
     */
    fun sealEvent(pcBoxPub: ByteArray, event: JSONObject, signKey: PrivateKey): Pair<ByteArray, ByteArray> {
        event.put("ts", System.currentTimeMillis()).put("nonce", Crypto.b64(Crypto.randomBytes(12)))
        val eph = Crypto.generateKeyPair()
        val ephPub = Crypto.rawPublic(eph.public)
        val key = Crypto.hkdf(Crypto.ecdh(eph.private, pcBoxPub), ephPub, "prd-event-v1")
        val blob = ephPub + Crypto.seal(key, Crypto.utf8(event.toString()))
        return blob to Crypto.sign(signKey, Crypto.concat(Crypto.ascii("prd-event-sig-v1"), blob))
    }

    /** PC side of [sealEvent] (used by tests). Throws if the signature is wrong. */
    fun openEvent(pcBoxPrivate: PrivateKey, phoneSignPub: ByteArray, blob: ByteArray, sig: ByteArray): JSONObject {
        require(Crypto.verify(phoneSignPub, sig, Crypto.concat(Crypto.ascii("prd-event-sig-v1"), blob))) { "bad event signature" }
        val ephPub = blob.copyOfRange(0, 65)
        val key = Crypto.hkdf(Crypto.ecdh(pcBoxPrivate, ephPub), ephPub, "prd-event-v1")
        return JSONObject(String(Crypto.open(key, blob.copyOfRange(65, blob.size)), Charsets.UTF_8))
    }

    /**
     * Walk-away lock: the 8 bytes this phone broadcasts over Bluetooth in 30-second window
     * [window] = unix seconds / 30. HMAC-SHA256(key, "prd-prox" || window as 8 bytes, big-endian).
     */
    fun proximityToken(key: ByteArray, window: Long): ByteArray {
        val msg = ByteArray(16)
        Crypto.ascii("prd-prox").copyInto(msg)
        for (i in 0 until 8) msg[8 + i] = (window ushr (56 - 8 * i)).toByte()
        val mac = javax.crypto.Mac.getInstance("HmacSHA256")
        mac.init(javax.crypto.spec.SecretKeySpec(key, "HmacSHA256"))
        return mac.doFinal(msg).copyOf(8)
    }

    fun openReport(pcBoxPrivate: PrivateKey, blob: ByteArray): JSONObject {
        val ephPub = blob.copyOfRange(0, 65)
        val key = Crypto.hkdf(Crypto.ecdh(pcBoxPrivate, ephPub), ephPub, "prd-report-v1")
        return JSONObject(String(Crypto.open(key, blob.copyOfRange(65, blob.size)), Charsets.UTF_8))
    }
}
