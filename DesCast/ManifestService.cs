using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace DesCast;

public sealed class ManifestService
{

    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(30);

    private const int MaxIncludeDepth = 3;

    private sealed class Subscription
    {
        public IReadOnlyList<ScreenPlacement> Screens = Array.Empty<ScreenPlacement>();
        public IReadOnlyList<string> Include = Array.Empty<string>();
        public string? Error;
        public DateTimeOffset? LoadedAt;
        public DateTimeOffset LastAttempt = DateTimeOffset.MinValue;
        public bool Fetching;
    }

    private readonly Configuration config;
    private readonly Dictionary<string, Subscription> subscriptions = new();

    public IReadOnlyList<ScreenPlacement> Screens { get; private set; } = Array.Empty<ScreenPlacement>();

    public ManifestService(Configuration config) => this.config = config;

    private List<string> RootUrls()
    {
        var urls = new List<string>(config.CompanyBoardUrls.Count + config.ManifestUrls.Count);
        urls.AddRange(config.CompanyBoardUrls);
        urls.AddRange(config.ManifestUrls);
        return urls;
    }

    private HashSet<string> ResolveWanted()
    {
        var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var frontier = new List<string>();

        foreach (var raw in RootUrls())
        {
            var url = raw.Trim();
            if (url.Length > 0 && wanted.Add(url)) frontier.Add(url);
        }

        for (var depth = 0; depth < MaxIncludeDepth && frontier.Count > 0; depth++)
        {
            var next = new List<string>();
            foreach (var url in frontier)
            {
                if (!subscriptions.TryGetValue(url, out var sub)) continue;
                foreach (var raw in sub.Include)
                {
                    var child = raw.Trim();
                    if (child.Length > 0 && wanted.Add(child)) next.Add(child);
                }
            }
            frontier = next;
        }

        return wanted;
    }

    public List<(string Url, int Count, string? Error, DateTimeOffset? LoadedAt, bool Fetching)> Status()
    {
        var status = new List<(string, int, string?, DateTimeOffset?, bool)>(config.ManifestUrls.Count);

        foreach (var raw in config.ManifestUrls)
        {
            var url = raw.Trim();
            status.Add(subscriptions.TryGetValue(url, out var sub)
                ? (url, sub.Screens.Count, sub.Error, sub.LoadedAt, sub.Fetching)
                : (url, 0, null, null, false));
        }

        return status;
    }

    public List<(string Url, int Count, string? Error)> IncludedStatus()
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in RootUrls()) roots.Add(r.Trim());

        var included = new List<(string, int, string?)>();

        foreach (var (url, sub) in subscriptions)
        {
            if (roots.Contains(url)) continue;
            included.Add((url, sub.Screens.Count, sub.Error));
        }

        return included;
    }

    public void Tick()
    {
        var changed = false;
        var wanted = ResolveWanted();

        foreach (var url in wanted)
        {
            if (!subscriptions.TryGetValue(url, out var sub))
            {
                sub = new Subscription();
                subscriptions[url] = sub;
                changed = true;
            }

            if (sub.Fetching) continue;

            var since = DateTimeOffset.UtcNow - sub.LastAttempt;
            var due = sub.LoadedAt is null ? since > RetryInterval : since > RefreshInterval;
            if (!due) continue;

            sub.LastAttempt = DateTimeOffset.UtcNow;
            _ = RefreshAsync(url, sub);
        }

        if (subscriptions.Count != wanted.Count)
        {
            foreach (var key in new List<string>(subscriptions.Keys))
                if (!wanted.Contains(key)) { subscriptions.Remove(key); changed = true; }
        }

        if (changed) Reflatten();
    }

    public void RefreshNow()
    {
        foreach (var sub in subscriptions.Values)
            sub.LastAttempt = DateTimeOffset.MinValue;
    }

    private void Reflatten()
    {
        var all = new List<ScreenPlacement>();

        foreach (var (url, sub) in subscriptions)
        {

            if (config.IsPaused(url)) continue;
            all.AddRange(sub.Screens);
        }

        Screens = all;
    }

    public void RefreshFlattened() => Reflatten();

    private async Task RefreshAsync(string url, Subscription sub)
    {
        sub.Fetching = true;
        try
        {
            var json = await Plugin.FetchTextAsync(url).ConfigureAwait(false);

            var manifest = JsonConvert.DeserializeObject<Manifest>(json)
                           ?? throw new InvalidOperationException("The file parsed to nothing.");

            var placements = new List<ScreenPlacement>(manifest.Screens.Count);
            var skipped = 0;
            foreach (var entry in manifest.Screens)
            {
                var placement = entry.ToPlacement();
                if (placement is null) { skipped++; continue; }
                placements.Add(placement);
            }

            sub.Screens = placements;
            sub.Include = manifest.Include ?? new List<string>();
            sub.LoadedAt = DateTimeOffset.UtcNow;

            sub.Error = skipped > 0
                ? $"{skipped} entr{(skipped == 1 ? "y has" : "ies have")} no valid \"house\" value."
                : null;
        }
        catch (Exception ex)
        {
            sub.Error = sub.Screens.Count > 0
                ? $"Could not refresh ({ex.Message}). Showing the last good copy."
                : $"Could not load: {ex.Message}";
            Plugin.Log.Warning($"Manifest fetch failed for '{url}': {ex.Message}");
        }
        finally
        {
            sub.Fetching = false;
            Reflatten();
        }
    }
}
