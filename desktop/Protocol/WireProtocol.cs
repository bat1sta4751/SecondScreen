using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace SecondScreen.Desktop.Protocol;

public enum PacketType : byte
{
    ClientHello = 0x01,
    StreamConfig = 0x02,
    VideoFrame = 0x03,
    Ping = 0x04,
    Pong = 0x05,
    RequestKeyframe = 0x06,
    AuthRejected = 0x07
}

[Flags]
public enum FrameFlags : uint
{
    None = 0,
    Keyframe = 1 << 0,
    CodecConfig = 1 << 1
}

public sealed class ClientHello
{
    [JsonPropertyName("model")]
    public string Model { get; set; } = "Android Device";

    [JsonPropertyName("width")]
    public int Width { get; set; }

    [JsonPropertyName("height")]
    public int Height { get; set; }

    [JsonPropertyName("refreshRate")]
    public int RefreshRate { get; set; } = 60;

    [JsonPropertyName("densityDpi")]
    public int DensityDpi { get; set; } = 240;

    [JsonPropertyName("supportsHevc")]
    public bool SupportsHevc { get; set; }

    [JsonPropertyName("token")]
    public string Token { get; set; } = "";

    public void Sanitize()
    {
        Width = Math.Clamp(Width, 0, 8192);
        Height = Math.Clamp(Height, 0, 8192);
        RefreshRate = Math.Clamp(RefreshRate, 1, 360);
        DensityDpi = Math.Clamp(DensityDpi, 72, 1200);
        Token = (Token ?? "").Trim();
        if (Token.Length > 256) Token = Token[..256];

        var rawModel = (Model ?? "").Trim();
        Span<char> clean = stackalloc char[Math.Min(rawModel.Length, 64)];
        int written = 0;
        for (int i = 0; i < rawModel.Length && written < clean.Length; i++)
        {
            char c = rawModel[i];
            if (!char.IsControl(c))
                clean[written++] = c;
        }
        Model = written > 0 ? new string(clean[..written]) : "Android Device";
    }
}

public sealed class StreamConfigPacket
{
    [JsonPropertyName("codec")]
    public string Codec { get; set; } = "h264";

    [JsonPropertyName("width")]
    public int Width { get; set; }

    [JsonPropertyName("height")]
    public int Height { get; set; }

    [JsonPropertyName("fps")]
    public int Fps { get; set; }

    [JsonPropertyName("bitrateKbps")]
    public int BitrateKbps { get; set; }

    [JsonPropertyName("scaleMode")]
    public string ScaleMode { get; set; } = "fit";

    [JsonPropertyName("encoderName")]
    public string EncoderName { get; set; } = "Hardware H.264";
}

public readonly struct PacketHeader
{
    public const int Size = 17; // 1 (type) + 4 (flags) + 8 (timestampUs) + 4 (length)

    public PacketType Type { get; }
    public uint Flags { get; }
    public long TimestampUs { get; }
    public int PayloadLength { get; }

    public PacketHeader(PacketType type, uint flags, long timestampUs, int payloadLength)
    {
        Type = type;
        Flags = flags;
        TimestampUs = timestampUs;
        PayloadLength = payloadLength;
    }

    public void WriteTo(Span<byte> dest)
    {
        dest[0] = (byte)Type;
        BinaryPrimitives.WriteUInt32BigEndian(dest[1..5], Flags);
        BinaryPrimitives.WriteInt64BigEndian(dest[5..13], TimestampUs);
        BinaryPrimitives.WriteInt32BigEndian(dest[13..17], PayloadLength);
    }

    public static PacketHeader ReadFrom(ReadOnlySpan<byte> src)
    {
        var type = (PacketType)src[0];
        var flags = BinaryPrimitives.ReadUInt32BigEndian(src[1..5]);
        var ts = BinaryPrimitives.ReadInt64BigEndian(src[5..13]);
        var len = BinaryPrimitives.ReadInt32BigEndian(src[13..17]);
        return new PacketHeader(type, flags, ts, len);
    }
}

public static class WireProtocol
{
    public const int MaxControlPayloadBytes = 64 * 1024;
    public const int MaxVideoPayloadBytes = 16 * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static async Task WritePacketAsync(
        Stream stream,
        PacketType type,
        uint flags,
        long timestampUs,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct)
    {
        var headerBuf = new byte[PacketHeader.Size];
        new PacketHeader(type, flags, timestampUs, payload.Length).WriteTo(headerBuf);
        await stream.WriteAsync(headerBuf, ct).ConfigureAwait(false);
        if (!payload.IsEmpty)
        {
            await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        }
    }

    public static Task WriteJsonPacketAsync<T>(Stream stream, PacketType type, T data, long timestampUs, CancellationToken ct)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(data, JsonOptions));
        return WritePacketAsync(stream, type, 0, timestampUs, bytes, ct);
    }

    public static async Task<(PacketHeader Header, byte[] Payload)?> ReadPacketAsync(Stream stream, CancellationToken ct)
    {
        var headerBuf = new byte[PacketHeader.Size];
        if (!await ReadExactAsync(stream, headerBuf, ct).ConfigureAwait(false))
            return null;

        var header = PacketHeader.ReadFrom(headerBuf);
        int maxPayload = header.Type == PacketType.VideoFrame ? MaxVideoPayloadBytes : MaxControlPayloadBytes;
        if (header.PayloadLength < 0 || header.PayloadLength > maxPayload)
            throw new InvalidDataException($"Invalid payload length {header.PayloadLength} for packet type {header.Type}");

        var payload = header.PayloadLength > 0 ? new byte[header.PayloadLength] : Array.Empty<byte>();
        if (payload.Length > 0 && !await ReadExactAsync(stream, payload, ct).ConfigureAwait(false))
            return null;

        return (header, payload);
    }

    public static T? DeserializeJson<T>(byte[] payload)
    {
        if (payload.Length == 0) return default;
        try
        {
            return JsonSerializer.Deserialize<T>(payload, JsonOptions);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (read == 0) return false;
            offset += read;
        }
        return true;
    }
}
