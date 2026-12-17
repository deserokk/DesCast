using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DesCast;

internal static class MediaFetch
{

    private const string Container = "mkv";

    private const long PlausibleBytes = 64 * 1024;

    private const string IncompleteSuffix = ".incomplete";

    private static string IncompleteMarker(string mediaPath) => mediaPath + IncompleteSuffix;

    private static void MarkIncomplete(string mediaPath)
    {
        try { File.WriteAllBytes(IncompleteMarker(mediaPath), Array.Empty<byte>()); }
        catch {  }
    }

    private static bool MarkComplete(string mediaPath)
    {
        try
        {
            TryDelete(IncompleteMarker(mediaPath));
            return !File.Exists(IncompleteMarker(mediaPath));
        }
        catch { return false; }
    }

    private static bool IsCached(string mediaPath)
    {
        try
        {
            return File.Exists(mediaPath)
                && !File.Exists(IncompleteMarker(mediaPath))
                && new FileInfo(mediaPath).Length >= PlausibleBytes;
        }
        catch { return false; }
    }

    private const long PlayableBytes = 6L * 1024 * 1024;

    private const int ChunkBytes = 4 * 1024 * 1024;

    private const int ChunkParallelism = 2;

    private const long RateCapBytesPerSecond = 4L * 1024 * 1024;

    private sealed class Pacer
    {
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private long taken;

