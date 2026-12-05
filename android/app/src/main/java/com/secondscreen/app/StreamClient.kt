package com.secondscreen.app

import android.os.SystemClock
import java.io.BufferedInputStream
import java.io.BufferedOutputStream
import java.io.DataInputStream
import java.io.DataOutputStream
import java.net.InetSocketAddress
import java.net.Socket
import java.util.concurrent.ExecutorService
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicLong

interface StreamClientListener {
    fun onConnectionStateChanged(connected: Boolean, statusText: String)
    fun onStreamConfig(config: StreamConfig)
    fun onVideoFrame(data: ByteArray, length: Int, isKeyframe: Boolean, timestampUs: Long)
}

class StreamClient(
    private val deviceModel: String,
    private val screenWidth: Int,
    private val screenHeight: Int,
    private val refreshRate: Int,
    private val densityDpi: Int,
    private val supportsHevc: Boolean,
    private val sessionToken: String,
    private val listener: StreamClientListener
) {
    private val running = AtomicBoolean(false)
    private var workerThread: Thread? = null
    private var pingThread: Thread? = null
    private var controlExecutor: ExecutorService? = null

    @Volatile
    private var activeSocket: Socket? = null
    @Volatile
    private var activeOutput: DataOutputStream? = null
    @Volatile
    private var port: Int = 27183

    @Volatile
    var rttMs: Double = 0.0
        private set

    private val bytesInWindow = AtomicLong(0)
    private val bitrateWindowStartMs = AtomicLong(SystemClock.elapsedRealtime())
    @Volatile
    var bitrateMbps: Double = 0.0
        private set

    fun start(port: Int) {
        stop()
        this.port = port.coerceIn(1024, 65535)
        running.set(true)
        controlExecutor = Executors.newSingleThreadExecutor { r ->
            Thread(r, "SecondScreen-Control").apply { isDaemon = true }
        }
        workerThread = Thread({ connectionLoop() }, "SecondScreen-NetClient").apply { start() }
    }

    fun stop() {
        running.set(false)
        closeSocket()
        try { controlExecutor?.shutdownNow() } catch (_: Exception) {}
        controlExecutor = null
        try { pingThread?.interrupt() } catch (_: Exception) {}
        try { workerThread?.interrupt() } catch (_: Exception) {}
        try { workerThread?.join(500) } catch (_: Exception) {}
        workerThread = null
        pingThread = null
    }

    fun requestKeyframe() {
        val out = activeOutput ?: return
        val exec = controlExecutor ?: return
        if (exec.isShutdown) return
        try {
            exec.execute {
                try {
                    WireProtocol.writePacket(out, PacketType.REQUEST_KEYFRAME, 0, nowUs(), ByteArray(0))
                } catch (_: Exception) {}
            }
        } catch (_: Exception) {}
    }

    private fun connectionLoop() {
        val packetBuf = PacketBuffer()

        while (running.get()) {
            listener.onConnectionStateChanged(false, "USB Port $port · Connecting...")
            var socket: Socket? = null
            var authRejected = false

            try {
                socket = Socket()
                socket.tcpNoDelay = true
                socket.receiveBufferSize = 1024 * 1024
                socket.connect(InetSocketAddress("127.0.0.1", port), 1500)

                val input = DataInputStream(BufferedInputStream(socket.getInputStream(), 256 * 1024))
                val output = DataOutputStream(BufferedOutputStream(socket.getOutputStream(), 64 * 1024))

                activeSocket = socket
                activeOutput = output
                bytesInWindow.set(0)
                bitrateWindowStartMs.set(SystemClock.elapsedRealtime())
                rttMs = 0.0
                bitrateMbps = 0.0

                // Send tablet hardware specs and PC-issued session token immediately
                val helloBytes = WireProtocol.buildClientHelloJson(
                    model = deviceModel,
                    width = screenWidth,
                    height = screenHeight,
                    refreshRate = refreshRate,
                    densityDpi = densityDpi,
                    supportsHevc = supportsHevc,
                    token = sessionToken
                )
                WireProtocol.writePacket(output, PacketType.CLIENT_HELLO, 0, nowUs(), helloBytes)
                listener.onConnectionStateChanged(true, "Connected via USB")

                // Periodic client-side ping to measure live RTT for tablet HUD
                val sessionActive = AtomicBoolean(true)
                pingThread = Thread({
                    while (running.get() && sessionActive.get()) {
                        try {
                            Thread.sleep(1000)
                            if (sessionActive.get()) {
                                WireProtocol.writePacket(output, PacketType.PING, 0, nowUs(), ByteArray(0))
                            }
                        } catch (_: Exception) {
                            break
                        }
                    }
                }, "SecondScreen-Ping").apply { start() }

                try {
                    while (running.get()) {
                        if (!WireProtocol.readPacketInto(input, packetBuf)) break
                        trackBandwidth(17 + packetBuf.length)

                        when (packetBuf.type) {
                            PacketType.STREAM_CONFIG -> {
                                val cfg = WireProtocol.parseStreamConfig(packetBuf.data, packetBuf.length)
                                if (cfg != null) {
                                    listener.onStreamConfig(cfg)
                                }
                            }
                            PacketType.VIDEO_FRAME -> {
                                val isKey = (packetBuf.flags and FrameFlags.KEYFRAME) != 0
                                listener.onVideoFrame(packetBuf.data, packetBuf.length, isKey, packetBuf.timestampUs)
                            }
                            PacketType.PING -> {
                                WireProtocol.writePacket(output, PacketType.PONG, 0, packetBuf.timestampUs, ByteArray(0))
                            }
                            PacketType.PONG -> {
                                val sampleMs = ((nowUs() - packetBuf.timestampUs) / 1000.0).coerceAtLeast(0.1)
                                rttMs = if (rttMs <= 0.0) sampleMs else (rttMs * 0.7 + sampleMs * 0.3)
                            }
                            PacketType.AUTH_REJECTED -> {
                                authRejected = true
                                break
                            }
                        }
                    }
                } finally {
                    sessionActive.set(false)
                }
            } catch (_: Exception) {
                // Retry silently when PC isn't streaming yet or USB unplugged
            } finally {
                closeSocket()
                try { socket?.close() } catch (_: Exception) {}
                val disconnectMsg = if (authRejected) {
                    "Session pairing required · Click 'Open App on Tablet' on PC"
                } else {
                    "USB Port $port · Waiting for PC..."
                }
                listener.onConnectionStateChanged(false, disconnectMsg)
            }

            if (running.get()) {
                try {
                    Thread.sleep(if (authRejected) 2500L else 1000L)
                } catch (_: InterruptedException) {
                    break
                }
            }
        }
    }

    private fun trackBandwidth(bytes: Int) {
        val total = bytesInWindow.addAndGet(bytes.toLong())
        val now = SystemClock.elapsedRealtime()
        val elapsed = now - bitrateWindowStartMs.get()
        if (elapsed >= 1000L) {
            bitrateMbps = (total * 8.0) / (elapsed * 1000.0)
            bytesInWindow.set(0)
            bitrateWindowStartMs.set(now)
        }
    }

    private fun closeSocket() {
        try { activeSocket?.close() } catch (_: Exception) {}
        activeSocket = null
        activeOutput = null
    }

    private fun nowUs(): Long = System.nanoTime() / 1000L
}
