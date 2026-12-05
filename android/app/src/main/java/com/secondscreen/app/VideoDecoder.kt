package com.secondscreen.app

import android.media.MediaCodec
import android.media.MediaCodecList
import android.media.MediaFormat
import android.os.Build
import android.os.SystemClock
import android.view.Surface
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicLong

class VideoDecoder(private val onFirstFrameRendered: () -> Unit) {

    private val lock = Any()
    private var codec: MediaCodec? = null
    private var drainThread: Thread? = null
    private val running = AtomicBoolean(false)
    @Volatile
    private var waitingForKeyframe = true
    @Volatile
    private var firstFrameSignaled = false

    private val renderedFramesWindow = AtomicInteger(0)
    private val windowStartMs = AtomicLong(SystemClock.elapsedRealtime())
    @Volatile
    var currentFps: Double = 0.0
        private set

    fun configure(surface: Surface, config: StreamConfig): Boolean {
        release()
        if (!surface.isValid) return false

        val mime = if (config.codec.equals("hevc", ignoreCase = true)) {
            MediaFormat.MIMETYPE_VIDEO_HEVC
        } else {
            MediaFormat.MIMETYPE_VIDEO_AVC
        }

        val format = MediaFormat.createVideoFormat(mime, config.width, config.height).apply {
            setInteger(MediaFormat.KEY_FRAME_RATE, config.fps)
            setInteger(MediaFormat.KEY_MAX_INPUT_SIZE, config.width * config.height)
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                setInteger(MediaFormat.KEY_LOW_LATENCY, 1)
            }
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.M) {
                setInteger(MediaFormat.KEY_OPERATING_RATE, Short.MAX_VALUE.toInt())
            }
        }

        return try {
            val dec = MediaCodec.createDecoderByType(mime)
            try {
                dec.configure(format, surface, null, 0)
            } catch (_: Exception) {
                // Retry without optional low-latency keys on stricter vendor decoders
                val fallbackFmt = MediaFormat.createVideoFormat(mime, config.width, config.height)
                dec.configure(fallbackFmt, surface, null, 0)
            }
            dec.start()

            synchronized(lock) {
                codec = dec
                waitingForKeyframe = true
                firstFrameSignaled = false
                running.set(true)
                renderedFramesWindow.set(0)
                windowStartMs.set(SystemClock.elapsedRealtime())
            }

            drainThread = Thread({ drainLoop(dec) }, "SecondScreen-DecodeDrain").apply {
                priority = Thread.MAX_PRIORITY
                start()
            }
            true
        } catch (_: Exception) {
            release()
            false
        }
    }

    fun submitFrame(data: ByteArray, length: Int, isKeyframe: Boolean, timestampUs: Long) {
        val dec = synchronized(lock) { codec } ?: return
        if (!running.get() || length <= 0 || length > data.size) return

        if (waitingForKeyframe) {
            if (!isKeyframe) return
            waitingForKeyframe = false
        }

        try {
            val inputIdx = dec.dequeueInputBuffer(15_000L)
            if (inputIdx >= 0) {
                val buf = dec.getInputBuffer(inputIdx) ?: return
                buf.clear()
                if (length > buf.remaining()) {
                    dec.queueInputBuffer(inputIdx, 0, 0, timestampUs, 0)
                    return
                }
                buf.put(data, 0, length)
                val flags = if (isKeyframe) MediaCodec.BUFFER_FLAG_KEY_FRAME else 0
                dec.queueInputBuffer(inputIdx, 0, length, timestampUs, flags)
            }
        } catch (_: Exception) {
            // Decoder was likely released/reconfigured concurrently
        }
    }

    private fun drainLoop(dec: MediaCodec) {
        val info = MediaCodec.BufferInfo()
        while (running.get()) {
            try {
                val outIdx = dec.dequeueOutputBuffer(info, 12_000L)
                if (outIdx >= 0) {
                    dec.releaseOutputBuffer(outIdx, true)

                    if (!firstFrameSignaled) {
                        firstFrameSignaled = true
                        onFirstFrameRendered()
                    }

                    val count = renderedFramesWindow.incrementAndGet()
                    val now = SystemClock.elapsedRealtime()
                    val elapsed = now - windowStartMs.get()
                    if (elapsed >= 1000L) {
                        currentFps = (count * 1000.0) / elapsed
                        renderedFramesWindow.set(0)
                        windowStartMs.set(now)
                    }
                }
            } catch (_: Exception) {
                if (!running.get()) break
                try { Thread.sleep(10) } catch (_: InterruptedException) { break }
            }
        }
    }

    fun release() {
        running.set(false)
        val oldCodec: MediaCodec?
        val oldThread: Thread?
        synchronized(lock) {
            oldCodec = codec
            codec = null
            oldThread = drainThread
            drainThread = null
            currentFps = 0.0
        }
        try { oldThread?.interrupt() } catch (_: Exception) {}
        try { oldThread?.join(300) } catch (_: Exception) {}
        try { oldCodec?.stop() } catch (_: Exception) {}
        try { oldCodec?.release() } catch (_: Exception) {}
    }

    companion object {
        fun supportsHardwareHevc(): Boolean {
            return try {
                val list = MediaCodecList(MediaCodecList.REGULAR_CODECS)
                list.codecInfos.any { info ->
                    !info.isEncoder && info.supportedTypes.any { it.equals(MediaFormat.MIMETYPE_VIDEO_HEVC, true) }
                }
            } catch (_: Exception) {
                false
            }
        }
    }
}
