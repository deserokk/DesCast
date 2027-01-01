using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DesCast;

public enum DependencyKind
{

    YtDlp,

    JsRuntime,

    FFmpeg,

    LibVlc,
}

public enum DependencyState
{

    Missing,

    Downloading,

    Extracting,

    Updating,

    Ready,

    Failed,
}

public sealed class DependencyStatus
{
    public DependencyKind Kind { get; init; }
    public DependencyState State { get; init; }

    public string? Path { get; init; }

    public string? Version { get; init; }

    public long BytesDone { get; init; }

    public long BytesTotal { get; init; }

    public string? Reason { get; init; }

    public string Label => Kind switch
    {
        DependencyKind.YtDlp => "yt-dlp",
        DependencyKind.JsRuntime => "Deno",
        DependencyKind.FFmpeg => "ffmpeg",
        DependencyKind.LibVlc => "LibVLC",
        _ => Kind.ToString(),
    };

    public string Describe()
    {
        switch (State)
        {

            case DependencyState.Ready:
                return $"{Label}: ready{(Version is { Length: > 0 } v ? " " + v : string.Empty)}";

            case DependencyState.Downloading when BytesTotal > 0:
                return $"{Label}: downloading {Mb(BytesDone)} of {Mb(BytesTotal)} MB";

            case DependencyState.Downloading:
                return $"{Label}: downloading {Mb(BytesDone)} MB";

            case DependencyState.Extracting:
                return $"{Label}: unpacking";

            case DependencyState.Updating:
                return $"{Label}: updating itself";

            case DependencyState.Failed:
                return $"{Label}: failed — {Reason}";

            default:
                return $"{Label}: not installed";
        }
    }

    private static string Mb(long bytes) => (bytes / 1048576.0).ToString("0.0");
}

internal sealed class Dependencies : IDisposable
{

    private const string YtDlpExeUrl =
        "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe";

    private const string YtDlpSumsUrl =
        "https://github.com/yt-dlp/yt-dlp/releases/latest/download/SHA2-256SUMS";

    private const string YtDlpLatestPageUrl =
        "https://github.com/yt-dlp/yt-dlp/releases/latest";

    private const string YtDlpVersionFloor = "2026.11.23";

    private const string DenoZipUrl =
        "https://github.com/denoland/deno/releases/latest/download/deno-x86_64-pc-windows-msvc.zip";

    private const string DenoSumUrl =
        "https://github.com/denoland/deno/releases/latest/download/deno-x86_64-pc-windows-msvc.zip.sha256sum";

    private const string FfmpegZipUrl =
        "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl.zip";

    private const string LibVlcZipUrl =
        "https://download.videolan.org/pub/videolan/vlc/3.0.18/win64/vlc-3.0.18-win64.zip";

    private const string LibVlcZipSha256 =
        "b2ac916a3369f9f48fd6f6865c13aa0f8c6cfae06e9d2b6f923c11ce6f1f85a1";

    private const string LibVlcZipPrefix = "vlc-3.0.18/";

    private const string FfmpegSumsUrl =
        "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/checksums.sha256";

    private readonly string root;
    private readonly string ytDlpDir;
    private readonly string ytDlpExe;
    private readonly string denoDir;
    private readonly string denoExe;
    private readonly string denoCache;
    private readonly string ffmpegDir;
    private readonly string ffmpegExe;

    private readonly string libVlcDir;
    private readonly string libVlcDll;
    private readonly string ffprobeExe;
    private readonly string staging;

    public string LogPath { get; }

    private DependencyStatus[] statuses;

    public IReadOnlyList<DependencyStatus> Snapshot => Volatile.Read(ref statuses);

    private int gate;

    public bool Busy => Volatile.Read(ref gate) != 0;

    private int backgroundCheckStarted;
    private volatile bool probeCompleted;
    private volatile bool cachedAllReady;
    private volatile bool updateAvailable;
    private volatile bool hasFailed;
    private volatile string? installedYtDlpVersion;
    private volatile string? latestYtDlpVersion;

    public bool ProbeCompleted => probeCompleted;
    public bool CachedAllReady => cachedAllReady;
    public bool UpdateAvailable => updateAvailable;
    public bool HasFailed => hasFailed;
    public string? InstalledYtDlpVersion => installedYtDlpVersion;
    public string? LatestYtDlpVersion => latestYtDlpVersion;
    public bool NeedsAttention => probeCompleted && (!cachedAllReady || updateAvailable || hasFailed);

    private readonly CancellationTokenSource cts = new();

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.None,
        ConnectTimeout = TimeSpan.FromSeconds(30),
        ConnectCallback = ConnectIpv4FirstAsync,
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    private static async ValueTask<Stream> ConnectIpv4FirstAsync(
        SocketsHttpConnectionContext context, CancellationToken token)
    {
        var addrs = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, token).ConfigureAwait(false);
        Array.Sort(addrs, (a, b) =>
        {
            var ka = a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1;
            var kb = b.AddressFamily == AddressFamily.InterNetwork ? 0 : 1;
            return ka.CompareTo(kb);
        });

