using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace DesCast;

public sealed class RelayEvent
{

    public long Id;

    public string Type = string.Empty;

    public JObject Data = new();

    public long RelayStampMs;

    public DateTime ReceivedUtc;
}

public sealed class RelayClient : IDisposable, ICastRelay
{
    public enum Status
    {

        Off,
        Connecting,
        Live,

        Retrying,

        Refused,
    }

    private static readonly HttpClient Http = new()
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(45);

    private static readonly TimeSpan ShortRequestTimeout = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan ClockProbeTimeout = TimeSpan.FromSeconds(3);

    private static readonly TimeSpan ClockProbeBudget = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan BackoffFirst = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan BackoffMax = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan ClockFreshEnough = TimeSpan.FromMinutes(2);

    private const int ClockProbes = 5;

    private const int MaxQueued = 256;

    private readonly ConcurrentQueue<RelayEvent> inbox = new();
    private CancellationTokenSource? cts;
    private Task? loop;
    private bool warnedQueueFull;

    private string baseUrl = string.Empty;
    private long lastEventId;
    private string? lastRawUrl;
    private string? lastRawRoom;
    private string? lastRawCred;

    private string bearer = string.Empty;

    private bool identityRefused;

    public Status State { get; private set; } = Status.Off;

    public string? LastError { get; private set; }

    public string? Room { get; private set; }

    public long ClockOffsetMs { get; private set; }

    public int RoundTripMs { get; private set; }

    public DateTime? ClockMeasuredUtc { get; private set; }

    public int EventsReceived { get; private set; }
    public int EventsPublished { get; private set; }
    public int Reconnects { get; private set; }

    public bool ClockFromCache { get; private set; }

    private readonly FileInfo? clockCache;

    private static readonly TimeSpan ClockCacheMaxAge = TimeSpan.FromDays(7);

    public RelayClient(FileInfo? clockCacheFile = null)
    {
        clockCache = clockCacheFile;
        LoadClockCache();
    }

    private void LoadClockCache()
    {
        if (clockCache is null) return;
        try
        {
            if (!clockCache.Exists) return;
            var obj = JObject.Parse(File.ReadAllText(clockCache.FullName));
            var measured = obj.Value<DateTime?>("measuredUtc");
            if (measured is null) return;
            if (DateTime.UtcNow - measured.Value > ClockCacheMaxAge)
            {
                Plugin.Log.Debug("[relay] the cached clock offset is too old to trust; ignoring it");
                return;
            }

            ClockOffsetMs = obj.Value<long?>("offsetMs") ?? 0;
            RoundTripMs = obj.Value<int?>("roundTripMs") ?? 0;
            ClockMeasuredUtc = measured;
            ClockFromCache = true;
            Plugin.Log.Debug(
                $"[relay] using the cached clock offset {ClockOffsetMs:+0;-0;0}ms until a probe answers");
        }
        catch (Exception ex)
        {

            Plugin.Log.Debug($"[relay] could not read the cached clock offset: {ex.GetType().Name}");
        }
    }

    private void SaveClockCache()
    {
        if (clockCache is null) return;
        try
        {
            clockCache.Directory?.Create();
            var obj = new JObject
            {
                ["offsetMs"] = ClockOffsetMs,
                ["roundTripMs"] = RoundTripMs,
                ["measuredUtc"] = DateTime.UtcNow,
            };
            File.WriteAllText(clockCache.FullName, obj.ToString(Newtonsoft.Json.Formatting.None));
        }
        catch (Exception ex)
        {
            Plugin.Log.Debug($"[relay] could not write the cached clock offset: {ex.GetType().Name}");
        }
    }

    public long RelayNowMs() => LocalNowMs() + ClockOffsetMs;

    private static long LocalNowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public bool Live => State == Status.Live;

