package net.cortana.companion

import android.appwidget.AppWidgetManager
import android.appwidget.AppWidgetProvider
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.os.Bundle
import android.widget.ArrayAdapter
import android.widget.ListView
import android.widget.RemoteViews
import androidx.activity.ComponentActivity
import androidx.core.view.ViewCompat
import androidx.core.view.WindowInsetsCompat
import androidx.lifecycle.lifecycleScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

class ControlWidget : AppWidgetProvider() {
    override fun onUpdate(context: Context, manager: AppWidgetManager, ids: IntArray) {
        val store = PrivateStore(context)
        ids.forEach { id -> render(context, manager, id, store.widget(id)) }
    }

    override fun onDeleted(context: Context, ids: IntArray) {
        val store = PrivateStore(context)
        ids.forEach(store::deleteWidget)
    }

    internal companion object {
        fun render(context: Context, manager: AppWidgetManager, id: Int, target: ControlTarget?) {
            val label = target?.label ?: "Set up in Cortana"
            val view = RemoteViews(context.packageName, R.layout.control_widget).apply {
                setTextViewText(R.id.widget_label, label)
                setImageViewResource(R.id.widget_icon, target?.icon ?: R.drawable.ic_control_device)
                if (target != null) {
                    setContentDescription(R.id.widget_control, "Toggle $label")
                    setOnClickPendingIntent(R.id.widget_control, Controls.widgetAction(context, id))
                }
            }
            manager.updateAppWidget(id, view)
        }
    }
}

class WidgetSetup : ComponentActivity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setResult(RESULT_CANCELED)

        val id = intent.getIntExtra(AppWidgetManager.EXTRA_APPWIDGET_ID, AppWidgetManager.INVALID_APPWIDGET_ID)
        val manager = AppWidgetManager.getInstance(this)
        if (manager.getAppWidgetInfo(id)?.provider != ComponentName(this, ControlWidget::class.java)) {
            finish()
            return
        }

        val list = ListView(this)
        list.contentDescription = "Choose Cortana control"
        setContentView(list)
        ViewCompat.setOnApplyWindowInsetsListener(list) { view, window ->
            val bars = window.getInsets(WindowInsetsCompat.Type.systemBars())
            view.setPadding(bars.left, bars.top, bars.right, bars.bottom)
            window
        }
        ViewCompat.requestApplyInsets(list)
        val store = PrivateStore(this)
        lifecycleScope.launch {
            val status = withContext(Dispatchers.IO) {
                runCatching { store.pairing()?.let { Kernel(it).status() } }.getOrNull()
            }
            val tiles = TileSlot.entries.mapNotNull(store::tile)
            val choices = if (status == null) listOf(ControlTarget.Lamp, ControlTarget.Sleep) else ControlTarget.choices(status)
            val targets = choices.map { target ->
                val tile = tiles.firstOrNull(target::sameAction)
                target.copy(icon = tile?.icon ?: target.icon)
            }
            list.adapter = ArrayAdapter(
                this@WidgetSetup,
                android.R.layout.simple_list_item_1,
                targets.map { it.label }.ifEmpty { listOf("No controls available") },
            )
            list.setOnItemClickListener { _, _, position, _ ->
                val target = targets.getOrNull(position) ?: return@setOnItemClickListener
                store.setWidget(id, target)
                ControlWidget.render(this@WidgetSetup, manager, id, target)
                setResult(RESULT_OK, Intent().putExtra(AppWidgetManager.EXTRA_APPWIDGET_ID, id))
                finish()
            }
        }
    }
}
