using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DesCast;

internal sealed class SlidingStreamProxy : IDisposable
{
    private const int ChunkBytes = 2 * 1024 * 1024;
    private const long RateCapBytesPerSecond = 4L * 1024 * 1024;
    private const int VideoMaxCachedChunks = 24;
    private const int AudioMaxCachedChunks = 12;
    private const int ChunkAttempts = 4;
    private const int WriteSliceBytes = 32 * 1024;
    private const double RefreshCooldownSeconds = 60.0;

    private static readonly HttpClient Http = new(
        new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            MaxConnectionsPerServer = 8,
            ConnectTimeout = TimeSpan.FromSeconds(15),
        })
    {
        Timeout = TimeSpan.FromSeconds(45),
    };

    private sealed class Pacer
    {
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private long taken;

        public async Task WaitTurnAsync(long bytes, CancellationToken cancel)
        {
            var total = Interlocked.Add(ref taken, bytes);
            var owed = (total / (double)RateCapBytesPerSecond) - clock.Elapsed.TotalSeconds;
            if (owed > 0.005)
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(owed, 3.0)), cancel)
                          .ConfigureAwait(false);
        }
    }

    private sealed class RangeTrack
    {
        private readonly SlidingStreamProxy owner;
        private readonly string label;
        private readonly int maxChunks;
        private readonly object urlLock = new();
        private readonly object cacheLock = new();
        private readonly Dictionary<long, byte[]> cache = new();
        private readonly LinkedList<long> lru = new();
        private readonly Dictionary<long, LinkedListNode<long>> lruNodes = new();
        private readonly ConcurrentDictionary<long, Lazy<Task<byte[]?>>> inFlight = new();

        private string url;
        private IReadOnlyDictionary<string, string>? headers;
        private long lastChunkIndex;

        public long TotalLength { get; private set; }
        public string ContentType { get; private set; }

        public RangeTrack(
            SlidingStreamProxy owner,
            string label,
            string url,
            IReadOnlyDictionary<string, string>? headers,
            string fallbackContentType,
            int maxChunks)
        {
            this.owner = owner;
            this.label = label;
            this.url = url;
            this.headers = headers;
            ContentType = fallbackContentType;
            this.maxChunks = maxChunks;
        }

        public void UpdateSource(string nextUrl, IReadOnlyDictionary<string, string>? nextHeaders)
        {
            lock (urlLock)
            {
                url = nextUrl;
                if (nextHeaders is { Count: > 0 })
                    headers = nextHeaders;
            }
        }

        private (string Url, IReadOnlyDictionary<string, string>? Headers) SnapshotSource()
        {
            lock (urlLock) return (url, headers);
        }

        public async Task<bool> ProbeLengthAsync(CancellationToken ct)
        {
            var settleClock = Stopwatch.StartNew();
            var settleBudget = TimeSpan.FromSeconds(15);
            var attempt = 0;

            while (true)
            {
                attempt++;
                var (curUrl, curHeaders) = SnapshotSource();
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, curUrl);
                    req.Headers.Range = new RangeHeaderValue(0, 0);
                    ApplyHeaders(req, curHeaders);

                    using var resp = await Http.SendAsync(
                        req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

                    if (resp.StatusCode == HttpStatusCode.PartialContent
                        && resp.Content.Headers.ContentRange?.Length is { } total
                        && total >= 1024)
                    {
                        TotalLength = total;
                        lastChunkIndex = (total - 1) / ChunkBytes;
                        if (resp.Content.Headers.ContentType?.MediaType is { Length: > 0 } mt)
                            ContentType = mt;
                        return true;
                    }

                    if (resp.StatusCode == HttpStatusCode.OK
                        && resp.Content.Headers.ContentLength is { } okLen
                        && okLen >= 1024
                        && resp.Headers.AcceptRanges.Contains("bytes"))
                    {
                        TotalLength = okLen;
                        lastChunkIndex = (okLen - 1) / ChunkBytes;
                        if (resp.Content.Headers.ContentType?.MediaType is { Length: > 0 } mt)
                            ContentType = mt;
                        return true;
                    }

                    if (resp.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests
                        or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable
                        or HttpStatusCode.GatewayTimeout)
                    {
                        if (settleClock.Elapsed < settleBudget && attempt < 6)
                        {
                            var delayMs = Math.Min(2500, 400 * attempt);
                            await Task.Delay(delayMs, ct).ConfigureAwait(false);
                            continue;
                        }
                    }

                    owner.log($"proxy: {label} probe returned HTTP {(int)resp.StatusCode} (non-rangeable or invalid length)");
                    return false;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    if (settleClock.Elapsed < settleBudget && attempt < 4)
                    {
                        await Task.Delay(500 * attempt, ct).ConfigureAwait(false);
                        continue;
                    }
                    owner.log($"proxy: {label} probe failed: {MediaFetch.Scrub(ex.Message)}");
                    return false;
                }
            }
        }

        public Task<byte[]?> GetChunkAsync(long chunkIndex, CancellationToken ct)
        {
            if (chunkIndex < 0 || TotalLength <= 0)
                return Task.FromResult<byte[]?>(null);

            var start = chunkIndex * ChunkBytes;
            if (start >= TotalLength)
                return Task.FromResult<byte[]?>(null);

            lock (cacheLock)
            {
                if (cache.TryGetValue(chunkIndex, out var hit))
                {
                    TouchLocked(chunkIndex);
                    return Task.FromResult<byte[]?>(hit);
                }
            }

            var lazy = new Lazy<Task<byte[]?>>(
                () => FetchChunkCoreAsync(chunkIndex, ct),
                LazyThreadSafetyMode.ExecutionAndPublication);

            var holder = inFlight.GetOrAdd(chunkIndex, lazy);
            return holder.Value;
        }

        public void PrefetchNext(long chunkIndex)
        {
            var next = chunkIndex + 1;
            if (next < 0 || next > lastChunkIndex) return;

            lock (cacheLock)
            {
                if (cache.ContainsKey(next)) return;
            }
            if (inFlight.ContainsKey(next)) return;

            var ct = owner.proxyCts.Token;
            if (ct.IsCancellationRequested) return;
            _ = GetChunkAsync(next, ct);
        }

        private async Task<byte[]?> FetchChunkCoreAsync(long chunkIndex, CancellationToken ct)
        {
            var start = chunkIndex * ChunkBytes;
            var end = Math.Min(TotalLength - 1, start + ChunkBytes - 1);
            var expected = (int)(end - start + 1);
            var refreshedOnce = false;

            try
            {
                for (var attempt = 1; attempt <= ChunkAttempts; attempt++)
                {
                    ct.ThrowIfCancellationRequested();
                    var (curUrl, curHeaders) = SnapshotSource();
                    try
                    {
                        using var req = new HttpRequestMessage(HttpMethod.Get, curUrl);
                        req.Headers.Range = new RangeHeaderValue(start, end);
                        ApplyHeaders(req, curHeaders);

                        using var resp = await Http.SendAsync(
                            req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

                        if (resp.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone)
                        {
                            if (!refreshedOnce)
                            {
                                refreshedOnce = true;
                                if (await owner.TryRefreshUrlsAsync(ct).ConfigureAwait(false))
                                {
                                    attempt--;
                                    continue;
                                }
                            }
                            owner.log($"proxy: {label} chunk {chunkIndex} HTTP {(int)resp.StatusCode}");
                            if (attempt == ChunkAttempts) return null;
                            await Task.Delay(350 * attempt, ct).ConfigureAwait(false);
                            continue;
                        }

                        if (resp.StatusCode is not (HttpStatusCode.PartialContent or HttpStatusCode.OK))
                        {
                            if (attempt == ChunkAttempts)
                            {
                                owner.log($"proxy: {label} chunk {chunkIndex} unexpected HTTP {(int)resp.StatusCode}");
                                return null;
                            }
                            await Task.Delay(350 * attempt, ct).ConfigureAwait(false);
                            continue;
                        }

                        if (resp.StatusCode == HttpStatusCode.OK && start > 0)
                        {
                            owner.log($"proxy: {label} ignored Range header on chunk {chunkIndex}");
                            return null;
                        }

                        await using var body = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                        var data = new byte[expected];
                        var readTotal = 0;
                        while (readTotal < expected)
                        {
                            var n = await body.ReadAsync(
                                data.AsMemory(readTotal, expected - readTotal), ct).ConfigureAwait(false);
                            if (n <= 0) break;
                            readTotal += n;
                        }

                        if (readTotal != expected)
                        {
                            if (attempt == ChunkAttempts)
                            {
                                owner.log($"proxy: {label} chunk {chunkIndex} short read ({readTotal}/{expected})");
                                return null;
                            }
                            await Task.Delay(300 * attempt, ct).ConfigureAwait(false);
                            continue;
                        }

                        await owner.pacer.WaitTurnAsync(readTotal, ct).ConfigureAwait(false);
                        StoreInCache(chunkIndex, data);
                        return data;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        if (attempt == ChunkAttempts)
                        {
                            owner.log($"proxy: {label} chunk {chunkIndex} failed: {MediaFetch.Scrub(ex.Message)}");
                            return null;
                        }
                        await Task.Delay(350 * attempt, ct).ConfigureAwait(false);
                    }
                }
                return null;
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            finally
            {
                inFlight.TryRemove(chunkIndex, out _);
            }
        }

        private void StoreInCache(long chunkIndex, byte[] data)
        {
            lock (cacheLock)
            {
                if (cache.ContainsKey(chunkIndex))
                {
                    cache[chunkIndex] = data;
                    TouchLocked(chunkIndex);
                    return;
                }

                cache[chunkIndex] = data;
                var node = lru.AddFirst(chunkIndex);
                lruNodes[chunkIndex] = node;

                while (cache.Count > maxChunks)
                {
                    var candidate = lru.Last;
                    var evicted = false;
                    while (candidate is not null)
                    {
                        var prev = candidate.Previous;
                        var idx = candidate.Value;
                        if (idx != 0 && idx != lastChunkIndex && idx != chunkIndex)
                        {
                            lru.Remove(candidate);
                            lruNodes.Remove(idx);
                            cache.Remove(idx);
                            evicted = true;
                            break;
                        }
                        candidate = prev;
                    }
                    if (!evicted) break;
                }
            }
        }

        private void TouchLocked(long chunkIndex)
        {
            if (lruNodes.TryGetValue(chunkIndex, out var node) && node != lru.First)
            {
                lru.Remove(node);
                lru.AddFirst(node);
            }
        }

        public void ClearCache()
        {
            lock (cacheLock)
            {
                cache.Clear();
                lru.Clear();
                lruNodes.Clear();
            }
        }
    }

    private readonly string ffmpegPath;
    private readonly RangeTrack videoTrack;
    private readonly RangeTrack? audioTrack;
    private readonly Func<CancellationToken, Task<(string? VideoUrl, string? AudioUrl, IReadOnlyDictionary<string, string>? Headers)?>>? refreshUrls;
    private readonly Action<string> log;
    private readonly Pacer pacer = new();
    private readonly CancellationTokenSource proxyCts = new();
    private readonly SemaphoreSlim refreshLock = new(1, 1);
    private readonly object procLock = new();
    private readonly HashSet<Process> activeProcs = new();

    private TcpListener? listener;
    private int streamGen;
    private int disposedFlag;
    private long lastRefreshTicks;

    public int Port { get; private set; }
    public bool HasSeparateAudio => audioTrack is not null;

    public SlidingStreamProxy(
        string ffmpegPath,
        string videoUrl,
        string? audioUrl,
        IReadOnlyDictionary<string, string>? headers,
        Func<CancellationToken, Task<(string? VideoUrl, string? AudioUrl, IReadOnlyDictionary<string, string>? Headers)?>>? refreshUrls,
        Action<string> log)
    {
        this.ffmpegPath = ffmpegPath;
        this.refreshUrls = refreshUrls;
        this.log = log;

        videoTrack = new RangeTrack(this, "video", videoUrl, headers, "video/mp4", VideoMaxCachedChunks);
        if (audioUrl is { Length: > 0 } && !string.Equals(audioUrl, videoUrl, StringComparison.Ordinal))
            audioTrack = new RangeTrack(this, "audio", audioUrl, headers, "audio/mp4", AudioMaxCachedChunks);
    }

    public async Task<bool> StartAsync(CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, proxyCts.Token);
        var vTask = videoTrack.ProbeLengthAsync(linked.Token);
        var aTask = audioTrack is not null ? audioTrack.ProbeLengthAsync(linked.Token) : Task.FromResult(true);
        await Task.WhenAll(vTask, aTask).ConfigureAwait(false);

        if (!vTask.Result || !aTask.Result)
            return false;

        if (Volatile.Read(ref disposedFlag) != 0)
            return false;

        var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        listener = tcp;
        Port = ((IPEndPoint)tcp.LocalEndpoint).Port;

        _ = Task.Run(() => AcceptLoopAsync(tcp, proxyCts.Token), CancellationToken.None);

        var videoMb = videoTrack.TotalLength / (1024.0 * 1024.0);
        var audioPart = audioTrack is not null
            ? $", audio {audioTrack.TotalLength / (1024.0 * 1024.0):F1} MB"
            : string.Empty;
        log($"proxy: sliding-window stream ready on 127.0.0.1:{Port} (video {videoMb:F1} MB{audioPart}, 2 MiB rolling chunks)");
        return true;
    }

    public string StreamUrl(double startSeconds)
    {
        var anchor = Math.Max(0.0, startSeconds).ToString("0.000", CultureInfo.InvariantCulture);
        var gen = Interlocked.Increment(ref streamGen);
        return $"http://127.0.0.1:{Port}/stream?start={anchor}&g={gen}";
    }

    private async Task<bool> TryRefreshUrlsAsync(CancellationToken ct)
    {
        if (refreshUrls is null) return false;
        await refreshLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = Stopwatch.GetTimestamp();
            var prev = Interlocked.Read(ref lastRefreshTicks);
            if (prev != 0 && (now - prev) / (double)Stopwatch.Frequency < RefreshCooldownSeconds)
                return false;

            log("proxy: upstream URL rejected — refreshing link");
            var fresh = await refreshUrls(ct).ConfigureAwait(false);
            if (fresh is not { VideoUrl: { Length: > 0 } nextV })
                return false;

            Interlocked.Exchange(ref lastRefreshTicks, Stopwatch.GetTimestamp());
            videoTrack.UpdateSource(nextV, fresh.Value.Headers);
            if (audioTrack is not null && fresh.Value.AudioUrl is { Length: > 0 } nextA)
                audioTrack.UpdateSource(nextA, fresh.Value.Headers);

            log("proxy: refreshed upstream stream URLs");
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            log($"proxy: URL refresh failed: {MediaFetch.Scrub(ex.Message)}");
            return false;
        }
        finally
        {
            refreshLock.Release();
        }
    }

    private async Task AcceptLoopAsync(TcpListener tcp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await tcp.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                break;
            }

            _ = Task.Run(() => HandleClientAsync(client, ct), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using var owned = client;
        try
        {
            owned.SendBufferSize = 65536;
            owned.NoDelay = true;
            await using var ns = owned.GetStream();

            var headerText = await ReadHttpHeadersAsync(ns, ct).ConfigureAwait(false);
            if (headerText is null) return;

            var lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) return;

            var parts = lines[0].Split(' ');
            if (parts.Length < 2) return;

            var verb = parts[0].ToUpperInvariant();
            var rawPath = parts[1];

            if (rawPath.StartsWith("/raw/v", StringComparison.OrdinalIgnoreCase))
            {
                await ServeRawAsync(ns, verb, lines, videoTrack, ct).ConfigureAwait(false);
            }
            else if (rawPath.StartsWith("/raw/a", StringComparison.OrdinalIgnoreCase) && audioTrack is not null)
            {
                await ServeRawAsync(ns, verb, lines, audioTrack, ct).ConfigureAwait(false);
            }
            else if (rawPath.StartsWith("/stream", StringComparison.OrdinalIgnoreCase))
            {
                var startSec = ParseStartSeconds(rawPath);
                await ServeMuxedStreamAsync(ns, startSec, ct).ConfigureAwait(false);
            }
            else
            {
                var r404 = Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                await ns.WriteAsync(r404, ct).ConfigureAwait(false);
            }
        }
        catch
        {

        }
    }

    private static async Task<string?> ReadHttpHeadersAsync(NetworkStream ns, CancellationToken ct)
    {
        var buf = new List<byte>(1024);
        var single = new byte[1];
        var matched = 0;

        while (buf.Count < 16384)
        {
            var n = await ns.ReadAsync(single.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (n <= 0) return null;

            var b = single[0];
            buf.Add(b);

            if ((matched == 0 || matched == 2) && b == (byte)'\r')
                matched++;
            else if ((matched == 1 || matched == 3) && b == (byte)'\n')
                matched++;
            else
                matched = b == (byte)'\r' ? 1 : 0;

            if (matched == 4)
                return Encoding.ASCII.GetString(buf.ToArray());
        }
        return null;
    }

    private async Task ServeRawAsync(
        NetworkStream ns,
        string verb,
        string[] lines,
        RangeTrack track,
        CancellationToken ct)
    {
        var totalLen = track.TotalLength;
        var hasRange = TryParseRange(lines, totalLen, out var startPos, out var endPos);

        if (startPos < 0 || startPos >= totalLen || startPos > endPos)
        {
            var r416 = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */{totalLen}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            await ns.WriteAsync(r416, ct).ConfigureAwait(false);
            return;
        }

        var sendLen = endPos - startPos + 1;
        var statusLine = hasRange ? "HTTP/1.1 206 Partial Content" : "HTTP/1.1 200 OK";
        var contentRange = hasRange ? $"Content-Range: bytes {startPos}-{endPos}/{totalLen}\r\n" : string.Empty;
        var respHdr = Encoding.ASCII.GetBytes(
            $"{statusLine}\r\nAccept-Ranges: bytes\r\nContent-Type: {track.ContentType}\r\nContent-Length: {sendLen}\r\n{contentRange}Connection: close\r\n\r\n");
        await ns.WriteAsync(respHdr, ct).ConfigureAwait(false);

        if (verb == "HEAD") return;

        var pos = startPos;
        var remaining = sendLen;

        while (remaining > 0 && !ct.IsCancellationRequested)
        {
            var chunkIdx = pos / ChunkBytes;
            var offsetInChunk = (int)(pos % ChunkBytes);

            var data = await track.GetChunkAsync(chunkIdx, ct).ConfigureAwait(false);
            if (data is null || offsetInChunk >= data.Length)
                break;

            var avail = Math.Min(data.Length - offsetInChunk, (int)Math.Min(int.MaxValue, remaining));
            if (pos + remaining > (chunkIdx + 1) * ChunkBytes)
                track.PrefetchNext(chunkIdx);

            var written = 0;
            while (written < avail && !ct.IsCancellationRequested)
            {
                var slice = Math.Min(WriteSliceBytes, avail - written);
                await ns.WriteAsync(data.AsMemory(offsetInChunk + written, slice), ct).ConfigureAwait(false);
                written += slice;
            }

            pos += avail;
            remaining -= avail;
        }
    }

    private async Task ServeMuxedStreamAsync(NetworkStream ns, double startSec, CancellationToken ct)
    {
        KillActiveProcs();

        var psi = new ProcessStartInfo(ffmpegPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(ffmpegPath) ?? string.Empty,
        };

        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-loglevel");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-nostdin");

        var hasAudio = audioTrack is not null;
        if (startSec > 0.001)
        {
            var startStr = startSec.ToString("0.000", CultureInfo.InvariantCulture);
            psi.ArgumentList.Add("-ss");
            psi.ArgumentList.Add(startStr);
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add($"http://127.0.0.1:{Port}/raw/v");

            if (hasAudio)
            {
                var audioLead = Math.Max(0.0, startSec - 8.0).ToString("0.000", CultureInfo.InvariantCulture);
                psi.ArgumentList.Add("-ss");
                psi.ArgumentList.Add(audioLead);
                psi.ArgumentList.Add("-i");
                psi.ArgumentList.Add($"http://127.0.0.1:{Port}/raw/a");
            }

            psi.ArgumentList.Add("-copyts");
            psi.ArgumentList.Add("-ss");
            psi.ArgumentList.Add(startStr);
        }
        else
        {
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add($"http://127.0.0.1:{Port}/raw/v");

            if (hasAudio)
            {
                psi.ArgumentList.Add("-i");
                psi.ArgumentList.Add($"http://127.0.0.1:{Port}/raw/a");
            }
        }

        psi.ArgumentList.Add("-map");
        psi.ArgumentList.Add("0:v:0");
        psi.ArgumentList.Add("-map");
        psi.ArgumentList.Add(hasAudio ? "1:a:0" : "0:a?");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("copy");
        psi.ArgumentList.Add("-live");
        psi.ArgumentList.Add("1");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("matroska");
        psi.ArgumentList.Add("pipe:1");

        Process? proc = null;
        Task<string>? errTask = null;
        try
        {
            proc = Process.Start(psi);
            if (proc is null)
            {
                log("proxy: ffmpeg did not start");
                return;
            }

            lock (procLock) activeProcs.Add(proc);
            errTask = proc.StandardError.ReadToEndAsync();

            var hdr = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: video/x-matroska\r\nConnection: close\r\n\r\n");
            await ns.WriteAsync(hdr, ct).ConfigureAwait(false);

            var buf = new byte[WriteSliceBytes];
            var stdout = proc.StandardOutput.BaseStream;
            while (!ct.IsCancellationRequested)
            {
                var n = await stdout.ReadAsync(buf.AsMemory(0, buf.Length), ct).ConfigureAwait(false);
                if (n <= 0) break;
                await ns.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
            }
        }
        catch
        {

        }
        finally
        {
            if (proc is not null)
            {
                lock (procLock) activeProcs.Remove(proc);
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                try
                {
                    if (errTask is not null)
                    {
                        var errText = await errTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                        foreach (var raw in errText.Split('\n'))
                        {
                            var line = raw.Trim();
                            if (line.Length == 0) continue;
                            if (line.Contains("Broken pipe", StringComparison.OrdinalIgnoreCase)
                                || line.Contains("Error writing trailer", StringComparison.OrdinalIgnoreCase)
                                || line.Contains("Immediate exit requested", StringComparison.OrdinalIgnoreCase))
                                continue;
                            log("proxy ffmpeg: " + MediaFetch.Scrub(line));
                        }
                    }
                }
                catch { }
                try { proc.Dispose(); } catch { }
            }
        }
    }

    private void KillActiveProcs()
    {
        List<Process>? snapshot = null;
        lock (procLock)
        {
            if (activeProcs.Count > 0)
            {
                snapshot = new List<Process>(activeProcs);
                activeProcs.Clear();
            }
        }
        if (snapshot is null) return;
        foreach (var p in snapshot)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
        }
    }

    private static bool TryParseRange(string[] lines, long totalLen, out long startPos, out long endPos)
    {
        startPos = 0;
        endPos = totalLen - 1;
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (!line.StartsWith("Range:", StringComparison.OrdinalIgnoreCase)) continue;
            var val = line[6..].Trim();
            if (!val.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) continue;

            var spec = val[6..].Trim();
            var comma = spec.IndexOf(',');
            if (comma >= 0) spec = spec[..comma].Trim();

            var dash = spec.IndexOf('-');
            if (dash < 0) continue;

            var sPart = spec[..dash].Trim();
            var ePart = spec[(dash + 1)..].Trim();

            if (sPart.Length == 0 && ePart.Length > 0)
            {
                if (long.TryParse(ePart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var suffix) && suffix > 0)
                {
                    startPos = Math.Max(0, totalLen - suffix);
                    endPos = totalLen - 1;
                    return true;
                }
                continue;
            }

            if (long.TryParse(sPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedStart))
            {
                startPos = parsedStart;
                endPos = ePart.Length > 0 && long.TryParse(ePart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedEnd)
                    ? Math.Min(totalLen - 1, parsedEnd)
                    : totalLen - 1;
                return true;
            }
        }
        return false;
    }

    private static double ParseStartSeconds(string rawPath)
    {
        var idx = rawPath.IndexOf("start=", StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return 0.0;
        var rest = rawPath[(idx + 6)..];
        var amp = rest.IndexOf('&');
        if (amp >= 0) rest = rest[..amp];
        return double.TryParse(rest, NumberStyles.Float, CultureInfo.InvariantCulture, out var val) && val > 0.0
            ? val
            : 0.0;
    }

    private static void ApplyHeaders(HttpRequestMessage req, IReadOnlyDictionary<string, string>? headers)
    {
        if (headers is not { Count: > 0 }) return;
        foreach (var kv in headers)
        {
            if (string.Equals(kv.Key, "Host", StringComparison.OrdinalIgnoreCase)
                || string.Equals(kv.Key, "Range", StringComparison.OrdinalIgnoreCase)
                || string.Equals(kv.Key, "Connection", StringComparison.OrdinalIgnoreCase))
                continue;
            req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposedFlag, 1) != 0) return;

        try { proxyCts.Cancel(); } catch { }
        try { listener?.Stop(); } catch { }
        listener = null;
        KillActiveProcs();
        videoTrack.ClearCache();
        audioTrack?.ClearCache();
        try { proxyCts.Dispose(); } catch { }
        try { refreshLock.Dispose(); } catch { }
    }
}
