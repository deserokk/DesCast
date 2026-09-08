using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Command;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace DesCast;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager Commands { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;
    [PluginService] internal static ITextureProvider Textures { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static IObjectTable Objects { get; private set; } = null!;
    [PluginService] internal static IDataManager Data { get; private set; } = null!;
    [PluginService] internal static IGameGui GameGui { get; private set; } = null!;
    [PluginService] internal static IChatGui Chat { get; private set; } = null!;

    private ulong locationLabelFor;
    private string? locationLabel;

    internal string DescribeLocation(GameView.HouseLocation loc)
    {
        if (locationLabelFor == loc.Id && locationLabel is { } cached) return cached;

        var world = Data.GetExcelSheet<Lumina.Excel.Sheets.World>()
                        .GetRowOrDefault(loc.WorldId)?.Name.ExtractText();

        var district = Data.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>()
                           .GetRowOrDefault(loc.TerritoryTypeId)?.PlaceName
                           .ValueNullable?.Name.ExtractText();

        var parts = new List<string>(5);
        if (!string.IsNullOrEmpty(world)) parts.Add(world);
        if (!string.IsNullOrEmpty(district)) parts.Add(district);
        parts.Add($"Ward {loc.WardNumber}");
        parts.Add($"Plot {loc.PlotNumber}");
        if (loc.RoomNumber > 0) parts.Add($"Room {loc.RoomNumber}");

        locationLabel = string.Join("  ·  ", parts);
        locationLabelFor = loc.Id;
        return locationLabel;
    }

    private const string CommandName = "/descast";

    internal Configuration Config { get; }
    internal GameView Game { get; }
    internal ScreenRenderer Renderer { get; }
    internal ManifestService Manifest { get; }
    internal Albums Albums { get; }
    internal CompanyBoard Board { get; }

    internal static DownloadCache Cache { get; private set; } = null!;

    private readonly WindowSystem windows = new("DesCast");
    private readonly PlacementWindow placementWindow;
    private readonly BuildWindow buildWindow;
    private readonly SettingsWindow settingsWindow;

    internal bool SettingsWindowOpen
    {
        get => settingsWindow.IsOpen;
        set => settingsWindow.IsOpen = value;
    }

    internal bool BuildWindowOpen
    {
        get => buildWindow.IsOpen;
        set => buildWindow.IsOpen = value;
    }

    private sealed class ContentEntry
    {
        public IDalamudTextureWrap? Wrap;

        public AnimatedImage? Animation;

        public string? Error;
        public bool Loading;

        public float Aspect;

        public long Bytes;

        public string? Note;

        public DateTimeOffset LastWanted = DateTimeOffset.UtcNow;
    }

    private readonly Dictionary<string, ContentEntry> content = new();
    private IDalamudTextureWrap? testCard;

    private const int MaxConcurrentLoads = 1;

    private int loadsInFlight;

    internal IReadOnlyDictionary<string, string> ContentErrors
    {
        get
        {
            var errors = new Dictionary<string, string>();
            foreach (var (path, entry) in content)
                if (entry.Error is { } e) errors[path] = e;
            return errors;
        }
    }

    internal IReadOnlyDictionary<string, string> ContentNotes
    {
        get
        {
            var notes = new Dictionary<string, string>();
            foreach (var (path, entry) in content)
                if (entry.Note is { } n) notes[path] = n;
            return notes;
        }
    }

    internal (long Bytes, int Images, int Animations) ContentMemory
    {
        get
        {
            long bytes = 0;
            var images = 0;
            var animations = 0;

            foreach (var entry in content.Values)
            {
                if (entry.Bytes <= 0) continue;

                bytes += entry.Bytes;
                if (entry.Animation != null) animations++;
                else images++;
            }

            return (bytes, images, animations);
        }
    }

    internal const long MemoryWarnBytes = 256L * 1024 * 1024;

    internal static string NormalisePath(string raw) => raw.Trim().Trim('"');

    internal float AspectOf(ScreenPlacement s)
    {
        var path = NormalisePath(s.CurrentSource(DateTimeOffset.UtcNow));
        return !string.IsNullOrWhiteSpace(path)
               && content.TryGetValue(path, out var e) && e.Wrap is not null
            ? e.Aspect
            : 0f;
    }

    internal float HeightOf(ScreenPlacement s)
    {
        var path = NormalisePath(s.CurrentSource(DateTimeOffset.UtcNow));
        var aspect = !string.IsNullOrWhiteSpace(path)
                     && content.TryGetValue(path, out var e) && e.Wrap is not null
            ? e.Aspect
            : 0f;
        return s.HeightFor(aspect);
    }

    private readonly List<ScreenRenderer.Panel> drawList = new();

    public Plugin()
    {
        Config = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        Config.Initialise(PluginInterface);

        var migratedAtLoad = Config.MigrateManifestUrls();
        foreach (var s in Config.Screens) migratedAtLoad |= s.MigrateSources();
        if (migratedAtLoad) Config.Save();

        Game = new GameView();
        Renderer = new ScreenRenderer(Game);
        Manifest = new ManifestService(Config);
        Albums = new Albums();
        Cache = new DownloadCache(PluginInterface.ConfigDirectory);
        Board = new CompanyBoard(Config);

        placementWindow = new PlacementWindow(this);
        buildWindow = new BuildWindow(this);
        settingsWindow = new SettingsWindow(this);
        windows.AddWindow(placementWindow);
        windows.AddWindow(buildWindow);
        windows.AddWindow(settingsWindow);

        Commands.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open the DesCast placement editor. /descast refresh checks for new pictures now.",
        });

        PluginInterface.UiBuilder.Draw += OnDraw;

        PluginInterface.UiBuilder.DisableUserUiHide = true;
        PluginInterface.UiBuilder.DisableAutomaticUiHide = true;
        PluginInterface.UiBuilder.DisableCutsceneUiHide = true;
        PluginInterface.UiBuilder.DisableGposeUiHide = true;
        PluginInterface.UiBuilder.OpenConfigUi += () => settingsWindow.IsOpen = true;
        PluginInterface.UiBuilder.OpenMainUi += () => placementWindow.IsOpen = true;

    }

    private void OnCommand(string command, string args)
    {

        if (args.Trim().Equals("refresh", StringComparison.OrdinalIgnoreCase))
        {
            Albums.RefreshNow();
            Manifest.RefreshNow();

            ForgetAllContent();

            Chat.Print("DesCast: checking for new pictures.");
            return;
        }

        if (args.Trim().Equals("ui", StringComparison.OrdinalIgnoreCase))
        {
            var size = ImGui.GetMainViewport().Size;
            var text = UiRects.Dump(size.X, size.Y);
            var path = System.IO.Path.Combine(PluginInterface.ConfigDirectory.FullName, "ui.log");
            try
            {
                if (!PluginInterface.ConfigDirectory.Exists) PluginInterface.ConfigDirectory.Create();
                System.IO.File.AppendAllText(path, text + Environment.NewLine);
                Chat.Print($"DesCast: interface dumped to {path}");
            }
            catch (Exception ex)
            {
                Chat.Print($"DesCast: could not write the dump: {ex.Message}");
            }
            return;
        }

        placementWindow.Toggle();
    }

    private bool AnyScreensHere(GameView.HouseLocation location)
    {
        foreach (var s in Config.Screens)
            if (s.Enabled && location.Matches(s)) return true;
        foreach (var s in Manifest.Screens)
            if (s.Enabled && location.Matches(s)) return true;
        return false;
    }

    internal bool AnyScreensFrom(GameView.HouseLocation location) => AnyScreensHere(location);

    private IEnumerable<ScreenPlacement> ScreensHere(GameView.HouseLocation location)
    {
        foreach (var s in Config.Screens)
            if (s.Enabled && location.Matches(s)) yield return s;
        foreach (var s in Manifest.Screens)
            if (s.Enabled && location.Matches(s)) yield return s;
    }

    private void OnDraw()
    {

        if (!GameGui.GameUiHidden) windows.Draw();

        SweepContent();

        FollowLayoutMode();

        if (!Config.Enabled) return;
        if (!ClientState.IsLoggedIn) return;

        Board.Tick();
        Manifest.Tick();

        var location = Game.GetLocation();
        if (location is null) return;
        if (!AnyScreensHere(location.Value)) return;

        if (!Game.Ready && !Game.Initialise()) return;
        if (!Renderer.Initialised && !Renderer.Initialise()) return;

        Game.CaptureDepth();

        var cam = Game.GetCamera();
        if (cam is null) return;

        drawList.Clear();
        var migrated = false;
        foreach (var s in Config.Screens)
            if (s.Enabled && location.Value.Matches(s))
                migrated |= location.Value.MigrateIdentity(s);
        if (migrated) Config.Save();

        foreach (var s in ScreensHere(location.Value))
        {
            var now = DateTimeOffset.UtcNow;

            var slides = ExpandSources(s);

            foreach (var slide in slides) TouchContent(slide);

            var handle = GetContentHandle(SlideAt(slides, s, now, 0), out var imageAspect);
            if (handle == 0) continue;

            var panelAspect = s.Width / MathF.Max(s.HeightFor(imageAspect), 0.0001f);
            var (uvScale, clipOutside) = FitUv(s.Fit, panelAspect, imageAspect);

            var next = SlideAt(slides, s, now, 1);
            var nextAspect = 0f;
            var nextHandle = next.Length > 0 ? GetContentHandle(next, out nextAspect) : 0;

            var progress = s.ChangeProgressAt(now, slides.Count);
            var (nextUv, _) = FitUv(s.Fit, panelAspect, nextAspect);

            drawList.Add(new ScreenRenderer.Panel(
                s.Position,
                s.AxisX,
                s.AxisYFor(imageAspect),
                s.Opacity,
                s.Brightness,
                s.Contrast,
                s.Saturation,
                s.Tint,
                s.EdgeSoftness,
                uvScale,
                clipOutside,
                s.Thickness,
                s.EdgeColour,
                handle,
                nextHandle,
                nextUv,
                progress,
                (int)s.Change));
        }
        if (drawList.Count == 0) return;

        var viewport = ImGui.GetMainViewport();
        var size = viewport.Size;

        if (!Renderer.Render(
                (int)size.X, (int)size.Y,
                cam.Value,
                System.Runtime.InteropServices.CollectionsMarshal.AsSpan(drawList),

                reverseDepth: true,
                Config.DisableOcclusion,

                Config.AvoidGameUi && !GameGui.GameUiHidden))
            return;

        var output = Renderer.OutputHandle;
        if (output == 0) return;

        ImGui.GetBackgroundDrawList(viewport)
             .AddImage(new ImTextureID(output), viewport.Pos, viewport.Pos + size);
    }

    private List<string> ExpandSources(ScreenPlacement s)
    {
        var anyAlbum = false;
        foreach (var src in s.Sources)
            if (Albums.IsAlbum(src)) { anyAlbum = true; break; }

        if (!anyAlbum) return s.Sources;

        var expanded = new List<string>(s.Sources.Count + 8);
        foreach (var src in s.Sources)
        {
            if (!Albums.IsAlbum(src)) { expanded.Add(src); continue; }
            foreach (var image in Albums.Images(src)) expanded.Add(image);
        }
        return expanded;
    }

    private static string SlideAt(
        List<string> slides, ScreenPlacement s, DateTimeOffset now, int offset)
    {
        if (slides.Count == 0) return string.Empty;
        if (slides.Count == 1) return slides[0];

        var dwell = MathF.Max(s.DwellSeconds, 1f);
        var index = (int)(now.ToUnixTimeMilliseconds() / 1000.0 / dwell % slides.Count);
        return slides[(index + offset) % slides.Count];
    }

    private static (Vector2 Scale, bool ClipOutside) FitUv(
        ScreenPlacement.Fitting mode, float panelAspect, float imageAspect)
    {
        if (mode == ScreenPlacement.Fitting.Stretch
            || imageAspect <= 0.0001f || panelAspect <= 0.0001f)
            return (Vector2.One, false);

        var ratio = panelAspect / imageAspect;

        return mode == ScreenPlacement.Fitting.Fill

            ? (ratio > 1f ? new Vector2(1f, 1f / ratio) : new Vector2(ratio, 1f), false)

            : (ratio > 1f ? new Vector2(ratio, 1f) : new Vector2(1f, 1f / ratio), true);
    }

    private nint GetContentHandle(string rawPath, out float aspect)
    {
        aspect = 0f;
        var testCardHandle = (nint)(EnsureTestCard()?.Handle.Handle ?? 0);

        var path = NormalisePath(rawPath);
        if (string.IsNullOrWhiteSpace(path))
        {

            return testCardHandle;
        }

        if (content.TryGetValue(path, out var entry))
        {

            if (entry.Animation is { Frames.Length: > 0 } anim)
            {
                aspect = entry.Aspect;
                return anim.HandleAt(DateTimeOffset.UtcNow);
            }

            if (entry.Wrap is not { } w) return testCardHandle;
            aspect = entry.Aspect;
            return (nint)w.Handle.Handle;
        }

        if (loadsInFlight >= MaxConcurrentLoads) return testCardHandle;

        entry = new ContentEntry { Loading = true };
        content[path] = entry;
        System.Threading.Interlocked.Increment(ref loadsInFlight);

        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            try
            {
                byte[] bytes;

                if (IsWebUrl(path))
                {
                    bytes = await FetchImageAsync(path).ConfigureAwait(false);
                }
                else
                {
                    if (!System.IO.File.Exists(path))
                        throw new System.IO.FileNotFoundException("No file at that path.");

                    var size = new System.IO.FileInfo(path).Length;
                    if (size > MaxImageBytes)
                        throw new InvalidOperationException(
                            $"That file is {size / (1024 * 1024)} MB; the limit is {MaxImageBytes / (1024 * 1024)} MB.");

                    bytes = await System.IO.File.ReadAllBytesAsync(path).ConfigureAwait(false);
                }

                var maxEdge = Config.MaxImageEdge;

                var animation = AnimatedImage.IsGif(bytes)
                    ? AnimatedImage.Decode(bytes, System.IO.Path.GetFileName(path),
                                           AnimatedImage.DefaultBudgetBytes, maxEdge)
                    : null;

                if (animation != null)
                {
                    entry.Aspect = animation.Aspect;
                    entry.Bytes = animation.Bytes;
                    entry.Note = animation.Compromise;
                    entry.Animation = animation;
                    entry.Loading = false;
                }
                else
                {

                    var scaled = ImageDecode.TryDownscale(
                        bytes, maxEdge, out var sw, out var sh, out var ow, out var oh);

                    IDalamudTextureWrap wrap;
                    if (scaled != null)
                    {
                        wrap = ImageDecode.Upload(scaled, sw, sh, $"DesCast {System.IO.Path.GetFileName(path)}");
                        entry.Note = $"Scaled from {ow}×{oh} to {sw}×{sh} — "
                                   + $"{(long)ow * oh * 4 / (1024 * 1024)} MB down to {(long)sw * sh * 4 / (1024 * 1024)} MB.";
                    }
                    else
                    {
                        wrap = await Textures.CreateFromImageAsync(bytes).ConfigureAwait(false);
                    }

                    entry.Aspect = wrap.Height > 0 ? (float)wrap.Width / wrap.Height : 0f;
                    entry.Bytes = (long)wrap.Width * wrap.Height * 4;
                    entry.Wrap = wrap;
                    entry.Loading = false;
                }

            }
            catch (Exception ex)
            {
                entry.Error = ex.Message;
                entry.Loading = false;
                Log.Warning($"Could not load screen image '{path}': {ex.Message}");
            }
            finally
            {
                System.Threading.Interlocked.Decrement(ref loadsInFlight);
            }
        });

        return testCardHandle;
    }

    private static readonly System.Net.Http.HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(20),
    };

    private const long MaxImageBytes = 32L * 1024 * 1024;

    internal static bool IsWebUrl(string s)
        => s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
        || s.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    internal static string ResolveImageUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return url;

        var host = uri.Host.TrimStart('w', '.').ToLowerInvariant();
        if (host is not ("imgur.com" or "m.imgur.com")) return url;

        var segments = uri.AbsolutePath.Trim('/').Split('/');
        if (segments.Length == 0 || segments[0].Length == 0) return url;

        if (segments[0] is "a" or "gallery")
            throw new InvalidOperationException(
                "That is an Imgur album. Album support is not built yet — open the image " +
                "itself and use its direct link (i.imgur.com/....png).");

        var id = System.IO.Path.GetFileNameWithoutExtension(segments[^1]);
        return $"https://i.imgur.com/{id}.png";
    }

    internal string ExportManifest(IReadOnlyList<ScreenPlacement> screens, string whereLabel)
    {
        var manifest = new Manifest();
        foreach (var s in screens) manifest.Screens.Add(ManifestScreen.From(s, whereLabel));
        return Newtonsoft.Json.JsonConvert.SerializeObject(manifest, Newtonsoft.Json.Formatting.Indented);
    }

    internal static string CollapseToCode(string input)
    {
        var text = (input ?? string.Empty).Trim().Trim('"');
        if (text.Length == 0) return text;

        if (IsPasteId(text)) return text;

        var probe = text.Contains("://") ? text : "https://" + text;
        if (!Uri.TryCreate(probe, UriKind.Absolute, out var uri)) return text;

        if (!uri.Host.EndsWith("pastebin.com", StringComparison.OrdinalIgnoreCase)) return text;

        var seg = uri.AbsolutePath.Trim('/').Split('/');
        var last = seg.Length > 0 ? seg[^1] : string.Empty;

        return IsPasteId(last) ? last : text;
    }

    internal static bool IsPasteId(string s)
    {
        if (s.Length != 8) return false;

        var hasDigit = false;
        var hasLetter = false;
        foreach (var c in s)
        {
            if (char.IsAsciiDigit(c)) hasDigit = true;
            else if (char.IsAsciiLetter(c)) hasLetter = true;
            else return false;
        }
        return hasDigit && hasLetter;
    }

    internal string BuildCompanyManifest(IReadOnlyList<string> memberFiles)
    {
        var manifest = new Manifest();
        foreach (var raw in memberFiles)
        {
            var url = raw.Trim();
            if (url.Length > 0) manifest.Include.Add(url);
        }
        return Newtonsoft.Json.JsonConvert.SerializeObject(manifest, Newtonsoft.Json.Formatting.Indented);
    }

    internal static System.Threading.Tasks.Task<string> FetchTextAsync(
        string url, params (string Name, string Value)[] headers)
        => FetchTextAsync(url, expectHtml: false, headers);

    internal static async System.Threading.Tasks.Task<string> FetchTextAsync(
        string url, bool expectHtml, params (string Name, string Value)[] headers)
    {
        var resolved = ResolveTextUrl(url);

        using var request = new System.Net.Http.HttpRequestMessage(
            System.Net.Http.HttpMethod.Get, resolved);
        request.Headers.TryAddWithoutValidation("User-Agent", "DesCast/0.1 (FFXIV Dalamud plugin)");
        foreach (var (name, value) in headers)
            request.Headers.TryAddWithoutValidation(name, value);

        using var response = await Http.SendAsync(request).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(
                $"Server returned {(int)response.StatusCode} {response.ReasonPhrase}.");

        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

        if (!expectHtml && body.TrimStart().StartsWith('<'))
            throw new InvalidOperationException(
                "That link returned a web page, not the file itself. Use the raw link — " +
                "on Pastebin that is the RAW button; on GitHub or a gist, the Raw button.");

        return body;
    }

    internal static string ResolveTextUrl(string url)
    {
        url = url.Trim();

        if (IsPasteId(url)) return $"https://pastebin.com/raw/{url}";

        if (!url.Contains("://") && url.Contains('.') && !url.Contains(' '))
            url = "https://" + url;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return url;

        var host = uri.Host.ToLowerInvariant();
        var seg = uri.AbsolutePath.Trim('/').Split('/');

        switch (host)
        {

            case "pastebin.com" when seg.Length == 1 && seg[0].Length > 0:
                return $"https://pastebin.com/raw/{seg[0]}";

            case "gist.github.com" when seg.Length == 2:
                return $"https://gist.github.com/{seg[0]}/{seg[1]}/raw";

            case "github.com" when seg.Length > 4 && seg[2] == "blob":
                return $"https://raw.githubusercontent.com/{seg[0]}/{seg[1]}/"
                       + string.Join('/', seg[3..]);

            default:
                return url;
        }
    }

    private static System.Threading.Tasks.Task<byte[]> FetchImageAsync(string url)
        => Cache.GetAsync(url, (etag, lastModified) => DownloadImageAsync(url, etag, lastModified));

    private static async System.Threading.Tasks.Task<(byte[]? Body, string? ETag, string? LastModified)>
        DownloadImageAsync(string url, string? etag, string? lastModified)
    {
        var resolved = ResolveImageUrl(url);

        using var request = new System.Net.Http.HttpRequestMessage(
            System.Net.Http.HttpMethod.Get, resolved);

        request.Headers.TryAddWithoutValidation("User-Agent", "DesCast/0.1 (FFXIV Dalamud plugin)");

        if (!string.IsNullOrEmpty(etag))
            request.Headers.TryAddWithoutValidation("If-None-Match", etag);
        else if (!string.IsNullOrEmpty(lastModified))
            request.Headers.TryAddWithoutValidation("If-Modified-Since", lastModified);

        using var response = await Http.SendAsync(
            request, System.Net.Http.HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);

        if (response.StatusCode == System.Net.HttpStatusCode.NotModified)
            return (null, etag, lastModified);

        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(
                $"Server returned {(int)response.StatusCode} {response.ReasonPhrase}.");

        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (mediaType is not null && !mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"That URL returned {mediaType}, not an image. Use a direct link to the picture itself.");

        if (response.Content.Headers.ContentLength is { } declared && declared > MaxImageBytes)
            throw new InvalidOperationException($"Image is {declared / (1024 * 1024)} MB; the limit is 32 MB.");

        var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        if (bytes.LongLength > MaxImageBytes)
            throw new InvalidOperationException("Image exceeds the 32 MB limit.");

        return (bytes,
                response.Headers.ETag?.Tag,
                response.Content.Headers.LastModified?.ToString("R"));
    }

    internal void ForgetContent(string rawPath)
    {
        var path = NormalisePath(rawPath);
        if (!content.Remove(path, out var entry)) return;

        entry.Wrap?.Dispose();
        entry.Animation?.Dispose();
    }

    private static readonly string[] LayoutAddons =
    {
        "HousingLayout", "HousingGoods", "HousingFurniture",
        "HousingSelectBlock", "HousingEditInterior", "HousingEditExterior",
    };

    private bool buildOpenedByLayout;

    private void FollowLayoutMode()
    {
        var inLayout = false;
        foreach (var name in LayoutAddons)
        {

            var addon = GameGui.GetAddonByName(name, 1);
            if (addon.Address == nint.Zero || !addon.IsVisible) continue;
            inLayout = true;
            break;
        }

        if (inLayout && !BuildWindowOpen && Game.CanPlaceHere())
        {
            BuildWindowOpen = true;
            buildOpenedByLayout = true;
        }
        else if (!inLayout && buildOpenedByLayout)
        {
            BuildWindowOpen = false;
            buildOpenedByLayout = false;
        }
    }

    private void TouchContent(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return;
        if (content.TryGetValue(NormalisePath(rawPath), out var entry))
            entry.LastWanted = DateTimeOffset.UtcNow;
    }

    private static readonly TimeSpan ContentIdleTimeout = TimeSpan.FromMinutes(2);

    private DateTimeOffset lastSweep = DateTimeOffset.MinValue;

    private void SweepContent()
    {
        var now = DateTimeOffset.UtcNow;
        if (now - lastSweep < TimeSpan.FromSeconds(10)) return;
        lastSweep = now;

        List<string>? drop = null;

        foreach (var (path, entry) in content)
        {

            if (entry.Loading) continue;

            if (now - entry.LastWanted < ContentIdleTimeout) continue;

            (drop ??= new List<string>()).Add(path);
        }

        if (drop == null) return;

        foreach (var path in drop)
        {
            if (!content.Remove(path, out var entry)) continue;
            entry.Wrap?.Dispose();
            entry.Animation?.Dispose();
        }

        Log.Debug($"DesCast released {drop.Count} cached picture(s).");
    }

    internal void ForgetAllContent()
    {
        foreach (var e in content.Values)
        {
            e.Wrap?.Dispose();
            e.Animation?.Dispose();
        }

        content.Clear();
    }

    private IDalamudTextureWrap? EnsureTestCard()
    {
        if (testCard != null) return testCard;

        const int w = 640, h = 360;
        var px = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            var i = (y * w + x) * 4;
            var checkerOn = ((x / 40) + (y / 40)) % 2 == 0;
            byte r = checkerOn ? (byte)40 : (byte)25;
            byte g = checkerOn ? (byte)44 : (byte)28;
            byte b = checkerOn ? (byte)52 : (byte)34;

            if (y < 12) { r = 200; g = 60; b = 60; }
            else if (x < 12) { r = 60; g = 190; b = 90; }

            px[i] = b; px[i + 1] = g; px[i + 2] = r; px[i + 3] = 255;
        }

        try
        {
            testCard = Textures.CreateFromRaw(RawImageSpecification.Bgra32(w, h), px, "DesCast test card");
        }
        catch (Exception ex)
        {
            Log.Error($"Could not build the test card: {ex.Message}");
        }
        return testCard;
    }

    public void Dispose()
    {
        PluginInterface.UiBuilder.Draw -= OnDraw;
        Commands.RemoveHandler(CommandName);
        windows.RemoveAllWindows();

        foreach (var e in content.Values)
        {
            e.Wrap?.Dispose();
            e.Animation?.Dispose();
        }
        content.Clear();
        testCard?.Dispose();

        Board.Dispose();
        Renderer.Dispose();
        Game.Dispose();
    }
}
