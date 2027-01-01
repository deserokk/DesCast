using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Windowing;
using DesCast.UI;

namespace DesCast;

public sealed class SourcesHelpWindow : Window
{
    public enum Tab
    {
        Casting,
        Images,
    }

    private const string UpstreamSitesUrl =
        "https://github.com/yt-dlp/yt-dlp/blob/master/supportedsites.md";

    private readonly Plugin plugin;
    private readonly Chrome.WindowScaler scaler = new(
        new Vector2(440, 380),
        new Vector2(760, 740),
        new Vector2(1280, 1100),
        persistKey: "sources-help-v2");

    private Tab activeTab = Tab.Casting;
    private string searchQuery = string.Empty;

    private readonly object extractorLock = new();
    private List<string> allSites = new();
    private bool extractorLoading;
    private string? extractorError;
    private string? loadedExePath;
    private DateTime loadedExeStamp;
    private int extractorGeneration;

    private string cachedFilterQuery = string.Empty;
    private int cachedFilterGeneration = -1;
    private readonly List<string> filteredSites = new();

    public SourcesHelpWindow(Plugin plugin)
        : base("DesHome - What Works##descast-sources-help")
    {
        this.plugin = plugin;
        RespectCloseHotkey = true;
        Flags = ImGuiWindowFlags.NoTitleBar
              | ImGuiWindowFlags.NoCollapse
              | ImGuiWindowFlags.NoBackground
              | ImGuiWindowFlags.NoScrollbar
              | ImGuiWindowFlags.NoScrollWithMouse;
    }

    internal void OpenTab(Tab tab)
    {
        activeTab = tab;
        IsOpen = true;
        if (tab == Tab.Casting)
            EnsureExtractorsLoaded(forceReload: false);
    }

    public override void PreDraw()
    {
        Neon.Push();
        scaler.PreDraw();
    }

    public override void PostDraw() => Neon.Pop();

    public override void Draw()
    {
        using var surface = Chrome.PushSurface();
        var pos = ImGui.GetWindowPos();
        var size = ImGui.GetWindowSize();
        var scale = Chrome.Scale;
        var pad = Chrome.Pad;

        scaler.Record(size);
        Chrome.PaintShell(pos, size);

        if (Chrome.WindowHeader("WHAT WORKS", "Supported sites & formats", out var bodyTopY))
        {
            IsOpen = false;
            return;
        }

        ImGui.SetCursorPos(new Vector2(pad, bodyTopY));
        var contentW = MathF.Max(120f, size.X - pad * 2f);

        if (Chrome.NeonButton("Casting (Video & Radio)##tab-casting", Neon.Accent, primary: activeTab == Tab.Casting))
        {
            activeTab = Tab.Casting;
            EnsureExtractorsLoaded(forceReload: false);
        }

        ImGui.SameLine(0f, 8f * scale);
        if (Chrome.NeonButton("Posters & Images##tab-images", Neon.Accent, primary: activeTab == Tab.Images))
        {
            activeTab = Tab.Images;
        }

        ImGui.Spacing();

        var bodyH = MathF.Max(100f, size.Y - ImGui.GetCursorPosY() - pad);
        if (ImGui.BeginChild("##sources-help-body", new Vector2(contentW, bodyH), false))
        {
            if (activeTab == Tab.Casting)
                DrawCastingTab(scale);
            else
                DrawImagesTab();
        }
        ImGui.EndChild();
    }

