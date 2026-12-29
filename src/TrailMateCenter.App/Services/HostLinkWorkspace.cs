using System.IO.Compression;
using System.Net;

namespace TrailMateCenter.Services;

// Stable origin keeps site storage (including pending operation receipts) across launches.
// Static requests have no access to USB. Only an explicitly authorized page
// can open a limited management channel, bound to the current device lifetime.
public sealed class HostLinkWorkspace : IDisposable
{
    private readonly HttpListener _listener = new();
    public Uri Origin { get; }
    private WorkspaceGrant? _grant;

    public Uri Share(string tool, string language, WorkspaceProtocol protocol)
    {
        if (tool is not ("device" or "tracks" or "geocaching") || language is not ("en" or "zh-Hans"))
            throw new ArgumentException("Tool or language");
        var grant = new WorkspaceGrant(protocol, TimeProvider.System);
        Interlocked.Exchange(ref _grant, grant)?.Revoke();
        return new Uri(Origin, $"{tool}/?lang={language}#center={grant.Ticket}");
    }

    public void Revoke() => Interlocked.Exchange(ref _grant, null)?.Revoke();

    public HostLinkWorkspace(int port = 48736)
    {
        Origin = new Uri($"http://127.0.0.1:{port}/");
        _listener.Prefixes.Add(Origin.AbsoluteUri);
        try { _listener.Start(); }
        catch { _listener.Close(); throw; }
        _ = ServeAsync();
    }

    public void Dispose()
    {
        Revoke();
        _listener.Close();
    }

    private async Task ServeAsync()
    {
        while (_listener.IsListening)
        {
            try
            {
                var context = await _listener.GetContextAsync().ConfigureAwait(false);
                _ = RespondAsync(context);
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
            {
                return;
            }
        }
    }

    private async Task RespondAsync(HttpListenerContext context)
    {
        try
        {
            using var response = context.Response;
            var request = context.Request;
            if (request.HttpMethod != "GET" || request.Headers["Host"] != Origin.Authority)
            {
                response.StatusCode = 403;
                return;
            }
            response.Headers["X-Frame-Options"] = "DENY";
            response.Headers["X-Content-Type-Options"] = "nosniff";
            response.Headers["Cache-Control"] = "no-store";
            var path = request.Url!.AbsolutePath.TrimStart('/');
            if (path == "center-usb")
            {
                var grant = Volatile.Read(ref _grant);
                var requested = request.Headers["Sec-WebSocket-Protocol"];
                if (request.IsWebSocketRequest && request.Headers["Origin"] == Origin.GetLeftPart(UriPartial.Authority)
                    && grant != null && grant.Claim(requested))
                {
                    await grant.ServeAsync(context, requested!);
                    return;
                }
                response.StatusCode = 403;
                return;
            }
            if (path == "")
            {
                response.Redirect("https://vicliu624.github.io/trail-mate/" + request.Url.Query);
                return;
            }
            if (path.EndsWith('/')) path += "index.html";
            response.Headers["Referrer-Policy"] = "no-referrer";
            response.Headers["Content-Security-Policy"] = "script-src 'self'; object-src 'none'; base-uri 'none'; frame-ancestors 'none'";
            using var file = typeof(HostLinkWorkspace).Assembly.GetManifestResourceStream("HostLink.zip")!;
            using var archive = new ZipArchive(file, ZipArchiveMode.Read);
            var entry = archive.GetEntry(path);
            if (entry == null)
            {
                response.StatusCode = 404;
                return;
            }
            response.ContentType = Path.GetExtension(path) switch
            {
                ".html" => "text/html; charset=utf-8",
                ".js" => "text/javascript; charset=utf-8",
                ".css" => "text/css",
                ".json" => "application/json",
                ".svg" => "image/svg+xml",
                ".png" => "image/png",
                ".webp" => "image/webp",
                ".woff2" => "font/woff2",
                ".woff" => "font/woff",
                ".ttf" => "font/ttf",
                _ => "text/plain; charset=utf-8"
            };
            response.ContentLength64 = entry.Length;
            using var content = entry.Open();
            await content.CopyToAsync(response.OutputStream).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or HttpListenerException or ObjectDisposedException
            or OperationCanceledException or System.Net.WebSockets.WebSocketException or InvalidDataException
            or InvalidOperationException or TimeoutException or ArgumentException or OverflowException)
        {
            // Browser navigated away or the application closed.
        }
    }
}
