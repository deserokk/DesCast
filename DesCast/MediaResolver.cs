using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace DesCast;

public enum MediaShape
{

    Timelined,

    Live,
}

public sealed class MediaItem
{

    public string Id { get; init; } = string.Empty;

    public string PageUrl { get; init; } = string.Empty;

    public string Title { get; init; } = string.Empty;

    public int? DurationSeconds { get; init; }

    public MediaShape Shape { get; init; }

    public bool IsDirectLink { get; init; }
}

public sealed class MediaListing
{

    public string? PlaylistTitle { get; init; }

    public IReadOnlyList<MediaItem> Items { get; init; } = Array.Empty<MediaItem>();

    public int TotalSeconds { get; init; }

    public bool CanBeScheduled => TotalSeconds > 0 && Items.All(i => i.Shape == MediaShape.Timelined);
}

public sealed class StoryboardSpec
{
    public int CellWidth { get; init; }
    public int CellHeight { get; init; }
    public int Rows { get; init; }
    public int Columns { get; init; }
    public double CellIntervalSeconds { get; init; }
    public IReadOnlyList<(string Url, double StartSec, double DurationSec)> Sheets { get; init; }
        = Array.Empty<(string, double, double)>();
    public IReadOnlyDictionary<string, string> Headers { get; init; }
        = new Dictionary<string, string>();
}

public sealed class ResolvedStream
{

    public string? VideoUrl { get; init; }

    public string? AudioUrl { get; init; }

    public string? AudioExt { get; init; }

    public int Width { get; init; }

    public int Height { get; init; }

    public double Fps { get; init; }

    public bool IsLive { get; init; }

    public StoryboardSpec? Storyboard { get; init; }

    public IReadOnlyDictionary<string, string> Headers { get; init; }
        = new Dictionary<string, string>();

    public DateTimeOffset? ExpiresAt { get; init; }

    public bool NeedsRenewalBefore(DateTimeOffset when) =>
        IsLive && ExpiresAt is { } exp && when >= exp - TimeSpan.FromMinutes(10);
}

public sealed class ResolveFailure
{
    public string Message { get; init; } = string.Empty;

    public bool IsLocal { get; init; }

    public bool Permanent { get; init; }
}

internal sealed class MediaResolver
{
    private readonly Dependencies deps;
    private readonly Configuration? config;

    private static readonly SemaphoreSlim YtDlpGate = new(1, 1);

    private static readonly ConcurrentDictionary<string, MediaItem> KnownItems = new(StringComparer.Ordinal);

    private static readonly ConcurrentDictionary<string, Lazy<Task<(MediaItem? Item, ResolvedStream? Stream, ResolveFailure? Failure)>>>
        InFlightResolves = new(StringComparer.Ordinal);

    internal static MediaItem? TryGetKnownItem(string id)
        => !string.IsNullOrEmpty(id) && KnownItems.TryGetValue(id, out var item) ? item : null;

    private static void RememberItem(MediaItem item)
    {
        if (item.Id.Length == 0) return;
        if (KnownItems.Count >= 512) KnownItems.Clear();
        KnownItems[item.Id] = item;
    }

    internal static string? TryExtractYouTubeId(string url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return null;

        var host = uri.Host.ToLowerInvariant();
        string? candidate = null;
        if (host is "youtu.be")
        {
            var path = uri.AbsolutePath.Trim('/');
            var slash = path.IndexOf('/');
            candidate = slash >= 0 ? path[..slash] : path;
        }
        else if (host is "youtube.com" or "www.youtube.com" or "m.youtube.com" or "music.youtube.com")
        {
            var v = System.Web.HttpUtility.ParseQueryString(uri.Query)["v"];
            if (!string.IsNullOrEmpty(v))
            {
                candidate = v;
            }
            else
            {
                var trimmed = uri.AbsolutePath.Trim('/');
                foreach (var prefix in new[] { "shorts/", "embed/", "live/" })
                {
                    if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        var rest = trimmed[prefix.Length..];
                        var slash = rest.IndexOf('/');
                        candidate = slash >= 0 ? rest[..slash] : rest;
                        break;
                    }
                }
            }
        }

