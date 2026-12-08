using Newtonsoft.Json.Linq;
using Shared.Services;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Phantom;

/// <summary>
/// Auth is bound to the browser session that supplied these CDN URLs.
/// The first captured Accepts-Controls value expires: use live WS edge_hash.
/// </summary>
public sealed class StreamData : IDisposable
{
    static readonly Regex segmentRe = new(@"/seg-(\d+)-", RegexOptions.Compiled);
    readonly CancellationTokenSource cancel = new();
    readonly SemaphoreSlim writeLock = new(1, 1);
    readonly object stateLock = new();
    ClientWebSocket socket;
    Task receiveTask;
    long edgeHashTicks;
    long lastTouchTicks = DateTime.UtcNow.Ticks;
    int currentSeconds;
    int playlistIndex;
    bool disposed;

    public string edge_hash { get; set; }
    public string id { get; set; } = Guid.NewGuid().ToString("N");
    public string requestOrigin { get; set; }
    public string requestReferer { get; set; }
    public string wsUrl { get; set; }
    public string sid { get; set; }
    public string[] playlistTokens { get; set; } = Array.Empty<string>();
    public string resolution { get; set; } = "1080";
    public string trackId { get; set; } = "1";

    public bool CanRefresh => !disposed && !string.IsNullOrEmpty(wsUrl) && !string.IsNullOrEmpty(sid);
    public bool IsFresh => !disposed && !string.IsNullOrEmpty(edge_hash) &&
        Interlocked.Read(ref edgeHashTicks) > 0 &&
        DateTime.UtcNow - new DateTime(Interlocked.Read(ref edgeHashTicks), DateTimeKind.Utc) < TimeSpan.FromSeconds(110);

    public void Touch() => Interlocked.Exchange(ref lastTouchTicks, DateTime.UtcNow.Ticks);
    public bool Expired => disposed ||
        DateTime.UtcNow - new DateTime(Interlocked.Read(ref lastTouchTicks), DateTimeKind.Utc) > TimeSpan.FromMinutes(15);

    public void UpdatePosition(string path)
    {
        var m = segmentRe.Match(path ?? string.Empty);
        if (m.Success && int.TryParse(m.Groups[1].Value, out int index))
            Interlocked.Exchange(ref currentSeconds, index <= 25 ? 0 : (index - 25) * 6);
    }

    public string PlaylistToken()
    {
        var tokens = playlistTokens;
        if (tokens == null || tokens.Length == 0)
            return edge_hash;
        uint index = unchecked((uint)(Interlocked.Increment(ref playlistIndex) - 1));
        return tokens[index % (uint)tokens.Length];
    }

    public async Task<bool> EnsureReadyAsync(CancellationToken ct)
    {
        if (!CanRefresh)
            return false;
        Touch();
        lock (stateLock)
        {
            if (receiveTask == null || receiveTask.IsCompleted)
                receiveTask = Task.Run(RunAsync);
        }

        for (int i = 0; i < 40 && !cancel.IsCancellationRequested; i++)
        {
            ClientWebSocket current;
            lock (stateLock) current = socket;
            if (IsFresh && current?.State == WebSocketState.Open)
                return true;
            if (ct.IsCancellationRequested)
                return false;
            try { await Task.Delay(250, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return false; }
        }
        return false;
    }

    async Task RunAsync()
    {
        for (int attempt = 0; attempt < 6 && !cancel.IsCancellationRequested; attempt++)
        {
            if (attempt > 0)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, 2 << (attempt - 1))), cancel.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }

