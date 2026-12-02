package net.cortana.companion

import android.content.Context
import android.content.Intent
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.*
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext

class MoodReviewActivity : ComponentActivity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        val store = PrivateStore(this)
        val id = intent.getStringExtra("concern")
        val reason = intent.getStringExtra("reason")
        if (id.isNullOrBlank() || reason.isNullOrBlank()) {
            finish()
            return
        }

        setContent {
            var result by remember { mutableStateOf("Marking reviewed…") }
            LaunchedEffect(id) {
                result = withContext(Dispatchers.IO) {
                    try {
                        val config = store.pairing() ?: error("No pairing")
                        Kernel(config).acknowledgeConcern(id)
                        "Marked reviewed. Active concerns stay in the dashboard log."
                    } catch (cancelled: CancellationException) {
                        throw cancelled
                    } catch (_: Exception) {
                        "Could not mark this concern reviewed."
                    }
                }
            }

            CompanionTheme {
                AlertDialog(
                    onDismissRequest = ::finish,
                    title = { Text("Why Cortana is worried") },
                    text = { Text("$reason\n\n$result") },
                    confirmButton = { TextButton(onClick = ::finish) { Text("Close") } },
                )
            }
        }
    }

    internal companion object {
        fun intent(context: Context, concern: MoodConcern): Intent =
            Intent(context, MoodReviewActivity::class.java).putExtra("concern", concern.id).putExtra("reason", concern.reason)
    }
}
