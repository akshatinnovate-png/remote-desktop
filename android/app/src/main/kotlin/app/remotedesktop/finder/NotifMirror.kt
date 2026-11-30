package app.remotedesktop.finder

import android.app.Notification
import android.app.RemoteInput
import android.content.Intent
import android.os.Bundle
import android.service.notification.NotificationListenerService
import android.service.notification.StatusBarNotification
import org.json.JSONObject

/**
 * Shows this phone's notifications on the paired PC (switched on by the user in the app
 * and in Android's notification access settings). Messages that can be answered from the
 * notification (WhatsApp, SMS, ...) can be answered from the PC too.
 */
class NotifMirror : NotificationListenerService() {
    override fun onListenerConnected() {
        instance = this
    }

    override fun onListenerDisconnected() {
        if (instance === this) instance = null
    }

    override fun onNotificationPosted(sbn: StatusBarNotification) {
        val store = Store(this)
        if (!store.mirrorNotifications || store.pc == null) return
        val n = sbn.notification
        if (sbn.packageName == packageName || sbn.isOngoing || n.flags and Notification.FLAG_GROUP_SUMMARY != 0) return
        if (n.category == Notification.CATEGORY_TRANSPORT || n.category == Notification.CATEGORY_PROGRESS) return
        val extras = n.extras
        val title = extras.getCharSequence(Notification.EXTRA_TITLE)?.toString().orEmpty()
        val text = (extras.getCharSequence(Notification.EXTRA_BIG_TEXT) ?: extras.getCharSequence(Notification.EXTRA_TEXT))?.toString().orEmpty()
        if (title.isEmpty() && text.isEmpty()) return
        // Same message again (apps re-post while updating): skip.
        val sig = "${sbn.key}|$title|$text"
        synchronized(recent) {
            if (recent[sbn.key] == sig) return
            recent[sbn.key] = sig
        }
        val reply = n.actions?.firstOrNull { a -> a.remoteInputs?.any { it.allowFreeFormInput } == true }
        synchronized(replies) {
            if (reply != null) replies[sbn.key] = reply else replies.remove(sbn.key)
        }
        val app = runCatching { packageManager.getApplicationLabel(packageManager.getApplicationInfo(sbn.packageName, 0)).toString() }.getOrDefault(sbn.packageName)
        FinderService.instance?.sendEvent(
            JSONObject().put("type", "notif").put("app", app).put("title", title.take(120)).put("text", text.take(600)).put("key", sbn.key).put("reply", reply != null),
        )
    }

    override fun onNotificationRemoved(sbn: StatusBarNotification) {
        synchronized(recent) { recent.remove(sbn.key) }
    }

    companion object {
        @Volatile
        var instance: NotifMirror? = null
            private set

        private val recent = object : LinkedHashMap<String, String>(64, 0.75f, true) {
            override fun removeEldestEntry(eldest: MutableMap.MutableEntry<String, String>?) = size > 200
        }
        private val replies = object : LinkedHashMap<String, Notification.Action>(64, 0.75f, true) {
            override fun removeEldestEntry(eldest: MutableMap.MutableEntry<String, Notification.Action>?) = size > 60
        }

        /** Answers a mirrored notification the way its own reply box would. */
        fun reply(key: String, text: String): Boolean {
            val svc = instance ?: return false
            val action = synchronized(replies) { replies[key] } ?: return false
            val inputs = action.remoteInputs ?: return false
            val intent = Intent()
            val results = Bundle()
            for (r in inputs) if (r.allowFreeFormInput) results.putCharSequence(r.resultKey, text)
            RemoteInput.addResultsToIntent(inputs, intent, results)
            return runCatching { action.actionIntent.send(svc, 0, intent) }.isSuccess
        }
    }
}
