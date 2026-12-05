package com.secondscreen.app

import android.content.Intent
import android.content.pm.ActivityInfo
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.util.DisplayMetrics
import android.view.SurfaceHolder
import android.view.View
import android.view.WindowManager
import android.widget.LinearLayout
import android.widget.TextView
import androidx.appcompat.app.AppCompatActivity
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.WindowInsetsControllerCompat
import java.util.Locale
import kotlin.math.roundToInt

class MainActivity : AppCompatActivity(), SurfaceHolder.Callback, StreamClientListener {

    private lateinit var surfaceView: AspectSurfaceView
    private lateinit var waitingOverlay: LinearLayout
    private lateinit var waitingTitle: TextView
    private lateinit var waitingStatusBadge: TextView
    private lateinit var hudBar: LinearLayout
    private lateinit var hudStatsText: TextView
    private lateinit var btnPinStats: TextView
    private lateinit var btnOrientation: TextView
    private lateinit var btnScaleMode: TextView
    private lateinit var btnHideHud: TextView
    private lateinit var pinnedStatsPill: TextView

    private lateinit var decoder: VideoDecoder
    private var client: StreamClient? = null

    private val uiHandler = Handler(Looper.getMainLooper())
    private var currentPort = 27183
    private var sessionToken = ""
    private var surfaceReady = false
    private var isStreaming = false
    private var latestConfig: StreamConfig? = null

    private var hudVisible = false
    private var statsPinned = false
    private var orientationMode = 0 // 0=Auto, 1=Landscape, 2=Portrait
    private var localScaleOverride: String? = null

    private val autoHideHudRunnable = Runnable { setHudVisible(false) }

    private val statsRefreshRunnable = object : Runnable {
        override fun run() {
            updateStatsUi()
            uiHandler.postDelayed(this, 500L)
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        setContentView(R.layout.activity_main)

        bindViews()
        enterImmersiveMode()

        decoder = VideoDecoder(onFirstFrameRendered = {
            runOnUiThread {
                isStreaming = true
                waitingOverlay.visibility = View.GONE
                updatePinnedStatsVisibility()
            }
        })

        surfaceView.holder.addCallback(this)
        setupControls()

        currentPort = (intent?.getIntExtra("port", 27183) ?: 27183).coerceIn(1024, 65535)
        sessionToken = intent?.getStringExtra("token")?.trim()?.take(256) ?: ""
        startClient(currentPort, sessionToken)
        uiHandler.post(statsRefreshRunnable)
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        enterImmersiveMode()
        val newPort = intent.getIntExtra("port", currentPort).coerceIn(1024, 65535)
        val newToken = intent.getStringExtra("token")?.trim()?.take(256) ?: sessionToken
        if (newPort != currentPort || newToken != sessionToken || client == null) {
            currentPort = newPort
            sessionToken = newToken
            startClient(currentPort, sessionToken)
        } else {
            client?.requestKeyframe()
        }
    }

    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (hasFocus) enterImmersiveMode()
    }

    private fun bindViews() {
        surfaceView = findViewById(R.id.videoSurface)
        waitingOverlay = findViewById(R.id.waitingOverlay)
        waitingTitle = findViewById(R.id.waitingTitle)
        waitingStatusBadge = findViewById(R.id.waitingStatusBadge)
        hudBar = findViewById(R.id.hudBar)
        hudStatsText = findViewById(R.id.hudStatsText)
        btnPinStats = findViewById(R.id.btnPinStats)
        btnOrientation = findViewById(R.id.btnOrientation)
        btnScaleMode = findViewById(R.id.btnScaleMode)
        btnHideHud = findViewById(R.id.btnHideHud)
        pinnedStatsPill = findViewById(R.id.pinnedStatsPill)
    }

    private fun setupControls() {
        val root = findViewById<View>(R.id.rootContainer)
        root.setOnClickListener {
            if (isStreaming) {
                setHudVisible(!hudVisible)
            }
        }

        pinnedStatsPill.setOnClickListener {
            setHudVisible(true)
        }

        btnHideHud.setOnClickListener {
            setHudVisible(false)
        }

        btnPinStats.setOnClickListener {
            statsPinned = !statsPinned
            btnPinStats.text = if (statsPinned) "Unpin Stats" else "Pin Stats"
            updatePinnedStatsVisibility()
            resetHudAutoHide()
        }

        btnOrientation.setOnClickListener {
            orientationMode = (orientationMode + 1) % 3
            requestedOrientation = when (orientationMode) {
                1 -> ActivityInfo.SCREEN_ORIENTATION_SENSOR_LANDSCAPE
                2 -> ActivityInfo.SCREEN_ORIENTATION_SENSOR_PORTRAIT
                else -> ActivityInfo.SCREEN_ORIENTATION_UNSPECIFIED
            }
            btnOrientation.text = when (orientationMode) {
                1 -> "Land"
                2 -> "Port"
                else -> "Auto"
            }
            resetHudAutoHide()
        }

        btnScaleMode.setOnClickListener {
            val current = localScaleOverride ?: latestConfig?.scaleMode ?: "fit"
            val next = when (current) {
                "fit" -> "fill"
                "fill" -> "stretch"
                else -> "fit"
            }
            localScaleOverride = next
            surfaceView.setScaleMode(next)
            btnScaleMode.text = next.replaceFirstChar { it.uppercase() }
            resetHudAutoHide()
        }
    }

