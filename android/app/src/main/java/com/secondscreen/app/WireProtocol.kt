package com.secondscreen.app

import org.json.JSONObject
import java.io.DataInputStream
import java.io.DataOutputStream
import java.io.EOFException
import java.nio.charset.StandardCharsets

object PacketType {
    const val CLIENT_HELLO: Byte = 0x01
    const val STREAM_CONFIG: Byte = 0x02
    const val VIDEO_FRAME: Byte = 0x03
    const val PING: Byte = 0x04
    const val PONG: Byte = 0x05
    const val REQUEST_KEYFRAME: Byte = 0x06
    const val AUTH_REJECTED: Byte = 0x07
}

object FrameFlags {
    const val KEYFRAME: Int = 1 shl 0
}

class PacketBuffer {
    var type: Byte = 0
    var flags: Int = 0
    var timestampUs: Long = 0L
    var length: Int = 0
    var data: ByteArray = ByteArray(256 * 1024)

    fun ensureCapacity(needed: Int) {
        if (data.size < needed) {
            data = ByteArray(maxOf(needed, data.size * 2))
        }
    }
}

data class StreamConfig(
    val codec: String,
    val width: Int,
    val height: Int,
    val fps: Int,
    val bitrateKbps: Int,
    val scaleMode: String,
    val encoderName: String
)

object WireProtocol {
    private const val MAX_CONTROL_PAYLOAD_BYTES = 64 * 1024
    private const val MAX_VIDEO_PAYLOAD_BYTES = 16 * 1024 * 1024

    /**
     * Reads a single wire packet directly into [out] without allocating a per-frame ByteArray.
     * Returns false on clean EOF.
     */
    fun readPacketInto(input: DataInputStream, out: PacketBuffer): Boolean {
        val type = try {
            input.readByte()
        } catch (_: EOFException) {
            return false
        }
        val flags = input.readInt()
        val timestampUs = input.readLong()
        val length = input.readInt()

        val maxLen = if (type == PacketType.VIDEO_FRAME) MAX_VIDEO_PAYLOAD_BYTES else MAX_CONTROL_PAYLOAD_BYTES
        if (length < 0 || length > maxLen) {
            throw IllegalStateException("Invalid packet length: $length for type $type")
        }

        if (length > 0) {
            out.ensureCapacity(length)
            input.readFully(out.data, 0, length)
        }

        out.type = type
        out.flags = flags
        out.timestampUs = timestampUs
        out.length = length
        return true
    }

    @Synchronized
    fun writePacket(
        output: DataOutputStream,
        type: Byte,
        flags: Int,
        timestampUs: Long,
        payload: ByteArray
    ) {
        output.writeByte(type.toInt())
        output.writeInt(flags)
        output.writeLong(timestampUs)
        output.writeInt(payload.size)
        if (payload.isNotEmpty()) {
            output.write(payload)
        }
        output.flush()
    }

    fun buildClientHelloJson(
        model: String,
        width: Int,
        height: Int,
        refreshRate: Int,
        densityDpi: Int,
        supportsHevc: Boolean,
        token: String
    ): ByteArray {
        val json = JSONObject().apply {
            put("model", model.take(64))
            put("width", width.coerceIn(0, 8192))
            put("height", height.coerceIn(0, 8192))
            put("refreshRate", refreshRate.coerceIn(1, 360))
            put("densityDpi", densityDpi.coerceIn(72, 1200))
            put("supportsHevc", supportsHevc)
            put("token", token.take(256))
        }
        return json.toString().toByteArray(StandardCharsets.UTF_8)
    }

    fun parseStreamConfig(payload: ByteArray, length: Int): StreamConfig? {
        return try {
            val obj = JSONObject(String(payload, 0, length, StandardCharsets.UTF_8))
            val rawCodec = obj.optString("codec", "h264")
            val codec = if (rawCodec.equals("hevc", ignoreCase = true)) "hevc" else "h264"
            val width = obj.optInt("width", 1920).coerceIn(320, 4096) and 1.inv()
            val height = obj.optInt("height", 1080).coerceIn(240, 4096) and 1.inv()
            val fps = obj.optInt("fps", 60).coerceIn(1, 240)
            val bitrateKbps = obj.optInt("bitrateKbps", 18000).coerceIn(500, 100_000)
            val rawScale = obj.optString("scaleMode", "fit")
            val scaleMode = when (rawScale) {
                "fit", "fill", "stretch" -> rawScale
                else -> "fit"
            }
            val encoderName = obj.optString("encoderName", "H.264").take(64)

            StreamConfig(
                codec = codec,
                width = width,
                height = height,
                fps = fps,
                bitrateKbps = bitrateKbps,
                scaleMode = scaleMode,
                encoderName = encoderName
            )
        } catch (_: Exception) {
            null
        }
    }
}
