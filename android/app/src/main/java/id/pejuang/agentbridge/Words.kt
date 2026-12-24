package id.pejuang.agentbridge

import android.content.Context
import android.text.format.DateFormat
import java.util.Date

// Same texts for cards, pages and notifications
object Words {
    // Follows the 12 or 24 hour setting
    fun time(at: Long, c: Context): String = DateFormat.getTimeFormat(c).format(Date(at))

    fun duration(c: Context, secs: Int): String =
        if (secs < 60) c.getString(R.string.s_s, secs) else c.getString(R.string.s_m, secs / 60)
}
