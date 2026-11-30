package app.remotedesktop.finder

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.os.Bundle
import android.view.WindowManager
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.Text
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.core.content.ContextCompat

/** Full-screen "this phone is ringing" page, shown over the lock screen. */
class AlarmActivity : ComponentActivity() {
    private val closer = object : BroadcastReceiver() {
        override fun onReceive(context: Context, intent: Intent) = finish()
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        ContextCompat.registerReceiver(this, closer, IntentFilter(ACTION_CLOSE), ContextCompat.RECEIVER_NOT_EXPORTED)
        val message = intent.getStringExtra(EXTRA_MESSAGE).orEmpty()
        val pc = intent.getStringExtra(EXTRA_PC) ?: "its owner's PC"
        setContent {
            Column(
                Modifier.fillMaxSize().background(Color(0xFFF2606B)).padding(28.dp),
                verticalArrangement = Arrangement.Center,
                horizontalAlignment = Alignment.CenterHorizontally,
            ) {
                Text("🔔", fontSize = 72.sp)
                Spacer(Modifier.height(20.dp))
                Text("This phone is ringing", color = Color.White, fontSize = 30.sp, fontWeight = FontWeight.Bold, textAlign = TextAlign.Center)
                Spacer(Modifier.height(12.dp))
                Text(
                    message.ifEmpty { "Its owner is looking for it from $pc." },
                    color = Color.White.copy(alpha = 0.92f), fontSize = 18.sp, textAlign = TextAlign.Center,
                )
                Spacer(Modifier.height(40.dp))
                Button(
                    onClick = {
                        FinderService.send(this@AlarmActivity, FinderService.ACTION_STOP_ALARM)
                        finish()
                    },
                    modifier = Modifier.fillMaxWidth().height(64.dp),
                    shape = RoundedCornerShape(18.dp),
                    colors = ButtonDefaults.buttonColors(containerColor = Color.White, contentColor = Color(0xFFD9434F)),
                ) { Text("Stop alarm", fontSize = 20.sp, fontWeight = FontWeight.Bold) }
            }
        }
    }

    override fun onDestroy() {
        unregisterReceiver(closer)
        super.onDestroy()
    }

    companion object {
        const val EXTRA_MESSAGE = "message"
        const val EXTRA_PC = "pc"
        const val ACTION_CLOSE = "app.remotedesktop.finder.CLOSE_ALARM"
    }
}
