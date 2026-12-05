using System;
using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using SecondScreen.Desktop.Protocol;

namespace SecondScreen.Desktop.Transport;

public sealed class StreamServer : IDisposable
{
    private readonly record struct OutgoingPacket(
        PacketType Type,
        uint Flags,
        long TimestampUs,
        byte[] Buffer,
        int Length,
        bool IsPooled)
    {
        public void ReturnIfPooled()
        {
            if (IsPooled && Buffer.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(Buffer);
            }
        }
    }

    private const int HandshakeTimeoutMs = 3000;
    private const int MaxConcurrentHandshakes = 4;

    private TcpListener? _listener;
    private CancellationTokenSource? _serverCts;
    private Task? _acceptTask;
    private readonly SemaphoreSlim _handshakeGate = new(MaxConcurrentHandshakes, MaxConcurrentHandshakes);

    private readonly object _clientLock = new();
    private TcpClient? _activeClient;
    private CancellationTokenSource? _clientCts;
    private Channel<OutgoingPacket>? _sendChannel;
    private int _port;

    private byte[] _sessionTokenBytes = Array.Empty<byte>();
    private volatile bool _hasClient;
    private long _droppedFrames;
    private long _bytesSent;
    private double _rttMs;

    public string SessionToken { get; private set; } = "";
    public bool HasClient => _hasClient;
    public ClientHello? ConnectedClientInfo { get; private set; }
    public double RttMs => Volatile.Read(ref _rttMs);
    public long DroppedFrames => Interlocked.Read(ref _droppedFrames);
    public long BytesSentSinceReset => Interlocked.Exchange(ref _bytesSent, 0);

    public event Action<ClientHello>? ClientConnected;
    public event Action? ClientDisconnected;
    public event Action? KeyframeRequested;

    public void Start(int port)
    {
        Stop();
        _port = Math.Clamp(port, 1024, 65535);

        // Generate a fresh 256-bit cryptographically random session token for loopback authentication
        SessionToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        _sessionTokenBytes = System.Text.Encoding.UTF8.GetBytes(SessionToken);

        _serverCts = new CancellationTokenSource();
        _listener = new TcpListener(IPAddress.Loopback, _port);
        _listener.Start();
        _acceptTask = Task.Run(() => AcceptLoopAsync(_serverCts.Token));
    }

    public void Stop()
    {
        DisconnectClient();
        try { _serverCts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        try { _acceptTask?.Wait(1000); } catch { }
        _serverCts?.Dispose();
        _serverCts = null;
        _listener = null;
        _acceptTask = null;
    }

    public void DisconnectClient()
    {
        bool notifyDisconnected = false;
        lock (_clientLock)
        {
            try { _clientCts?.Cancel(); } catch { }
            try { _sendChannel?.Writer.TryComplete(); } catch { }
            try { _activeClient?.Close(); } catch { }
            _activeClient = null;
            _clientCts = null;
            _sendChannel = null;
            if (_hasClient)
            {
                _hasClient = false;
                ConnectedClientInfo = null;
                Volatile.Write(ref _rttMs, 0.0);
                notifyDisconnected = true;
            }
        }

        if (notifyDisconnected)
        {
            ClientDisconnected?.Invoke();
        }
    }

    public void SendStreamConfig(StreamConfigPacket config)
    {
        var jsonBytes = System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(config));
        EnqueuePacket(new OutgoingPacket(PacketType.StreamConfig, 0, GetTimestampUs(), jsonBytes, jsonBytes.Length, IsPooled: false), essential: true);
    }

    public void SendVideoFrame(byte[] buffer, int length, bool isKeyframe, long timestampUs, bool isPooled)
    {
        var flags = isKeyframe ? (uint)FrameFlags.Keyframe : 0u;
        EnqueuePacket(new OutgoingPacket(PacketType.VideoFrame, flags, timestampUs, buffer, length, isPooled), essential: isKeyframe);
    }

