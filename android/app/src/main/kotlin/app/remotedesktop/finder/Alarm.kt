package app.remotedesktop.finder

import android.app.NotificationManager
import android.content.Context
import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioManager
import android.media.AudioTrack
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.os.PowerManager
import android.os.VibrationEffect
import android.os.Vibrator
import android.os.VibratorManager
import kotlin.math.PI
import kotlin.math.sin

/**
 * The loud alarm. Plays on the alarm channel (not muted by silent or vibrate mode)
 * at full volume, lifts Do Not Disturb if the user allowed it, vibrates, and keeps the
 * CPU awake. Stops by itself after 5 minutes; restores volume and DND afterwards.
 */
class Alarm(private val context: Context) {
    private val audio = context.getSystemService(AudioManager::class.java)
    private val notifications = context.getSystemService(NotificationManager::class.java)
    private val handler = Handler(Looper.getMainLooper())
    private var track: AudioTrack? = null
    private var savedVolume = -1
    private var savedFilter = -1
    private var wakeLock: PowerManager.WakeLock? = null
    private val keepLoud = object : Runnable {
        override fun run() {
            if (track == null) return
            // Someone turning the volume down won't silence it.
            audio.setStreamVolume(AudioManager.STREAM_ALARM, audio.getStreamMaxVolume(AudioManager.STREAM_ALARM), 0)
            handler.postDelayed(this, 1000)
        }
    }

    val isRinging get() = track != null

    @Synchronized
    fun start() {
        if (track != null) return
        savedVolume = audio.getStreamVolume(AudioManager.STREAM_ALARM)
        audio.setStreamVolume(AudioManager.STREAM_ALARM, audio.getStreamMaxVolume(AudioManager.STREAM_ALARM), 0)
        if (notifications.isNotificationPolicyAccessGranted) {
            savedFilter = notifications.currentInterruptionFilter
            notifications.setInterruptionFilter(NotificationManager.INTERRUPTION_FILTER_ALL)
        }
        val pcm = siren()
        track = AudioTrack.Builder()
            .setAudioAttributes(AudioAttributes.Builder().setUsage(AudioAttributes.USAGE_ALARM).setContentType(AudioAttributes.CONTENT_TYPE_SONIFICATION).build())
            .setAudioFormat(AudioFormat.Builder().setEncoding(AudioFormat.ENCODING_PCM_16BIT).setSampleRate(RATE).setChannelMask(AudioFormat.CHANNEL_OUT_MONO).build())
            .setTransferMode(AudioTrack.MODE_STATIC)
            .setBufferSizeInBytes(pcm.size * 2)
            .build().apply {
                write(pcm, 0, pcm.size)
                setLoopPoints(0, pcm.size, -1)
                play()
            }
        vibrator().vibrate(VibrationEffect.createWaveform(longArrayOf(0, 800, 400), 0))
        wakeLock = context.getSystemService(PowerManager::class.java)
            .newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "finder:alarm").apply { acquire(MAX_MS + 10_000) }
        handler.post(keepLoud)
        handler.postDelayed({ stop() }, MAX_MS)
        FinderState.ringing.value = true
    }

    @Synchronized
    fun stop() {
        val t = track ?: return
        track = null
        handler.removeCallbacksAndMessages(null)
        runCatching { t.stop(); t.release() }
        vibrator().cancel()
        if (savedVolume >= 0) audio.setStreamVolume(AudioManager.STREAM_ALARM, savedVolume, 0)
        if (savedFilter > 0 && notifications.isNotificationPolicyAccessGranted) notifications.setInterruptionFilter(savedFilter)
        savedFilter = -1
        wakeLock?.let { if (it.isHeld) it.release() }
        wakeLock = null
        FinderState.ringing.value = false
    }

    private fun vibrator(): Vibrator =
        if (Build.VERSION.SDK_INT >= 31) context.getSystemService(VibratorManager::class.java).defaultVibrator
        else @Suppress("DEPRECATION") context.getSystemService(Vibrator::class.java)

    companion object {
        private const val RATE = 22050
        const val MAX_MS = 5 * 60 * 1000L

        /** Two-tone siren sweep, 1.2 s, 16-bit mono. */
        fun siren(): ShortArray {
            val n = (RATE * 1.2).toInt()
            val out = ShortArray(n)
            var phase = 0.0
            for (i in 0 until n) {
                val t = i.toDouble() / n
                val f = if (t < 0.5) 650 + 900 * (t * 2) else 1550 - 900 * ((t - 0.5) * 2)
                phase += 2 * PI * f / RATE
                val s = (sin(phase) + 0.3 * sin(3 * phase)) / 1.3
                out[i] = (s.coerceIn(-1.0, 1.0) * 30000).toInt().toShort()
            }
            return out
        }
    }
}
