using System.Security.Cryptography;
using TrailMateCenter.Protocol;

namespace TrailMateCenter.Services;

// A session is permanently bound to one open transport. Captured sessions cannot
// issue writes to a replacement device after a hotplug or reconnect.
public sealed class ManagementSession
{
    private readonly byte[] _owner = RandomNumberGenerator.GetBytes(16);
    private readonly SemaphoreSlim _window = new(1, 1);
    private readonly CancellationTokenSource _lifetime;
    private readonly Func<byte[], CancellationToken, Task<byte[]>> _exchange;
    private ManagementCapabilities? _caps;

    internal ManagementSession(Func<byte[], CancellationToken, Task<byte[]>> exchange, CancellationToken token)
    {
        _exchange = exchange;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
    }

    internal void Stop() => _lifetime.Cancel();
    public CancellationToken Lifetime => _lifetime.Token;
    public byte[] Owner => _owner.ToArray();

    // The local workspace supplies its own correlation IDs for resumable uploads.
    // Use the same physical request window without allowing it to close the native owner.
    internal async Task<byte[]> ExchangeWorkspaceAsync(string tool, byte[] payload, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, Lifetime);
        await _window.WaitAsync(linked.Token);
        try
        {
            var caps = _caps ?? await DiscoverLockedAsync(linked.Token);
            int operation = WorkspaceProtocol.CheckRequest(tool, payload, _owner, caps);
            if (operation == 0) return WorkspaceProtocol.Capabilities(tool, payload, caps);
            var response = await _exchange(payload, linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            if (!response.AsSpan().StartsWith(payload.AsSpan(0, 38))) throw new InvalidDataException("Workspace correlation");
            return response;
        }
        finally { _window.Release(); }
    }

    public async Task<ManagementCapabilities> DiscoverAsync(CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, Lifetime);
        await _window.WaitAsync(linked.Token);
        try { return await DiscoverLockedAsync(linked.Token); }
        finally { _window.Release(); }
    }

    private async Task<ManagementCapabilities> DiscoverLockedAsync(CancellationToken token)
    {
        var request = ManagementCapabilities.NewRequest();
        _owner.CopyTo(request, 4);
        var response = await _exchange(request, token);
        var capabilities = ManagementCapabilities.Parse(response);
        _caps = capabilities;
        return capabilities;
    }

    internal async Task<object?> RequestAsync(int operation, object?[] body, CancellationToken token,
        byte[]? exportRequestId = null)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, Lifetime);
        await _window.WaitAsync(linked.Token);
        try
        {
            var caps = _caps ?? await DiscoverLockedAsync(linked.Token);
            if (!caps.Operations.Contains(operation))
                throw new NotSupportedException($"HostLink operation {operation}");
            if (exportRequestId != null && (operation != 8 || exportRequestId.Length != 16))
                throw new ArgumentException(nameof(exportRequestId));
            var request = ManagementWire.Encode(1, _owner, exportRequestId ?? RandomNumberGenerator.GetBytes(16), operation, body);
            byte[]? response = null;
            try
            {
                if (request.Length > caps.FrameBytes) throw new InvalidDataException("HostLink frame too large");
                response = await _exchange(request, linked.Token);
                linked.Token.ThrowIfCancellationRequested();
                return ManagementWire.DecodeReply(response);
            }
            finally
            {
                if (operation is 4 or 5 or 8 or 9)
                {
                    CryptographicOperations.ZeroMemory(request);
                    if (response != null) CryptographicOperations.ZeroMemory(response);
                }
            }
        }
        finally { _window.Release(); }
    }
}
