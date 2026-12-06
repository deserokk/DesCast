using System;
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

public sealed class ResolvedStream
{

    public string? VideoUrl { get; init; }

    public string? AudioUrl { get; init; }

    public string? AudioExt { get; init; }

    public int Width { get; init; }

    public int Height { get; init; }

    public double Fps { get; init; }

    public bool IsLive { get; init; }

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

    private static readonly TimeSpan ResolveBudget = TimeSpan.FromSeconds(90);

    private static readonly TimeSpan ListingBudget = TimeSpan.FromSeconds(60);

    private readonly Action<string>? log;

    public MediaResolver(Dependencies deps, Action<string>? log = null)
    {
        this.deps = deps;
        this.log = log;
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
            return (null, Local("The YouTube tools are not installed yet. Type /descast deps."));

        var args = new List<string>
        {
            "--dump-single-json",
            "--flat-playlist",

        };
        AppendCommonArgs(args);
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
            return (null, Local("The YouTube tools are not installed yet. Type /descast deps."));

        var args = new List<string>
        {
            "--dump-single-json",
            "--no-playlist",

            "-f", wantVideo ? VideoSelector : AudioSelector,
        };
        AppendCommonArgs(args);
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

    private const string VideoSelector =
        "bestvideo[height<=?1080][vcodec^=avc1]+bestaudio[ext=m4a]/"
        + "bestvideo[height<=?1080]+bestaudio/best[height<=?1080]/best";

    private const string AudioSelector = "bestaudio[ext=m4a]/bestaudio/best";

    private void AppendCommonArgs(List<string> args)
    {

        var runtime = deps.JsRuntimeArgument;
        if (!string.IsNullOrEmpty(runtime)) { args.Add("--js-runtimes"); args.Add(runtime); }

        args.Add("--no-cookies");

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

    private static MediaItem ItemFrom(JObject o)
    {
        var id = o.Value<string>("id") ?? string.Empty;

        var live = o.Value<bool?>("is_live") ?? false;
        var wasLive = o.Value<bool?>("was_live") ?? false;

        var duration = o.Value<double?>("duration");
        var seconds = duration is { } d && d > 0 ? (int)Math.Round(d) : (int?)null;

        var shape = live && seconds is null ? MediaShape.Live : MediaShape.Timelined;
        if (live) shape = MediaShape.Live;
        else if (wasLive && seconds is not null) shape = MediaShape.Timelined;

        return new MediaItem
        {
            Id = id,
            PageUrl = o.Value<string>("webpage_url")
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

            if (vcodec is not null && vcodec != "none")
            {
                video = url;
                width = root.Value<int?>("width") ?? 0;
                height = root.Value<int?>("height") ?? 0;
                fps = root.Value<double?>("fps") ?? 0;
            }

            if (acodec is not null && acodec != "none") audio = url;

            if (video is null && audio is null) audio = url;

            if (audio is not null) audioExt = root.Value<string>("ext");
        }

        if (!wantVideo) video = null;

        return new ResolvedStream
        {
            VideoUrl = video,
            AudioUrl = audio,
            AudioExt = audioExt,
            Width = width,
            Height = height,
            Fps = fps,
            IsLive = live,
            ExpiresAt = ExpiryOf(video) ?? ExpiryOf(audio),
            Headers = HeadersFrom(root),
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
            return Local("The JavaScript runtime is missing. Type /descast deps.");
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

        if (lower.Contains("sign in to confirm") && lower.Contains("bot"))
            return Media("YouTube asked us to sign in. Try again in a minute.");
        if (lower.Contains("http error 403"))

            return Local("YouTube refused the download. The tools may be out of date — "
                         + "type /descast deps to update.");

        return Media("That link could not be played.");
    }

    private static ResolveFailure Media(string message) => new() { Message = message, IsLocal = false };

    private static ResolveFailure Gone(string message) =>
        new() { Message = message, IsLocal = false, Permanent = true };

    private static bool LooksLikeDirectMedia(string url)
    {
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return false;

        var path = url;
        var cut = path.IndexOfAny(new[] { '?', '#' });
        if (cut >= 0) path = path[..cut];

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
