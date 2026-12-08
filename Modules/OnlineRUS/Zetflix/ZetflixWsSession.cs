using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Zetflix;

public class ZetflixWsSession : IDisposable
{
    private readonly string _wsUrl;
    private readonly string _sid;
    private readonly string _origin;
    private readonly CancellationTokenSource _cts = new();

    private ClientWebSocket _ws;
    private Task _workerTask;
    private DateTime _lastActiveAt = DateTime.UtcNow;
    private long _edgeAtTicks;
    private int _currentTime;
    private int _pendingSeek;
    private bool _disposed;

    public string EdgeHash { get; private set; }
    public string Sid => _sid;
    public bool IsExpired => _disposed ||
        DateTime.UtcNow - _lastActiveAt > TimeSpan.FromMinutes(15);
    public string FreshEdgeHash => !_disposed &&
        Interlocked.Read(ref _edgeAtTicks) > 0 &&
        DateTime.UtcNow - new DateTime(Interlocked.Read(ref _edgeAtTicks), DateTimeKind.Utc) < TimeSpan.FromSeconds(110)
            ? EdgeHash : null;

    private const string ChromeUa = "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36";

    private readonly IWebProxy _proxy;
    private static readonly Regex SegmentPattern = new(@"/seg-(\d+)-", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public ZetflixWsSession(string wsUrl, string sid, string origin, IWebProxy proxy = null)
    {
        _wsUrl = wsUrl;
        _sid = sid;
        _origin = origin.TrimEnd('/');
        _proxy = proxy;
    }

    public void Start()
    {
        if (_workerTask == null && !_disposed)
        {
            _workerTask = Task.Run(RunLoopAsync);
        }
    }

    public void Touch()
    {
        _lastActiveAt = DateTime.UtcNow;
    }

    public void TrackSegment(string path)
    {
        var m = SegmentPattern.Match(path ?? string.Empty);
        if (!m.Success || !int.TryParse(m.Groups[1].Value, out int index))
            return;

        int position = index <= 25 ? 0 : (index - 25) * 6;
        int previous = Interlocked.Exchange(ref _currentTime, position);
        if (previous > 0 && Math.Abs(position - previous) > 90)
            Interlocked.Exchange(ref _pendingSeek, 1);
        Touch();
    }

    private async Task RunLoopAsync()
    {
        int maxAttempts = 20;
        int attempt = 0;

        while (!_cts.IsCancellationRequested && attempt < maxAttempts)
        {
            if (DateTime.UtcNow - _lastActiveAt > TimeSpan.FromMinutes(15))
                break;

            if (attempt > 0)
            {
                int delaySec = Math.Min((int)Math.Pow(2, attempt - 1), 30);
                await Task.Delay(TimeSpan.FromSeconds(delaySec), _cts.Token);
            }

            attempt++;

            try
            {
                await ConnectAndStreamAsync();
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // reconnect on connection failure
            }
        }
    }

    private async Task ConnectAndStreamAsync()
    {
        long ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string wsEndpoint = $"{_wsUrl}?sid={Uri.EscapeDataString(_sid)}&v=2.1&t={ts}";

        _ws = new ClientWebSocket();
        _ws.Options.SetRequestHeader("Origin", _origin);
        _ws.Options.SetRequestHeader("User-Agent", ChromeUa);
        _ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        // Use the same outgoing proxy/IP as /bnsi and HLS CDN requests.
        if (_proxy != null)
            _ws.Options.Proxy = _proxy;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        linkedCts.CancelAfter(TimeSpan.FromHours(4));

        await _ws.ConnectAsync(new Uri(wsEndpoint), linkedCts.Token);

        // 1. Handshake messages
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string playbackStartMsg = JsonSerializer.Serialize(new
        {
            type = "playback_start",
            current_time = 0,
            resolution = "1080",
            track_id = "1",
            speed = 1,
            subtitle = -1,
            ts = now
        });
        await SendTextAsync(_ws, playbackStartMsg, linkedCts.Token);

        string initMsg = JsonSerializer.Serialize(new
        {
            type = "init",
            current_time = 0,
            resolution = "1080",
            track_id = "1",
            speed = 1,
            subtitle = -1,
            ts = now + 1
        });
        await SendTextAsync(_ws, initMsg, linkedCts.Token);

        // 2. Start heartbeat loop task (every 30 seconds)
        using var heartbeatCts = new CancellationTokenSource();
        var heartbeatTask = Task.Run(async () =>
        {
            while (!heartbeatCts.IsCancellationRequested && _ws.State == WebSocketState.Open)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), heartbeatCts.Token);
                    if (_ws.State != WebSocketState.Open)
                        break;

                    if (Interlocked.Exchange(ref _pendingSeek, 0) != 0)
                    {
                        var seek = JsonSerializer.Serialize(new
                        {
                            type = "seeked",
                            current_time = Volatile.Read(ref _currentTime),
                            resolution = "1080",
                            track_id = "1",
                            speed = 1,
                            subtitle = -1,
                            ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                        });
                        await SendTextAsync(_ws, seek, heartbeatCts.Token);
                    }

                    long curTs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    string playingMsg = JsonSerializer.Serialize(new
                    {
                        type = "playing",
                        current_time = Volatile.Read(ref _currentTime),
                        resolution = "1080",
                        track_id = "1",
                        speed = 1,
                        subtitle = -1,
                        ts = curTs
                    });
                    await SendTextAsync(_ws, playingMsg, heartbeatCts.Token);

                    // The edge token expires independently of the signed CDN URL.
                    // Request another config_update before the 90-second rotation.
                    long edgeTicks = Interlocked.Read(ref _edgeAtTicks);
                    if (edgeTicks > 0 &&
                        DateTime.UtcNow - new DateTime(edgeTicks, DateTimeKind.Utc) > TimeSpan.FromSeconds(60))
                    {
                        var refresh = JsonSerializer.Serialize(new
                        {
                            type = "playback_start",
                            current_time = Volatile.Read(ref _currentTime),
                            resolution = "1080",
                            track_id = "1",
                            speed = 1,
                            subtitle = -1,
                            ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                        });
                        await SendTextAsync(_ws, refresh, heartbeatCts.Token);
                    }
                }
                catch
                {
                    break;
                }
            }
        });

        // 3. Receive messages and extract edge_hash
        var buffer = new byte[16384];
        try
        {
            while (!linkedCts.IsCancellationRequested && _ws.State == WebSocketState.Open)
            {
                using var parts = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await _ws.ReceiveAsync(new ArraySegment<byte>(buffer), linkedCts.Token);
                    if (result.MessageType == WebSocketMessageType.Close)
                        break;
                    if (parts.Length + result.Count > 262144)
                        throw new InvalidDataException("Zetflix WS message exceeds 256 KiB");
                    parts.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Close)
                    break;

                string text = Encoding.UTF8.GetString(parts.ToArray());
                var match = Regex.Match(text, @"""edge_hash""\s*:\s*""([^""]+)""");
                if (match.Success)
                {
                    EdgeHash = match.Groups[1].Value;
                    Interlocked.Exchange(ref _edgeAtTicks, DateTime.UtcNow.Ticks);
                    ZetflixSessionManager.SetGlobalEdgeHash(EdgeHash);
                }
            }
        }
        finally
        {
            heartbeatCts.Cancel();
            try { await heartbeatTask; } catch { }
            if (_ws.State == WebSocketState.Open)
            {
                try
                {
                    await _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Closing", CancellationToken.None);
                }
                catch { }
            }
            _ws.Dispose();
            EdgeHash = null;
            Interlocked.Exchange(ref _edgeAtTicks, 0);
        }
    }

    private static async Task SendTextAsync(ClientWebSocket ws, string message, CancellationToken ct)
    {
        if (ws.State != WebSocketState.Open)
            return;
        byte[] bytes = Encoding.UTF8.GetBytes(message);
        await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        _cts.Dispose();
        _ws?.Dispose();
    }
}

