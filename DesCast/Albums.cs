using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace DesCast;

internal sealed class Albums
{

    private static readonly TimeSpan RefreshInterval = TimeSpan.FromHours(1);

    private sealed class Entry
    {
        public IReadOnlyList<string> Images = Array.Empty<string>();
        public DateTimeOffset LastAttempt = DateTimeOffset.MinValue;
        public bool Loaded;
        public bool Fetching;
        public string? Error;
    }

    private readonly Dictionary<string, Entry> cache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly Regex ImgurAlbum = new(
        @"^https?://(?:www\.|m\.)?imgur\.com/(?:a|gallery)/([A-Za-z0-9]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex GitHubFolder = new(
        @"^https?://github\.com/([^/]+)/([^/]+)/tree/([^/]+)/(.+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool IsAlbum(string source)
        => ImgurAlbum.IsMatch(source) || GitHubFolder.IsMatch(source);

    public IReadOnlyList<string> Images(string albumUrl)
    {
        var url = albumUrl.Trim();
        if (!cache.TryGetValue(url, out var entry))
        {
            entry = new Entry();
            cache[url] = entry;
        }

        var due = DateTimeOffset.UtcNow - entry.LastAttempt
                  > (entry.Loaded ? RefreshInterval : TimeSpan.FromSeconds(20));

        if (!entry.Fetching && due)
        {
            entry.LastAttempt = DateTimeOffset.UtcNow;
            _ = RefreshAsync(url, entry);
        }

        return entry.Images;
    }

    public void RefreshNow()
    {
        foreach (var entry in cache.Values) entry.LastAttempt = DateTimeOffset.MinValue;
    }

    public string? ErrorFor(string albumUrl)
        => cache.TryGetValue(albumUrl.Trim(), out var e) ? e.Error : null;

    public int CountFor(string albumUrl)
        => cache.TryGetValue(albumUrl.Trim(), out var e) ? e.Images.Count : 0;

    private async Task RefreshAsync(string url, Entry entry)
    {
        entry.Fetching = true;
        try
        {
            var images = ImgurAlbum.Match(url) is { Success: true } imgur
                ? await ImgurAsync(imgur.Groups[1].Value).ConfigureAwait(false)
                : await GitHubAsync(GitHubFolder.Match(url)).ConfigureAwait(false);

            if (images.Count > 0 || !entry.Loaded)
            {
                entry.Images = images;
                entry.Loaded = true;
            }

            entry.Error = images.Count == 0 ? "That album appears to be empty." : null;
        }
        catch (Exception ex)
        {
            entry.Error = entry.Loaded
                ? $"Could not refresh the album ({ex.Message}). Showing the last listing."
                : $"Could not read the album: {ex.Message}";

            Plugin.Log.Warning(
                LogScrub.Clean($"Album fetch failed for '{url}': {ex.Message}"));
        }
        finally
        {
            entry.Fetching = false;
        }
    }

    private static async Task<IReadOnlyList<string>> ImgurAsync(string albumId)
    {
        var html = await Plugin.FetchTextAsync(
            $"https://imgur.com/a/{albumId}/embed?pub=true",
            expectHtml: true,
            ("Accept", "text/html")).ConfigureAwait(false);

        var images = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (Match m in Regex.Matches(
                     html,
                     @"""hash""\s*:\s*""([A-Za-z0-9]+)"".{0,300}?""ext""\s*:\s*""([^""]*)""",
                     RegexOptions.Singleline))
        {
            var hash = m.Groups[1].Value;
            if (!seen.Add(hash)) continue;

            var ext = m.Groups[2].Value.Split('?')[0];
            if (ext.Length == 0) ext = ".jpg";

            images.Add($"https://i.imgur.com/{hash}{ext}");
        }

        return images;
    }

    private static async Task<IReadOnlyList<string>> GitHubAsync(Match m)
    {
        if (!m.Success) throw new InvalidOperationException("That is not an album link.");

        var (owner, repo, branch, path) =
            (m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value, m.Groups[4].Value);

        var json = await Plugin.FetchTextAsync(
            $"https://api.github.com/repos/{owner}/{repo}/contents/{path}?ref={branch}",
            ("Accept", "application/vnd.github+json")).ConfigureAwait(false);

        var images = new List<string>();
        foreach (var item in JArray.Parse(json))
        {
            if (item["type"]?.ToString() != "file") continue;

            var download = item["download_url"]?.ToString();
            if (string.IsNullOrEmpty(download)) continue;

            var lower = download.ToLowerInvariant();
            if (lower.EndsWith(".png") || lower.EndsWith(".jpg") || lower.EndsWith(".jpeg")
                || lower.EndsWith(".gif") || lower.EndsWith(".webp") || lower.EndsWith(".bmp"))
                images.Add(download);
        }

        images.Sort(StringComparer.OrdinalIgnoreCase);
        return images;
    }
}