        Exception? last = null;
        foreach (var addr in addrs)
        {
            var sock = new Socket(addr.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true,
            };
            using var perAddr = CancellationTokenSource.CreateLinkedTokenSource(token);
            perAddr.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                await sock.ConnectAsync(addr, context.DnsEndPoint.Port, perAddr.Token).ConfigureAwait(false);
                return new NetworkStream(sock, ownsSocket: true);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                sock.Dispose();
                last = ex;
            }
            catch
            {
                sock.Dispose();
                throw;
            }
        }

        throw last ?? new HttpRequestException($"Could not connect to {context.DnsEndPoint.Host}.");
    }

    private static string FormatException(Exception ex)
        => ex.InnerException is { } inner
            ? $"{ex.GetType().Name}: {ex.Message} ({inner.GetType().Name}: {inner.Message})"
            : $"{ex.GetType().Name}: {ex.Message}";

    private const int MaxRedirects = 5;

    private static readonly TimeSpan BigDownloadBudget = TimeSpan.FromMinutes(45);

    private static readonly TimeSpan SmallRequestBudget = TimeSpan.FromSeconds(30);

    public string? JsRuntimeArgument
        => ResolvedPath(DependencyKind.JsRuntime, denoExe) is { Length: > 0 } p
            ? "deno:" + p
            : null;

    public string DenoCacheDirectory => denoCache;

    public string? YtDlpPath => ResolvedPath(DependencyKind.YtDlp, ytDlpExe);

    public string? FfmpegPath => ResolvedPath(DependencyKind.FFmpeg, ffmpegExe);

    private string? ResolvedPath(DependencyKind kind, string exePath)
    {
        if (Find(kind) is { State: DependencyState.Ready, Path: { Length: > 0 } p }) return p;

        try
        {
            return File.Exists(exePath) ? exePath : null;
        }
        catch
        {
            return null;
        }
    }

    public string FfprobePath => ffprobeExe;

    public string? LibVlcPath => File.Exists(libVlcDll) ? libVlcDir : null;

    public bool AllReady
        => YtDlpPath is not null
        && ResolvedPath(DependencyKind.JsRuntime, denoExe) is not null
        && FfmpegPath is not null
        && LibVlcPath is not null;

    private DependencyStatus? Find(DependencyKind kind)
    {
        foreach (var s in Volatile.Read(ref statuses))
            if (s.Kind == kind) return s;
        return null;
    }

    private volatile bool announceInChat;

    public Dependencies(DirectoryInfo configDirectory)
    {
        root = Path.Combine(configDirectory.FullName, "Dependencies");

        ytDlpDir = Path.Combine(root, "yt-dlp");
        ytDlpExe = Path.Combine(ytDlpDir, "yt-dlp.exe");

        denoDir = Path.Combine(root, "deno");
        denoExe = Path.Combine(denoDir, "deno.exe");

        denoCache = Path.Combine(root, "deno-cache");

        ffmpegDir = Path.Combine(root, "ffmpeg");
        ffmpegExe = Path.Combine(ffmpegDir, "ffmpeg.exe");
        ffprobeExe = Path.Combine(ffmpegDir, "ffprobe.exe");

        libVlcDir = Path.Combine(root, "libvlc");
        libVlcDll = Path.Combine(libVlcDir, "libvlc.dll");

        staging = Path.Combine(root, "staging");

        LogPath = Path.Combine(configDirectory.FullName, "dependencies.log");

        statuses = new[]
        {
            Blank(DependencyKind.YtDlp),
            Blank(DependencyKind.JsRuntime),
            Blank(DependencyKind.FFmpeg),
            Blank(DependencyKind.LibVlc),
        };
    }

    private static DependencyStatus Blank(DependencyKind kind)
        => new() { Kind = kind, State = DependencyState.Missing };

    public IReadOnlyList<string> Begin(bool announceInChat = false)
    {
        var lines = new List<string>(6);

        if (Busy)
        {
            if (announceInChat) this.announceInChat = true;

            foreach (var s in Snapshot) lines.Add("DesHome: " + s.Describe());
            lines.Add($"DesHome: still working. Details in {LogPath}");
            return lines;
        }

        this.announceInChat = announceInChat;
        Start(RunAsync);
        lines.Add("DesHome: checking the four external tools — yt-dlp, Deno, ffmpeg and LibVLC.");
        lines.Add($"DesHome: results will be printed here and written to {LogPath}");
        return lines;
    }

    public void EnsureBackgroundCheck()
    {
        if (Interlocked.CompareExchange(ref backgroundCheckStarted, 1, 0) != 0) return;
        _ = Task.Run(BackgroundProbeAsync);
    }

    private async Task BackgroundProbeAsync()
    {
        var token = cts.Token;
        try
        {
            if (Busy) return;

            var hasYt = File.Exists(ytDlpExe);
            var hasDeno = File.Exists(denoExe);
            var hasFfmpeg = File.Exists(ffmpegExe);
            var hasVlc = File.Exists(libVlcDll);

            string? localVersion = null;
            if (hasYt)
            {
                localVersion = await ReadVersionAsync(ytDlpExe, "--version", token).ConfigureAwait(false);
                if (localVersion is null)
                    hasYt = false;
            }

            if (!Busy)
            {
                if (hasYt && Find(DependencyKind.YtDlp)?.State == DependencyState.Missing)
                    Set(DependencyKind.YtDlp, DependencyState.Ready, path: ytDlpExe, version: localVersion);
                if (hasDeno && Find(DependencyKind.JsRuntime)?.State == DependencyState.Missing)
                    Set(DependencyKind.JsRuntime, DependencyState.Ready, path: denoExe);
                if (hasFfmpeg && Find(DependencyKind.FFmpeg)?.State == DependencyState.Missing)
                    Set(DependencyKind.FFmpeg, DependencyState.Ready, path: ffmpegExe);
                if (hasVlc && Find(DependencyKind.LibVlc)?.State == DependencyState.Missing)
                    Set(DependencyKind.LibVlc, DependencyState.Ready, path: libVlcDir);

                installedYtDlpVersion = localVersion;
                if (localVersion is not null)
                    RecomputeUpdateAvailable(localVersion, latestYtDlpVersion);
                cachedAllReady = hasYt && hasDeno && hasFfmpeg && hasVlc;
                probeCompleted = true;
            }

            if (hasYt && localVersion is not null && !Busy)
            {
                var latest = await FetchLatestYtDlpTagAsync(token).ConfigureAwait(false);
                if (latest is { Length: > 0 })
                {
                    latestYtDlpVersion = latest;
                    RecomputeUpdateAvailable(installedYtDlpVersion ?? localVersion, latest);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {

        }
        catch (Exception ex)
        {
            Plugin.Log.Debug($"DesCast: background dependency check skipped: {ex.Message}");
        }
    }

    private static async Task<string?> FetchLatestYtDlpTagAsync(CancellationToken token)
    {
        var uri = new Uri(YtDlpLatestPageUrl);
        if (!AllowedHost(uri)) return null;

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(10));

        using var request = new HttpRequestMessage(HttpMethod.Head, uri);
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("DesCast", "1"));

        using var response = await Http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token)
            .ConfigureAwait(false);

        var code = (int)response.StatusCode;
        if (code is >= 300 and < 400 && response.Headers.Location is { } loc)
        {
            var target = loc.IsAbsoluteUri ? loc : new Uri(uri, loc);
            const string marker = "/releases/tag/";
            var path = target.AbsolutePath;
            var idx = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                var rest = path[(idx + marker.Length)..];
                var slash = rest.IndexOf('/');
                var tag = (slash >= 0 ? rest[..slash] : rest).Trim();
                if (LooksLikeYtDlpDateVersion(tag))
                    return tag;
            }
        }

        return null;
    }

    private void RecomputeUpdateAvailable(string? local, string? latest)
    {
        if (string.IsNullOrWhiteSpace(local))
        {
            updateAvailable = false;
            return;
        }

        var trimmedLocal = local.Trim();
        if (BelowFloor(trimmedLocal))
        {
            updateAvailable = true;
            return;
        }

        if (latest is { Length: > 0 }
            && LooksLikeYtDlpDateVersion(latest)
            && LooksLikeYtDlpDateVersion(trimmedLocal))
        {
            updateAvailable = string.CompareOrdinal(latest.Trim(), trimmedLocal) > 0;
            return;
        }

        updateAvailable = false;
    }

    private static bool LooksLikeYtDlpDateVersion(string s)
    {
        var t = s.Trim();
        return t.Length >= 10
            && char.IsDigit(t[0]) && char.IsDigit(t[1]) && char.IsDigit(t[2]) && char.IsDigit(t[3])
            && t[4] == '.'
            && char.IsDigit(t[5]) && char.IsDigit(t[6])
            && t[7] == '.'
            && char.IsDigit(t[8]) && char.IsDigit(t[9]);
    }

    private async Task SelfUpdateAsync()
    {
        var token = cts.Token;
        var ours = Find(DependencyKind.YtDlp);

        if (ours is null || !File.Exists(ytDlpExe)) return;
        if (ours.State is not (DependencyState.Ready or DependencyState.Updating)) return;

        Set(DependencyKind.YtDlp, DependencyState.Updating, path: ytDlpExe, version: ours.Version);

        var (code, output) = await RunToolAsync(ytDlpExe, new[] { "-U" }, TimeSpan.FromMinutes(5), token)
            .ConfigureAwait(false);

        if (code != 0)
        {
            Append($"yt-dlp -U did not succeed (exit {code}).");
            Append(Indent(output));
        }
        else
        {
            Append("yt-dlp -U: " + FirstLine(output));
        }

        var version = await ReadVersionAsync(ytDlpExe, "--version", token).ConfigureAwait(false);

        if (BelowFloor(version))
        {
            Fail(DependencyKind.YtDlp,
                $"DesHome's own yt-dlp is {version ?? "unreadable"} and could not update itself "
                + $"to {YtDlpVersionFloor} or newer. YouTube will list videos and then refuse to "
                + "play them. Check your connection and type /deshome deps again.");
            return;
        }

        Set(DependencyKind.YtDlp, DependencyState.Ready, path: ytDlpExe, version: version);
        installedYtDlpVersion = version;
        RecomputeUpdateAvailable(version, latestYtDlpVersion);
    }

    private void Start(Func<Task> work)
    {
        if (Interlocked.CompareExchange(ref gate, 1, 0) != 0) return;
        _ = Task.Run(work).ContinueWith(_ => Volatile.Write(ref gate, 0), TaskScheduler.Default);
    }

    private async Task RunAsync()
    {
        var token = cts.Token;
        var log = new StringBuilder();
        log.Append("DesHome dependency report  ")
           .Append(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"))
           .Append(Environment.NewLine)
           .Append("Install root: ").Append(root).Append(Environment.NewLine)
           .Append(Environment.NewLine);
        report = log;

        try
        {
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(staging);

            SweepStaging();

            await EnsureYtDlpAsync(token).ConfigureAwait(false);
            await EnsureJsRuntimeAsync(token).ConfigureAwait(false);
            await EnsureFfmpegAsync(token).ConfigureAwait(false);
            await EnsureLibVlcAsync(token).ConfigureAwait(false);

            await SelfUpdateAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {

            return;
        }
        catch (Exception ex)
        {
            Append("The acquisition pass itself failed: " + ex.Message);
            Plugin.Log.Error(ex, "DesCast: dependency acquisition failed.");
        }

        probeCompleted = true;
        WriteReport();
        if (announceInChat) await AnnounceAsync().ConfigureAwait(false);
    }

    private async Task EnsureYtDlpAsync(CancellationToken token)
    {

        if (File.Exists(ytDlpExe))
        {
            var ours = await ReadVersionAsync(ytDlpExe, "--version", token).ConfigureAwait(false);
            if (ours is not null)
            {
                if (BelowFloor(ours))
                {
                    Set(DependencyKind.YtDlp, DependencyState.Updating, path: ytDlpExe, version: ours);
                    Append($"yt-dlp.exe: ours, {ours}, below the {YtDlpVersionFloor} floor — "
                           + "SelfUpdateAsync will raise it.");
                }
                else
                {
                    Set(DependencyKind.YtDlp, DependencyState.Ready, path: ytDlpExe, version: ours);
                    installedYtDlpVersion = ours;
                    RecomputeUpdateAvailable(ours, latestYtDlpVersion);
                    Append($"yt-dlp.exe: ours, {ours} at {ytDlpExe}");
                }
                return;
            }
            Append($"yt-dlp.exe exists at {ytDlpExe} but would not report a version; refetching.");
        }

        try
        {
            Directory.CreateDirectory(ytDlpDir);

            var sums = await FetchSumsAsync(YtDlpSumsUrl, token).ConfigureAwait(false);
            var expected = Lookup(sums, "yt-dlp.exe");

            var got = await DownloadAsync(DependencyKind.YtDlp, YtDlpExeUrl, "yt-dlp.exe",
                BigDownloadBudget, token).ConfigureAwait(false);

            Set(DependencyKind.YtDlp, DependencyState.Extracting);

            if (expected is null)
            {

                TryDelete(got);
                Fail(DependencyKind.YtDlp,
                    "yt-dlp's published checksum list no longer mentions yt-dlp.exe, so the "
                    + "download could not be verified and was discarded. Nothing was installed.");
                return;
            }

            var actual = Sha256Of(got);
            if (!Matches(expected, actual))
            {
                TryDelete(got);
                Append($"yt-dlp.exe checksum mismatch. expected {expected} got {actual}");
                Fail(DependencyKind.YtDlp,
                    "the downloaded yt-dlp did not match the checksum GitHub published for it. "
                    + "That is almost always an interrupted download — type /deshome deps to "
                    + "try again.");
                return;
            }

            if (!PlaceFile(got, ytDlpExe, DependencyKind.YtDlp, 1_000_000)) return;

            var version = await ReadVersionAsync(ytDlpExe, "--version", token).ConfigureAwait(false);

            if (BelowFloor(version))
            {
                Fail(DependencyKind.YtDlp,
                    $"the yt-dlp GitHub served is {version ?? "unreadable"}, older than the "
                    + $"{YtDlpVersionFloor} DesHome needs. Nothing here can fix that — please "
                    + "report it.");
                return;
            }

            Set(DependencyKind.YtDlp, DependencyState.Ready, path: ytDlpExe, version: version);
            installedYtDlpVersion = version;
            RecomputeUpdateAvailable(version, latestYtDlpVersion);
            Append($"yt-dlp installed: {version} at {ytDlpExe}");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Append("yt-dlp: " + FormatException(ex));
            Fail(DependencyKind.YtDlp, Humanise(ex, "yt-dlp"));
        }
    }

    private static bool BelowFloor(string? version)
        => version is null
           || string.CompareOrdinal(version.Trim(), YtDlpVersionFloor) < 0;

    private async Task EnsureJsRuntimeAsync(CancellationToken token)
    {
        if (await InstalledAsync(DependencyKind.JsRuntime, denoExe, "deno.exe", "--version", token)
                .ConfigureAwait(false))
        {

            TryCreate(denoCache);
            return;
        }

        try
        {
            Directory.CreateDirectory(denoDir);
            Directory.CreateDirectory(denoCache);

            var sums = await FetchSumsAsync(DenoSumUrl, token).ConfigureAwait(false);

            var expected = Lookup(sums, "deno-x86_64-pc-windows-msvc.zip") ?? Sole(sums);

            var zip = await DownloadAsync(DependencyKind.JsRuntime, DenoZipUrl, "deno.zip",
                BigDownloadBudget, token).ConfigureAwait(false);

            Set(DependencyKind.JsRuntime, DependencyState.Extracting);

            var actual = Sha256Of(zip);
            if (!Matches(expected, actual))
            {
                TryDelete(zip);
                Append($"deno zip checksum mismatch. expected {expected ?? "(none published)"} got {actual}");
                Fail(DependencyKind.JsRuntime,
                    "the Deno download did not match its published checksum and was discarded. "
                    + "Type /deshome deps to try again.");
                return;
            }

            if (!ExtractOne(zip, "deno.exe", denoExe, DependencyKind.JsRuntime, 4_000_000)) return;
            TryDelete(zip);

            var version = await ReadVersionAsync(denoExe, "--version", token).ConfigureAwait(false);
            Set(DependencyKind.JsRuntime, DependencyState.Ready, path: denoExe, version: version);
            Append($"Deno installed: {version} at {denoExe}");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Fail(DependencyKind.JsRuntime, Humanise(ex, "Deno"));
            Append("Deno: " + FormatException(ex));
        }
    }

    private async Task EnsureFfmpegAsync(CancellationToken token)
    {
        if (await InstalledAsync(DependencyKind.FFmpeg, ffmpegExe, "ffmpeg.exe", "-version", token)
                .ConfigureAwait(false))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(ffmpegDir);

            var sums = await FetchSumsAsync(FfmpegSumsUrl, token).ConfigureAwait(false);
            var expected = Lookup(sums, "ffmpeg-master-latest-win64-gpl.zip");

            var zip = await DownloadAsync(DependencyKind.FFmpeg, FfmpegZipUrl, "ffmpeg.zip",
                BigDownloadBudget, token).ConfigureAwait(false);

            Set(DependencyKind.FFmpeg, DependencyState.Extracting);

            var actual = Sha256Of(zip);
            if (!Matches(expected, actual))
            {
                TryDelete(zip);
                Append($"ffmpeg zip checksum mismatch. expected {expected ?? "(not listed)"} got {actual}");
                Fail(DependencyKind.FFmpeg,
                    "the ffmpeg download did not match the checksum its publisher listed, so it "
                    + "was discarded. A 200 MB download is easy to interrupt — type /deshome "
                    + "deps to try again.");
                return;
            }

            if (!ExtractOne(zip, "ffmpeg.exe", ffmpegExe, DependencyKind.FFmpeg, 4_000_000)) return;
            ExtractOne(zip, "ffprobe.exe", ffprobeExe, DependencyKind.FFmpeg, 4_000_000);
            TryDelete(zip);

            var version = await ReadVersionAsync(ffmpegExe, "-version", token).ConfigureAwait(false);
            Set(DependencyKind.FFmpeg, DependencyState.Ready, path: ffmpegExe, version: version);
            Append($"ffmpeg installed: {version} at {ffmpegExe}");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Fail(DependencyKind.FFmpeg, Humanise(ex, "ffmpeg"));
            Append("ffmpeg: " + FormatException(ex));
        }
    }

    private async Task EnsureLibVlcAsync(CancellationToken token)
    {

        if (File.Exists(libVlcDll) && Directory.Exists(Path.Combine(libVlcDir, "plugins")))
        {
            Set(DependencyKind.LibVlc, DependencyState.Ready, path: libVlcDir, version: "3.0.18");
            return;
        }

        try
        {
            Directory.CreateDirectory(libVlcDir);

            var zip = await DownloadAsync(DependencyKind.LibVlc, LibVlcZipUrl, "libvlc.zip",
                BigDownloadBudget, token).ConfigureAwait(false);

            Set(DependencyKind.LibVlc, DependencyState.Extracting);

            var actual = Sha256Of(zip);
            if (!Matches(LibVlcZipSha256, actual))
            {
                TryDelete(zip);
                Append($"LibVLC zip checksum mismatch. expected {LibVlcZipSha256} got {actual}");
                Fail(DependencyKind.LibVlc,
                    "the LibVLC download did not match its published checksum, so it was "
                    + "discarded. A 76 MB download is easy to interrupt — type /deshome deps "
                    + "to try again.");
                return;
            }

            if (!ExtractTree(zip, DependencyKind.LibVlc)) return;
            TryDelete(zip);

            Set(DependencyKind.LibVlc, DependencyState.Ready, path: libVlcDir, version: "3.0.18");
            Append($"LibVLC installed at {libVlcDir}");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Fail(DependencyKind.LibVlc, Humanise(ex, "LibVLC"));
            Append("LibVLC: " + FormatException(ex));
        }
    }

    private bool ExtractTree(string zip, DependencyKind kind)
    {
        try
        {
            using var archive = ZipFile.OpenRead(zip);

            var full = Path.GetFullPath(libVlcDir);
            var wrote = 0;

            foreach (var e in archive.Entries)
            {
                if (e.Length == 0 && e.Name.Length == 0) continue;
                if (!e.FullName.StartsWith(LibVlcZipPrefix, StringComparison.OrdinalIgnoreCase))
                    continue;

                var rel = e.FullName.Substring(LibVlcZipPrefix.Length);
                if (rel.Length == 0) continue;

                var keep = rel.Equals("libvlc.dll", StringComparison.OrdinalIgnoreCase)
                           || rel.Equals("libvlccore.dll", StringComparison.OrdinalIgnoreCase)

                           || rel.Equals("COPYING.txt", StringComparison.OrdinalIgnoreCase)
                           || rel.StartsWith("plugins/", StringComparison.OrdinalIgnoreCase);

                if (!keep) continue;

                var destination = Path.GetFullPath(Path.Combine(libVlcDir, rel));

                if (!destination.StartsWith(full + Path.DirectorySeparatorChar,
                        StringComparison.OrdinalIgnoreCase))
                {
                    Append($"LibVLC: refusing an archive entry that points outside our folder: {e.FullName}");
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                e.ExtractToFile(destination, overwrite: true);
                wrote++;
            }

            if (new FileInfo(libVlcDll).Length < 100_000)
            {
                Fail(kind, "the LibVLC that was unpacked was far too small to be real, so it "
                           + "was discarded. Type /deshome deps to try again.");
                return false;
            }

            Append($"LibVLC: unpacked {wrote} files into {libVlcDir}");
            return true;
        }
        catch (Exception ex)
        {
            Fail(kind, Humanise(ex, "LibVLC"));
            Append("LibVLC extract: " + ex.Message);
            return false;
        }
    }

    private async Task<bool> InstalledAsync(
        DependencyKind kind, string ourPath, string exeName, string versionArg,
        CancellationToken token)
    {
        if (!File.Exists(ourPath)) return false;

        var version = await ReadVersionAsync(ourPath, versionArg, token).ConfigureAwait(false);
        if (version is not null)
        {
            Set(kind, DependencyState.Ready, path: ourPath, version: version);
            Append($"{exeName}: {version} at {ourPath}");
            return true;
        }

        Append($"{exeName} exists at {ourPath} but would not report a version; refetching.");
        return false;
    }

    private async Task<string?> ReadVersionAsync(string exe, string arg, CancellationToken token)
    {
        var (code, output) = await RunToolAsync(exe, new[] { arg }, TimeSpan.FromSeconds(15), token)
            .ConfigureAwait(false);

        if (code != 0 && output.Length == 0) return null;
        var line = FirstLine(output);
        return line.Length == 0 ? null : line;
    }

    private static async Task<(int Code, string Output)> RunToolAsync(
        string exe, IReadOnlyList<string> args, TimeSpan budget, CancellationToken token)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(exe) ?? string.Empty,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var budgeted = CancellationTokenSource.CreateLinkedTokenSource(token);
        budgeted.CancelAfter(budget);

        try
        {
            using var proc = Process.Start(psi);
            if (proc is null) return (-1, string.Empty);

            var stdout = proc.StandardOutput.ReadToEndAsync();
            var stderr = proc.StandardError.ReadToEndAsync();

            try
            {
                await proc.WaitForExitAsync(budgeted.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {

                TryKill(proc);
                return (-2, "timed out");
            }

            var text = (await stdout.ConfigureAwait(false)) + (await stderr.ConfigureAwait(false));
            return (proc.ExitCode, text);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }

    private static void TryKill(Process proc)
    {
        try
        {
            if (!proc.HasExited) proc.Kill(entireProcessTree: true);
        }
        catch
        {

        }
    }

    private static bool AllowedHost(Uri uri)
    {
        if (!string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)) return false;

        var host = uri.Host;
        return host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
               || host.Equals("codeload.github.com", StringComparison.OrdinalIgnoreCase)
               || host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase)
               || host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase)

               || host.Equals("download.videolan.org", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<HttpResponseMessage> OpenAsync(string url, CancellationToken token)
    {
        var uri = new Uri(url);
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            if (!AllowedHost(uri))
                throw new InvalidOperationException(
                    $"refusing a redirect to {uri.Host}, which is not a GitHub download host");

            var request = new HttpRequestMessage(HttpMethod.Get, uri);

            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("DesCast", "1"));

            var response = await Http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);

            var code = (int)response.StatusCode;
            if (code is >= 300 and < 400 && response.Headers.Location is { } next)
            {
                response.Dispose();
                uri = next.IsAbsoluteUri ? next : new Uri(uri, next);
                continue;
            }

            response.EnsureSuccessStatusCode();
            return response;
        }

        throw new InvalidOperationException("too many redirects");
    }

    private async Task<string> DownloadAsync(
        DependencyKind kind, string url, string name, TimeSpan budget, CancellationToken token)
    {
        Directory.CreateDirectory(staging);
        var temp = Path.Combine(staging, $"{name}.{Guid.NewGuid():N}.part");

        using var budgeted = CancellationTokenSource.CreateLinkedTokenSource(token);
        budgeted.CancelAfter(budget);

        using var response = await OpenAsync(url, budgeted.Token).ConfigureAwait(false);
        var total = response.Content.Headers.ContentLength ?? 0;

        Set(kind, DependencyState.Downloading, done: 0, total: total);

        await using (var body = await response.Content.ReadAsStreamAsync(budgeted.Token)
                         .ConfigureAwait(false))
        await using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write,
                         FileShare.None, 1 << 16, useAsync: true))
        {
            var buffer = new byte[1 << 16];
            long done = 0;
            var lastReport = 0L;

            while (true)
            {
                var read = await body.ReadAsync(buffer, budgeted.Token).ConfigureAwait(false);
                if (read == 0) break;
                await file.WriteAsync(buffer.AsMemory(0, read), budgeted.Token).ConfigureAwait(false);
                done += read;

                if (done - lastReport < 512 * 1024) continue;
                lastReport = done;
                Set(kind, DependencyState.Downloading, done: done, total: total);
            }

            Set(kind, DependencyState.Downloading, done: done, total: total);
        }

        return temp;
    }

    private static async Task<Dictionary<string, string>> FetchSumsAsync(
        string url, CancellationToken token)
    {
        using var budgeted = CancellationTokenSource.CreateLinkedTokenSource(token);
        budgeted.CancelAfter(SmallRequestBudget);

        using var response = await OpenAsync(url, budgeted.Token).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(budgeted.Token).ConfigureAwait(false);

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;

            if (line.StartsWith("Hash", StringComparison.OrdinalIgnoreCase)
                && line.Contains(':', StringComparison.Ordinal))
            {
                var value = line[(line.IndexOf(':', StringComparison.Ordinal) + 1)..].Trim();
                if (IsHex64(value)) map[string.Empty] = value.ToLowerInvariant();
                continue;
            }

            var space = line.IndexOf(' ', StringComparison.Ordinal);
            if (space < 0) continue;

            var digest = line[..space];
            if (!IsHex64(digest)) continue;

            var file = line[(space + 1)..].TrimStart(' ', '*');
            if (file.Length == 0) continue;
            map[file] = digest.ToLowerInvariant();
        }

        return map;
    }

    private static string? Lookup(Dictionary<string, string> sums, string name)
        => sums.TryGetValue(name, out var hash) ? hash : null;

    private static string? Sole(Dictionary<string, string> sums)
        => sums.Count == 1 && sums.TryGetValue(string.Empty, out var only) ? only : null;

    private static bool IsHex64(string s)
    {
        if (s.Length != 64) return false;
        foreach (var c in s) if (!Uri.IsHexDigit(c)) return false;
        return true;
    }

    private static string Sha256Of(string file)
    {
        try
        {
            using var stream = File.OpenRead(file);
            var bytes = SHA256.HashData(stream);
            var sb = new StringBuilder(64);
            foreach (var b in bytes) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }
        catch
        {
            return string.Empty;
        }
    }

    private static bool Matches(string? expected, string actual)
        => expected is { Length: 64 }
           && actual.Length == 64
           && string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase);

    private bool ExtractOne(string zip, string entryName, string destination,
        DependencyKind kind, long minimumBytes)
    {
        try
        {
            using var archive = ZipFile.OpenRead(zip);

            ZipArchiveEntry? found = null;
            foreach (var e in archive.Entries)
            {
                if (!e.Name.Equals(entryName, StringComparison.OrdinalIgnoreCase)) continue;
                if (found is null || e.Length > found.Length) found = e;
            }

            if (found is null)
            {
                Fail(kind, $"{entryName} was not inside the archive that was downloaded, so "
                           + "nothing was installed. Type /deshome deps to try again.");
                return false;
            }

            if (found.Length < minimumBytes)
            {

                Fail(kind, $"the {entryName} inside the download was far too small to be real, "
                           + "so it was discarded. Type /deshome deps to try again.");
                return false;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            var temp = destination + ".new";
            TryDelete(temp);
            found.ExtractToFile(temp, overwrite: true);

            return PlaceFile(temp, destination, kind, minimumBytes);
        }
        catch (Exception ex)
        {
            Fail(kind, Humanise(ex, entryName));
            Append($"{entryName}: {ex.Message}");
            return false;
        }
    }

    private bool PlaceFile(string temp, string destination, DependencyKind kind, long minimumBytes)
    {
        try
        {
            var staged = new FileInfo(temp);
            if (!staged.Exists || staged.Length < minimumBytes)
            {
                TryDelete(temp);
                Fail(kind, "the download finished but was too small to be the real file, so it "
                           + "was discarded. Type /deshome deps to try again.");
                return false;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Move(temp, destination, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var existing = new FileInfo(destination);
            if (existing.Exists && existing.Length >= minimumBytes)
            {
                Append($"{Path.GetFileName(destination)} is in use, so the copy already there "
                       + "was kept. That copy is fine; the update will land next time.");
                TryDelete(temp);
                return true;
            }

            TryDelete(temp);
            Fail(kind,
                $"{Path.GetFileName(destination)} could not be written because another program "
                + "is holding it — usually a second FFXIV client, or one that crashed. Close it "
                + "and type /deshome deps again.");
            return false;
        }
    }

    private void SweepStaging()
    {
        try
        {
            foreach (var f in Directory.GetFiles(staging, "*.part")) TryDelete(f);
        }
        catch
        {

        }
    }

    private static void TryCreate(string path)
    {
        try { Directory.CreateDirectory(path); } catch { }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private void Set(DependencyKind kind, DependencyState state, string? path = null,
        string? version = null, long done = 0, long total = 0,
        string? reason = null)
    {
        var current = Volatile.Read(ref statuses);
        var next = new DependencyStatus[current.Length];

        for (var i = 0; i < current.Length; i++)
        {
            if (current[i].Kind != kind)
            {
                next[i] = current[i];
                continue;
            }

            next[i] = new DependencyStatus
            {
                Kind = kind,
                State = state,

                Path = path ?? current[i].Path,
                Version = version ?? current[i].Version,
                BytesDone = done,
                BytesTotal = total,
                Reason = reason,

            };
        }

        Volatile.Write(ref statuses, next);

        var allReady = true;
        var anyFailed = false;
        for (var i = 0; i < next.Length; i++)
        {
            if (next[i].State != DependencyState.Ready) allReady = false;
            if (next[i].State == DependencyState.Failed) anyFailed = true;
        }
        cachedAllReady = allReady;
        hasFailed = anyFailed;
    }

    private void Fail(DependencyKind kind, string reason)
    {
        Set(kind, DependencyState.Failed, reason: reason);
        Append($"FAILED {kind}: {reason}");
    }

    private StringBuilder? report;

    private void Append(string line)
    {
        var sb = report;
        if (sb is null) return;
        lock (sb) sb.Append(line).Append(Environment.NewLine);
    }

    private static string Indent(string text)
    {
        if (text.Length == 0) return string.Empty;
        var sb = new StringBuilder();
        foreach (var line in text.Replace("\r", string.Empty).Split('\n'))
            sb.Append("    ").Append(line).Append(Environment.NewLine);
        return sb.ToString().TrimEnd();
    }

    private static string FirstLine(string text)
    {
        if (text.Length == 0) return string.Empty;
        var cut = text.IndexOfAny(new[] { '\r', '\n' });
        return (cut < 0 ? text : text[..cut]).Trim();
    }

    private static string Humanise(Exception ex, string what) => ex switch
    {
        HttpRequestException =>
            $"{what} could not be downloaded — the download server was unreachable. Check your internet "
            + "connection and type /deshome deps again.",

        TaskCanceledException or TimeoutException =>
            $"the {what} download took too long and was stopped. Type /deshome deps to try again.",

        UnauthorizedAccessException =>
            $"Windows refused to write {what} into the DesHome folder. Antivirus is the usual "
            + "reason; allow the folder and type /deshome deps again.",

        IOException io when io.Message.Contains("disk", StringComparison.OrdinalIgnoreCase)
                            || io.Message.Contains("space", StringComparison.OrdinalIgnoreCase) =>
            $"there was not enough disk space for {what}. Free about 500 MB and type "
            + "/deshome deps again.",

        InvalidDataException =>
            $"the {what} download was not a valid archive and was discarded. Type /deshome deps "
            + "to try again.",

        _ => $"{what} could not be installed. The log file has the details.",
    };

    private void WriteReport()
    {
        var sb = report;
        if (sb is null) return;

        try
        {
            var text = new StringBuilder();
            lock (sb) text.Append(sb);

            text.Append(Environment.NewLine).Append("Summary").Append(Environment.NewLine);
            foreach (var s in Snapshot)
            {
                text.Append("  ").Append(s.Describe());
                if (s.Path is { Length: > 0 } p) text.Append("  [").Append(p).Append(']');
                text.Append(Environment.NewLine);
            }

            using var file = new StreamWriter(
                new FileStream(LogPath, FileMode.Create, FileAccess.Write, FileShare.Read),
                Encoding.UTF8);

            file.Write(LogScrub.Clean(text.ToString()));
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning($"DesCast: could not write the dependency log: {ex.Message}");
        }
    }

    private async Task AnnounceAsync()
    {
        var lines = new List<string>(5);
        var bad = 0;

        foreach (var s in Snapshot)
        {
            if (s.State == DependencyState.Failed) bad++;
        }

        if (bad == 0)
        {
            lines.Add("DesHome: all four external components are ready. "
                      + string.Join(", ", Describe(Snapshot)));
        }
        else
        {
            foreach (var s in Snapshot)
                if (s.State != DependencyState.Ready) lines.Add("DesHome: " + s.Describe());
        }

        lines.Add($"DesHome: full report in {LogPath}");

        try
        {
            await Plugin.Framework.RunOnFrameworkThread(() =>
            {
                foreach (var line in lines) Plugin.Chat.Print(line);
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {

            Plugin.Log.Debug($"DesCast: could not print the dependency summary: {ex.Message}");
        }
    }

    private static IEnumerable<string> Describe(IReadOnlyList<DependencyStatus> all)
    {
        foreach (var s in all)
            yield return s.Version is { Length: > 0 } v ? $"{s.Label} {FirstLine(v)}" : s.Label;
    }

    public void Dispose()
    {
        try { cts.Cancel(); } catch { }
        cts.Dispose();
    }
}