        if (string.IsNullOrEmpty(candidate) || candidate.Length != 11) return null;
        for (var i = 0; i < candidate.Length; i++)
        {
            var c = candidate[i];
            if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c is '-' or '_'))
                return null;
        }
        return candidate;
    }

    internal static bool LooksLikePlaylistOnlyUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return false;

        return uri.AbsolutePath.StartsWith("/playlist", StringComparison.OrdinalIgnoreCase)
            || (uri.Query.Contains("list=", StringComparison.OrdinalIgnoreCase) && TryExtractYouTubeId(url) is null);
    }

    private static readonly TimeSpan ResolveBudget = TimeSpan.FromSeconds(90);

    private static readonly TimeSpan ListingBudget = TimeSpan.FromSeconds(60);

    private readonly Action<string>? log;

    public MediaResolver(Dependencies deps, Action<string>? log = null, Configuration? config = null)
    {
        this.deps = deps;
        this.log = log;
        this.config = config;
    }

    public async Task<(MediaListing? Listing, ResolveFailure? Failure)> ProbeAsync(
        string url, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(url))
            return (null, Local("Nothing to play — paste a link first."));

        if (LooksLikeDirectMedia(url))
        {
            var direct = new MediaItem
            {
                Id = url,
                PageUrl = url,
                Title = GuessTitleFromUrl(url),
                DurationSeconds = null,
                Shape = MediaShape.Live,
                IsDirectLink = true,
            };
            return (new MediaListing { Items = new[] { direct }, TotalSeconds = 0 }, null);
        }

        var exe = deps.YtDlpPath;
        if (exe is null)
            return (null, Local("The YouTube tools are not installed yet. Type /deshome deps."));

        var args = new List<string>
        {
            "--dump-single-json",
            "--flat-playlist",

        };
        AppendCommonArgs(args, out var cookieFail);
        if (cookieFail is not null) return (null, cookieFail);
        args.Add(url);

        var (code, stdout, stderr) = await RunAsync(exe, args, ListingBudget, token).ConfigureAwait(false);
        if (code == -2) return (null, Local("Looking up that link took too long. Try again."));
        if (code != 0) return (null, Interpret(stdout + "\n" + stderr));

        try
        {
            return (Parse(JObject.Parse(FirstJsonObject(stdout))), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {

            return (null, new ResolveFailure
            {
                Message = "That link could not be read as a video or a playlist.",
                IsLocal = false,
            });
        }
    }

    public async Task<(ResolvedStream? Stream, ResolveFailure? Failure)> ResolveAsync(
        MediaItem item, bool wantVideo, CancellationToken token)
    {
        if (item.IsDirectLink)
        {

            return (new ResolvedStream
            {
                VideoUrl = wantVideo ? item.Id : null,
                AudioUrl = item.Id,

                AudioExt = ExtensionOf(item.Id),
                IsLive = false,
                ExpiresAt = null,
            }, null);
        }

        var exe = deps.YtDlpPath;
        if (exe is null)
            return (null, Local("The YouTube tools are not installed yet. Type /deshome deps."));

        var args = new List<string>
        {
            "--dump-single-json",
            "--no-playlist",

            "-f", wantVideo ? VideoSelector : AudioSelector,
        };
        AppendCommonArgs(args, out var cookieFail);
        if (cookieFail is not null) return (null, cookieFail);
        args.Add(item.PageUrl.Length > 0 ? item.PageUrl : item.Id);

        var (code, stdout, stderr) = await RunAsync(exe, args, ResolveBudget, token).ConfigureAwait(false);
        if (code == -2) return (null, Local("That video took too long to open. Try again."));
        if (code != 0) return (null, Interpret(stdout + "\n" + stderr));

        try
        {
            return (ParseStream(JObject.Parse(FirstJsonObject(stdout)), wantVideo), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (null, new ResolveFailure
            {
                Message = "That video resolved to something unplayable.",
                IsLocal = false,
            });
        }
    }

    public Task<(MediaItem? Item, ResolvedStream? Stream, ResolveFailure? Failure)> ProbeAndResolveAsync(
        string url, bool wantVideo, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(url))
            return Task.FromResult<(MediaItem?, ResolvedStream?, ResolveFailure?)>(
                (null, null, Local("Nothing to play — paste a link first.")));

        if (LooksLikeDirectMedia(url))
        {
            var direct = new MediaItem
            {
                Id = url,
                PageUrl = url,
                Title = GuessTitleFromUrl(url),
                DurationSeconds = null,
                Shape = MediaShape.Live,
                IsDirectLink = true,
            };
            var stream = new ResolvedStream
            {
                VideoUrl = wantVideo ? url : null,
                AudioUrl = url,
                AudioExt = ExtensionOf(url),
                IsLive = false,
                ExpiresAt = null,
            };
            return Task.FromResult<(MediaItem?, ResolvedStream?, ResolveFailure?)>((direct, stream, null));
        }

        var key = $"{(wantVideo ? "v" : "a")}|{url}";
        var mine = new Lazy<Task<(MediaItem? Item, ResolvedStream? Stream, ResolveFailure? Failure)>>(
            () => ProbeAndResolveCoreAsync(key, url, wantVideo, token),
            LazyThreadSafetyMode.ExecutionAndPublication);

        var holder = InFlightResolves.GetOrAdd(key, mine);
        return holder.Value;
    }

    private async Task<(MediaItem? Item, ResolvedStream? Stream, ResolveFailure? Failure)> ProbeAndResolveCoreAsync(
        string key, string url, bool wantVideo, CancellationToken token)
    {
        try
        {
            if (LooksLikePlaylistOnlyUrl(url))
            {
                var (listing, probeFail) = await ProbeAsync(url, token).ConfigureAwait(false);
                if (probeFail is not null) return (null, null, probeFail);
                if (listing is null || listing.Items.Count == 0)
                    return (null, null, Gone("That link held nothing playable."));

                var first = listing.Items[0];
                RememberItem(first);
                var (stream, resolveFail) = await ResolveAsync(first, wantVideo, token).ConfigureAwait(false);
                if (resolveFail is not null || stream is null) return (null, null, resolveFail);
                return (first, stream, null);
            }

            var exe = deps.YtDlpPath;
            if (exe is null)
                return (null, null, Local("The YouTube tools are not installed yet. Type /deshome deps."));

            var args = new List<string>
            {
                "--dump-single-json",
                "--no-playlist",
                "-f", wantVideo ? VideoSelector : AudioSelector,
            };
            AppendCommonArgs(args, out var cookieFail);
            if (cookieFail is not null) return (null, null, cookieFail);
            args.Add(url);

            var (code, stdout, stderr) = await RunAsync(exe, args, ResolveBudget, token).ConfigureAwait(false);
            if (code == -2) return (null, null, Local("That video took too long to open. Try again."));
            if (code != 0) return (null, null, Interpret(stdout + "\n" + stderr));

            try
            {
                var root = JObject.Parse(FirstJsonObject(stdout));
                var node = root;
                if (root["entries"] is JArray entries)
                {
                    var firstNode = entries.OfType<JObject>().FirstOrDefault();
                    if (firstNode is null)
                        return (null, null, Gone("That link held nothing playable."));
                    node = firstNode;
                }

                var item = ItemFrom(node, fallbackPageUrl: url);
                var stream = ParseStream(node, wantVideo);
                if (item.Id.Length == 0 && stream.VideoUrl is null && stream.AudioUrl is null)
                    return (null, null, Gone("That link held nothing playable."));

                RememberItem(item);
                return (item, stream, null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return (null, null, new ResolveFailure
                {
                    Message = "That video resolved to something unplayable.",
                    IsLocal = false,
                });
            }
        }
        finally
        {
            InFlightResolves.TryRemove(key, out _);
        }
    }

    private const string VideoSelector =
        "bestvideo[height<=?1080][vcodec^=avc1]+bestaudio[ext=m4a]/"
        + "bestvideo[height<=?1080]+bestaudio/best[height<=?1080]/best";

    private const string AudioSelector = "bestaudio[ext=m4a]/bestaudio/best";

    internal async Task<(bool Ok, string Message)> TestYouTubeAuthAsync(CancellationToken token)
    {
        var exe = deps.YtDlpPath;
        if (exe is null)
            return (false, "Media tools are not installed yet.");

        var args = new List<string>
        {
            "--dump-single-json",
            "--no-playlist",
            "-f", "bestaudio/best",
        };
        AppendCommonArgs(args, out var cookieFail);
        if (cookieFail is not null)
            return (false, cookieFail.Message);
        args.Add("https://www.youtube.com/watch?v=dQw4w9WgXcQ");

        var (code, stdout, stderr) = await RunAsync(exe, args, TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
        if (code == -2) return (false, "Timed out checking YouTube sign-in.");
        if (code != 0) return (false, Interpret(stdout + "\n" + stderr).Message);
        return (true, "YouTube sign-in check passed.");
    }

    private void AppendCommonArgs(List<string> args, out ResolveFailure? cookieFailure)
    {
        cookieFailure = null;

        var runtime = deps.JsRuntimeArgument;
        if (!string.IsNullOrEmpty(runtime)) { args.Add("--js-runtimes"); args.Add(runtime); }

        if (deps.FfmpegPath is { Length: > 0 } ffmpegPath
            && Path.GetDirectoryName(ffmpegPath) is { Length: > 0 } ffmpegDir)
        {
            args.Add("--ffmpeg-location");
            args.Add(ffmpegDir);
        }

        var mode = config?.YouTubeAuthMode ?? YouTubeCookieMode.Off;
        switch (mode)
        {
            case YouTubeCookieMode.Firefox:
                args.Add("--cookies-from-browser");
                args.Add("firefox");
                break;
            case YouTubeCookieMode.Chrome:
                args.Add("--cookies-from-browser");
                args.Add("chrome");
                break;
            case YouTubeCookieMode.Edge:
                args.Add("--cookies-from-browser");
                args.Add("edge");
                break;
            case YouTubeCookieMode.Brave:
                args.Add("--cookies-from-browser");
                args.Add("brave");
                break;
            case YouTubeCookieMode.CookiesFile:
                var path = (config?.YouTubeCookiesPath ?? string.Empty).Trim().Trim('"');
                if (path.Length == 0 || !File.Exists(path))
                {
                    cookieFailure = Local("YouTube cookies.txt file not found — check the path in Settings -> General.");
                    return;
                }
                args.Add("--cookies");
                args.Add(path);
                break;
            default:
                args.Add("--no-cookies");
                break;
        }

        args.Add("--no-progress");

    }

    private async Task<(int Code, string Output, string Error)> RunAsync(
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

        psi.Environment["DENO_DIR"] = deps.DenoCacheDirectory;

        using var budgeted = CancellationTokenSource.CreateLinkedTokenSource(token);
        budgeted.CancelAfter(budget);

        await YtDlpGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var proc = Process.Start(psi);
            if (proc is null) return (-1, string.Empty, "could not start");

            var stdout = proc.StandardOutput.ReadToEndAsync();
            var stderr = proc.StandardError.ReadToEndAsync();

            try
            {
                await proc.WaitForExitAsync(budgeted.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {

                TryKill(proc);

                if (token.IsCancellationRequested) throw;

                return (-2, string.Empty, "timed out");
            }

            var o = await stdout.ConfigureAwait(false);
            var e = await stderr.ConfigureAwait(false);
            Report(e);
            return (proc.ExitCode, o, e);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (-1, string.Empty, ex.Message);
        }
        finally
        {
            YtDlpGate.Release();
        }
    }

    private const int MaxLoggedStderrLines = 24;

    private void Report(string stderr)
    {
        if (log is null || string.IsNullOrWhiteSpace(stderr)) return;

        var shown = 0;
        foreach (var raw in stderr.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;

            if (shown++ >= MaxLoggedStderrLines)
            {
                log("yt-dlp: (further lines suppressed)");
                return;
            }

            log("yt-dlp: " + Scrub(line));
        }
    }

    internal static string Scrub(string message)
    {
        var words = message.Split(' ');
        for (var i = 0; i < words.Length; i++)
        {
            var w = words[i].TrimStart('"', '\'', '(', '[');
            if (w.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || w.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                words[i] = Redact(w.TrimEnd('"', '\'', ')', ']', ',', '.'));
        }

        return string.Join(' ', words);
    }

    private static void TryKill(Process proc)
    {
        try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); }
        catch {  }
    }

    private static MediaListing Parse(JObject root)
    {
        var entries = root["entries"] as JArray;

        if (entries is null)
        {
            var single = ItemFrom(root);
            RememberItem(single);
            return new MediaListing
            {
                Items = new[] { single },
                TotalSeconds = single.DurationSeconds ?? 0,
            };
        }

        var items = new List<MediaItem>(entries.Count);
        foreach (var e in entries.OfType<JObject>())
        {

            var item = ItemFrom(e);
            if (item.Id.Length == 0) continue;
            RememberItem(item);
            items.Add(item);
        }

        var total = 0;
        var schedulable = items.Count > 0;
        foreach (var i in items)
        {
            if (i.Shape != MediaShape.Timelined || i.DurationSeconds is not { } d || d <= 0)
            {
                schedulable = false;
                break;
            }

            total += d;
        }

        return new MediaListing
        {
            PlaylistTitle = root.Value<string>("title"),
            Items = items,
            TotalSeconds = schedulable ? total : 0,
        };
    }

    private static MediaItem ItemFrom(JObject o, string? fallbackPageUrl = null)
    {
        var id = o.Value<string>("id") ?? string.Empty;

        var live = o.Value<bool?>("is_live") ?? false;
        var wasLive = o.Value<bool?>("was_live") ?? false;

        var duration = o.Value<double?>("duration");
        var seconds = duration is { } d && d > 0 ? (int)Math.Round(d) : (int?)null;

        var shape = live && seconds is null ? MediaShape.Live : MediaShape.Timelined;
        if (live) shape = MediaShape.Live;
        else if (wasLive && seconds is not null) shape = MediaShape.Timelined;

        var webpageUrl = o.Value<string>("webpage_url");
        var originalUrl = !string.IsNullOrEmpty(fallbackPageUrl)
            ? fallbackPageUrl
            : o.Value<string>("original_url");
        var pageUrl = webpageUrl;
        if (!string.IsNullOrEmpty(originalUrl)
            && (string.IsNullOrEmpty(webpageUrl)
                || originalUrl.StartsWith(webpageUrl.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase)))
        {
            pageUrl = originalUrl;
        }

        return new MediaItem
        {
            Id = id,
            PageUrl = pageUrl
                      ?? o.Value<string>("url")
                      ?? (id.Length > 0 ? "https://www.youtube.com/watch?v=" + id : string.Empty),
            Title = o.Value<string>("title") ?? "(untitled)",
            DurationSeconds = shape == MediaShape.Live ? null : seconds,
            Shape = shape,
        };
    }

    private static ResolvedStream ParseStream(JObject root, bool wantVideo)
    {
        var live = root.Value<bool?>("is_live") ?? false;

        string? video = null, audio = null, audioExt = null;
        var width = 0;
        var height = 0;
        var fps = 0.0;

        if (root["requested_formats"] is JArray chosen)
        {
            foreach (var f in chosen.OfType<JObject>())
            {
                var vcodec = f.Value<string>("vcodec");
                var acodec = f.Value<string>("acodec");
                var hasV = vcodec is not null && vcodec != "none";
                var hasA = acodec is not null && acodec != "none";

                if (hasV && video is null)
                {
                    video = f.Value<string>("url");
                    width = f.Value<int?>("width") ?? 0;
                    height = f.Value<int?>("height") ?? 0;
                    fps = f.Value<double?>("fps") ?? 0;
                }
                else if (hasA && audio is null)
                {
                    audio = f.Value<string>("url");
                    audioExt = f.Value<string>("ext");
                }
            }
        }
        else
        {
            var url = root.Value<string>("url");
            var vcodec = root.Value<string>("vcodec");
            var acodec = root.Value<string>("acodec");
            var videoExt = root.Value<string>("video_ext");
            var w = root.Value<int?>("width") ?? 0;
            var h = root.Value<int?>("height") ?? 0;

            var hasVideo = (vcodec is not null && vcodec != "none")
                || (vcodec is null && ((videoExt is not null && videoExt != "none")
                                       || w > 0 || h > 0
                                       || (wantVideo && acodec is null)));

            if (hasVideo && !string.IsNullOrEmpty(url))
            {
                video = url;
                width = w;
                height = h;
                fps = root.Value<double?>("fps") ?? 0;
            }

            if ((acodec is not null && acodec != "none")
                || (acodec is null && video is not null))
                audio = url;

            if (video is null && audio is null) audio = url;

            if (audio is not null) audioExt = root.Value<string>("ext");
        }

        if (!wantVideo) video = null;

        var headers = HeadersFrom(root);

        return new ResolvedStream
        {
            VideoUrl = video,
            AudioUrl = audio,
            AudioExt = audioExt,
            Width = width,
            Height = height,
            Fps = fps,
            IsLive = live,
            Storyboard = wantVideo && !live ? ParseStoryboard(root, headers) : null,
            ExpiresAt = ExpiryOf(video) ?? ExpiryOf(audio),
            Headers = headers,
        };
    }

    private static StoryboardSpec? ParseStoryboard(JObject root, IReadOnlyDictionary<string, string> headers)
    {
        if (root["formats"] is not JArray formats) return null;

        JObject? best = null;
        var bestW = -1;
        foreach (var token in formats)
        {
            if (token is not JObject f) continue;
            var ext = f.Value<string>("ext") ?? string.Empty;
            var fid = f.Value<string>("format_id") ?? string.Empty;
            if (!string.Equals(ext, "mhtml", StringComparison.OrdinalIgnoreCase)
                && !fid.StartsWith("sb", StringComparison.OrdinalIgnoreCase))
                continue;

            var w = f.Value<int?>("width") ?? 0;
            var h = f.Value<int?>("height") ?? 0;
            var rows = f.Value<int?>("rows") ?? 0;
            var cols = f.Value<int?>("columns") ?? 0;
            if (w <= 0 || h <= 0 || rows <= 0 || cols <= 0) continue;
            if (f["fragments"] is not JArray frags || frags.Count == 0) continue;

            var fitsCap = w <= 320;
            var bestFitsCap = bestW > 0 && bestW <= 320;
            if (best is null
                || (fitsCap && !bestFitsCap)
                || (fitsCap == bestFitsCap && w > bestW))
            {
                best = f;
                bestW = w;
            }
        }

        if (best is null || best["fragments"] is not JArray bestFrags) return null;

        var cellW = best.Value<int>("width");
        var cellH = best.Value<int>("height");
        var cellRows = best.Value<int>("rows");
        var cellCols = best.Value<int>("columns");
        var sheets = new List<(string Url, double StartSec, double DurationSec)>(bestFrags.Count);
        var startSec = 0.0;

        for (var i = 0; i < bestFrags.Count; i++)
        {
            if (bestFrags[i] is not JObject frag) continue;
            var url = frag.Value<string>("url") ?? string.Empty;
            var dur = frag.Value<double?>("duration") ?? 0.0;
            if (url.Length == 0 || dur <= 0.01) continue;
            sheets.Add((url, startSec, dur));
            startSec += dur;
        }

        if (sheets.Count == 0) return null;
        var interval = Math.Max(0.01, sheets[0].DurationSec / Math.Max(1, cellRows * cellCols));

        return new StoryboardSpec
        {
            CellWidth = cellW,
            CellHeight = cellH,
            Rows = cellRows,
            Columns = cellCols,
            CellIntervalSeconds = interval,
            Sheets = sheets,
            Headers = headers,
        };
    }

    private static IReadOnlyDictionary<string, string> HeadersFrom(JObject root)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        void Take(JToken? node)
        {
            if (result.Count > 0 || node is not JObject headers) return;
            foreach (var p in headers.Properties())
            {
                var v = p.Value.Type == JTokenType.String ? p.Value.Value<string>() : null;
                if (!string.IsNullOrEmpty(v)) result[p.Name] = v;
            }
        }

        if (root["requested_formats"] is JArray chosen)
            foreach (var f in chosen.OfType<JObject>()) Take(f["http_headers"]);

        Take(root["http_headers"]);
        return result;
    }

    private static DateTimeOffset? ExpiryOf(string? url)
    {
        if (string.IsNullOrEmpty(url)) return null;

        var q = url.IndexOf('?');
        if (q < 0) return null;

        foreach (var pair in url.AsSpan(q + 1).ToString().Split('&'))
        {

            if (!pair.StartsWith("expire=", StringComparison.Ordinal)
                && !pair.StartsWith("expires=", StringComparison.Ordinal)) continue;

            var value = pair[(pair.IndexOf('=') + 1)..];
            if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unix)
                && unix > 0)
                return DateTimeOffset.FromUnixTimeSeconds(unix);
        }

        return null;
    }

    private static string FirstJsonObject(string text)
    {
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start) throw new FormatException("no JSON object in output");
        return text[start..(end + 1)];
    }

    private static ResolveFailure Local(string message) => new() { Message = message, IsLocal = true };

    private static ResolveFailure Interpret(string output)
    {
        var lower = output.ToLowerInvariant();

        if (lower.Contains("deno") && (lower.Contains("not found") || lower.Contains("no such file")))
            return Local("The JavaScript runtime is missing. Type /deshome deps.");
        if (lower.Contains("unable to download") && lower.Contains("getaddrinfo"))
            return Local("No connection. Check your internet and try again.");

        if (lower.Contains("private video"))
            return Gone("That video is private.");
        if (lower.Contains("members-only") || lower.Contains("members only"))
            return Gone("That video is members-only, which we cannot play.");
        if (lower.Contains("age") && lower.Contains("confirm"))
            return Gone("That video is age-restricted, which we cannot play.");
        if (lower.Contains("video unavailable") || lower.Contains("has been removed"))
            return Gone("That video is unavailable or has been removed.");
        if (lower.Contains("not available in your country") || lower.Contains("blocked it in your country"))
            return Gone("That video is blocked in your region.");
        if (lower.Contains("is not a valid url") || lower.Contains("unsupported url"))
            return Gone("That does not look like a link we can play.");

        if ((lower.Contains("could not copy") && lower.Contains("cookie"))
            || lower.Contains("failed to decrypt with dpapi")
            || (lower.Contains("cookie") && (lower.Contains("permission denied")
                                             || lower.Contains("database is locked")
                                             || lower.Contains("could not find"))))
            return Local("Could not read browser cookies (Chrome/Edge/Brave often lock cookies while open on Windows). Try Firefox or a cookies.txt file in Settings.");

        if (lower.Contains("sign in to confirm") && lower.Contains("bot"))
            return Media("YouTube asked us to sign in. Try again in a minute, or enable optional YouTube Sign-In in Settings -> General.");
        if (lower.Contains("http error 403"))

            return Local("YouTube refused the download. The tools may be out of date — "
                         + "type /deshome deps to update.");

        return Media("That link could not be played.");
    }

    private static ResolveFailure Media(string message) => new() { Message = message, IsLocal = false };

    private static ResolveFailure Gone(string message) =>
        new() { Message = message, IsLocal = false, Permanent = true };

    private static bool LooksLikeDirectMedia(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;

        var host = uri.Host.ToLowerInvariant();
        var path = uri.AbsolutePath;

        if ((host is "archive.org" or "www.archive.org")
            && (path.StartsWith("/details/", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("/embed/", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("/stream/", StringComparison.OrdinalIgnoreCase)))
            return false;

        if ((host.EndsWith(".wikimedia.org", StringComparison.OrdinalIgnoreCase)
             || host.EndsWith(".wikipedia.org", StringComparison.OrdinalIgnoreCase))
            && path.StartsWith("/wiki/", StringComparison.OrdinalIgnoreCase))
            return false;

        if (host is "github.com" or "www.github.com"
            && path.Contains("/blob/", StringComparison.OrdinalIgnoreCase))
            return false;

        if (host is "dropbox.com" or "www.dropbox.com"
            && !uri.Query.Contains("dl=1", StringComparison.OrdinalIgnoreCase)
            && !uri.Query.Contains("raw=1", StringComparison.OrdinalIgnoreCase))
            return false;

        foreach (var ext in new[]
                 {
                     ".mp3", ".m4a", ".aac", ".flac", ".ogg", ".opus", ".wav",
                     ".mp4", ".webm", ".mkv", ".mov",
                 })
            if (path.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) return true;

        return false;
    }

    private static string GuessTitleFromUrl(string url)
    {
        try
        {
            var name = Path.GetFileNameWithoutExtension(new Uri(url).AbsolutePath);
            return string.IsNullOrWhiteSpace(name) ? "(direct link)" : Uri.UnescapeDataString(name);
        }
        catch
        {
            return "(direct link)";
        }
    }

    public static string Redact(string? url)
    {
        if (string.IsNullOrEmpty(url)) return "(none)";

        try
        {
            var u = new Uri(url);
            return u.Query.Length > 0 ? $"{u.Scheme}://{u.Host}{u.AbsolutePath}?(redacted)"
                                      : $"{u.Scheme}://{u.Host}{u.AbsolutePath}";
        }
        catch
        {
            return "(unparseable url)";
        }
    }

    private static string? ExtensionOf(string url)
    {
        try
        {
            var ext = System.IO.Path.GetExtension(new Uri(url).AbsolutePath);
            return ext.Length > 1 ? ext[1..] : null;
        }
        catch
        {
            return null;
        }
    }
}
