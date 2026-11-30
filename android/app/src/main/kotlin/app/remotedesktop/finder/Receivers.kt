package app.remotedesktop.finder

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent

/** Starts protection again after the phone restarts or the app is updated. */
class BootReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        if (intent.action == Intent.ACTION_BOOT_COMPLETED || intent.action == Intent.ACTION_MY_PACKAGE_REPLACED) {
            if (Store(context).enabled) FinderService.start(context)
        }
    }
}

/** "Stop" button on the alarm notification. */
class StopAlarmReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        FinderService.send(context, FinderService.ACTION_STOP_ALARM)
    }
}