    public string Tag
    {
        get
        {
            if (Room is not { Length: > 0 } room) return string.Empty;

            var dot = bearer.IndexOf('.');
            var uid = dot > 0 ? bearer[..dot] : bearer;
            if (uid.Length == 0) return string.Empty;

            if (tagRoom == room && tagUid == uid) return tagCache;

            var bytes = System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(room + "|" + uid));

            tagCache = Convert.ToHexString(bytes, 0, 4).ToLowerInvariant();
            tagRoom = room;
            tagUid = uid;
            return tagCache;
        }
    }

    private string tagCache = string.Empty;
    private string tagRoom = string.Empty;
    private string tagUid = string.Empty;

    long ICastRelay.NowMs() => RelayNowMs();

    void ICastRelay.Send(string type, JObject payload) => Publish(type, payload);

    public bool ConsumeRelayRestarted()
    {

        if (!relayRestarted || State != Status.Live) return false;
        relayRestarted = false;
        return true;
    }

    private volatile bool relayRestarted;

    private long relayBootMs;

    private const long BootMoveThresholdMs = 5000;

    private async Task<bool> ProbeHealthAsync(CancellationToken token)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(ClockProbeTimeout);

            var body = await Http.GetStringAsync($"{baseUrl}/v1/health", timeout.Token)
                                 .ConfigureAwait(false);

            healthEverAnswered = true;

            var obj = JObject.Parse(body);
            var st = obj.Value<long?>("st") ?? 0;
            var uptime = obj.Value<long?>("uptime_s") ?? -1;
            if (st <= 0 || uptime < 0) return true;

            var boot = st - uptime * 1000;

            if (relayBootMs == 0)
            {
                relayBootMs = boot;
                return true;
            }

            if (boot - relayBootMs <= BootMoveThresholdMs) return true;

            relayBootMs = boot;
            relayRestarted = true;

            lastEventId = 0;

            Plugin.Log.Information(
                "[relay] the relay has restarted since we last connected; taking a full "
                + "snapshot and letting the playback layer restore the room");
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {

            return false;
        }
        catch (Exception ex)
        {

            Plugin.Log.Debug($"[relay] health probe failed: {ex.GetType().Name}");
            return false;
        }
    }

    private bool healthEverAnswered;

    public void Connect(string relayUrl, string room, string credential = "")
    {
        if (loop is { IsCompleted: false }
            && ReferenceEquals(relayUrl, lastRawUrl)
            && ReferenceEquals(room, lastRawRoom)
            && ReferenceEquals(credential, lastRawCred))
            return;

        var url = (relayUrl ?? string.Empty).Trim().TrimEnd('/');
        var cleanRoom = (room ?? string.Empty).Trim();
        var cleanCred = (credential ?? string.Empty).Trim();

        if (url.Length == 0 || cleanRoom.Length == 0)
        {
            lastRawUrl = lastRawRoom = lastRawCred = null;
            Disconnect();
            LastError = "No relay address or room code.";
            return;
        }

        if (loop is { IsCompleted: false } && url == baseUrl && cleanRoom == Room && cleanCred == bearer)
        {
            lastRawUrl = relayUrl;
            lastRawRoom = room;
            lastRawCred = credential;
            return;
        }

        room = cleanRoom;
        credential = cleanCred;

        if (State == Status.Refused && url == baseUrl && room == Room && credential == bearer) return;

        Disconnect();

        baseUrl = url;
        Room = room;
        bearer = credential;
        identityRefused = false;

        lastEventId = 0;
        warnedQueueFull = false;

        cts = new CancellationTokenSource();
        var token = cts.Token;
        State = Status.Connecting;
        LastError = null;
        loop = Task.Run(() => RunAsync(token), token);
    }

    public void Disconnect()
    {
        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {

        }

        cts?.Dispose();
        cts = null;
        loop = null;
        State = Status.Off;
        Room = null;
        while (inbox.TryDequeue(out _)) { }
    }

    public bool TryDequeue(out RelayEvent? ev) => inbox.TryDequeue(out ev);

    private static readonly int[] PublishRetryWaitsMs = { 350, 700, 1400 };

    public void Publish(string type, JObject? payload = null)
    {
        if (baseUrl.Length == 0 || Room is not { } room)
        {
            LastError = "Nothing to publish to — not connected.";
            return;
        }

        var body = payload is null ? new JObject() : (JObject)payload.DeepClone();
        body["type"] = type;
        var json = body.ToString(Newtonsoft.Json.Formatting.None);

        var url = $"{baseUrl}/v1/publish?room={Uri.EscapeDataString(room)}";
        _ = Task.Run(async () =>
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    using var timeout = new CancellationTokenSource(ShortRequestTimeout);

                    using var content = new StringContent(json, Encoding.UTF8, "application/json");

                    using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
                    Authorise(req);
                    using var resp = await Http.SendAsync(req, timeout.Token).ConfigureAwait(false);

                    if (resp.IsSuccessStatusCode)
                    {
                        EventsPublished++;
                        return;
                    }

                    var worthRetrying =
                        resp.StatusCode == System.Net.HttpStatusCode.TooManyRequests
                        || (int)resp.StatusCode >= 500;

                    if (worthRetrying && attempt < PublishRetryWaitsMs.Length)
                    {
                        PublishRetries++;
                        Plugin.Log.Debug(
                            $"[relay] publish {type} got {(int)resp.StatusCode}; waiting "
                            + $"{PublishRetryWaitsMs[attempt]}ms and trying again");
                        await Task.Delay(PublishRetryWaitsMs[attempt]).ConfigureAwait(false);
                        continue;
                    }

                    LastError = resp.StatusCode switch
                    {
                        System.Net.HttpStatusCode.Unauthorized =>
                            "The relay would not accept your identity, so nothing was sent.",
                        System.Net.HttpStatusCode.Forbidden =>
                            "Only the room owner or an editor can do that right now.",
                        System.Net.HttpStatusCode.NotFound => NoSuchRoom,
                        System.Net.HttpStatusCode.TooManyRequests =>
                            "Sending too fast — the relay asked us to slow down, and kept asking.",
                        _ => $"Relay refused a {type}: {(int)resp.StatusCode}.",
                    };
                    Plugin.Log.Warning($"[relay] publish {type} refused with {(int)resp.StatusCode}");
                    PublishesDropped++;
                    return;
                }
                catch (Exception ex)
                {
                    LastError = Describe(ex);
                    Plugin.Log.Warning($"[relay] publish {type} failed: {ex.GetType().Name}");
                    PublishesDropped++;
                    return;
                }
            }
        });
    }

    public int PublishRetries { get; private set; }

    public int PublishesDropped { get; private set; }

    private async Task RunAsync(CancellationToken token)
    {
        var backoff = BackoffFirst;

        while (!token.IsCancellationRequested)
        {
            try
            {
                State = Status.Connecting;

                var reachable = await ProbeHealthAsync(token).ConfigureAwait(false);

                if (!reachable && healthEverAnswered)
                {
                    Plugin.Log.Debug(
                        "[relay] no answer from the relay; skipping the clock pass this attempt");
                }
                else if (ClockMeasuredUtc is { } measured
                         && DateTime.UtcNow - measured < ClockFreshEnough)
                {

                    Plugin.Log.Debug("[relay] the measured clock offset is still fresh; reusing it");
                }
                else
                {
                    await ProbeClockAsync(token).ConfigureAwait(false);
                }

                using var req = new HttpRequestMessage(
                    HttpMethod.Get, $"{baseUrl}/v1/stream?room={Uri.EscapeDataString(Room ?? string.Empty)}");
                req.Headers.Accept.ParseAdd("text/event-stream");
                Authorise(req);
                if (lastEventId > 0)
                {

                    req.Headers.TryAddWithoutValidation("Last-Event-ID", lastEventId.ToString());
                }

                using var resp = await Http

                    .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token)
                    .ConfigureAwait(false);

                if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                {

                    LastError =
                        "The relay would not accept your identity. Nothing has been changed — "
                        + "your saved identity is still here. If you moved it from another "
                        + "computer, check you pasted the whole line.";
                    Plugin.Log.Warning(
                        "[relay] stream refused with 401; stopping. ⚠ No identity will be minted "
                        + "to work around this — see RelayIdentity.");
                    identityRefused = true;
                    break;
                }

                if (!resp.IsSuccessStatusCode)
                {
                    LastError = DescribeStreamRefusal(resp.StatusCode);
                    throw new HttpRequestException(LastError);
                }

                State = Status.Live;
                LastError = null;
                backoff = BackoffFirst;

                await ReadStreamAsync(resp, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                LastError = Describe(ex);

                Plugin.Log.Debug($"[relay] stream ended: {ex.GetType().Name}: "
                                 + LogScrub.Clean(ex.Message));
            }

            if (token.IsCancellationRequested) break;

            State = Status.Retrying;
            Reconnects++;
            try
            {
                await Task.Delay(backoff, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            var next = backoff.TotalMilliseconds * 2;
            backoff = TimeSpan.FromMilliseconds(Math.Min(next, BackoffMax.TotalMilliseconds));
        }

        State = identityRefused ? Status.Refused : Status.Off;
    }

    private async Task ReadStreamAsync(HttpResponseMessage resp, CancellationToken token)
    {
        await using var stream = await resp.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);

        string? type = null;
        long id = 0;
        var data = new StringBuilder();

        while (!token.IsCancellationRequested)
        {
            string? line;
            using (var idle = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                idle.CancelAfter(StaleAfter);
                try
                {
                    line = await reader.ReadLineAsync(idle.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {

                    throw new TimeoutException($"no keepalive for {StaleAfter.TotalSeconds:0}s");
                }
            }

            if (line is null) throw new IOException("the relay closed the stream");

            if (line.Length == 0)
            {
                if (data.Length > 0 && Dispatch(type, id, data.ToString()))
                {

                    throw new IOException("the relay restarted (its event ids went backwards)");
                }

                type = null;
                data.Clear();
                continue;
            }

            if (line[0] == ':') continue;

            var colon = line.IndexOf(':');
            var field = colon < 0 ? line : line[..colon];
            var value = colon < 0 ? string.Empty : line[(colon + 1)..];
            if (value.StartsWith(' ')) value = value[1..];

            switch (field)
            {
                case "event":
                    type = value;
                    break;
                case "data":
                    if (data.Length > 0) data.Append('\n');
                    data.Append(value);
                    break;
                case "id":
                    if (long.TryParse(value, out var parsed)) id = parsed;
                    break;
                case "retry":

                    break;
            }
        }
    }

    private bool Dispatch(string? type, long id, string json)
    {
        JObject obj;
        try
        {
            obj = JObject.Parse(json);
        }
        catch (Exception ex)
        {

            Plugin.Log.Warning($"[relay] unparseable event: {ex.GetType().Name}");
            return false;
        }

        var ev = new RelayEvent
        {
            Id = id,
            Type = type ?? obj.Value<string>("type") ?? "message",
            Data = obj,
            RelayStampMs = obj.Value<long?>("st") ?? 0,
            ReceivedUtc = DateTime.UtcNow,
        };

        var restarted = id > 0 && lastEventId > 0 && id < lastEventId;
        if (restarted)
        {
            relayRestarted = true;
            lastEventId = 0;
            Reconnects++;
            Plugin.Log.Information(
                "[relay] the relay restarted; forgetting the last event id so the reconnect "
                + "takes a full snapshot");
        }
        else if (id > 0)
        {
            lastEventId = id;
        }

        EventsReceived++;

        if (inbox.Count >= MaxQueued)
        {

            inbox.TryDequeue(out _);
            if (!warnedQueueFull)
            {
                warnedQueueFull = true;
                Plugin.Log.Warning($"[relay] inbox hit {MaxQueued} — nothing is draining it");
            }
        }

        inbox.Enqueue(ev);
        return restarted;
    }

    private async Task ProbeClockAsync(CancellationToken token)
    {

        var samples = new List<(long Rtt, long Offset)>(ClockProbes);
        var giveUpAt = LocalNowMs() + (long)ClockProbeBudget.TotalMilliseconds;

        for (var i = 0; i < ClockProbes; i++)
        {
            if (token.IsCancellationRequested) return;

            if (LocalNowMs() > giveUpAt)
            {
                Plugin.Log.Debug($"[relay] clock probe budget spent after {samples.Count} samples");
                break;
            }

            try
            {
                var t0 = LocalNowMs();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(ClockProbeTimeout);

                var body = await Http.GetStringAsync($"{baseUrl}/v1/time?t={t0}", timeout.Token)
                                     .ConfigureAwait(false);
                var back = LocalNowMs();

                var t1 = JObject.Parse(body).Value<long?>("t1") ?? 0;
                if (t1 <= 0) continue;

                var rtt = Math.Max(0, back - t0);
                samples.Add((rtt, t1 - (t0 + rtt / 2)));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Plugin.Log.Debug($"[relay] clock probe {i + 1} failed: {ex.GetType().Name}");
            }
        }

        if (samples.Count == 0)
        {
            Plugin.Log.Warning("[relay] no clock probe succeeded; keeping the previous offset");
            return;
        }

        samples.Sort((a, b) => a.Offset.CompareTo(b.Offset));
        var chosen = samples[(samples.Count - 1) / 2];

        ClockOffsetMs = chosen.Offset;
        RoundTripMs = (int)Math.Min(chosen.Rtt, int.MaxValue);
        ClockMeasuredUtc = DateTime.UtcNow;
        ClockFromCache = false;

        SaveClockCache();

        Plugin.Log.Debug(
            $"[relay] clock offset {chosen.Offset:+0;-0;0}ms (median of {samples.Count}), "
            + $"round trip {chosen.Rtt}ms");
    }

    private const string NoSuchRoom =
        "This address does not have a room by that name, or it is not shared with you.";

    private void Authorise(HttpRequestMessage req)
    {
        if (bearer.Length == 0) return;
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearer);
    }

    private static string DescribeStreamRefusal(System.Net.HttpStatusCode status) => status switch
    {
        System.Net.HttpStatusCode.NotFound => NoSuchRoom,
        System.Net.HttpStatusCode.ServiceUnavailable =>
            "The relay is at capacity right now. It will keep trying.",
        _ => $"The relay answered {(int)status}.",
    };

    private static string Describe(Exception ex) => ex switch
    {
        TimeoutException => "The relay stopped answering. Reconnecting.",
        TaskCanceledException => "The relay took too long to answer.",
        HttpRequestException { InnerException: System.Net.Sockets.SocketException s }
            => s.SocketErrorCode switch
            {
                System.Net.Sockets.SocketError.ConnectionRefused
                    => "Nothing is listening at that address — is the relay running?",
                System.Net.Sockets.SocketError.HostNotFound
                    => "That address does not resolve.",
                System.Net.Sockets.SocketError.TimedOut
                    => "The relay did not answer — the port may not be open to the internet.",
                _ => $"Could not reach the relay ({s.SocketErrorCode}).",
            },

        HttpRequestException h => LogScrub.Clean(h.Message),
        IOException => "The connection to the relay dropped. Reconnecting.",
        _ => $"{ex.GetType().Name}: {LogScrub.Clean(ex.Message)}",
    };

    public void Dispose() => Disconnect();
}
