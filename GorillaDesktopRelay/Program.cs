// GorillaDesktop relay server.
// A sharer (role=pub) sends video/audio messages; the server forwards them to the viewers (role=sub)
// of the same channel. Channel = an id derived from the room and the sharer. Nothing is stored.
//
// Environment variables:
//   SECRET        Optional. If set, clients must send the same key (the mod's "Key" setting)
//   MAX_VIEWERS   Max viewers per channel (default 10)
//   MAX_CHANNELS  Max channels at once (default 300)
//   MAX_PER_IP    Max open connections from one IP (default 16)
//   PORT          Port to listen on (Render sets this)

using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.RegularExpressions;

var builder = WebApplication.CreateBuilder(args);
var port = Environment.GetEnvironmentVariable("PORT") ?? "8080";
builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
builder.Logging.SetMinimumLevel(LogLevel.Warning);
var app = builder.Build();

var secret = Environment.GetEnvironmentVariable("SECRET") ?? "";
var maxViewers = EnvInt("MAX_VIEWERS", 10);
var maxChannels = EnvInt("MAX_CHANNELS", 300);
var maxPerIp = EnvInt("MAX_PER_IP", 16);
var channels = new ConcurrentDictionary<string, Channel>();
var perIp = new ConcurrentDictionary<string, int>();
var validId = new Regex("^[a-zA-Z0-9]{8,64}$");

app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });

app.MapGet("/", () => $"GorillaDesktop relay OK - {channels.Count} channels");

app.Map("/s/{id}", async (HttpContext ctx, string id) =>
{
    if (!ctx.WebSockets.IsWebSocketRequest) return Results.BadRequest("websocket required");
    if (secret.Length > 0 && ctx.Request.Query["key"] != secret) return Results.Unauthorized();
    if (!validId.IsMatch(id)) return Results.BadRequest("invalid channel");

    // Render puts the real client address in X-Forwarded-For
    var ip = ctx.Request.Headers["X-Forwarded-For"].ToString().Split(',')[0].Trim();
    if (ip.Length == 0) ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "?";
    if (perIp.AddOrUpdate(ip, 1, (_, n) => n + 1) > maxPerIp)
    {
        Leave(ip);
        return Results.StatusCode(429);
    }

    try
    {
        if (!channels.ContainsKey(id) && channels.Count >= maxChannels) return Results.StatusCode(503);
        var role = ctx.Request.Query["role"].ToString();
        var channel = channels.GetOrAdd(id, _ => new Channel());

        if (role == "pub")
        {
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            await channel.RunPublisher(ws, ctx.RequestAborted);
        }
        else
        {
            if (channel.ViewerCount >= maxViewers) return Results.StatusCode(429);
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            await channel.RunViewer(ws, ctx.RequestAborted);
        }

        // Remove empty channels
        if (channel.IsEmpty) channels.TryRemove(new KeyValuePair<string, Channel>(id, channel));
        return Results.Empty;
    }
    finally
    {
        Leave(ip);
    }
});

app.Run();

void Leave(string ip)
{
    if (perIp.AddOrUpdate(ip, 0, (_, n) => n - 1) <= 0) perIp.TryRemove(new KeyValuePair<string, int>(ip, 0));
}

static int EnvInt(string name, int fallback) =>
    int.TryParse(Environment.GetEnvironmentVariable(name), out var v) && v > 0 ? v : fallback;

// Message types (first byte): 1 = JPEG frame, 2 = audio, 4 = viewer count (server -> sharer)
sealed class Channel
{
    private readonly object gate = new();
    private Viewer? publisher;
    private readonly List<Viewer> viewers = new();

    public int ViewerCount { get { lock (gate) return viewers.Count; } }
    public bool IsEmpty { get { lock (gate) return publisher == null && viewers.Count == 0; } }

    public async Task RunPublisher(WebSocket ws, CancellationToken ct)
    {
        var me = new Viewer(ws);
        Viewer? old;
        lock (gate) { old = publisher; publisher = me; }
        old?.Close(); // a new sharer on the same channel replaces the old one
        _ = me.SendLoop(ct);
        NotifyCount();

        var buffer = new byte[64 * 1024];
        var message = new MemoryStream();
        try
        {
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var result = await ws.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close) break;
                message.Write(buffer, 0, result.Count);
                if (message.Length > 2 * 1024 * 1024) break; // message too big: drop the connection
                if (!result.EndOfMessage) continue;

                var data = message.ToArray();
                message.SetLength(0);
                if (data.Length == 0 || (data[0] != 1 && data[0] != 2)) continue; // only video and audio are forwarded
                Viewer[] targets;
                lock (gate) targets = viewers.ToArray();
                foreach (var v in targets) v.Enqueue(data);
            }
        }
        catch { }
        finally
        {
            lock (gate) if (publisher == me) publisher = null;
            me.Close();
        }
    }

    public async Task RunViewer(WebSocket ws, CancellationToken ct)
    {
        var me = new Viewer(ws);
        lock (gate) viewers.Add(me);
        NotifyCount();
        var send = me.SendLoop(ct);

        var buffer = new byte[1024];
        try
        {
            // Viewers send nothing; just wait for the close
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var result = await ws.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close) break;
            }
        }
        catch { }
        finally
        {
            lock (gate) viewers.Remove(me);
            me.Close();
            NotifyCount();
        }
        await send;
    }

    // Tell the sharer how many people are watching
    private void NotifyCount()
    {
        Viewer? pub;
        int count;
        lock (gate) { pub = publisher; count = viewers.Count; }
        pub?.Enqueue(new byte[] { 4, (byte)count });
    }
}

// Send queue of one connection. A slow viewer drops old video frames (audio is kept),
// so one person's slow internet does not affect the others.
sealed class Viewer(WebSocket ws)
{
    private readonly ConcurrentQueue<byte[]> queue = new();
    private readonly SemaphoreSlim signal = new(0);
    private long queuedBytes;
    private volatile bool closed;

    public void Enqueue(byte[] data)
    {
        if (closed) return;
        var size = Interlocked.Read(ref queuedBytes);
        if (data[0] == 1 && size > 1_500_000) return; // video: skip this frame if behind
        if (size > 6_000_000) return;                  // anything: far behind
        Interlocked.Add(ref queuedBytes, data.Length);
        queue.Enqueue(data);
        signal.Release();
    }

    public async Task SendLoop(CancellationToken ct)
    {
        try
        {
            while (!closed && !ct.IsCancellationRequested)
            {
                await signal.WaitAsync(ct);
                if (!queue.TryDequeue(out var data)) continue;
                Interlocked.Add(ref queuedBytes, -data.Length);
                if (ws.State != WebSocketState.Open) break;
                await ws.SendAsync(data, WebSocketMessageType.Binary, true, ct);
            }
        }
        catch { }
    }

    public void Close()
    {
        if (closed) return;
        closed = true;
        signal.Release();
        try { ws.Abort(); } catch { }
    }
}
