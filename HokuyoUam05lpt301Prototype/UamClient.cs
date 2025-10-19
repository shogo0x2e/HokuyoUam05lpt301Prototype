using System;
using System.Buffers;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace HokuyoUam05lpt301Prototype;

public sealed class UamClient : IAsyncDisposable
{
    private const byte STX = 0x02;
    private const byte ETX = 0x03;

    private readonly TimeSpan _connectBackoffMin = TimeSpan.FromSeconds(2);
    private readonly TimeSpan _connectBackoffMax = TimeSpan.FromSeconds(5);
    private readonly TimeSpan _keepAliveInterval = TimeSpan.FromSeconds(5);
    private readonly TimeSpan _frameTimeout = TimeSpan.FromSeconds(3);
    private readonly TimeSpan _socketTimeout = TimeSpan.FromSeconds(2);
    private readonly TimeSpan _connectTimeout = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly object _runGate = new();

    private TcpClient? _tcpClient;
    private NetworkStream? _stream;
    private CancellationTokenSource? _loopCts;
    private Task? _runLoopTask;

    private string? _host;
    private int _port;

    private volatile bool _continuous;
    private long _lastRxTicks;
    private long _lastTxTicks;

    private Action<UamFrame>? _onFrame;
    private Action<UamFrame>? _onReply;
    private Action<Exception>? _onError;
    private Action? _onConnected;
    private Action? _onDisconnected;
    private Action<string>? _onCommandSent;
    private Action<string>? _onRawFrame;

    public event Action<UamFrame>? FrameReceived;
    public event Action<UamFrame>? ReplyReceived;
    public event Action? Connected;
    public event Action? Disconnected;
    public event Action<Exception>? Error;
    public event Action<string>? CommandSent;
    public event Action<string>? RawFrameReceived;

    public UamClient()
    {
    }

    public UamClient(string host, int port)
    {
        ResetEndpoint(host, port);
    }

    public bool IsRunning => _runLoopTask is { IsCompleted: false };
    public bool IsConnected => _stream is not null;

    public Action<UamFrame>? OnFrame
    {
        get => _onFrame;
        set => _onFrame = value;
    }

    public Action<UamFrame>? OnReply
    {
        get => _onReply;
        set => _onReply = value;
    }

    public Action<Exception>? OnError
    {
        get => _onError;
        set => _onError = value;
    }

    public Action? OnConnected
    {
        get => _onConnected;
        set => _onConnected = value;
    }

    public Action? OnDisconnected
    {
        get => _onDisconnected;
        set => _onDisconnected = value;
    }

    public Action<string>? OnCommandSent
    {
        get => _onCommandSent;
        set => _onCommandSent = value;
    }

    public Action<string>? OnRawFrame
    {
        get => _onRawFrame;
        set => _onRawFrame = value;
    }

    public void Start()
    {
        StartInternal();
    }

    public void Start(string host, int port)
    {
        ResetEndpoint(host, port);
        StartInternal();
    }

    public async Task StopAsync()
    {
        CancellationTokenSource? cts;
        Task? runner;

        lock (_runGate)
        {
            cts = _loopCts;
            runner = _runLoopTask;
            _loopCts = null;
            _runLoopTask = null;
        }

        if (cts is null)
        {
            await SafeCloseAsync().ConfigureAwait(false);
            return;
        }

        cts.Cancel();
        try
        {
            if (runner is not null)
            {
                await runner.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // expected during shutdown
        }
        finally
        {
            cts.Dispose();
        }

        try
        {
            await StopContinuousAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // ignore best-effort shutdown
        }

        await SafeCloseAsync().ConfigureAwait(false);
    }

    private void StartInternal()
    {
        lock (_runGate)
        {
            if (_loopCts is not null)
            {
                throw new InvalidOperationException("Client is already running.");
            }

            if (_host is null)
            {
                throw new InvalidOperationException("Endpoint is not configured. Call Start(host, port) first.");
            }

            _loopCts = new CancellationTokenSource();
            _runLoopTask = Task.Run(() => ConnectAndRunAsync(_loopCts.Token));
        }
    }

    private void ResetEndpoint(string host, int port)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            throw new ArgumentException("Host must be provided.", nameof(host));
        }

