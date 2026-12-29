using System.Security.Cryptography;
using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using TrailMateCenter.Models;
using TrailMateCenter.Protocol;
using TrailMateCenter.StateMachine;
using TrailMateCenter.Storage;
using TrailMateCenter.Transport;

namespace TrailMateCenter.Services;

// One connection lifetime per instance. A replaced USB device gets a fresh
// client, event store, request tracker and author proof before any history loads.
public sealed class DeviceEndpoint : IAsyncDisposable
{
    private readonly string _root;
    private readonly Channel<object> _writes = Channel.CreateUnbounded<object>(
        new UnboundedChannelOptions { SingleReader = true });
    private Task _writer = Task.CompletedTask;
    private int _closed;
    private int _opened;
    public string Port { get; }
    public HostLinkClient Client { get; }
    public SessionStore Live { get; } = new();
    public DeviceAuthor? Author { get; private set; }
    public ManagementCapabilities? Capabilities { get; private set; }
    public string? HistoryKey { get; private set; }
    public string? Warning { get; private set; }
    public IReadOnlyList<MessageEntry> PriorMessages { get; private set; } = [];
    public IReadOnlyList<NodeInfoUpdate> PriorNodes { get; private set; } = [];
    public IReadOnlyList<PositionUpdate> PriorPositions { get; private set; } = [];
    public event Action<string>? StorageError;

    public DeviceEndpoint(string port, string root, Func<TransportEndpoint, IHostLinkTransport>? factory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(port);
        Port = port;
        _root = root;
        Client = new HostLinkClient(NullLogger<HostLinkClient>.Instance, new LogStore(), Live, factory);
        Live.MessageAdded += (_, m) => _writes.Writer.TryWrite(m);
        Live.MessageUpdated += (_, m) => _writes.Writer.TryWrite(m);
        Live.NodeInfoUpdated += (_, n) => _writes.Writer.TryWrite(n);
        Live.PositionUpdated += (_, p) => _writes.Writer.TryWrite(p);
    }

    public async Task OpenAsync(CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_closed != 0, this);
        if (Interlocked.Exchange(ref _opened, 1) != 0) throw new InvalidOperationException("Endpoint already opened");
        try
        {
            await Client.ConnectAsync(new SerialEndpoint(Port), new ConnectionOptions { AutoReconnect = false }, token);
            if (Client.Management is not { } session) return;
            try
            {
                Capabilities = await session.DiscoverAsync(token);
                if (!Capabilities.Operations.Contains(1) || !Capabilities.Operations.Contains(2)) return;
                Author = await DeviceAuthor.ProveAsync(session, token);
                // A transferable author key alone cannot distinguish cloned devices.
                if (!Capabilities.Operations.Contains(112)) return;
                if (await session.RequestAsync(112, [], token) is not object?[] row ||
                    row is not [1, byte[] store, byte[] context, _, _, _, _, _] ||
                    store.Length != 16 || store.All(x => x == 0) || context.Length != 16)
                    throw new InvalidDataException("Invalid device store");
                var key = Convert.ToHexString(SHA256.HashData((byte[])[.. Convert.FromHexString(Author.PublicKey), .. store]));
                var database = new SqliteStore(Path.Combine(_root, key, "history.db"));
                await database.InitializeAsync(token);
                var messages = await database.LoadMessagesAsync(token);
                var nodes = await database.LoadNodeInfosAsync(token);
                var positions = await database.LoadPositionsAsync(token);
                if (await DeviceAuthor.ProveAsync(session, token) != Author)
                    throw new InvalidDataException("Device author changed");
                PriorMessages = messages;
                PriorNodes = nodes;
                PriorPositions = positions;
                HistoryKey = key;
                _writer = Task.Run(() => PersistAsync(database));
            }
            catch (Exception ex) when (ex is not OperationCanceledException && Client.ConnectionState == ConnectionState.Ready)
            {
                Warning = ex.Message;
            }
        }
        finally
        {
            if (HistoryKey == null)
            {
                _writes.Writer.TryComplete();
                while (_writes.Reader.TryRead(out _)) { }
            }
        }
    }

    private async Task PersistAsync(SqliteStore database)
    {
        await foreach (var entry in _writes.Reader.ReadAllAsync())
        {
            try
            {
                switch (entry)
                {
                    case MessageEntry message: await database.UpsertMessageAsync(message, default); break;
                    case NodeInfoUpdate node: await database.UpsertNodeInfoAsync(node, default); break;
                    case PositionUpdate position: await database.AddPositionAsync(position, default); break;
                }
            }
            catch (Exception ex)
            {
                Warning = ex.Message;
                StorageError?.Invoke(ex.Message);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        try { await Client.DisconnectAsync(default); }
        finally
        {
            _writes.Writer.TryComplete();
            await _writer;
            await Client.DisposeAsync();
        }
    }
}
