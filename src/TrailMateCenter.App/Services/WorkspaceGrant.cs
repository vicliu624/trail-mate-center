using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;

namespace TrailMateCenter.Services;

// Exactly one local page can consume a grant. The secret never enters an HTTP
// URL, cookie, server log or persistent browser storage.
internal sealed class WorkspaceGrant(WorkspaceProtocol protocol, TimeProvider clock)
{
    private readonly CancellationTokenSource _revoke = new();
    private readonly long _issued = clock.GetTimestamp();
    private int _used;
    public string Ticket { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    public void Revoke() => _revoke.Cancel();

    public bool Claim(string? requested)
    {
        if (requested?.Length != 71 || !requested.StartsWith("center.", StringComparison.Ordinal) ||
            clock.GetElapsedTime(_issued) >= TimeSpan.FromSeconds(60) ||
            _revoke.IsCancellationRequested || protocol.Lifetime.IsCancellationRequested) return false;
        if (!CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(requested[7..]),
                System.Text.Encoding.ASCII.GetBytes(Ticket))) return false;
        return Interlocked.CompareExchange(ref _used, 1, 0) == 0;
    }

    public async Task ServeAsync(HttpListenerContext context, string requested)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_revoke.Token, protocol.Lifetime);
        var token = cancellation.Token;
        var connection = await context.AcceptWebSocketAsync(requested);
        using var socket = connection.WebSocket;
        using var registration = token.Register(socket.Abort);
        var buffer = new byte[522];
        while (socket.State == WebSocketState.Open && !token.IsCancellationRequested)
        {
            int offset = 0;
            WebSocketReceiveResult result;
            do
            {
                if (offset == buffer.Length) throw new InvalidDataException("Frame length");
                result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer, offset, buffer.Length - offset), token);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", token);
                    return;
                }
                if (result.MessageType != WebSocketMessageType.Binary) throw new InvalidDataException("Binary frames only");
                offset += result.Count;
            } while (!result.EndOfMessage);
            var reply = await protocol.RespondAsync(buffer[..offset], token);
            await socket.SendAsync(new ArraySegment<byte>(reply), WebSocketMessageType.Binary, true, token);
        }
    }
}