        _host = host;
        _port = port;
    }

    private async Task ConnectAndRunAsync(CancellationToken cancellationToken)
    {
        var rng = new Random();

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await ConnectAsync(cancellationToken).ConfigureAwait(false);
                await HandshakeAsync(cancellationToken).ConfigureAwait(false);
                await StartContinuousAsync(cancellationToken).ConfigureAwait(false);
                await RunIoLoopAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                InvokeError(ex);
                await SafeCloseAsync().ConfigureAwait(false);
                int min = (int)_connectBackoffMin.TotalMilliseconds;
                int max = (int)_connectBackoffMax.TotalMilliseconds;
                int delayMs = rng.Next(min, Math.Max(min + 1, max));
                await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task ConnectAsync(CancellationToken cancellationToken)
    {
        await SafeCloseAsync().ConfigureAwait(false);

        if (_host is null)
        {
            throw new InvalidOperationException("Endpoint is not configured.");
        }

        var tcpClient = new TcpClient();
        using var timeoutCts = new CancellationTokenSource(_connectTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        await tcpClient.ConnectAsync(_host, _port, linked.Token).ConfigureAwait(false);
        tcpClient.NoDelay = true;

        var stream = tcpClient.GetStream();
        stream.ReadTimeout = (int)_socketTimeout.TotalMilliseconds;
        stream.WriteTimeout = (int)_socketTimeout.TotalMilliseconds;

        _tcpClient = tcpClient;
        _stream = stream;
        _continuous = false;
        StampNow(ref _lastRxTicks);
        StampNow(ref _lastTxTicks);

        InvokeConnected();
    }

    private async Task HandshakeAsync(CancellationToken cancellationToken)
    {
        await SendCommandAsync("VR", "00", cancellationToken: cancellationToken).ConfigureAwait(false);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_socketTimeout);
        var reply = await WaitForReplyAsync(static frame => string.Equals(frame.Header, "VR", StringComparison.Ordinal), timeout.Token).ConfigureAwait(false);
        if (!string.Equals(reply.Status, "00", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"VR00 failed with status {reply.Status}");
        }
    }

    private Task StartContinuousAsync(CancellationToken cancellationToken)
    {
        _continuous = true;
        return SendCommandAsync("AR", "02", cancellationToken: cancellationToken);
    }

    private async Task StopContinuousAsync(CancellationToken cancellationToken)
    {
        if (!_continuous || _stream is null)
        {
            _continuous = false;
            return;
        }

        try
        {
            await SendCommandAsync("AR", "03", cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _continuous = false;
        }
    }

    private async Task RunIoLoopAsync(CancellationToken cancellationToken)
    {
        var readTask = ReadRepliesAsync(cancellationToken);

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await PerformMaintenanceAsync(cancellationToken).ConfigureAwait(false);

                if (readTask.IsCompleted)
                {
                    await readTask.ConfigureAwait(false);
                    break;
                }

                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }

            await readTask.ConfigureAwait(false);
        }
        catch
        {
            if (readTask.IsFaulted)
            {
                readTask.GetAwaiter().GetResult();
            }

            throw;
        }
        finally
        {
            InvokeDisconnected();
        }
    }

    private async Task PerformMaintenanceAsync(CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;

        if (now - ReadTimestamp(ref _lastTxTicks) >= _keepAliveInterval)
        {
            await SendCommandAsync("VR", "00", cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        if (_continuous && now - ReadTimestamp(ref _lastRxTicks) >= _frameTimeout)
        {
            await SendCommandAsync("AR", "02", cancellationToken: cancellationToken).ConfigureAwait(false);
            StampNow(ref _lastRxTicks);
        }
    }

    private async Task ReadRepliesAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            UamFrame? frame;
            try
            {
                frame = await ReadFrameAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            if (frame is null)
            {
                continue;
            }

            InvokeReplyCallbacks(frame);

            if (!string.Equals(frame.Status, "00", StringComparison.Ordinal))
            {
                continue;
            }

            if (string.Equals(frame.Header, "AR", StringComparison.Ordinal))
            {
                StampNow(ref _lastRxTicks);
                InvokeFrameCallbacks(frame);
            }
        }
    }

    private async Task<UamFrame?> ReadFrameAsync(CancellationToken cancellationToken)
    {
        var stream = EnsureStream();
        var singleByte = new byte[1];
        var lengthBuffer = new byte[4];

        while (!cancellationToken.IsCancellationRequested)
        {
            await ReadExactlyAsync(stream, singleByte, cancellationToken).ConfigureAwait(false);
            if (singleByte[0] != STX)
            {
                continue;
            }

            await ReadExactlyAsync(stream, lengthBuffer, cancellationToken).ConfigureAwait(false);
            ushort asciiLength = UamCodec.FromAsciiU16(lengthBuffer);

            if (asciiLength < 12)
            {
                await DrainAsync(stream, asciiLength + 1, cancellationToken).ConfigureAwait(false);
                continue;
            }

            int bodyLength = asciiLength - 2;
            if (bodyLength < 10)
            {
                await DrainAsync(stream, asciiLength + 1, cancellationToken).ConfigureAwait(false);
                continue;
            }

            byte[] bodyBuffer = ArrayPool<byte>.Shared.Rent(bodyLength);
            try
            {
                lengthBuffer.CopyTo(bodyBuffer, 0);
                await ReadExactlyAsync(stream, bodyBuffer.AsMemory(4, bodyLength - 4), cancellationToken).ConfigureAwait(false);
                await ReadExactlyAsync(stream, singleByte, cancellationToken).ConfigureAwait(false);
                if (singleByte[0] != ETX)
                {
                    continue;
                }

                var asciiBody = Encoding.ASCII.GetString(bodyBuffer, 0, bodyLength);
                InvokeRawFrame(asciiBody);

                if (!TryParseFrame(bodyBuffer.AsSpan(0, bodyLength), out var frame))
                {
                    continue;
                }

                return frame;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(bodyBuffer);
            }
        }

        return null;
    }

    private async Task<UamFrame> WaitForReplyAsync(Func<UamFrame, bool> predicate, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var frame = await ReadFrameAsync(cancellationToken).ConfigureAwait(false);
            if (frame is null)
            {
                continue;
            }

            InvokeReplyCallbacks(frame);

            if (string.Equals(frame.Header, "AR", StringComparison.Ordinal) && string.Equals(frame.Status, "00", StringComparison.Ordinal))
            {
                StampNow(ref _lastRxTicks);
                InvokeFrameCallbacks(frame);
            }

            if (predicate(frame))
            {
                return frame;
            }
        }

        throw new OperationCanceledException(cancellationToken);
    }

    private void InvokeFrameCallbacks(UamFrame frame)
    {
        var frameHandler = FrameReceived;
        frameHandler?.Invoke(frame);

        _onFrame?.Invoke(frame);
    }

    private void InvokeReplyCallbacks(UamFrame frame)
    {
        var replyHandler = ReplyReceived;
        replyHandler?.Invoke(frame);

        _onReply?.Invoke(frame);
    }

    private void InvokeError(Exception exception)
    {
        var handler = Error;
        handler?.Invoke(exception);

        _onError?.Invoke(exception);
    }

    private void InvokeCommandSent(string ascii)
    {
        var handler = CommandSent;
        handler?.Invoke(ascii);

        _onCommandSent?.Invoke(ascii);
    }

    private void InvokeRawFrame(string ascii)
    {
        var handler = RawFrameReceived;
        handler?.Invoke(ascii);

        _onRawFrame?.Invoke(ascii);
    }

    private void InvokeConnected()
    {
        var handler = Connected;
        handler?.Invoke();

        _onConnected?.Invoke();
    }

    private void InvokeDisconnected()
    {
        var handler = Disconnected;
        handler?.Invoke();

        _onDisconnected?.Invoke();
    }

    public async Task SendCommandAsync(string header2, string sub2, ReadOnlyMemory<byte> dataAscii = default, CancellationToken cancellationToken = default)
    {
        if (header2 is null)
            throw new ArgumentNullException(nameof(header2));
        if (sub2 is null)
            throw new ArgumentNullException(nameof(sub2));
        if (header2.Length != 2)
            throw new ArgumentException("Header must be 2 ASCII characters.", nameof(header2));
        if (sub2.Length != 2)
            throw new ArgumentException("Sub header must be 2 ASCII characters.", nameof(sub2));

        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var stream = EnsureStream();

            const int lengthField = 4;
            const int headerField = 2;
            const int subField = 2;
            const int crcField = 4;

            int dataLength = dataAscii.Length;
            int bodyLength = lengthField + headerField + subField + dataLength + crcField;
            if (bodyLength + 2 > ushort.MaxValue)
            {
                throw new InvalidOperationException("Frame exceeds protocol length limit.");
            }

            byte[] buffer = ArrayPool<byte>.Shared.Rent(1 + bodyLength + 1);
            try
            {
                var span = buffer.AsSpan(0, 1 + bodyLength + 1);
                span[0] = STX;

                UamCodec.ToAsciiU16((ushort)(bodyLength + 2), span.Slice(1, lengthField));
                Encoding.ASCII.GetBytes(header2.AsSpan(), span.Slice(1 + lengthField, headerField));
                Encoding.ASCII.GetBytes(sub2.AsSpan(), span.Slice(1 + lengthField + headerField, subField));
                if (!dataAscii.IsEmpty)
                {
                    dataAscii.Span.CopyTo(span.Slice(1 + lengthField + headerField + subField, dataLength));
                }

                var crcTarget = span.Slice(1, bodyLength - crcField);
                ushort crc = UamCodec.CrcKermit(crcTarget);
                UamCodec.ToAsciiU16(crc, span.Slice(1 + bodyLength - crcField, crcField));

                span[^1] = ETX;

                var asciiBody = Encoding.ASCII.GetString(span.Slice(1, bodyLength));
                InvokeCommandSent(asciiBody);

                await stream.WriteAsync(buffer.AsMemory(0, 1 + bodyLength + 1), cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            StampNow(ref _lastTxTicks);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private NetworkStream EnsureStream()
    {
        if (_stream is null)
        {
            throw new InvalidOperationException("Client is not connected.");
        }

        return _stream;
    }

    private async Task SafeCloseAsync()
    {
        var stream = Interlocked.Exchange(ref _stream, null);
        if (stream is not null)
        {
            try { await stream.DisposeAsync().ConfigureAwait(false); }
            catch { }
        }

        var tcp = Interlocked.Exchange(ref _tcpClient, null);
        if (tcp is not null)
        {
            try { tcp.Dispose(); }
            catch { }
        }

        _continuous = false;
        Interlocked.Exchange(ref _lastRxTicks, 0);
        Interlocked.Exchange(ref _lastTxTicks, 0);
    }

    private static async Task ReadExactlyAsync(NetworkStream stream, Memory<byte> destination, CancellationToken cancellationToken)
    {
        while (!destination.IsEmpty)
        {
            int read = await stream.ReadAsync(destination, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                throw new IOException("Connection closed while reading frame.");
            }

            destination = destination[read..];
        }
    }

    private static Task ReadExactlyAsync(NetworkStream stream, byte[] buffer, CancellationToken cancellationToken)
        => ReadExactlyAsync(stream, buffer.AsMemory(), cancellationToken);

    private static async Task DrainAsync(NetworkStream stream, int bytes, CancellationToken cancellationToken)
    {
        if (bytes <= 0)
        {
            return;
        }

        byte[] temp = ArrayPool<byte>.Shared.Rent(Math.Min(bytes, 1024));
        try
        {
            int remaining = bytes;
            while (remaining > 0)
            {
                int toRead = Math.Min(remaining, temp.Length);
                int read = await stream.ReadAsync(temp.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                remaining -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(temp);
        }
    }

    private static DateTime ReadTimestamp(ref long ticks)
    {
        long value = Interlocked.Read(ref ticks);
        return value <= 0 ? DateTime.MinValue : new DateTime(value, DateTimeKind.Utc);
    }

    private static void StampNow(ref long ticks)
        => Interlocked.Exchange(ref ticks, DateTime.UtcNow.Ticks);

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _sendLock.Dispose();
    }

    public static bool TryParseArReply(ReadOnlySpan<byte> body, out UamFrame frame, out string header, out string subHeader, out string status)
    {
        header = string.Empty;
        subHeader = string.Empty;
        status = string.Empty;

        if (!TryParseFrame(body, out var parsed))
        {
            frame = null!;
            return false;
        }

        header = parsed.Header;
        subHeader = parsed.SubHeader;
        status = parsed.Status;

        if (!string.Equals(header, "AR", StringComparison.Ordinal))
        {
            frame = null!;
            return false;
        }

        frame = parsed;
        return true;
    }

    private static bool TryParseFrame(ReadOnlySpan<byte> frame, out UamFrame result)
    {
        result = null!;
        if (frame.Length < 12)
        {
            return false;
        }

        string header = Encoding.ASCII.GetString(frame.Slice(4, 2));
        string subHeader = Encoding.ASCII.GetString(frame.Slice(6, 2));

        if (frame.Length < 12)
        {
            return false;
        }

        int crcStart = frame.Length - 4;
        ushort expectedCrc = UamCodec.FromAsciiU16(frame.Slice(crcStart, 4));
        ushort actualCrc = UamCodec.CrcKermit(frame.Slice(0, crcStart));
        if (expectedCrc != actualCrc)
        {
            return false;
        }

        string status = Encoding.ASCII.GetString(frame.Slice(8, 2));
        ReadOnlySpan<byte> dataSpan = frame.Slice(10, crcStart - 10);

        if (!string.Equals(header, "AR", StringComparison.Ordinal))
        {
            result = new UamFrame
            {
                Header = header,
                SubHeader = subHeader,
                Status = status,
                RawData = dataSpan.Length > 0 ? dataSpan.ToArray() : Array.Empty<byte>()
            };
            return true;
        }

        return TryParseArFrame(header, subHeader, status, dataSpan, out result);
    }

    private static bool TryParseArFrame(string header, string subHeader, string status, ReadOnlySpan<byte> data, out UamFrame frame)
    {
        byte operatingMode = 0;
        ushort areaNo = 0;
        byte errorState = 0;
        byte lockoutState = 0;
        byte ossd1 = 0;
        byte ossd2 = 0;
        byte ossd3 = 0;
        byte ossd4 = 0;
        ushort encoderSpeed = 0;
        uint timestamp = 0;

        int index = 0;

        if (index < data.Length)
        {
            operatingMode = UamCodec.FromAsciiNibble(data[index]);
            index += 1;
        }

        if (index + 1 < data.Length)
        {
            areaNo = (ushort)((UamCodec.FromAsciiNibble(data[index]) << 4) | UamCodec.FromAsciiNibble(data[index + 1]));
            index += 2;
        }

        if (index + 1 < data.Length)
        {
            errorState = (byte)((UamCodec.FromAsciiNibble(data[index]) << 4) | UamCodec.FromAsciiNibble(data[index + 1]));
            index += 2;
        }

        if (index + 1 < data.Length)
        {
            lockoutState = (byte)((UamCodec.FromAsciiNibble(data[index]) << 4) | UamCodec.FromAsciiNibble(data[index + 1]));
            index += 2;
        }

        if (index < data.Length) { ossd1 = UamCodec.FromAsciiNibble(data[index++]); }
        if (index < data.Length) { ossd2 = UamCodec.FromAsciiNibble(data[index++]); }
        if (index < data.Length) { ossd3 = UamCodec.FromAsciiNibble(data[index++]); }
        if (index < data.Length) { ossd4 = UamCodec.FromAsciiNibble(data[index++]); }

        if (index + 3 < data.Length)
        {
            encoderSpeed = UamCodec.FromAsciiU16(data.Slice(index, 4));
            index += 4;
        }

        if (index + 7 < data.Length)
        {
            timestamp = 0;
            for (int i = 0; i < 8; ++i)
            {
                timestamp = (timestamp << 4) | UamCodec.FromAsciiNibble(data[index + i]);
            }
            index += 8;
        }

        ReadOnlySpan<byte> distanceSpan = index < data.Length ? data[index..] : ReadOnlySpan<byte>.Empty;
        if (distanceSpan.Length % 4 != 0)
        {
            frame = null!;
            return false;
        }

        int pointCount = distanceSpan.Length / 4;
        ushort[] distances = pointCount > 0 ? new ushort[pointCount] : Array.Empty<ushort>();
        for (int i = 0; i < pointCount; ++i)
        {
            distances[i] = UamCodec.FromAsciiU16(distanceSpan.Slice(i * 4, 4));
        }

        frame = new UamFrame
        {
            Header = header,
            SubHeader = subHeader,
            Status = status,
            RawData = data.Length > 0 ? data.ToArray() : Array.Empty<byte>(),
            OperatingMode = operatingMode,
            AreaNumber = areaNo,
            ErrorState = errorState,
            LockoutState = lockoutState,
            Ossd1 = ossd1,
            Ossd2 = ossd2,
            Ossd3 = ossd3,
            Ossd4 = ossd4,
            EncoderSpeed = encoderSpeed,
            Timestamp = timestamp,
            Distances = distances
        };
        return true;
    }
}