public static class ZetflixSessionManager
{
    private static readonly ConcurrentDictionary<string, ZetflixWsSession> _sessions = new();
    // Keyed by the actual stream selection; a different episode has a different SID.
    private static readonly ConcurrentDictionary<string, string> _streamSids = new();
    private static readonly Timer _cleanup = new(state =>
    {
        foreach (var kv in _sessions)
        {
            if (kv.Value.IsExpired && _sessions.TryRemove(kv.Key, out var expired))
                expired.Dispose();
        }
        foreach (var kv in _streamSids)
            if (!_sessions.ContainsKey(kv.Value))
                _streamSids.TryRemove(kv.Key, out _);
    }, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    private static string _globalEdgeHash;
    private static DateTime _globalEdgeHashTime = DateTime.MinValue;

    public static void SetGlobalEdgeHash(string hash)
    {
        if (!string.IsNullOrEmpty(hash))
        {
            _globalEdgeHash = hash;
            _globalEdgeHashTime = DateTime.UtcNow;
        }
    }

    public static string GetGlobalEdgeHash()
    {
        if (!string.IsNullOrEmpty(_globalEdgeHash) && (DateTime.UtcNow - _globalEdgeHashTime) < TimeSpan.FromMinutes(3))
            return _globalEdgeHash;
        return null;
    }

    private static string StreamKey(string user, string tokenMovie, string translation, int season, int episode)
        => $"{user ?? ""}\u001f{tokenMovie ?? ""}\u001f{translation ?? ""}\u001f{season}\u001f{episode}";

    public static ZetflixWsSession GetOrCreate(string pnr, string pnk, string origin, IWebProxy proxy = null)
    {
        if (string.IsNullOrEmpty(pnr) || string.IsNullOrEmpty(pnk))
            return null;

        var session = _sessions.GetOrAdd(pnk, sid =>
        {
            var s = new ZetflixWsSession(pnr, sid, origin, proxy);
            s.Start();
            return s;
        });

        session.Touch();
        return session;
    }

    public static void BindStream(string user, string tokenMovie, string translation, int season, int episode, string sid)
    {
        if (!string.IsNullOrEmpty(sid) && _sessions.ContainsKey(sid))
            _streamSids[StreamKey(user, tokenMovie, translation, season, episode)] = sid;
    }

    public static string GetStreamEdgeHash(string user, string tokenMovie, string translation, int season, int episode)
    {
        if (!_streamSids.TryGetValue(StreamKey(user, tokenMovie, translation, season, episode), out var sid) ||
            !_sessions.TryGetValue(sid, out var session) || session.IsExpired)
            return null;

        session.Touch();
        return session.FreshEdgeHash;
    }

    public static bool HasStreamSession(string user, string tokenMovie, string translation, int season, int episode)
        => _streamSids.TryGetValue(StreamKey(user, tokenMovie, translation, season, episode), out var sid) &&
           _sessions.TryGetValue(sid, out var session) && !session.IsExpired;

    public static void TrackStreamSegment(string user, string tokenMovie, string translation, int season, int episode, string path)
    {
        if (_streamSids.TryGetValue(StreamKey(user, tokenMovie, translation, season, episode), out var sid) &&
            _sessions.TryGetValue(sid, out var session) && !session.IsExpired)
            session.TrackSegment(path);
    }

    public static string GetLiveEdgeHash(string pnk)
    {
        if (!string.IsNullOrEmpty(pnk) && _sessions.TryGetValue(pnk, out var sess))
            return sess.FreshEdgeHash;
        // Never borrow a hash from another viewer or another episode.
        return null;
    }
}
