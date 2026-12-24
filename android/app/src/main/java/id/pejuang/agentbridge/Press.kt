package id.pejuang.agentbridge

import android.graphics.Color
import android.graphics.drawable.GradientDrawable
import android.graphics.drawable.InsetDrawable
import android.graphics.drawable.StateListDrawable
import android.view.View
import android.view.accessibility.AccessibilityNodeInfo
import android.widget.Button
import android.widget.CheckBox
import android.widget.RadioButton

// Button for touch, keyboard, and TalkBack
fun View.press(radiusDp: Float, ring: Int, act: () -> Unit) {
    ring(radiusDp, ring)
    accessibilityDelegate = AsButton
    setOnClickListener { act() }
}

// One option of several; selected means chosen
fun View.radio(radiusDp: Float, ring: Int, act: () -> Unit) {
    press(radiusDp, ring, act)
    accessibilityDelegate = AsRadio
}

// One of several that can all be on; selected means checked
fun View.check(radiusDp: Float, ring: Int, act: () -> Unit) {
    press(radiusDp, ring, act)
    accessibilityDelegate = AsCheck
}

// Outline while the keyboard is here
fun View.ring(radiusDp: Float, color: Int) {
    val d = resources.displayMetrics.density
    val thick = (2 * d).toInt()
    val line = GradientDrawable().apply { setColor(Color.TRANSPARENT); setStroke(thick, color); cornerRadius = maxOf(4f, radiusDp - 2f) * d }
    isFocusable = true
    foreground = StateListDrawable().apply { addState(intArrayOf(android.R.attr.state_focused), InsetDrawable(line, thick)) }
}

private object AsButton : View.AccessibilityDelegate() {
    override fun onInitializeAccessibilityNodeInfo(host: View, info: AccessibilityNodeInfo) {
        super.onInitializeAccessibilityNodeInfo(host, info)
        info.className = Button::class.java.name
    }
}

private object AsCheck : View.AccessibilityDelegate() {
    override fun onInitializeAccessibilityNodeInfo(host: View, info: AccessibilityNodeInfo) {
        super.onInitializeAccessibilityNodeInfo(host, info)
        info.className = CheckBox::class.java.name
        info.isCheckable = true
        @Suppress("DEPRECATION")
        info.isChecked = host.isSelected
    }
}

private object AsRadio : View.AccessibilityDelegate() {
    override fun onInitializeAccessibilityNodeInfo(host: View, info: AccessibilityNodeInfo) {
        super.onInitializeAccessibilityNodeInfo(host, info)
        info.className = RadioButton::class.java.name
        info.isCheckable = true
        @Suppress("DEPRECATION")
        info.isChecked = host.isSelected
    }
}
