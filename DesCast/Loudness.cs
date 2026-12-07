using System;
using System.Collections.Concurrent;
using System.Globalization;

namespace DesCast;

internal static class Loudness
{

    private static readonly ConcurrentDictionary<string, float> Known = new();

    private static readonly ConcurrentDictionary<string, bool> InFlight = new();

    internal static int Hits, Fetched, Failures, Unsupported;

    internal static float? TrimDbFor(string videoId)
        => videoId.Length > 0 && Known.TryGetValue(videoId, out var db) ? db : null;

    internal static void Apply(string pageUrl, string videoId, VlcVideo video, Action<string> log)
    {
        if (videoId.Length == 0 || pageUrl.Length == 0) return;

        if (Known.TryGetValue(videoId, out var cached))
        {
            System.Threading.Interlocked.Increment(ref Hits);
            video.SetLoudnessTrimDb(cached);
            if (cached < -0.05f)
                log($"loudness: {videoId} is known to be {-cached:0.0} dB hot — trimming it "
                    + "from the first sample");
            else if (cached > 0.05f)
                log($"loudness: {videoId} is known to be quiet — boosting +{cached:0.0} dB "
                    + "from the first sample");
            return;
        }

        if (!IsYouTubePage(pageUrl))
        {
            System.Threading.Interlocked.Increment(ref Unsupported);
            return;
        }

        if (!InFlight.TryAdd(videoId, true)) return;

        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            try
            {

                var html = await Plugin
                    .FetchTextAsync(CanonicalWatchUrl(pageUrl), expectHtml: true)
                    .ConfigureAwait(false);

                if (Parse(html) is not { } hot)
                {
                    System.Threading.Interlocked.Increment(ref Failures);
                    log($"loudness: {videoId} — the watch page carried no loudness figure; "
                        + "playing it untrimmed");
                    return;
                }

                var trim = Math.Clamp(-hot, -20f, 12f);

                if (Known.Count >= 512) Known.Clear();

                Known[videoId] = trim;
                System.Threading.Interlocked.Increment(ref Fetched);

                video.SetLoudnessTrimDb(trim);

                log(hot > 0.05f
                    ? $"loudness: {videoId} measures {hot:+0.00;-0.00} dB above YouTube's "
                      + $"−14 LUFS target — trimming {-trim:0.00} dB, which is what the website "
                      + "would have done"
                    : trim > 0.05f
                        ? $"loudness: {videoId} measures {-hot:0.00} dB below YouTube's −14 LUFS "
                          + $"target — boosting +{trim:0.00} dB"
                          + (-hot > 12f ? " (capped at +12 dB)" : string.Empty)
                        : $"loudness: {videoId} is already at YouTube's −14 LUFS target");
            }
            catch (Exception ex)
            {
                System.Threading.Interlocked.Increment(ref Failures);

                log($"loudness: could not read a figure for {videoId} "
                    + $"({LogScrub.Clean(ex.Message)}); playing it untrimmed");
            }
            finally
            {
                InFlight.TryRemove(videoId, out _);
            }
        });
    }

    internal static float? Parse(string html)
    {
        const string key = "\"loudnessDb\":";

        var at = html.IndexOf(key, StringComparison.Ordinal);
        if (at < 0) return null;

        var from = at + key.Length;
        var to = from;
        while (to < html.Length && html[to] is not (',' or '}')) to++;
        if (to <= from) return null;

        return float.TryParse(
            html.AsSpan(from, to - from).Trim(),
            NumberStyles.Float, CultureInfo.InvariantCulture, out var db) && float.IsFinite(db)
            ? db
            : null;
    }

    private static bool IsYouTubePage(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        var host = uri.Host.ToLowerInvariant();
        return host is "youtube.com" or "www.youtube.com" or "m.youtube.com" or "music.youtube.com"
            or "youtu.be";
    }

    private static string CanonicalWatchUrl(string pageUrl)
    {
        if (!Uri.TryCreate(pageUrl, UriKind.Absolute, out var uri)) return pageUrl;

        var id = uri.Host.EndsWith("youtu.be", StringComparison.OrdinalIgnoreCase)
            ? uri.AbsolutePath.Trim('/')
            : System.Web.HttpUtility.ParseQueryString(uri.Query)["v"] ?? string.Empty;

        return id.Length == 0 ? pageUrl : "https://www.youtube.com/watch?v=" + id;
    }
}