    private void DrawCastingTab(float scale)
    {
        Chrome.BeginCard();
        Chrome.SectionLabel("THE EASY STUFF - JUST PASTE IT");
        BulletLine(Neon.Green, "Big sites:",
            "YouTube (videos, playlists, livestreams), SoundCloud, Bandcamp, Twitch, Vimeo, "
            + "Dailymotion, Bilibili, Internet Archive (archive.org), Mixcloud, TikTok, Reddit, Twitter/X.");
        ImGui.Spacing();
        BulletLine(Neon.Green, "Direct file links:",
            "Any raw link ending in .mp4, .webm, .mkv, .mov (video) or .mp3, .m4a, .aac, .flac, "
            + ".ogg, .opus, .wav (audio). These skip yt-dlp completely and play straight away.");
        ImGui.Spacing();
        BulletLine(Neon.Amber, "Dropbox / GitHub gotcha:",
            "A normal share link is just a webpage, not the file. On Dropbox, swap the end to "
            + "?dl=1 (or ?raw=1). On GitHub, hit Raw first. Any link with /blob/ in it will fail.");
        Chrome.EndCard();

        Chrome.BeginCard();
        Chrome.SectionLabel("DON'T BOTHER - WON'T WORK");
        BulletLine(Neon.Red, "DRM / paywalled streaming:",
            "Netflix, Spotify, Disney+, Crunchyroll, Prime Video, Hulu, Apple Music. Nothing "
            + "in-game can crack DRM streams.");
        ImGui.Spacing();
        BulletLine(Neon.Red, "Locked links:",
            "Private videos, members-only uploads, Google Drive preview pages, or anything behind "
            + "a login. If YouTube hits you with an age check or bot check, turn on optional "
            + "YouTube Sign-In under Settings -> General.");
        Chrome.EndCard();

        var ytDlpPath = plugin.Deps.YtDlpPath;
        bool loading;
        string? error;
        int generation;
        List<string> snapshot;
        lock (extractorLock)
        {
            loading = extractorLoading;
            error = extractorError;
            generation = extractorGeneration;
            snapshot = allSites;
        }

        Chrome.BeginCard();
        Chrome.SectionLabel("CHECK ANY SITE (YT-DLP LIST)");

        var frameH = ImGui.GetFrameHeight();
        var hasQuery = searchQuery.Length > 0;
        var clearReserve = hasQuery ? frameH + 6f * scale : 0f;
        ImGui.SetNextItemWidth(MathF.Max(120f, ImGui.GetContentRegionAvail().X - clearReserve));
        ImGui.InputTextWithHint(
            "##site-search",
            "Type a site name to check (e.g. vimeo, niconico, soundcloud)...",
            ref searchQuery,
            128);

        if (hasQuery)
        {
            ImGui.SameLine(0f, 6f * scale);
            if (Chrome.IconPill("##clear-site-search", FontAwesomeIcon.Times, frameH, Neon.Accent))
                searchQuery = string.Empty;
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Clear search");
        }

        ImGui.PushStyleColor(ImGuiCol.Text, Neon.Dim);
        ImGui.TextWrapped(
            "Pulled straight from your installed yt-dlp. Weird niche sites are best-effort; some "
            + "want logins or break the moment a site updates.");
        ImGui.PopStyleColor();

        if (ytDlpPath is null)
        {
            ImGui.Spacing();
            ImGui.PushStyleColor(ImGuiCol.Text, Neon.Amber);
            ImGui.TextWrapped(
                "Media tools aren't installed yet, so only direct file links work right now. "
                + "Run /deshome deps to unlock streaming sites.");
            ImGui.PopStyleColor();
        }
        else if (loading)
        {
            ImGui.Spacing();
            ImGui.TextColored(Neon.Dim, "Reading site list from your yt-dlp...");
        }
        else if (error is not null)
        {
            ImGui.Spacing();
            Ui.ErrorText(error);
            if (Chrome.NeonButton("Retry##retry-extractors", Neon.Accent))
                EnsureExtractorsLoaded(forceReload: true);
        }
        else
        {
            EnsureFiltered(snapshot, generation);
            ImGui.Spacing();
            var status = hasQuery
                ? $"{filteredSites.Count} matches out of {snapshot.Count} sites"
                : $"{snapshot.Count} sites in your installed yt-dlp";
            ImGui.TextColored(Neon.Dim, status);
        }

        ImGui.Spacing();
        if (Chrome.NeonButton("Open full upstream list (GitHub)##open-ytdlp-sites", Neon.Accent))
            Ui.OpenLink(UpstreamSitesUrl);
        Chrome.EndCard();

        if (ytDlpPath is not null && !loading && error is null)
        {
            var listMin = ImGui.GetCursorScreenPos();
            var listW = ImGui.GetContentRegionAvail().X;
            var listH = MathF.Max(200f * scale, ImGui.GetContentRegionAvail().Y - 4f * scale);
            Chrome.PaintCard(listMin, listMin + new Vector2(listW, listH));

            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(12f * scale, 10f * scale));
            if (ImGui.BeginChild("##ytdlp-sites", new Vector2(listW, listH), false, ImGuiWindowFlags.AlwaysUseWindowPadding))
            {
                if (filteredSites.Count == 0)
                {
                    ImGui.TextColored(Neon.Dim, "No match in your installed yt-dlp.");
                }
                else
                {
                    var availW = MathF.Max(120f, ImGui.GetContentRegionAvail().X);
                    var cols = availW >= 540f * scale ? 3 : 2;
                    var colW = availW / cols;
                    var rowH = ImGui.GetTextLineHeightWithSpacing();
                    var totalRows = (filteredSites.Count + cols - 1) / cols;

                    var scrollY = ImGui.GetScrollY();
                    var winH = ImGui.GetWindowHeight();
                    var firstRow = Math.Max(0, (int)(scrollY / rowH) - 1);
                    var lastRow = Math.Min(totalRows - 1, (int)((scrollY + winH) / rowH) + 1);

                    if (firstRow > 0)
                        ImGui.Dummy(new Vector2(0f, firstRow * rowH));

                    var startX = ImGui.GetCursorPosX();
                    for (var r = firstRow; r <= lastRow; r++)
                    {
                        for (var c = 0; c < cols; c++)
                        {
                            var idx = r * cols + c;
                            if (idx >= filteredSites.Count) break;
                            if (c > 0)
                                ImGui.SameLine(startX + c * colW);
                            ImGui.TextUnformatted(Chrome.Fit(filteredSites[idx], colW - 8f * scale));
                        }
                    }

                    var tailRows = totalRows - 1 - lastRow;
                    if (tailRows > 0)
                        ImGui.Dummy(new Vector2(0f, tailRows * rowH));
                }
            }
            ImGui.EndChild();
            ImGui.PopStyleVar();
        }
    }

    private void DrawImagesTab()
    {
        Chrome.BeginCard();
        Chrome.SectionLabel("IMAGE FORMATS - WHAT WORKS & THE WEIRD ONES");
        BulletLine(Neon.Green, "Use these (everything works):",
            ".png and .webp (best for transparent signs and Neon Glow), .jpg / .jpeg (best for "
            + "posters & photos), .gif and animated .webp (both stay synced for everyone in the "
            + "room), .bmp. Oversized images are automatically shrunk so they don't eat VRAM.");
        ImGui.Spacing();
        BulletLine(Neon.Red, "Won't work:",
            ".avif, .heic / .heif (iPhone defaults), .svg, .psd, and .gifv (Imgur's .gifv is a "
            + "silent video webpage, not a GIF. Grab a real .gif, or put an .mp4 on a Video "
            + "screen). Animated .apng only shows the first frame.");
        Chrome.EndCard();

        Chrome.BeginCard();
        Chrome.SectionLabel("HOW TO GRAB A WORKING LINK");
        BulletLine(Neon.Accent, "Copy the image itself, not the webpage:",
            "Right-click the picture in your browser and hit Copy image address. A working link "
            + "usually ends in .png, .jpg, .webp, or .gif (like i.imgur.com/abc123.png). Single "
            + "Imgur page links (imgur.com/abc123) get fixed for you automatically; most other "
            + "sites don't.");
        ImGui.Spacing();
        BulletLine(Neon.Accent, "Auto-updating slideshows (albums):",
            "Point a screen at an Imgur album (imgur.com/a/... or imgur.com/gallery/...) or a "
            + "public GitHub folder (github.com/user/repo/tree/main/folder). Drop new pictures in "
            + "and every screen picks them up automatically. Checks once an hour, or right now "
            + "with /deshome refresh.");
        ImGui.Spacing();
        BulletLine(Neon.Amber, "Local files & quick signs:",
            "A file path on your PC works for testing, but ONLY you can see it. Nobody else in "
            + "the house can read your drive. If you just want a quick sign without hosting "
            + "anything, hit + Notice.");
        Chrome.EndCard();
    }

    private static void BulletLine(Vector4 color, string heading, string body)
    {
        ImGui.TextColored(color, heading);
        ImGui.TextWrapped(body);
    }

    private void EnsureFiltered(List<string> snapshot, int generation)
    {
        var query = searchQuery.Trim();
        if (generation == cachedFilterGeneration
            && string.Equals(query, cachedFilterQuery, StringComparison.Ordinal))
            return;

        cachedFilterGeneration = generation;
        cachedFilterQuery = query;
        filteredSites.Clear();

        if (query.Length == 0)
        {
            filteredSites.AddRange(snapshot);
            return;
        }

        foreach (var site in snapshot)
        {
            if (site.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                filteredSites.Add(site);
        }
    }

    private void EnsureExtractorsLoaded(bool forceReload)
    {
        var exePath = plugin.Deps.YtDlpPath;
        if (string.IsNullOrEmpty(exePath))
            return;

        DateTime stamp;
        try
        {
            stamp = File.GetLastWriteTimeUtc(exePath);
        }
        catch
        {
            stamp = DateTime.MinValue;
        }

        lock (extractorLock)
        {
            if (extractorLoading)
                return;

            var sameFile = string.Equals(loadedExePath, exePath, StringComparison.OrdinalIgnoreCase)
                           && loadedExeStamp == stamp;
            if (!forceReload && sameFile && allSites.Count > 0 && extractorError is null)
                return;

            extractorLoading = true;
            extractorError = null;
            loadedExePath = exePath;
            loadedExeStamp = stamp;
        }

        _ = LoadExtractorsAsync(exePath);
    }

    private async Task LoadExtractorsAsync(string exePath)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = "--list-extractors",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };

            using var proc = Process.Start(psi)
                ?? throw new InvalidOperationException("yt-dlp did not start.");

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(cts.Token);

            try
            {
                await Task.WhenAll(stdoutTask, stderrTask, proc.WaitForExitAsync(cts.Token))
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                throw new TimeoutException("yt-dlp took too long to list sites.");
            }

            if (proc.ExitCode != 0)
            {
                var err = (await stderrTask.ConfigureAwait(false)).Trim();
                throw new InvalidOperationException(
                    err.Length > 0 ? $"yt-dlp returned an error: {err}" : $"yt-dlp exited with code {proc.ExitCode}.");
            }

            var output = await stdoutTask.ConfigureAwait(false);
            var parsed = ParseExtractors(output);

            lock (extractorLock)
            {
                allSites = parsed;
                extractorGeneration++;
                extractorError = null;
                extractorLoading = false;
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(LogScrub.Clean($"SourcesHelpWindow: failed to list yt-dlp extractors: {ex.Message}"));
            lock (extractorLock)
            {
                extractorError = "Couldn't read the site list from yt-dlp. Try /deshome deps or click Retry.";
                extractorLoading = false;
            }
        }
    }

    private static List<string> ParseExtractors(string stdout)
    {
        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var lines = stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);

        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.Contains("(CURRENTLY BROKEN)", StringComparison.OrdinalIgnoreCase)) continue;
            if (string.Equals(line, "generic", StringComparison.OrdinalIgnoreCase)) continue;

            var colonIdx = line.IndexOf(':');
            var hasColon = colonIdx >= 0;
            var name = (hasColon ? line[..colonIdx] : line).Trim();
            if (name.Length == 0) continue;
            if (string.Equals(name, "generic", StringComparison.OrdinalIgnoreCase)) continue;

            if (!seen.TryGetValue(name, out _) || !hasColon)
                seen[name] = name;
        }

        var list = new List<string>(seen.Values);
        list.Sort(StringComparer.OrdinalIgnoreCase);
        return list;
    }
}
