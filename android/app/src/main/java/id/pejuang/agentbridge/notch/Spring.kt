// Adapted from Tepi (MIT)
package id.pejuang.agentbridge.notch

import android.os.Handler
import kotlin.math.abs

// Damped spring; slight overshoot at defaults
class Spring(var value: Float, private val eps: Float, var k: Float = 380f, var c: Float = 32f) {
    var target = value
    var v = 0f
        private set

    // True while still moving
    fun step(dt: Float): Boolean {
        var left = dt
        while (left > 0f) {
            val h = minOf(left, 1f / 240f)
            v += (k * (target - value) - c * v) * h
            value += v * h
            left -= h
        }
        if (abs(target - value) < eps && abs(v) < eps * 10f) {
            value = target
            v = 0f
            return false
        }
        return true
    }

    fun snap(x: Float) {
        value = x
        target = x
        v = 0f
    }

    // Carry the finger's speed on
    fun push(speed: Float) { v += speed }

    fun to(x: Float, tune: Tune) {
        target = x
        k = tune.k
        c = tune.c
    }
}

// Stiffness and damping pair
class Tune(val k: Float, val c: Float)

// How often a shown scene changes
enum class Pace { Still, Frame }

// One timer for everything on screen
class Beat(private val main: Handler, private val wait: () -> Long, private val draw: () -> Unit) {
    private val run = Runnable { draw(); arm() }

    fun arm() {
        main.removeCallbacks(run)
        val ms = wait()
        if (ms >= 0) main.postDelayed(run, ms)
    }

    fun stop() = main.removeCallbacks(run)
}