            try
            {
                using var ws = new ClientWebSocket();
                if (!string.IsNullOrEmpty(requestOrigin))
                    ws.Options.SetRequestHeader("Origin", requestOrigin);
                ws.Options.SetRequestHeader("User-Agent", Http.UserAgent);
                ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
                string sep = wsUrl.Contains('?') ? "&" : "?";
                string url = wsUrl + sep + "sid=" + Uri.EscapeDataString(sid) +
                             "&v=2.1&t=" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

                using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
                connectTimeout.CancelAfter(TimeSpan.FromSeconds(12));
                await ws.ConnectAsync(new Uri(url), connectTimeout.Token).ConfigureAwait(false);
                lock (stateLock) socket = ws;

                await SendAsync(ws, "playback_start", cancel.Token).ConfigureAwait(false);
                await SendAsync(ws, "init", cancel.Token).ConfigureAwait(false);
                using var beatStop = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
                var beat = HeartbeatAsync(ws, beatStop.Token);
                try
                {
                    var buffer = new byte[16384];
                    while (ws.State == WebSocketState.Open && !cancel.IsCancellationRequested)
                    {
                        using var data = new System.IO.MemoryStream();
                        WebSocketReceiveResult result;
                        do
                        {
                            result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), cancel.Token).ConfigureAwait(false);
                            if (result.MessageType == WebSocketMessageType.Close)
                                break;
                            if (data.Length + result.Count > 262144)
                                throw new InvalidOperationException("Phantom WS message too large");
                            data.Write(buffer, 0, result.Count);
                        } while (!result.EndOfMessage);

                        if (result.MessageType == WebSocketMessageType.Close)
                            break;

                        try
                        {
                            var message = JObject.Parse(Encoding.UTF8.GetString(data.ToArray()));
                            string hash = (string)message["edge_hash"] ?? (string)message.SelectToken("data.edge_hash");
                            if (!string.IsNullOrEmpty(hash))
                            {
                                edge_hash = hash;
                                Interlocked.Exchange(ref edgeHashTicks, DateTime.UtcNow.Ticks);
                            }
                            if (message["pnc"] is JArray list)
                                playlistTokens = list.Values<string>().Where(x => !string.IsNullOrEmpty(x)).ToArray();
                        }
                        catch { /* Ignore non-config messages */ }
                    }
                }
                finally
                {
                    beatStop.Cancel();
                    try { await beat.ConfigureAwait(false); } catch { }
                    lock (stateLock) if (ReferenceEquals(socket, ws)) socket = null;
                    edge_hash = null;
                    Interlocked.Exchange(ref edgeHashTicks, 0);
                }
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                if (ModInit.conf?.debug == true)
                    Console.WriteLine("[Phantom WS] reconnect " + ex.GetType().Name);
            }

            if (DateTime.UtcNow - new DateTime(Interlocked.Read(ref lastTouchTicks), DateTimeKind.Utc) > TimeSpan.FromMinutes(15))
                return;
        }
    }

    async Task HeartbeatAsync(ClientWebSocket ws, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
                var idle = DateTime.UtcNow - new DateTime(Interlocked.Read(ref lastTouchTicks), DateTimeKind.Utc);
                if (idle > TimeSpan.FromMinutes(15))
                {
                    cancel.Cancel();
                    return;
                }
                if (idle > TimeSpan.FromMinutes(5)) continue;
                await SendAsync(ws, "playing", ct).ConfigureAwait(false);
                long at = Interlocked.Read(ref edgeHashTicks);
                if (at > 0 && DateTime.UtcNow - new DateTime(at, DateTimeKind.Utc) > TimeSpan.FromSeconds(60))
                    await SendAsync(ws, "playback_start", ct).ConfigureAwait(false);
            }
            catch { return; }
        }
    }

    async Task SendAsync(ClientWebSocket ws, string type, CancellationToken ct)
    {
        string payload = Newtonsoft.Json.JsonConvert.SerializeObject(new
        {
            type,
            current_time = Volatile.Read(ref currentSeconds),
            resolution,
            track_id = trackId,
            speed = 1,
            subtitle = -1,
            ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });
        byte[] bytes = Encoding.UTF8.GetBytes(payload);
        await writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (ws.State == WebSocketState.Open)
                await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        finally { writeLock.Release(); }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        cancel.Cancel();
        lock (stateLock) { try { socket?.Abort(); } catch { } }
    }
}

/// <summary>Only this small value enters the encrypted proxy URL.</summary>
public sealed class PhantomStreamRef
{
    public string id { get; set; }
    public string resolution { get; set; }
}

public static class PhantomSessions
{
    static readonly ConcurrentDictionary<string, StreamData> sessions = new();
    static readonly Timer cleanup = new(_ =>
    {
        foreach (var kv in sessions)
            if (kv.Value.Expired && sessions.TryRemove(kv.Key, out var expired))
                expired.Dispose();
    }, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));

    public static void Register(StreamData session) => sessions[session.id] = session;
    public static StreamData Get(string id) =>
        !string.IsNullOrEmpty(id) && sessions.TryGetValue(id, out var session) && !session.Expired ? session : null;
    public static void Remove(string id)
    {
        if (!string.IsNullOrEmpty(id) && sessions.TryRemove(id, out var session))
            session.Dispose();
    }
}
