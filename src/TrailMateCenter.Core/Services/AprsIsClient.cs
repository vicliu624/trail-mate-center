using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;
using TrailMateCenter.Storage;
using TrailMateCenter.Aprs;

namespace TrailMateCenter.Services;

public enum AprsIsConnectionState
{
    Disabled,
    Connecting,
    Connected,
    Error,
    Disconnected,
}

public sealed record AprsIsStatus(
    AprsIsConnectionState State,
    string? Message,
    int QueueLength,
    long Sent,
    long Dropped);

public sealed class AprsIsClient : IAsyncDisposable
{
    private readonly ConcurrentQueue<AprsQueuedLine> _queue = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private volatile AprsSettings _settings = new();
    private CancellationTokenSource? _connection;
    public event EventHandler<WeavePacket>? Packet;
    private AprsIsStatus _status = new(AprsIsConnectionState.Disabled, null, 0, 0, 0);
    private long _sent;
    private long _dropped;

    private const int MaxQueueSize = 2000;

    public event EventHandler<AprsIsStatus>? StatusChanged;

    public AprsIsStatus Status => _status;

    public void ApplySettings(AprsSettings settings)
    {
        lock (_gate)
        {
            if (_settings != settings)
            {
                _settings = settings;
                _connection?.Cancel();
                while (_queue.TryDequeue(out _)) Interlocked.Increment(ref _dropped);
            }
        }
        EnsureLoop();
    }

    public void Enqueue(string line, DateTimeOffset? expiresAt)
    {
        if (!_settings.Enabled || _settings.Passcode == "-1")
            return;

        if (line.Length is 0 or > 510 || line.IndexOfAny(['\r', '\n', '\0']) >= 0 || _queue.Count >= MaxQueueSize)
        {
            Interlocked.Increment(ref _dropped);
            UpdateStatus(_status with { Dropped = _dropped, QueueLength = _queue.Count });
            return;
        }

        _queue.Enqueue(new AprsQueuedLine(line, expiresAt));
        _signal.Release();
        UpdateStatus(_status with { QueueLength = _queue.Count });
    }

    private void EnsureLoop()
    {
        lock (_gate)
        {
            if (_loop is not null && !_loop.IsCompleted)
                return;
            _cts = new CancellationTokenSource();
            _loop = Task.Run(() => RunAsync(_cts.Token));
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts is not null)
        {
            _cts.Cancel();
            if (_loop is not null)
            {
                try { await _loop; }
                catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
            }
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            using var connection = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            AprsSettings settings;
            lock (_gate)
            {
                settings = _settings;
                _connection = connection;
            }
            var token = connection.Token;
            try
            {
                if (!settings.Enabled || string.IsNullOrWhiteSpace(settings.IgateCallsign) ||
                    string.IsNullOrWhiteSpace(settings.Passcode))
                {
                    UpdateStatus(new(AprsIsConnectionState.Disabled, "APRS-IS inactive", _queue.Count, _sent, _dropped));
                    await Task.Delay(Timeout.Infinite, token);
                    continue;
                }
                _ = BuildLoginLine(settings);
                UpdateStatus(new(AprsIsConnectionState.Connecting, $"Connecting {settings.ServerHost}:{settings.ServerPort}",
                    _queue.Count, _sent, _dropped));
                using var client = new TcpClient { NoDelay = true };
                await client.ConnectAsync(settings.ServerHost, settings.ServerPort, token);
                using var stream = client.GetStream();
                var writer = new StreamWriter(stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
                var auth = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var read = ReadLoopAsync(stream, writer, settings, auth, token);
                try
                {
                    var verified = await auth.Task.WaitAsync(TimeSpan.FromSeconds(20), token);
                    UpdateStatus(new(AprsIsConnectionState.Connected, verified ? "Verified" : "Receive only",
                        _queue.Count, _sent, _dropped));
                    if (!verified)
                    {
                        await read;
                        throw new EndOfStreamException("APRS-IS disconnected");
                    }
                    while (!read.IsCompleted)
                    {
                        token.ThrowIfCancellationRequested();
                        if (!_queue.TryDequeue(out var item))
                        {
                            await _signal.WaitAsync(TimeSpan.FromSeconds(1), token);
                            continue;
                        }
                        if (item.ExpiresAt.HasValue && DateTimeOffset.UtcNow > item.ExpiresAt.Value)
                        {
                            Interlocked.Increment(ref _dropped);
                            continue;
                        }
                        await writer.WriteLineAsync(item.Line.AsMemory(), token);
                        Observe("Center TX", item.Line);
                        Interlocked.Increment(ref _sent);
                        UpdateStatus(_status with { QueueLength = _queue.Count, Sent = _sent, Dropped = _dropped });
                    }
                    await read;
                    throw new EndOfStreamException("APRS-IS disconnected");
                }
                finally
                {
                    client.Close();
                    try { await read; }
                    catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException) { }
                }
            }
            catch (Exception) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                UpdateStatus(new(AprsIsConnectionState.Error, ex.Message, _queue.Count, _sent, _dropped));
                try { await Task.Delay(TimeSpan.FromSeconds(3), token); }
                catch (OperationCanceledException) { }
            }
            finally { lock (_gate) _connection = null; }
        }
    }

    private async Task ReadLoopAsync(Stream stream, StreamWriter writer, AprsSettings settings,
        TaskCompletionSource<bool> auth, CancellationToken token)
    {
        bool greeted = false;
        try
        {
            await foreach (var line in AprsIsFeed.Lines(stream, token))
            {
                if (!greeted)
                {
                    if (!line.StartsWith('#')) throw new InvalidDataException("APRS-IS greeting");
                    await writer.WriteLineAsync(BuildLoginLine(settings).AsMemory(), token);
                    greeted = true;
                }
                else if (AprsIsFeed.LoginResult(line, settings) is bool verified)
                {
                    if (!auth.TrySetResult(verified)) throw new InvalidDataException("Repeated APRS-IS login");
                }
                else if (auth.Task.IsCompletedSuccessfully && !line.StartsWith('#'))
                    Observe("Center RX", line);
            }
        }
        finally { auth.TrySetException(new EndOfStreamException("APRS-IS login incomplete")); }
    }

    private void Observe(string origin, string line)
    {
        try { Packet?.Invoke(this, WeavePackets.Parse(origin, line)); }
        catch (InvalidDataException) { }
    }

    private static string BuildLoginLine(AprsSettings settings) => AprsIsFeed.Login(settings);

    private void UpdateStatus(AprsIsStatus status)
    {
        _status = status;
        StatusChanged?.Invoke(this, status);
    }

    private sealed record AprsQueuedLine(string Line, DateTimeOffset? ExpiresAt);
}