    private void EnqueuePacket(OutgoingPacket pkt, bool essential)
    {
        var ch = _sendChannel;
        if (ch == null || !_hasClient)
        {
            pkt.ReturnIfPooled();
            return;
        }

        if (!ch.Writer.TryWrite(pkt))
        {
            if (essential)
            {
                // Drop oldest queued frame to make room for essential config/keyframe
                if (ch.Reader.TryRead(out var evicted))
                {
                    evicted.ReturnIfPooled();
                }
                if (!ch.Writer.TryWrite(pkt))
                {
                    pkt.ReturnIfPooled();
                }
            }
            else
            {
                Interlocked.Increment(ref _droppedFrames);
                pkt.ReturnIfPooled();
            }
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener != null)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                client.NoDelay = true;
                client.SendBufferSize = 1024 * 1024;
                client.ReceiveBufferSize = 64 * 1024;

                if (!_handshakeGate.Wait(0))
                {
                    // Too many concurrent unauthenticated handshakes — reject immediately
                    try { client.Close(); } catch { }
                    continue;
                }

                _ = Task.Run(() => AuthenticateAndRunClientAsync(client, ct));
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                try { await Task.Delay(250, ct).ConfigureAwait(false); } catch { break; }
            }
        }
    }

    private async Task AuthenticateAndRunClientAsync(TcpClient client, CancellationToken serverCt)
    {
        ClientHello? hello = null;
        NetworkStream? stream = null;
        bool gateReleased = false;

        try
        {
            stream = client.GetStream();

            using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
            handshakeCts.CancelAfter(HandshakeTimeoutMs);

            var firstPacket = await WireProtocol.ReadPacketAsync(stream, handshakeCts.Token).ConfigureAwait(false);
            if (firstPacket == null || firstPacket.Value.Header.Type != PacketType.ClientHello)
            {
                try { client.Close(); } catch { }
                return;
            }

            hello = WireProtocol.DeserializeJson<ClientHello>(firstPacket.Value.Payload);
            if (hello == null)
            {
                try { client.Close(); } catch { }
                return;
            }

            hello.Sanitize();

            if (!VerifySessionToken(hello.Token))
            {
                // Inform legitimate client that a fresh PC-initiated session token is required
                try
                {
                    await WireProtocol.WritePacketAsync(
                        stream,
                        PacketType.AuthRejected,
                        0,
                        GetTimestampUs(),
                        ReadOnlyMemory<byte>.Empty,
                        handshakeCts.Token).ConfigureAwait(false);
                }
                catch { }
                try { client.Close(); } catch { }
                return;
            }

            _handshakeGate.Release();
            gateReleased = true;
        }
        catch
        {
            try { client.Close(); } catch { }
            return;
        }
        finally
        {
            if (!gateReleased)
                _handshakeGate.Release();
        }

        // Authentication succeeded — atomically replace any previous active client
        DisconnectClient();

        var clientCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
        var channel = Channel.CreateBounded<OutgoingPacket>(new BoundedChannelOptions(4)
        {
            SingleReader = false, // EnqueuePacket may also pop oldest frame on essential packets
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });

        lock (_clientLock)
        {
            _activeClient = client;
            _clientCts = clientCts;
            _sendChannel = channel;
            ConnectedClientInfo = hello;
            _hasClient = true;
            Interlocked.Exchange(ref _droppedFrames, 0);
            Volatile.Write(ref _rttMs, 0.0);
        }

        ClientConnected?.Invoke(hello);

        try
        {
            var sendTask = SendLoopAsync(stream, channel.Reader, clientCts.Token);
            var pingTask = PingLoopAsync(channel.Writer, clientCts.Token);
            var recvTask = ReceiveLoopAsync(stream, channel.Writer, clientCts.Token);

            await Task.WhenAny(sendTask, recvTask).ConfigureAwait(false);
            try { clientCts.Cancel(); } catch { }
            channel.Writer.TryComplete();
            try { await Task.WhenAll(sendTask, pingTask).ConfigureAwait(false); } catch { }
        }
        catch
        {
            // Normal disconnect
        }
        finally
        {
            // Ensure any remaining pooled packets in the channel are returned cleanly
            while (channel.Reader.TryRead(out var leftover))
            {
                leftover.ReturnIfPooled();
            }

            bool shouldDisconnect = false;
            lock (_clientLock)
            {
                if (ReferenceEquals(_activeClient, client))
                {
                    shouldDisconnect = true;
                }
            }

            if (shouldDisconnect)
            {
                DisconnectClient();
            }
            else
            {
                try { client.Close(); } catch { }
            }

            clientCts.Dispose();
        }
    }

    private bool VerifySessionToken(string candidateToken)
    {
        if (string.IsNullOrEmpty(candidateToken) || _sessionTokenBytes.Length == 0)
            return false;

        var candidateBytes = System.Text.Encoding.UTF8.GetBytes(candidateToken);
        if (candidateBytes.Length != _sessionTokenBytes.Length)
            return false;

        return CryptographicOperations.FixedTimeEquals(candidateBytes, _sessionTokenBytes);
    }

    private async Task SendLoopAsync(NetworkStream stream, ChannelReader<OutgoingPacket> reader, CancellationToken ct)
    {
        byte[] sendBuffer = new byte[256 * 1024];

        await foreach (var pkt in reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            try
            {
                int totalSize = PacketHeader.Size + pkt.Length;
                if (sendBuffer.Length < totalSize)
                    sendBuffer = new byte[Math.Max(totalSize, sendBuffer.Length * 2)];

                new PacketHeader(pkt.Type, pkt.Flags, pkt.TimestampUs, pkt.Length).WriteTo(sendBuffer);
                if (pkt.Length > 0)
                    Buffer.BlockCopy(pkt.Buffer, 0, sendBuffer, PacketHeader.Size, pkt.Length);

                await stream.WriteAsync(sendBuffer.AsMemory(0, totalSize), ct).ConfigureAwait(false);
                Interlocked.Add(ref _bytesSent, totalSize);
            }
            finally
            {
                pkt.ReturnIfPooled();
            }
        }
    }

    private async Task PingLoopAsync(ChannelWriter<OutgoingPacket> writer, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(1000, ct).ConfigureAwait(false);
            writer.TryWrite(new OutgoingPacket(PacketType.Ping, 0, GetTimestampUs(), Array.Empty<byte>(), 0, IsPooled: false));
        }
    }

    private async Task ReceiveLoopAsync(NetworkStream stream, ChannelWriter<OutgoingPacket> writer, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var packet = await WireProtocol.ReadPacketAsync(stream, ct).ConfigureAwait(false);
            if (packet == null) break;

            var (header, _) = packet.Value;
            switch (header.Type)
            {
                case PacketType.Pong:
                {
                    long nowUs = GetTimestampUs();
                    double sampleMs = Math.Max(0.1, (nowUs - header.TimestampUs) / 1000.0);
                    double prev = Volatile.Read(ref _rttMs);
                    Volatile.Write(ref _rttMs, prev <= 0 ? sampleMs : (prev * 0.7 + sampleMs * 0.3));
                    break;
                }
                case PacketType.Ping:
                {
                    writer.TryWrite(new OutgoingPacket(PacketType.Pong, 0, header.TimestampUs, Array.Empty<byte>(), 0, IsPooled: false));
                    break;
                }
                case PacketType.RequestKeyframe:
                {
                    KeyframeRequested?.Invoke();
                    break;
                }
            }
        }
    }

    public static long GetTimestampUs()
    {
        return (long)(Stopwatch.GetTimestamp() * 1_000_000.0 / Stopwatch.Frequency);
    }

    public void Dispose()
    {
        Stop();
        _handshakeGate.Dispose();
    }
}