    private fun setHudVisible(visible: Boolean) {
        hudVisible = visible
        hudBar.visibility = if (visible) View.VISIBLE else View.GONE
        updatePinnedStatsVisibility()
        uiHandler.removeCallbacks(autoHideHudRunnable)
        if (visible) {
            uiHandler.postDelayed(autoHideHudRunnable, 5000L)
        }
        enterImmersiveMode()
    }

    private fun resetHudAutoHide() {
        uiHandler.removeCallbacks(autoHideHudRunnable)
        if (hudVisible) {
            uiHandler.postDelayed(autoHideHudRunnable, 5000L)
        }
    }

    private fun updatePinnedStatsVisibility() {
        pinnedStatsPill.visibility = if (isStreaming && statsPinned && !hudVisible) View.VISIBLE else View.GONE
    }

    private fun updateStatsUi() {
        val cfg = latestConfig
        if (cfg == null || !isStreaming) return
        if (!hudVisible && !statsPinned) return

        val fps = decoder.currentFps
        val rtt = client?.rttMs ?: 0.0
        val mbps = client?.bitrateMbps ?: 0.0

        if (hudVisible) {
            val res = "${cfg.width}×${cfg.height}"
            val codecLabel = cfg.codec.uppercase(Locale.US)
            hudStatsText.text = String.format(
                Locale.US,
                "%.1f fps · %.1f ms · %.1f Mbps · %s %s",
                fps, rtt, mbps, res, codecLabel
            )
        }
        if (statsPinned && !hudVisible) {
            pinnedStatsPill.text = String.format(Locale.US, "%.0f fps · %.1fms · %.1fM", fps, rtt, mbps)
        }
    }

    private fun startClient(port: Int, token: String) {
        client?.stop()

        val (realW, realH, refreshHz, dpi) = queryDisplaySpecs()
        val model = "${Build.MANUFACTURER} ${Build.MODEL}".trim()

        client = StreamClient(
            deviceModel = model,
            screenWidth = realW,
            screenHeight = realH,
            refreshRate = refreshHz,
            densityDpi = dpi,
            supportsHevc = VideoDecoder.supportsHardwareHevc(),
            sessionToken = token,
            listener = this
        ).also { it.start(port) }
    }

    private fun queryDisplaySpecs(): Quad<Int, Int, Int, Int> {
        val dpi = resources.displayMetrics.densityDpi
        val refresh = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            display?.refreshRate?.roundToInt() ?: 60
        } else {
            @Suppress("DEPRECATION")
            windowManager.defaultDisplay.refreshRate.roundToInt()
        }

        return if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            val bounds = windowManager.maximumWindowMetrics.bounds
            Quad(bounds.width(), bounds.height(), refresh, dpi)
        } else {
            val dm = DisplayMetrics()
            @Suppress("DEPRECATION")
            windowManager.defaultDisplay.getRealMetrics(dm)
            Quad(dm.widthPixels, dm.heightPixels, refresh, dpi)
        }
    }

    private fun enterImmersiveMode() {
        WindowCompat.setDecorFitsSystemWindows(window, false)
        val controller = WindowInsetsControllerCompat(window, window.decorView)
        controller.systemBarsBehavior = WindowInsetsControllerCompat.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
        controller.hide(WindowInsetsCompat.Type.systemBars())
    }

    override fun surfaceCreated(holder: SurfaceHolder) {
        surfaceReady = true
        val cfg = latestConfig
        if (cfg != null) {
            decoder.configure(holder.surface, cfg)
            client?.requestKeyframe()
        }
    }

    override fun surfaceChanged(holder: SurfaceHolder, format: Int, width: Int, height: Int) {
        // AspectSurfaceView handles layout smoothly
    }

    override fun surfaceDestroyed(holder: SurfaceHolder) {
        surfaceReady = false
        decoder.release()
    }

    override fun onConnectionStateChanged(connected: Boolean, statusText: String) {
        runOnUiThread {
            waitingStatusBadge.text = statusText
            if (!connected) {
                isStreaming = false
                decoder.release()
                waitingTitle.text = "Waiting for PC over USB..."
                waitingOverlay.visibility = View.VISIBLE
                setHudVisible(false)
                pinnedStatsPill.visibility = View.GONE
            } else {
                waitingTitle.text = "Connected · Starting display..."
            }
        }
    }

    override fun onStreamConfig(config: StreamConfig) {
        latestConfig = config
        runOnUiThread {
            val mode = localScaleOverride ?: config.scaleMode
            surfaceView.setVideoFormat(config.width, config.height, mode)
            btnScaleMode.text = mode.replaceFirstChar { it.uppercase() }
            if (surfaceReady && surfaceView.holder.surface.isValid) {
                decoder.configure(surfaceView.holder.surface, config)
                client?.requestKeyframe()
            }
        }
    }

    override fun onVideoFrame(data: ByteArray, length: Int, isKeyframe: Boolean, timestampUs: Long) {
        decoder.submitFrame(data, length, isKeyframe, timestampUs)
    }

    override fun onDestroy() {
        uiHandler.removeCallbacksAndMessages(null)
        client?.stop()
        decoder.release()
        super.onDestroy()
    }

    private data class Quad<A, B, C, D>(val first: A, val second: B, val third: C, val fourth: D)
}