        public async Task WaitTurnAsync(long bytes, CancellationToken cancel)
        {
            var total = Interlocked.Add(ref taken, bytes);

            var owed = (total / (double)RateCapBytesPerSecond) - clock.Elapsed.TotalSeconds;
            if (owed > 0.005)
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(owed, 5.0)), cancel)
                          .ConfigureAwait(false);
        }
    }

    private const int ChunkAttempts = 4;

    private static readonly HttpClient Http = new(
        new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            MaxConnectionsPerServer = ChunkParallelism * 2,
            ConnectTimeout = TimeSpan.FromSeconds(20),
        })
    {

        Timeout = TimeSpan.FromSeconds(90),
    };

    private const long CacheBudgetBytes = 6L * 1024 * 1024 * 1024;

    private sealed record FetchHandle(Task<string?> Playable, Task<string?> Complete);

    private static readonly ConcurrentDictionary<string, Lazy<FetchHandle>> InFlight = new();

    public static string CacheKey(string mediaId)
    {
        var safe = new StringBuilder(24);
        foreach (var c in mediaId)
        {
            if (safe.Length >= 24) break;
            if (char.IsLetterOrDigit(c) || c is '-' or '_') safe.Append(c);
        }

        var hash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(mediaId))).ToLowerInvariant()[..16];

        return safe.Length > 0 ? $"{safe}-{hash}" : hash;
    }

    public sealed class PermanentMediaException : Exception
    {
        public PermanentMediaException(string message) : base(message) { }
    }

    public static string? TryGetCached(string directory, string cacheKey, bool music)
    {
        if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(cacheKey)) return null;

        if (!music)
        {
            var final = Path.Combine(directory, $"{cacheKey}.{Container}");
            return IsCached(final) ? final : null;
        }

        var preferred = Path.Combine(directory, $"{cacheKey}.m4a");
        if (IsCached(preferred)) return preferred;

        try
        {
            if (!Directory.Exists(directory)) return null;

            foreach (var file in Directory.EnumerateFiles(directory, $"{cacheKey}.*"))
            {
                var name = Path.GetFileName(file);
                if (name.Contains(".part.", StringComparison.OrdinalIgnoreCase)) continue;
                if (name.EndsWith(IncompleteSuffix, StringComparison.OrdinalIgnoreCase)) continue;
                if (name.EndsWith($".{Container}", StringComparison.OrdinalIgnoreCase)) continue;
                if (IsCached(file)) return file;
            }
        }
        catch { }

        return null;
    }

    public static bool IsInFlight(string cacheKey, bool music)
        => !string.IsNullOrEmpty(cacheKey) && InFlight.ContainsKey(music ? cacheKey + ".audio" : cacheKey);

    public static async Task<int?> ProbeLocalDurationSecondsAsync(
        string? ffmpegPath, string localFile, CancellationToken cancel)
    {
        if (string.IsNullOrEmpty(ffmpegPath) || !File.Exists(ffmpegPath) || !File.Exists(localFile))
            return null;

        var psi = new ProcessStartInfo(ffmpegPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(ffmpegPath) ?? string.Empty,
        };
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(localFile);

        using var budgeted = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        budgeted.CancelAfter(TimeSpan.FromSeconds(5));

        try
        {
            using var proc = Process.Start(psi);
            if (proc is null) return null;

            var stdout = proc.StandardOutput.ReadToEndAsync();
            var stderr = proc.StandardError.ReadToEndAsync();

            try
            {
                await proc.WaitForExitAsync(budgeted.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                return null;
            }

            _ = await stdout.ConfigureAwait(false);
            var err = await stderr.ConfigureAwait(false);
            var idx = err.IndexOf("Duration: ", StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return null;

            var rest = err.AsSpan(idx + 10);
            var comma = rest.IndexOf(',');
            if (comma <= 0) return null;

            var raw = rest[..comma].Trim();
            if (raw.Equals("N/A", StringComparison.OrdinalIgnoreCase)) return null;

            var firstColon = raw.IndexOf(':');
            var secondColon = firstColon >= 0 ? raw[(firstColon + 1)..].IndexOf(':') : -1;
            if (firstColon > 0 && secondColon > 0)
            {
                var hSpan = raw[..firstColon];
                var mSpan = raw.Slice(firstColon + 1, secondColon);
                var sSpan = raw[(firstColon + 1 + secondColon + 1)..];
                if (int.TryParse(hSpan, System.Globalization.NumberStyles.Integer,
                                 System.Globalization.CultureInfo.InvariantCulture, out var h)
                    && int.TryParse(mSpan, System.Globalization.NumberStyles.Integer,
                                    System.Globalization.CultureInfo.InvariantCulture, out var m)
                    && double.TryParse(sSpan, System.Globalization.NumberStyles.Float,
                                       System.Globalization.CultureInfo.InvariantCulture, out var s))
                {
                    var total = h * 3600.0 + m * 60.0 + s;
                    var rounded = (int)Math.Round(total);
                    return rounded > 0 ? rounded : null;
                }
            }

            if (TimeSpan.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture, out var ts))
            {
                var rounded = (int)Math.Round(ts.TotalSeconds);
                return rounded > 0 ? rounded : null;
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    public static Task<string?> EnsureAsync(
        string ffmpegPath, string directory, string cacheKey,
        string videoUrl, string? audioUrl, IReadOnlyDictionary<string, string>? headers,
        Action<string> log, Action<long>? onProgress, Func<bool> stillWanted,
        CancellationToken cancel, bool waitForComplete = false)
    {
        var final = Path.Combine(directory, $"{cacheKey}.{Container}");

        if (IsCached(final))
        {
            log($"fetch: already have {cacheKey}.{Container}; playing it straight away");
            return Task.FromResult<string?>(final);
        }

        if (waitForComplete)
            log("fetch: late-join seek requested — waiting for the full file so the seek lands cleanly");

        var mine = new Lazy<FetchHandle>(
            () => FetchAsync(ffmpegPath, directory, cacheKey, final, videoUrl, audioUrl,
                             headers, log, onProgress, stillWanted, cancel),
            LazyThreadSafetyMode.ExecutionAndPublication);

        var holder = InFlight.GetOrAdd(cacheKey, mine);

        if (!ReferenceEquals(holder, mine))
            log($"fetch: {cacheKey} is already being fetched; waiting for that one rather than "
                + "starting a second copy");

        return waitForComplete ? holder.Value.Complete : holder.Value.Playable;
    }

    public static Task<string?> EnsureAudioAsync(
        string directory, string cacheKey, string audioUrl, string? extension,
        IReadOnlyDictionary<string, string>? headers,
        Action<string> log, Action<long>? onProgress, Func<bool> stillWanted,
        CancellationToken cancel)
    {
        var ext = SafeExtension(extension);
        var final = Path.Combine(directory, $"{cacheKey}.{ext}");

        if (IsCached(final))
        {
            log($"fetch: already have {cacheKey}.{ext}; playing it straight away");
            return Task.FromResult<string?>(final);
        }

        var mine = new Lazy<FetchHandle>(
            () =>
            {
                var task = FetchAudioAsync(final, audioUrl, headers, log, onProgress, stillWanted,
                                           cacheKey, cancel);
                return new FetchHandle(task, task);
            },
            LazyThreadSafetyMode.ExecutionAndPublication);

        var holder = InFlight.GetOrAdd(cacheKey + ".audio", mine);

        if (!ReferenceEquals(holder, mine))
            log($"fetch: {cacheKey} is already being fetched; waiting for that one rather than "
                + "starting a second copy");

        return holder.Value.Complete;
    }

    private static string SafeExtension(string? reported)
    {
        if (string.IsNullOrWhiteSpace(reported)) return "m4a";

        var safe = new StringBuilder(8);
        foreach (var c in reported)
        {
            if (safe.Length >= 8) break;
            if (char.IsLetterOrDigit(c)) safe.Append(char.ToLowerInvariant(c));
        }

        return safe.Length > 0 ? safe.ToString() : "m4a";
    }

    private static async Task<string?> FetchAudioAsync(
        string final, string audioUrl, IReadOnlyDictionary<string, string>? headers,
        Action<string> log, Action<long>? onProgress, Func<bool> stillWanted,
        string cacheKey, CancellationToken cancel)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(final)!);
        }
        catch (Exception ex)
        {
            log("fetch: could not make a place for the track: " + ex.Message);
            return null;
        }

        var clock = Stopwatch.StartNew();
        var fetched = 0L;
        var reported = 0L;

        void Bump(long n)
        {
            var done = Interlocked.Add(ref fetched, n);
            if (onProgress is null) return;
            if (done - Interlocked.Read(ref reported) < 1024 * 1024) return;
            Interlocked.Exchange(ref reported, done);
            onProgress(done);
        }

        MarkIncomplete(final);

        try
        {
            log($"fetch: downloading {MediaResolver.Redact(audioUrl)} as a track, "
                + $"capped at {RateCapBytesPerSecond / (1024 * 1024)} MB/s");

            var pacer = new Pacer();
            var ok = await DownloadTrackAsync(audioUrl, headers, final, Bump, pacer,
                                              stillWanted, log, cancel).ConfigureAwait(false);

            if (!ok)
            {
                log("fetch: the track could not be downloaded");
                DiscardIncomplete(final);
                return null;
            }

            var size = 0L;
            try { size = new FileInfo(final).Length; } catch { }

            if (size < PlausibleBytes)
            {
                log($"fetch: the track came back as {size} bytes — treating that as a failure");
                DiscardIncomplete(final);
                return null;
            }

            if (!MarkComplete(final))
                log("fetch: the track is playable but could not be marked complete, so it will "
                    + "be fetched again next time");

            log($"fetch: {size / 1024} KB in {clock.Elapsed.TotalSeconds:F1}s "
                + $"({size / 1024.0 / Math.Max(0.001, clock.Elapsed.TotalSeconds):F0} KB/s) "
                + $"— saved as {Path.GetFileName(final)}");

            return final;
        }
        catch (OperationCanceledException)
        {
            log($"fetch: abandoned after {clock.Elapsed.TotalSeconds:F0}s — "
                + "nothing wants it any more");
            DiscardIncomplete(final);
            return null;
        }

        catch (PermanentMediaException)
        {
            DiscardIncomplete(final);
            throw;
        }
        catch (Exception ex)
        {
            log("fetch: the track could not be downloaded: " + Scrub(ex.Message));
            DiscardIncomplete(final);
            return null;
        }
        finally
        {
            InFlight.TryRemove(cacheKey + ".audio", out _);
        }
    }

    private static void DiscardIncomplete(string mediaPath)
    {
        try
        {
            if (!File.Exists(mediaPath)) { TryDelete(IncompleteMarker(mediaPath)); return; }

            File.Delete(mediaPath);
            TryDelete(IncompleteMarker(mediaPath));
        }
        catch {  }
    }

    private static FetchHandle FetchAsync(
        string ffmpegPath, string directory, string cacheKey, string final,
        string videoUrl, string? audioUrl, IReadOnlyDictionary<string, string>? headers,
        Action<string> log, Action<long>? onProgress, Func<bool> stillWanted,
        CancellationToken cancel)
    {

        var playable = new TaskCompletionSource<string?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var complete = new TaskCompletionSource<string?>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        _ = Task.Run(
            () => FetchCoreAsync(ffmpegPath, directory, cacheKey, final, videoUrl, audioUrl,
                                 headers, log, onProgress, stillWanted, playable, complete, cancel),
            CancellationToken.None);

        return new FetchHandle(playable.Task, complete.Task);
    }

    private static async Task FetchCoreAsync(
        string ffmpegPath, string directory, string cacheKey, string final,
        string videoUrl, string? audioUrl, IReadOnlyDictionary<string, string>? headers,
        Action<string> log, Action<long>? onProgress, Func<bool> stillWanted,
        TaskCompletionSource<string?> playable, TaskCompletionSource<string?> complete,
        CancellationToken cancel)
    {

        var audioTrack = Path.Combine(directory, $"{cacheKey}.part.audio");
        var hasAudioTrack = audioUrl is { Length: > 0 }
            && !string.Equals(audioUrl, videoUrl, StringComparison.Ordinal);
        var handedOutPart = false;

        try
        {
            try
            {
                Directory.CreateDirectory(directory);
            }
            catch (Exception ex)
            {
                log("fetch: could not make a place for the video: " + ex.Message);
                return;
            }

            MarkIncomplete(final);
            try { if (File.Exists(final)) File.Delete(final); } catch { }

            var clock = Stopwatch.StartNew();
            var fetched = 0L;
            var reported = 0L;

            void Bump(long n)
            {
                var done = Interlocked.Add(ref fetched, n);
                if (onProgress is null) return;

                if (done - Interlocked.Read(ref reported) < 1024 * 1024) return;
                Interlocked.Exchange(ref reported, done);
                onProgress(done);
            }

            var pacer = new Pacer();

            log($"fetch: downloading {MediaResolver.Redact(videoUrl)}"
                + (hasAudioTrack ? " + its soundtrack" : " (no separate soundtrack)")
                + $", capped at {RateCapBytesPerSecond / (1024 * 1024)} MB/s to leave the "
                + "connection usable");

            try
            {
                if (hasAudioTrack
                    && !await DownloadTrackAsync(audioUrl!, headers, audioTrack, Bump, pacer,
                                                 stillWanted, log, cancel).ConfigureAwait(false))
                {
                    log("fetch: the soundtrack could not be downloaded");
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                log($"fetch: abandoned after {clock.Elapsed.TotalSeconds:F0}s — "
                    + "nothing wants it any more");
                return;
            }
            catch (Exception ex)
            {
                log("fetch: the soundtrack could not be downloaded: " + Scrub(ex.Message));
                return;
            }

            var args = new List<string>
            {
                "-hide_banner",
                "-loglevel", "error",

                "-nostdin",
                "-y",
                "-i", "pipe:0",
            };

            if (hasAudioTrack)
            {
                args.Add("-i");
                args.Add(audioTrack);
            }

            args.Add("-map");
            args.Add("0:v:0");
            args.Add("-map");
            args.Add(hasAudioTrack ? "1:a:0" : "0:a?");

            args.Add("-c");
            args.Add("copy");
            args.Add(final);

            int code;
            string stderr;

            try
            {
                var psi = new ProcessStartInfo(ffmpegPath)
                {
                    UseShellExecute = false,

                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,

                    RedirectStandardInput = true,
                    WorkingDirectory = Path.GetDirectoryName(ffmpegPath) ?? string.Empty,
                };
                foreach (var a in args) psi.ArgumentList.Add(a);

                using var proc = Process.Start(psi);
                if (proc is null)
                {
                    log("fetch: ffmpeg did not start");
                    return;
                }

                var errTask = proc.StandardError.ReadToEndAsync();
                var outTask = proc.StandardOutput.ReadToEndAsync();

                long videoBytes = 0;
                var feed = DownloadTrackToStreamAsync(
                    videoUrl, headers, proc.StandardInput.BaseStream,
                    n => { Interlocked.Add(ref videoBytes, n); Bump(n); },
                    pacer, stillWanted, log, cancel);

                var announce = AnnouncePlayableAsync(
                    final, playable, feed, () => Volatile.Read(ref videoBytes), log, cancel);

                bool pumped;

                try
                {
                    pumped = await feed.ConfigureAwait(false);

                    try { proc.StandardInput.Close(); } catch { }

                    await proc.WaitForExitAsync(cancel).ConfigureAwait(false);

                    code = proc.ExitCode;
                    stderr = await errTask.ConfigureAwait(false);
                    _ = await outTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {

                    try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                    try { proc.WaitForExit(2000); } catch { }

                    log($"fetch: abandoned after {clock.Elapsed.TotalSeconds:F0}s — "
                        + "nothing wants it any more");
                    return;
                }
                finally
                {
                    handedOutPart = playable.Task.IsCompleted;
                    await announce.ConfigureAwait(false);
                }

                if (!pumped)
                {
                    log("fetch: the video track could not be downloaded");
                    return;
                }
            }
            catch (Exception ex)
            {
                log("fetch: the video could not be muxed: " + Scrub(ex.Message));
                return;
            }

            foreach (var raw in stderr.Split('\n'))
            {
                var line = raw.Trim();

                if (line.Length > 0) log("fetch ffmpeg: " + Scrub(line));
            }

            var size = 0L;
            try { size = new FileInfo(final).Length; } catch { }

            if (code != 0 || size < PlausibleBytes)
            {
                log($"fetch: ffmpeg exited {code} after {clock.Elapsed.TotalSeconds:F1}s with "
                    + $"{size} bytes — treating that as a failure");
                return;
            }

            var pulled = Interlocked.Read(ref fetched);
            log($"fetch: {pulled / (1024 * 1024)} MB in {clock.Elapsed.TotalSeconds:F1}s "
                + $"({pulled / 1024.0 / Math.Max(0.001, clock.Elapsed.TotalSeconds):F0} KB/s)");

            if (MarkComplete(final))
                log($"fetch: saved as {cacheKey}.{Container}");
            else
                log("fetch: finished and playable, but could not be marked complete, so it "
                    + "will be fetched again next time");

            playable.TrySetResult(final);
            complete.TrySetResult(final);
        }
        catch (Exception ex)
        {
            log("fetch: unexpected failure: " + Scrub(ex.Message));
        }
        finally
        {

            playable.TrySetResult(null);
            complete.TrySetResult(null);

            InFlight.TryRemove(cacheKey, out _);

            TryDelete(audioTrack);

            if (!handedOutPart && playable.Task.Result is null) DiscardIncomplete(final);
        }
    }

    private static async Task AnnouncePlayableAsync(
        string media, TaskCompletionSource<string?> playable, Task feed,
        Func<long> videoBytesWritten, Action<string> log, CancellationToken cancel)
    {
        while (!playable.Task.IsCompleted)
        {
            long size = 0;
            try { size = new FileInfo(media).Length; } catch { }

            if (videoBytesWritten() >= PlayableBytes && size >= PlayableBytes)
            {
                if (playable.TrySetResult(media))
                    log($"fetch: {size / (1024 * 1024)} MB muxed and playable — starting now, "
                        + "the rest keeps downloading behind it");

                return;
            }

            if (feed.IsCompleted) return;

            try { await Task.Delay(250, cancel).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    private static async Task<bool> DownloadTrackAsync(
        string url, IReadOnlyDictionary<string, string>? headers, string dest,
        Action<long>? bump, Pacer pacer, Func<bool> stillWanted, Action<string> log,
        CancellationToken cancel)
    {
        var total = await TotalLengthAsync(url, headers, log, cancel).ConfigureAwait(false);
        if (total <= 0) return false;

        using var handle = File.OpenHandle(
            dest, FileMode.Create, FileAccess.Write, FileShare.None, FileOptions.None, total);

        var chunks = (int)((total + ChunkBytes - 1) / ChunkBytes);
        var next = -1;
        var failed = 0;

        async Task WorkerAsync()
        {
            while (true)
            {

                var index = Interlocked.Increment(ref next);
                if (index >= chunks || Volatile.Read(ref failed) != 0) return;

                cancel.ThrowIfCancellationRequested();
                if (!stillWanted())
                    throw new OperationCanceledException("nothing wants this video any more");

                var from = (long)index * ChunkBytes;
                var to = Math.Min(from + ChunkBytes, total) - 1;

                var bytes = await GetRangeAsync(url, headers, from, to, cancel)
                                .ConfigureAwait(false);
                if (bytes is null)
                {
                    Interlocked.Exchange(ref failed, 1);
                    return;
                }

                await RandomAccess.WriteAsync(handle, bytes, from, cancel).ConfigureAwait(false);
                bump?.Invoke(bytes.Length);

                await pacer.WaitTurnAsync(bytes.Length, cancel).ConfigureAwait(false);
            }
        }

        var workers = new Task[Math.Min(ChunkParallelism, chunks)];
        for (var i = 0; i < workers.Length; i++) workers[i] = WorkerAsync();
        await Task.WhenAll(workers).ConfigureAwait(false);

        return Volatile.Read(ref failed) == 0;
    }

    private static async Task<bool> DownloadTrackToStreamAsync(
        string url, IReadOnlyDictionary<string, string>? headers, Stream dest,
        Action<long>? bump, Pacer pacer, Func<bool> stillWanted, Action<string> log,
        CancellationToken cancel)
    {
        var total = await TotalLengthAsync(url, headers, log, cancel).ConfigureAwait(false);
        if (total <= 0) return false;

        var chunks = (int)((total + ChunkBytes - 1) / ChunkBytes);

        for (var start = 0; start < chunks; start += ChunkParallelism)
        {
            cancel.ThrowIfCancellationRequested();
            if (!stillWanted())
                throw new OperationCanceledException("nothing wants this video any more");

            var batch = Math.Min(ChunkParallelism, chunks - start);
            var pending = new Task<byte[]?>[batch];

            for (var i = 0; i < batch; i++)
            {
                var index = start + i;
                var from = (long)index * ChunkBytes;
                var to = Math.Min(from + ChunkBytes, total) - 1;
                pending[i] = GetRangeAsync(url, headers, from, to, cancel);
            }

            for (var i = 0; i < batch; i++)
            {
                var bytes = await pending[i].ConfigureAwait(false);
                if (bytes is null) return false;

                await dest.WriteAsync(bytes, cancel).ConfigureAwait(false);
                bump?.Invoke(bytes.Length);
                await dest.FlushAsync(cancel).ConfigureAwait(false);
                await pacer.WaitTurnAsync(bytes.Length, cancel).ConfigureAwait(false);
            }
        }

        return true;
    }

    private static readonly TimeSpan FirstByteCeiling = TimeSpan.FromSeconds(20);

    private static readonly int[] FirstByteBackoffMs = { 250, 500, 750, 1000, 1500, 2000, 3000, 4000, 5000 };

    private static async Task<long> TotalLengthAsync(
        string url, IReadOnlyDictionary<string, string>? headers, Action<string> log,
        CancellationToken cancel)
    {
        var clock = Stopwatch.StartNew();

        for (var attempt = 0; ; attempt++)
        {
            var (length, refused, permanent) = await TryTotalLengthAsync(url, headers, cancel)
                                                   .ConfigureAwait(false);

            if (length > 0)
            {
                if (attempt > 0)
                    log($"fetch: the URL settled after {clock.Elapsed.TotalSeconds:F1}s "
                                + $"and {attempt + 1} attempt(s)");

                return length;
            }

            if (permanent)
                throw new PermanentMediaException(
                    "that file is not there any more — the server says it is gone");

            if (!refused) return -1;

            if (attempt >= FirstByteBackoffMs.Length || clock.Elapsed >= FirstByteCeiling)
            {
                log($"fetch: the URL was still refusing us after "
                            + $"{clock.Elapsed.TotalSeconds:F1}s — giving this attempt up");
                return -1;
            }

            await Task.Delay(FirstByteBackoffMs[attempt], cancel).ConfigureAwait(false);
        }
    }

    private static async Task<(long Length, bool Refused, bool Permanent)> TryTotalLengthAsync(
        string url, IReadOnlyDictionary<string, string>? headers, CancellationToken cancel)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            ApplyHeaders(req, headers);
            req.Headers.Range = new RangeHeaderValue(0, 0);

            using var res = await Http
                .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancel)
                .ConfigureAwait(false);

            if (!res.IsSuccessStatusCode)
                return (-1,
                        res.StatusCode is System.Net.HttpStatusCode.Forbidden
                                        or System.Net.HttpStatusCode.Unauthorized
                                        or System.Net.HttpStatusCode.TooManyRequests
                                        or System.Net.HttpStatusCode.ServiceUnavailable
                                        or System.Net.HttpStatusCode.InternalServerError,
                        res.StatusCode is System.Net.HttpStatusCode.NotFound
                                        or System.Net.HttpStatusCode.Gone
                                        or System.Net.HttpStatusCode.UnavailableForLegalReasons);

            return (res.Content.Headers.ContentRange?.Length ?? -1, false, false);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { throw; }
        catch { return (-1, true, false); }
    }

    private static async Task<byte[]?> GetRangeAsync(
        string url, IReadOnlyDictionary<string, string>? headers,
        long from, long to, CancellationToken cancel)
    {
        var want = (int)(to - from + 1);

        for (var attempt = 1; attempt <= ChunkAttempts; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                ApplyHeaders(req, headers);
                req.Headers.Range = new RangeHeaderValue(from, to);

                using var res = await Http
                    .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancel)
                    .ConfigureAwait(false);

                if (res.IsSuccessStatusCode)
                {
                    var bytes = await res.Content.ReadAsByteArrayAsync(cancel)
                                        .ConfigureAwait(false);
                    if (bytes.Length == want) return bytes;
                }
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { throw; }
            catch
            {

            }

            if (attempt < ChunkAttempts)
                await Task.Delay(250 * attempt, cancel).ConfigureAwait(false);
        }

        return null;
    }

    private static void ApplyHeaders(
        HttpRequestMessage req, IReadOnlyDictionary<string, string>? headers)
    {
        if (headers is not { Count: > 0 }) return;

        foreach (var kv in headers)
            req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
    }

    internal static string Scrub(string message)
    {
        var words = message.Split(' ');
        for (var i = 0; i < words.Length; i++)
            if (words[i].StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || words[i].StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                words[i] = MediaResolver.Redact(words[i]);

        return string.Join(' ', words);
    }

    internal static void TryDelete(string? path)
    {
        if (path is null) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static int sweptThisSession;

    public static void TidyAtStartup(string directory, Action<string> log)
    {
        if (Interlocked.Exchange(ref sweptThisSession, 1) != 0) return;
        if (!Directory.Exists(directory)) return;

        SweepIncomplete(directory, log);
        SweepParts(directory, log);
        SweepLegacy(directory, log);
        EnforceBudget(directory, log);
    }

    private static void SweepIncomplete(string directory, Action<string> log)
    {
        try
        {
            var swept = 0;
            long bytes = 0;
            var kept = 0;

            foreach (var mark in Directory.EnumerateFiles(directory, "*" + IncompleteSuffix))
            {

                if (!mark.EndsWith(IncompleteSuffix, StringComparison.OrdinalIgnoreCase)) continue;

                var media = mark[..^IncompleteSuffix.Length];

                try
                {
                    var size = 0L;
                    if (File.Exists(media))
                    {
                        size = new FileInfo(media).Length;
                        File.Delete(media);
                    }

                    File.Delete(mark);
                    swept++;
                    bytes += size;
                }
                catch
                {
                    kept++;
                }
            }

            if (swept > 0)
                log($"fetch: swept {swept} unfinished cache file(s) "
                    + $"({bytes / (1024 * 1024)} MB) left by an earlier session");

            if (kept > 0)
                log($"fetch: {kept} unfinished cache file(s) are still in use and were left "
                    + "marked, to be collected next time");
        }
        catch { }
    }

    private static void SweepLegacy(string directory, Action<string> log)
    {
        try
        {
            var swept = 0;
            long bytes = 0;

            foreach (var file in Directory.EnumerateFiles(directory, $"video-*.{Container}"))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (name.Length != "video-".Length + 32) continue;

                var hex = name.AsSpan("video-".Length);
                var allHex = true;
                foreach (var c in hex)
                    if (!Uri.IsHexDigit(c)) { allHex = false; break; }

                if (!allHex) continue;

                try
                {
                    var size = new FileInfo(file).Length;
                    File.Delete(file);
                    swept++;
                    bytes += size;
                }
                catch { }
            }

            if (swept > 0)
                log($"fetch: removed {swept} file(s) ({bytes / (1024 * 1024)} MB) left by the "
                    + "old randomly-named download scheme");
        }
        catch { }
    }

    public static void TidyAtShutdown(string directory, Action<string> log)
    {
        try
        {
            if (!Directory.Exists(directory)) return;
            SweepIncomplete(directory, log);
            SweepParts(directory, log);
        }
        catch { }
    }

    private static void SweepParts(string directory, Action<string> log)
    {

        try
        {
            var swept = 0;
            long bytes = 0;

            foreach (var file in Directory.EnumerateFiles(directory, "*.part.*"))
            {
                try
                {
                    var size = new FileInfo(file).Length;
                    File.Delete(file);
                    swept++;
                    bytes += size;
                }
                catch { }
            }

            if (swept > 0)
                log($"fetch: swept {swept} half-finished download(s) "
                    + $"({bytes / (1024 * 1024)} MB)");
        }
        catch { }
    }

    private static void EnforceBudget(string directory, Action<string> log)
    {
        try
        {
            var files = new List<FileInfo>();
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                try
                {
                    var info = new FileInfo(file);
                    if (info.Name.Contains(".part.", StringComparison.OrdinalIgnoreCase)) continue;
                    if (info.Name.EndsWith(IncompleteSuffix, StringComparison.OrdinalIgnoreCase))
                        continue;

                    files.Add(info);
                }
                catch { }
            }

            var total = 0L;
            foreach (var f in files) total += f.Length;
            if (total <= CacheBudgetBytes) return;

            files.Sort((a, b) => a.LastAccessTimeUtc.CompareTo(b.LastAccessTimeUtc));

            var freed = 0L;
            var dropped = 0;

            foreach (var f in files)
            {
                if (total - freed <= CacheBudgetBytes) break;

                try
                {
                    var size = f.Length;

                    f.Delete();
                    freed += size;
                    dropped++;
                }
                catch { }
            }

            if (dropped > 0)
                log($"fetch: cache was {total / (1024 * 1024)} MB over its "
                    + $"{CacheBudgetBytes / (1024 * 1024)} MB budget; dropped the "
                    + $"{dropped} least recently used ({freed / (1024 * 1024)} MB)");
        }
        catch { }
    }
}
