using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Command;
using Dalamud.Interface;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using RenderLightShape = FFXIVClientStructs.FFXIV.Client.Graphics.Render.LightShape;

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
    [PluginService] internal static ICondition Condition { get; private set; } = null!;
    [PluginService] internal static IGameInteropProvider GameInterop { get; private set; } = null!;
    [PluginService] internal static ISigScanner SigScanner { get; private set; } = null!;
    [PluginService] internal static IGameConfig GameConfig { get; private set; } = null!;

    [PluginService] internal static IKeyState Keys { get; private set; } = null!;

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

    private const string CommandName = "/deshome";
    private const string LegacyCommandName = "/descast";

    internal Configuration Config { get; }

    internal static Configuration? UiConfig { get; private set; }
    internal GameView Game { get; }
    internal ScreenRenderer Renderer { get; }

    internal VideoProbe Probe { get; }

    private readonly System.Threading.CancellationTokenSource videoShutdown = new();

    internal RoomService Rooms { get; }

    internal Albums Albums { get; }
    internal CompanyBoard Board { get; }

    internal Dependencies Deps { get; }

    internal RelayClient Relay { get; }

    internal RelayIdentity Identity { get; }

    internal CastManager Casts { get; }

    internal CastSync Cast => Casts.Default;

    internal CastSync CastFor(string? channel) => Casts.ForChannel(channel);

    internal static DownloadCache Cache { get; private set; } = null!;

    private readonly WindowSystem windows = new("DesCast");
    private readonly WindowSystem focusWindows = new("DesCast.Focus");
    private readonly PlacementWindow placementWindow;
    private readonly BuildWindow buildWindow;
    private readonly SettingsWindow settingsWindow;
    private readonly RemoteWindow remoteWindow;
    private readonly RadioWindow radioWindow;
    private readonly SourcesHelpWindow sourcesHelpWindow;
    private readonly FocusHudWindow focusHudWindow;
    private bool onboardingDismissed;

    internal bool SettingsWindowOpen
    {
        get => settingsWindow.IsOpen;
        set => settingsWindow.IsOpen = value;
    }

    internal bool RemoteWindowOpen
    {
        get => remoteWindow.IsOpen;
        set => remoteWindow.IsOpen = value;
    }

    internal bool IsAdvancedSeekOpen => remoteWindow.IsAdvancedSeekOpen;

    internal VlcVideo? PlayerFor(string source)
        => content.TryGetValue(source, out var entry) ? entry.Video : null;

    internal string ConfigDirectory => PluginInterface.ConfigDirectory.FullName;

    internal void ShowTroubleshooting()
    {
        settingsWindow.ShowTrouble();
        settingsWindow.IsOpen = true;
        settingsWindow.Minimized = false;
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

        public Vector3? AmbientRgb;

        public Vector4 OpaqueBounds = new(0f, 0f, 1f, 1f);

        public IDalamudTextureWrap? GlowWrap;

        public bool GlowRequested;

        public VlcVideo? Video;

        public void ReleaseContent()
        {
            Wrap?.Dispose();
            Wrap = null;
            GlowWrap?.Dispose();
            GlowWrap = null;
            GlowRequested = false;
            Animation?.Dispose();
            Animation = null;

            Video?.StopAudio();

            Video?.Dispose();
            Video = null;
        }

        public volatile bool VideoSupervised;

        public volatile bool VideoFinal;

        public volatile bool VideoGaveUp;

        public volatile bool Dropped;

        public string? VideoState;

        public long DownloadMb;

        public DateTimeOffset VideoRevivedAt = DateTimeOffset.MinValue;

        public string? Error;
        public bool Loading;

        public float Aspect;

        public long Bytes;

        public string? Note;

        public DateTimeOffset LastWanted = DateTimeOffset.UtcNow;
    }

    private readonly Dictionary<string, ContentEntry> content = new();
    private IDalamudTextureWrap? testCard;

    private IDalamudTextureWrap?[]? idleFrames;

    private bool idleFramesBuilt;

    private const int IdleFrameCount = 9;

    private static readonly TimeSpan StandbyPulsePeriod = TimeSpan.FromSeconds(2.4);

    private const byte StandbyPeakGrey = 30;

    private const int IdleFrameEdge = 4;

    private const int MaxConcurrentLoads = 1;

    private int loadsInFlight;

    private static readonly long YardPollIntervalTicks = System.Diagnostics.Stopwatch.Frequency / 2;
    private static readonly long YardDwellTicks = System.Diagnostics.Stopwatch.Frequency * 2;
    private const int MaxYardPrefetchImages = 32;
    private long nextYardPollTicks;
    private GameView.OutdoorPlot? yardCandidatePlot;
    private long yardCandidateSinceTicks;
    private GameView.OutdoorPlot? yardPrefetchedPlot;
    private System.Threading.CancellationTokenSource? yardPrefetchCts;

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

            CollectTextNotes(notes);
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

            foreach (var notice in textPlates.Values)
            {
                if (notice.Bytes <= 0) continue;

                bytes += notice.Bytes;
                images++;
            }

            return (bytes, images, animations);
        }
    }

    internal const long MemoryWarnBytes = 256L * 1024 * 1024;

    internal static string NormalisePath(string raw) => raw.Trim().Trim('"');

    internal float AspectOf(ScreenPlacement s)
    {
        var path = NormalisePath(s.CurrentSource(RelayNow()));
        return !string.IsNullOrWhiteSpace(path)
               && content.TryGetValue(path, out var e) && e.Wrap is not null
            ? e.Aspect
            : 0f;
    }

    internal float HeightOf(ScreenPlacement s)
    {
        var path = NormalisePath(s.CurrentSource(RelayNow()));
        var aspect = !string.IsNullOrWhiteSpace(path)
                     && content.TryGetValue(path, out var e) && e.Wrap is not null
            ? e.Aspect
            : 0f;
        return s.HeightFor(aspect);
    }

    private readonly List<ScreenRenderer.Panel> drawList = new();
    private readonly List<WorldLightManager.ActiveLightSnapshot> activeLightsScratch = new(WorldLightManager.MaxLights);
    private readonly PreUiComposite preUi;
    private readonly PropSwapManager propSwap;
    private readonly SkyManager skyManager;
    private bool lastFocusMuted;
    internal PropSwapManager PropSwaps => propSwap;
    internal SkyManager Skies => skyManager;
    private readonly List<string> propSwapIdsScratch = new(4);
    private readonly Dictionary<ulong, uint> propSwapHouseMasksScratch = new(4);
    private readonly List<ScreenRenderer.SceneLightData> sceneLightsScratch = new(WorldLightManager.MaxLights);
    private readonly List<ScreenRenderer.VolumetricBeam> beamList = new(WorldLightManager.MaxLights);
    private bool anyReceiveLightingThisFrame;

    private bool TryFindLightSnapshot(string key, out WorldLightManager.ActiveLightSnapshot snap)
    {
        for (var i = 0; i < activeLightsScratch.Count; i++)
        {
            if (string.Equals(activeLightsScratch[i].Key, key, StringComparison.Ordinal))
            {
                snap = activeLightsScratch[i];
                return true;
            }
        }
        snap = default;
        return false;
    }

    internal UI.Fonts Fonts { get; }

    private readonly Action openRemote;
    private readonly Action<ScreenPlacement?> openRemoteTarget;
    private readonly Action<ScreenPlacement?> openRadioTarget;
    private readonly Action openBuild;
    private readonly Action openMain;
    private readonly Action openSettings;

    private void OpenRemote() => remoteWindow.IsOpen = true;
    internal void OpenRemoteFor(ScreenPlacement? target) => remoteWindow.OpenFor(target);
    private void OpenRadioFor(ScreenPlacement? target) => radioWindow.OpenFor(target);
    internal void OpenQueueFor(ScreenPlacement? target) => remoteWindow.OpenQueueFor(target);
    internal void OpenBuild() { buildWindow.IsOpen = true; buildWindow.Minimized = false; }
    internal void OpenSourcesHelp(SourcesHelpWindow.Tab tab) => sourcesHelpWindow.OpenTab(tab);
    private void OpenMain() { placementWindow.IsOpen = true; placementWindow.Minimized = false; }
    private void OpenSettings() { settingsWindow.IsOpen = true; settingsWindow.Minimized = false; }

    public Plugin()
    {
        var loaded = PluginInterface.GetPluginConfig() as Configuration;
        Config = loaded ?? new Configuration { VolumeCurveVersion = 3 };
        Config.Initialise(PluginInterface);

        UiConfig = Config;

        openRemote = OpenRemote;
        openRemoteTarget = OpenRemoteFor;
        openRadioTarget = OpenRadioFor;
        openBuild = OpenBuild;
        openMain = OpenMain;
        openSettings = OpenSettings;
        VolumeControl.Initialise(Config, openRemote);

        var migratedAtLoad = false;
        if (string.IsNullOrWhiteSpace(Config.RelayUrl)
            || Config.RelayUrl.Contains("nuvok-hearth.duckdns.org", StringComparison.OrdinalIgnoreCase))
        {
            Config.RelayUrl = Configuration.DefaultRelayUrl;
            migratedAtLoad = true;
        }
        foreach (var s in Config.Screens) migratedAtLoad |= s.MigrateSources();
        if (Config.DvdIdleScreen)
        {
            foreach (var s in Config.Screens)
            {
                if (s.Kind == ScreenPlacement.EmitterKind.Video
                    && s.IdleMode == ScreenPlacement.IdleScreenMode.NoSource)
                    s.IdleMode = ScreenPlacement.IdleScreenMode.DvdBounce;
            }
            Config.DvdIdleScreen = false;
            migratedAtLoad = true;
        }
        if (migratedAtLoad) Config.Save();

        Game = new GameView();
        Renderer = new ScreenRenderer(Game);
        Renderer.PrewarmShaders();

        Rooms = new RoomService(Config, PluginInterface.ConfigDirectory);
        Albums = new Albums();
        Cache = new DownloadCache(PluginInterface.ConfigDirectory);
        Board = new CompanyBoard();

        Relay = new RelayClient(new System.IO.FileInfo(
            System.IO.Path.Combine(PluginInterface.ConfigDirectory.FullName, "relay-clock.json")));
        Identity = new RelayIdentity(Config);

        Casts = new CastManager(Relay, LogVideo, DropCastContent);
        Boards.WarmUpAsync();
        WarmUpJitAsync();
        Cast.OnBoardStateReceived = (key, strokes, rev, ce, hasCe, rm) => Boards.ApplyRemoteBoard(key, strokes, rev, ce, hasCe, rm, Cast.LocalTag);
        Cast.OnCastSourceChanged = _ =>
        {
            if (Game.GetLocation() is { } loc)
            {
                FillScreensHere(loc, updateScreensScratch);
                Boards.OnTrackChanged(updateScreensScratch, Cast);
            }
        };
        Probe = new VideoProbe(Game, PluginInterface.ConfigDirectory.FullName);
        preUi = new PreUiComposite(GameInterop, Game, Renderer);
        propSwap = new PropSwapManager(GameInterop, Data);
        skyManager = new SkyManager(SigScanner, GameInterop, Data);

        try { MediaFetch.TidyAtStartup(VideoCacheDirectory, LogVideo); } catch { }
        Deps = new Dependencies(PluginInterface.ConfigDirectory);

        Fonts = new UI.Fonts();
        UI.Chrome.Attach(Fonts);

        placementWindow = new PlacementWindow(this);
        buildWindow = new BuildWindow(this);
        settingsWindow = new SettingsWindow(this);
        remoteWindow = new RemoteWindow(this);
        radioWindow = new RadioWindow(this);
        sourcesHelpWindow = new SourcesHelpWindow(this);
        focusHudWindow = new FocusHudWindow(this, Focus);
        windows.AddWindow(placementWindow);
        windows.AddWindow(buildWindow);
        windows.AddWindow(settingsWindow);
        windows.AddWindow(remoteWindow);
        windows.AddWindow(radioWindow);
        windows.AddWindow(sourcesHelpWindow);
        focusWindows.AddWindow(focusHudWindow);
        Focus.OnFocusChanged = open => focusHudWindow.IsOpen = open;

        Commands.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open the DesHome placement editor. /deshome play <link> puts a video "
                          + "on the selected screen, /deshome music <link> plays sound with no "
                          + "picture, /deshome cast <link> plays it for everybody in the room, "
                          + "/deshome volume up|down|<0-100> sets how loud it is for "
                          + "you, /deshome on|off|power switches a screen on and off, "
                          + "/deshome remote opens the remote — pause, seek and volume — and "
                          + "/deshome refresh checks for new pictures now.",
        });
        Commands.AddHandler(LegacyCommandName, new CommandInfo(OnCommand) { ShowInHelp = false });

        PluginInterface.UiBuilder.Draw += OnDraw;

        Framework.Update += OnUpdate;

        PluginInterface.UiBuilder.DisableUserUiHide = true;
        PluginInterface.UiBuilder.DisableAutomaticUiHide = true;
        PluginInterface.UiBuilder.DisableCutsceneUiHide = true;
        PluginInterface.UiBuilder.DisableGposeUiHide = true;
        PluginInterface.UiBuilder.OpenConfigUi += OpenSettings;
        PluginInterface.UiBuilder.OpenMainUi += OpenMain;
        ClientState.TerritoryChanged += OnTerritoryChanged;
        ClientState.Logout += OnLogout;

    }

    private void OnCommand(string command, string args)
    {

        if (args.Trim().StartsWith("play", StringComparison.OrdinalIgnoreCase))
        {
            PlayCommand(args.Trim()[4..].Trim(), music: false);
            return;
        }

        if (args.Trim().StartsWith("music", StringComparison.OrdinalIgnoreCase))
        {
            PlayCommand(args.Trim()[5..].Trim(), music: true);
            return;
        }

        if (args.Trim().StartsWith("volume", StringComparison.OrdinalIgnoreCase)
            || args.Trim().StartsWith("vol", StringComparison.OrdinalIgnoreCase))
        {
            var rest = args.Trim();
            rest = rest[(rest.StartsWith("volume", StringComparison.OrdinalIgnoreCase) ? 6 : 3)..]
                .Trim();

            var aimed = AimedVolume();
            if (aimed is null)
            {
                Chat.Print("DesHome: look at a screen first — the volume follows whichever "
                           + "television you are facing, because a venue has several.");
                return;
            }

            var at = aimed.Value.Screen;
            if (rest.Equals("up", StringComparison.OrdinalIgnoreCase)) VolumeControl.Nudge(at, +1);
            else if (rest.Equals("down", StringComparison.OrdinalIgnoreCase)) VolumeControl.Nudge(at, -1);
            else if (int.TryParse(rest, out var level)) VolumeControl.SetPercent(at, level);
            else if (rest.Length == 0)

                VolumeControl.Reveal(at);
            else
                Chat.Print("DesHome: /deshome volume up, /deshome volume down, or "
                           + "/deshome volume 60.");
            return;
        }

        if (args.Trim().Equals("remote", StringComparison.OrdinalIgnoreCase))
        {
            remoteWindow.IsOpen = true;
            return;
        }

        if (args.Trim().StartsWith("cast", StringComparison.OrdinalIgnoreCase))
        {
            CastCommand(args.Trim()[4..].Trim());
            return;
        }

        var trimmed = args.Trim();
        if (trimmed.Equals("off", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("on", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("power", StringComparison.OrdinalIgnoreCase))
        {
            PowerCommand(trimmed);
            return;
        }

        if (args.Trim().Equals("refresh", StringComparison.OrdinalIgnoreCase))
        {
            Albums.RefreshNow();
            Rooms.RefreshNow();

            ForgetAllContent();

            Chat.Print("DesHome: checking for new pictures.");
            return;
        }

        if (args.Trim().Equals("probe", StringComparison.OrdinalIgnoreCase))
        {
            Chat.Print(Probe.Arm()
                ? "DesHome: video probe armed. The next frame will stall for about half a "
                  + "second while it measures — that is the measurement, not a fault."
                : "DesHome: the video probe is already running.");
            return;
        }

        if (args.Trim().Equals("cost", StringComparison.OrdinalIgnoreCase))
        {
            if (FrameCost.Armed)
            {
                Chat.Print($"DesHome: already measuring, {FrameCost.Remaining:0} seconds left.");
                return;
            }

            FrameCost.Arm(FrameCost.DefaultWindowSeconds);
            Chat.Print($"DesHome: measuring frame cost for {FrameCost.DefaultWindowSeconds} "
                       + "seconds, then writing cost.log. Go and stand wherever you want the "
                       + "answer for.");
            return;
        }

        if (args.Trim().Equals("deps", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var line in Deps.Begin(announceInChat: true)) Chat.Print(line);
            return;
        }

        if (args.Trim().Equals("log", StringComparison.OrdinalIgnoreCase))
        {
            var size = LogUpload.Build(Config, PluginInterface.ConfigDirectory.FullName);
            ShowTroubleshooting();
            Chat.Print($"DesHome: {size / 1024} KB of log is ready. Nothing has been sent — "
                       + "read it in the window that just opened, then press \"Send it\".");
            return;
        }

        if (args.Trim().Equals("audio", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var line in DescribeSpatialAudio()) Chat.Print(line);
            return;
        }

        if (args.Trim().Equals("uipass", StringComparison.OrdinalIgnoreCase))
        {
            var path = System.IO.Path.Combine(PluginInterface.ConfigDirectory.FullName, "uipass.log");
            if (preUi.ArmProbe(path, msg => Chat.Print("DesHome: " + msg)))
                Chat.Print("DesHome: UI pass boundary probe armed — capturing one frame to uipass.log.");
            else if (preUi.Error is { } err)
                Chat.Print($"DesHome: UI pass probe unavailable ({err}).");
            else
                Chat.Print("DesHome: UI pass probe is already running.");
            return;
        }

        if (args.Trim().Equals("preui", StringComparison.OrdinalIgnoreCase)
            || args.Trim().Equals("preui reset", StringComparison.OrdinalIgnoreCase))
        {
            var reset = args.Trim().EndsWith("reset", StringComparison.OrdinalIgnoreCase);
            var stats = preUi.FormatStats(reset) + $" | sceneColor={Game.SceneColorStatus}";
            Log.Information("[pre-ui] " + stats);
            Chat.Print("DesHome: " + stats);
            return;
        }

        if (args.Trim().StartsWith("lightprobe", StringComparison.OrdinalIgnoreCase))
        {
            var lpTrimmed = args.Trim();
            var sub = lpTrimmed.Length > "lightprobe".Length
                ? lpTrimmed["lightprobe".Length..].Trim()
                : string.Empty;

            var tag = sub.Length > 0 ? sub : "snap";
            var cam = Game.GetCamera();
            var lp = Objects.LocalPlayer;
            var sb = new System.Text.StringBuilder();
            sb.AppendLine(Lights.DumpProbe(tag, cam?.Position, lp?.Position, lp?.Rotation));

            if (Game.GetLocation() is { } loc)
            {
                foreach (var s in DevicesHere(loc))
                {
                    if (!s.AmbientLight) continue;
                    var n = s.Normal;
                    sb.AppendLine(
                        $"  screen={s.Name} kind={s.Kind} pos=({s.Position.X:0.00},{s.Position.Y:0.00},{s.Position.Z:0.00}) " +
                        $"rot=({s.RotationDegrees.X:0.0},{s.RotationDegrees.Y:0.0},{s.RotationDegrees.Z:0.0}) " +
                        $"norm=({n.X:0.00},{n.Y:0.00},{n.Z:0.00}) off={s.LightOffset:0.00} rng={s.LightRange:0.00} int={s.LightIntensity:0.00}");
                }
            }

            var text = sb.ToString().TrimEnd();
            Log.Information(text);
            var probePath = System.IO.Path.Combine(PluginInterface.ConfigDirectory.FullName, "lightprobe.log");
            try
            {
                if (!PluginInterface.ConfigDirectory.Exists) PluginInterface.ConfigDirectory.Create();
                System.IO.File.AppendAllText(probePath, LogScrub.Clean(text) + Environment.NewLine);
                Chat.Print($"DesHome: lightprobe logged to {probePath} ({tag}, {Lights.ActiveCount} lights)");
            }
            catch (Exception ex)
            {
                Chat.Print($"DesHome: lightprobe logged to dalamud.log ({tag}); file write failed: {ex.Message}");
            }
            return;
        }

        if (args.Trim().StartsWith("bellprobe", StringComparison.OrdinalIgnoreCase))
        {
            var bpTrimmed = args.Trim();
            var bpSub = bpTrimmed.Length > "bellprobe".Length
                ? bpTrimmed["bellprobe".Length..].Trim().ToLowerInvariant()
                : string.Empty;
            var bpPath = System.IO.Path.Combine(PluginInterface.ConfigDirectory.FullName, "bellprobe.log");

            switch (bpSub)
            {
                case "on":
                    Chat.Print($"DesHome: bellprobe {propSwap.SetProbe(logging: true, swap: false, bpPath)} | log: {bpPath}");
                    break;
                case "swap":
                    Chat.Print($"DesHome: bellprobe {propSwap.SetProbe(logging: true, swap: true, bpPath)} | log: {bpPath}");
                    break;
                case "snd":
                    Chat.Print($"DesHome: bellprobe {propSwap.SetSoundProbe(true, bpPath)} | log: {bpPath}");
                    break;
                case "redraw":
                    Chat.Print($"DesHome: bellprobe redraw ({propSwap.TriggerBellRedraw(bpPath)}) | log: {bpPath}");
                    break;
                case "off":
                    Chat.Print($"DesHome: bellprobe {propSwap.SetProbe(logging: false, swap: false, bpPath)} | log: {bpPath}");
                    break;
                case "":
                case "status":
                    Chat.Print($"DesHome: bellprobe {propSwap.GetStatus()} | usage: on|swap|snd|redraw|off | log: {bpPath}");
                    break;
                default:
                    Chat.Print("DesHome: bellprobe usage: /deshome bellprobe [on|swap|snd|redraw|off|status]");
                    break;
            }
            return;
        }

        if (args.Trim().StartsWith("collprobe", StringComparison.OrdinalIgnoreCase))
        {
            var cpTrimmed = args.Trim();
            var cpSub = cpTrimmed.Length > "collprobe".Length
                ? cpTrimmed["collprobe".Length..].Trim()
                : string.Empty;
            var parts = cpSub.Length > 0
                ? cpSub.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                : Array.Empty<string>();
            var verb = parts.Length > 0 ? parts[0].ToLowerInvariant() : "dump";

            var cpPath = System.IO.Path.Combine(PluginInterface.ConfigDirectory.FullName, "collprobe.log");

            if (verb == "clear")
            {
                Collisions.ClearProbe();
                var clearMsg = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}] clear (managedActive={Collisions.ActiveManagedCount})";
                try
                {
                    if (!PluginInterface.ConfigDirectory.Exists) PluginInterface.ConfigDirectory.Create();
                    System.IO.File.AppendAllText(cpPath, clearMsg + Environment.NewLine);
                }
                catch { }
                Log.Information("[collprobe] " + clearMsg);
                Chat.Print("DesHome: collprobe cleared.");
                return;
            }

            if (verb == "test")
            {
                var lp = Objects.LocalPlayer;
                if (lp is null)
                {
                    Chat.Print("DesHome: collprobe test requires a loaded character.");
                    return;
                }

                var useBox = parts.Length >= 2 && parts[1].Equals("box", StringComparison.OrdinalIgnoreCase);
                ulong? overrideLayer = null;
                if (parts.Length >= 3)
                {
                    var rawHex = parts[2].StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                        ? parts[2][2..]
                        : parts[2];
                    if (ulong.TryParse(rawHex, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
                        overrideLayer = parsed;
                }

                var msg = Collisions.SpawnProbeWall(lp.Position, lp.Rotation, useBox, overrideLayer, null, null);
                var logLine = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}] test: {msg}";
                try
                {
                    if (!PluginInterface.ConfigDirectory.Exists) PluginInterface.ConfigDirectory.Create();
                    System.IO.File.AppendAllText(cpPath, LogScrub.Clean(logLine) + Environment.NewLine);
                }
                catch { }
                Log.Information("[collprobe] " + msg);
                Chat.Print("DesHome: collprobe " + msg);
                return;
            }

            var cam = Game.GetCamera();
            Vector3? camFwd = null;
            if (cam is { } c)
            {
                var mid = Vector4.Transform(new Vector4(0f, 0f, 0.5f, 1f), c.InverseViewProjection);
                if (MathF.Abs(mid.W) > 1e-6f && float.IsFinite(mid.W))
                    camFwd = new Vector3(mid.X, mid.Y, mid.Z) / mid.W - c.Position;
            }

            var dumpText = Collisions.DumpProbe(
                cam?.Position,
                camFwd,
                Objects.LocalPlayer?.Position,
                Objects.LocalPlayer?.Rotation);
            Log.Information(dumpText.TrimEnd());
            try
            {
                if (!PluginInterface.ConfigDirectory.Exists) PluginInterface.ConfigDirectory.Create();
                System.IO.File.AppendAllText(cpPath, LogScrub.Clean(dumpText) + Environment.NewLine);
                Chat.Print($"DesHome: collprobe dump saved to {cpPath}");
            }
            catch (Exception ex)
            {
                Chat.Print($"DesHome: collprobe logged to dalamud.log; file write failed: {ex.Message}");
            }
            return;
        }

        if (args.Trim().StartsWith("skyprobe", StringComparison.OrdinalIgnoreCase))
        {
            var spTrimmed = args.Trim();
            var spSub = spTrimmed.Length > "skyprobe".Length
                ? spTrimmed["skyprobe".Length..].Trim()
                : string.Empty;
            var parts = spSub.Length > 0
                ? spSub.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                : Array.Empty<string>();
            var verb = parts.Length > 0 ? parts[0].ToLowerInvariant() : "dump";
            var spPath = System.IO.Path.Combine(PluginInterface.ConfigDirectory.FullName, "skyprobe.log");

            switch (verb)
            {
                case "time":
                {
                    if (parts.Length < 2
                        || !float.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var hour))
                    {
                        Chat.Print("DesHome: skyprobe usage: /deshome skyprobe time <0..24>");
                        return;
                    }
                    var msg = SkyProbe.SetTimeHours(hour);
                    try
                    {
                        if (!PluginInterface.ConfigDirectory.Exists) PluginInterface.ConfigDirectory.Create();
                        System.IO.File.AppendAllText(spPath, $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}] {msg}" + Environment.NewLine);
                    }
                    catch { }
                    Log.Information("[skyprobe] " + msg);
                    Chat.Print("DesHome: skyprobe " + msg);
                    return;
                }
                default:
                {
                    var dumpText = SkyProbe.Dump(Data, ClientState.TerritoryType, Game.GetLocation(), skyManager, out var summary);
                    Log.Information(dumpText.TrimEnd());
                    try
                    {
                        if (!PluginInterface.ConfigDirectory.Exists) PluginInterface.ConfigDirectory.Create();
                        System.IO.File.AppendAllText(spPath, LogScrub.Clean(dumpText) + Environment.NewLine);
                        Chat.Print($"DesHome: skyprobe {summary} | saved to {spPath}");
                    }
                    catch (Exception ex)
                    {
                        Chat.Print($"DesHome: skyprobe {summary} | file write failed: {ex.Message}");
                    }
                    return;
                }
            }
        }

        if (args.Trim().StartsWith("camprobe", StringComparison.OrdinalIgnoreCase))
        {
            var cpTrim = args.Trim();
            var cpSub = cpTrim.Length > "camprobe".Length
                ? cpTrim["camprobe".Length..].Trim().ToLowerInvariant()
                : string.Empty;

            if (cpSub == "arm")
            {
                Focus.ProbeArmed = !Focus.ProbeArmed;
                Chat.Print($"DesHome: camprobe hold-ring {(Focus.ProbeArmed ? "ARMED (hold LMB 0.75s on any screen)" : "DISARMED")}.");
                return;
            }

            if (cpSub == "off")
            {
                Focus.ProbeArmed = false;
                Focus.Exit("command-off");
                Chat.Print("DesHome: camprobe off.");
                return;
            }

            if (cpSub == "dump")
            {
                var dump = Focus.DumpDiagnostics(Game.GetCamera());
                Chat.Print("DesHome: " + dump);
                return;
            }

            var cam = Game.GetCamera();
            var loc = Game.GetLocation();
            if (cam is null || loc is null)
            {
                Chat.Print("DesHome: camprobe requires being inside a house.");
                return;
            }

            FillScreensHere(loc.Value, updateScreensScratch);
            var picked = ScreenAim.Pick(cam.Value, updateScreensScratch);
            if (picked is null || picked.IsDoor || picked.Kind is not (ScreenPlacement.EmitterKind.Video or ScreenPlacement.EmitterKind.Info))
            {
                var bestDist = float.MaxValue;
                ScreenPlacement? nearest = null;
                for (var i = 0; i < updateScreensScratch.Count; i++)
                {
                    var s = updateScreensScratch[i];
                    if (!s.Enabled || !s.Powered || s.IsDoor
                        || s.Kind is not (ScreenPlacement.EmitterKind.Video or ScreenPlacement.EmitterKind.Info))
                        continue;
                    var d = Vector3.Distance(cam.Value.Position, s.Position);
                    if (d < bestDist)
                    {
                        bestDist = d;
                        nearest = s;
                    }
                }
                picked = nearest;
            }

            if (picked is null)
            {
                Chat.Print("DesHome: camprobe found no Video/Info screen in this house.");
                return;
            }

            Focus.TryFocus(picked, loc, ClientState.TerritoryType, cam, out var focusMsg);
            Chat.Print("DesHome: " + focusMsg);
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

                System.IO.File.AppendAllText(path, LogScrub.Clean(text) + Environment.NewLine);
                Chat.Print($"DesHome: interface dumped to {path}");
            }
            catch (Exception ex)
            {
                Chat.Print($"DesHome: could not write the dump: {ex.Message}");
            }
            return;
        }

        if (!placementWindow.IsOpen)
        {
            placementWindow.IsOpen = true;
            placementWindow.Minimized = false;
        }
        else
        {
            placementWindow.IsOpen = false;
        }
    }

    private readonly List<ScreenPlacement> drawScreensScratch = new(16);
    private readonly List<ScreenPlacement> updateScreensScratch = new(16);

    private void FillScreensHere(GameView.HouseLocation location, List<ScreenPlacement> into, bool poweredOnly = false)
    {
        into.Clear();
        if (!Rooms.HasOwnedRoomFor(location.Id.ToString()))
        {
            var own = Config.Screens;
            for (var i = 0; i < own.Count; i++)
            {
                var s = own[i];
                if (s.Enabled && (!poweredOnly || s.Powered) && location.Matches(s))
                    into.Add(s);
            }
        }

        var shared = Rooms.Screens;
        for (var i = 0; i < shared.Count; i++)
        {
            var s = shared[i];
            if (s.Enabled && (!poweredOnly || s.Powered) && location.Matches(s))
                into.Add(s);
        }

        if (buildWindow.ActiveSharedDraftHouseId == location.Id)
        {
            var draft = buildWindow.ActiveSharedDraftScreens;
            for (var i = 0; i < draft.Count; i++)
            {
                var s = draft[i];
                if (s.Enabled && (!poweredOnly || s.Powered) && location.Matches(s))
                    into.Add(s);
            }
        }
    }

    internal int DeviceCountHere(GameView.HouseLocation location)
    {
        var count = 0;
        if (!Rooms.HasOwnedRoomFor(location.Id.ToString()))
        {
            var own = Config.Screens;
            for (var i = 0; i < own.Count; i++)
            {
                var s = own[i];
                if (s.Enabled && location.Matches(s)) count++;
            }
        }

        var shared = Rooms.Screens;
        for (var i = 0; i < shared.Count; i++)
        {
            var s = shared[i];
            if (s.Enabled && location.Matches(s)) count++;
        }

        if (buildWindow.ActiveSharedDraftHouseId == location.Id)
        {
            var draft = buildWindow.ActiveSharedDraftScreens;
            for (var i = 0; i < draft.Count; i++)
            {
                var s = draft[i];
                if (s.Enabled && location.Matches(s)) count++;
            }
        }

        return count;
    }

    private bool AnyScreensHere(GameView.HouseLocation location)
    {
        if (!Rooms.HasOwnedRoomFor(location.Id.ToString()))
        {
            var own = Config.Screens;
            for (var i = 0; i < own.Count; i++)
                if (own[i].Enabled && location.Matches(own[i])) return true;
        }
        var shared = Rooms.Screens;
        for (var i = 0; i < shared.Count; i++)
            if (shared[i].Enabled && location.Matches(shared[i])) return true;
        if (buildWindow.ActiveSharedDraftHouseId == location.Id)
        {
            var draft = buildWindow.ActiveSharedDraftScreens;
            for (var i = 0; i < draft.Count; i++)
                if (draft[i].Enabled && location.Matches(draft[i])) return true;
        }
        return false;
    }

    private IEnumerable<ScreenPlacement> ScreensHere(GameView.HouseLocation location)
    {
        if (!Rooms.HasOwnedRoomFor(location.Id.ToString()))
        {
            foreach (var s in Config.Screens)
                if (s.Enabled && location.Matches(s)) yield return s;
        }
        foreach (var s in Rooms.Screens)
            if (s.Enabled && location.Matches(s)) yield return s;
        if (buildWindow.ActiveSharedDraftHouseId == location.Id)
        {
            foreach (var s in buildWindow.ActiveSharedDraftScreens)
                if (s.Enabled && location.Matches(s)) yield return s;
        }
    }

    internal void PruneLocalScreensForHouse(ulong houseId)
    {
        if (houseId == 0) return;
        var removed = Config.Screens.RemoveAll(s => s.HouseId == houseId);
        if (removed > 0) Config.Save();
    }

    private IEnumerable<ScreenPlacement> PoweredScreensHere(GameView.HouseLocation location)
    {
        foreach (var s in ScreensHere(location))
            if (s.Powered) yield return s;
    }

    internal VolumeControl.Target? AimedVolume() => VolumeControl.Aimed;

    private void RefreshVolumeTarget()
    {

        var focusLoc = ClientState.IsLoggedIn ? Game.GetLocation() : null;
        var focusCam = ClientState.IsLoggedIn ? Game.GetCamera() : null;
        Focus.TickFramework(Config.Enabled, ClientState.IsLoggedIn, focusLoc, ClientState.TerritoryType, Condition, ClientState.IsGPosing, focusCam);
        if (wantInteractCursor && Config.Enabled && ClientState.IsLoggedIn && !GameGui.GameUiHidden && !Focus.IsFocused)
            ApplyInteractCursor(true);

        if (!Config.Enabled || !ClientState.IsLoggedIn) { Unaim(); return; }

        if (focusLoc is not { } location) { Unaim(); return; }
        if (focusCam is not { } camera) { Unaim(); return; }

        try
        {
            FillScreensHere(location, updateScreensScratch);
            VolumeControl.Aim(ScreenAim.Pick(camera, updateScreensScratch));
            Doors.TickFramework(location.Id, updateScreensScratch, Cast, Objects);
            ScreenHint.Near(NearestRadio(updateScreensScratch), updateScreensScratch.Count > 0);
        }
        catch (InvalidOperationException)
        {

        }
        catch (ArgumentOutOfRangeException)
        {

        }
    }

    private static void Unaim()
    {
        VolumeControl.Aim(null);
        ScreenHint.Near(null, false);
    }

    private ScreenPlacement? NearestRadio(IReadOnlyList<ScreenPlacement> screens)
    {
        ScreenPlacement? bestLos = null;
        var bestLosDistance = float.MaxValue;
        ScreenPlacement? bestClose = null;
        var bestCloseDistance = float.MaxValue;
        Vector3? ear = null;

        var closeCap = Spatial.OcclusionError is not null
            ? ScreenHint.NearYalms
            : ScreenHint.PropFallbackYalms;

        for (var i = 0; i < screens.Count; i++)
        {
            var s = screens[i];
            if (!IsSilentSpeaker(s)) continue;

            ear ??= SpatialAudio.Ear();
            if (ear is not { } at) return null;

            var distance = Vector3.Distance(at, s.Position);
            if (distance > SpatialAudio.SilenceYalms) continue;

            if (Spatial.HasRadioLineOfSight(s, at))
            {
                if (distance < bestLosDistance)
                {
                    bestLosDistance = distance;
                    bestLos = s;
                }
            }
            else if (distance <= closeCap && distance < bestCloseDistance)
            {
                bestCloseDistance = distance;
                bestClose = s;
            }
        }

        return bestLos ?? bestClose;
    }

    internal IEnumerable<ScreenPlacement> DevicesHere(GameView.HouseLocation location)
        => ScreensHere(location);

    internal bool SetPower(ScreenPlacement screen, bool on)
    {
        var synced = Cast.PowerOverrideFor(screen.Name);
        if (screen.Powered == on && synced == on) return false;
        screen.Powered = on;
        Config.Save();

        if (on)
        {
            RetryGivenUpSources(screen);
            if (screen.Kind == ScreenPlacement.EmitterKind.Video)
            {
                tvLastActiveMs[VolumeControl.KeyFor(screen)] = Relay.Live
                    ? Cast.RelayNowMs()
                    : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            }
        }

        if (Relay.Live && RelayRoomForHere.Length > 0
            && Game.GetLocation() is { } loc && loc.Matches(screen))
            Cast.SetScreenPower(screen.Name, on);

        if (!on && screen.Kind is ScreenPlacement.EmitterKind.Video or ScreenPlacement.EmitterKind.Music)
        {
            var ch = ScreenPlacement.NormaliseChannel(screen.Channel);
            var here = Game.GetLocation();
            var otherPoweredOnChannel = false;
            if (here is { } loc2)
            {
                foreach (var d in ScreensHere(loc2))
                {
                    if (ReferenceEquals(d, screen) || !d.Enabled || !d.Powered) continue;
                    if (d.Kind is not (ScreenPlacement.EmitterKind.Video or ScreenPlacement.EmitterKind.Music)) continue;
                    if (string.Equals(ScreenPlacement.NormaliseChannel(d.Channel), ch, StringComparison.Ordinal))
                    {
                        otherPoweredOnChannel = true;
                        break;
                    }
                }
            }

            if (!otherPoweredOnChannel)
            {
                var cs = Casts.ForChannel(ch);
                var castSrc = cs.Current?.Source;
                cs.StopCast();
                if (!cs.Queue.Autoplay && !cs.Queue.Repeat)
                    cs.Queue.Clear();
                if (castSrc is { Length: > 0 }) DropOrphanedSource(castSrc, screen, here);
                for (var i = 0; i < screen.Sources.Count; i++)
                    DropOrphanedSource(screen.Sources[i], screen, here);
            }
        }

        return true;
    }

    private void DropOrphanedSource(
        string rawSrc, ScreenPlacement turnedOff, GameView.HouseLocation? here)
    {
        var path = NormalisePath(rawSrc);
        if (path.Length == 0) return;

        if (here is { } loc)
        {
            foreach (var d in ScreensHere(loc))
            {
                if (ReferenceEquals(d, turnedOff) || !d.Enabled || !d.Powered) continue;
                var slides = ExpandSources(d);
                for (var i = 0; i < slides.Count; i++)
                {
                    if (string.Equals(NormalisePath(slides[i]), path, StringComparison.Ordinal))
                        return;
                }
            }
        }

        DropCastContent(path);
    }

    private void ApplySyncedPower(ScreenPlacement s)
    {
        if (Cast.PowerOverrideFor(s.Name) is { } syncedOn && s.Powered != syncedOn)
        {
            s.Powered = syncedOn;
            if (syncedOn) RetryGivenUpSources(s);
        }
    }

    private void RetryGivenUpSources(ScreenPlacement screen)
    {
        foreach (var src in screen.Sources)
        {
            var path = NormalisePath(src);
            if (path.Length == 0) continue;
            if (!content.TryGetValue(path, out var e) || !e.VideoGaveUp) continue;

            LogVideo("switched on again, so the link that was given up on gets another go");
            ForgetContent(path);
        }
    }

    internal bool TogglePower(ScreenPlacement screen) => SetPower(screen, !screen.Powered);

    internal static bool IsSilentSpeaker(ScreenPlacement s)
    {
        if (s.Kind == ScreenPlacement.EmitterKind.Music) return true;
        if (s.Kind == ScreenPlacement.EmitterKind.Info) return false;
        if (s.Sources.Count == 0) return false;

        foreach (var src in s.Sources)
            if (!IsMusicSource(src)) return false;

        return true;
    }

    private void RelayTick()
    {

        Identity.Pump();

        if (!string.IsNullOrWhiteSpace(Config.RelayUrl))
        {

            Identity.MintIfMissing(Config.RelayUrl);

            if (!Identity.Busy)
            {
                var room = RelayRoomHere();
                if (room.Length > 0) Relay.Connect(Config.RelayUrl, room, Config.RelayToken);

                else if (Relay.State != RelayClient.Status.Off) Relay.Disconnect();
            }
        }
        else if (Relay.State != RelayClient.Status.Off) Relay.Disconnect();

        Rooms.Tick(Game.GetLocation()?.Id.ToString());
        CastSync.MaxPublishBytes = Rooms.ServerMaxPublishBytes;

        if (Relay.Room != castRoom)
        {
            castRoom = Relay.Room;
            Casts.OnRoomChanged();
            Boards.ClearHouse();
            lock (prefetchLock) prefetchedSources.Clear();
            screenFade.Clear();
            screenPowerAnim.Clear();
        }

        if (Relay.ConsumeRelayRestarted()) Casts.OnRelayRestarted();

        var locNow = Config.Enabled && ClientState.IsLoggedIn ? Game.GetLocation() : null;
        Casts.SetHouse(locNow?.Id ?? 0);

        const int maxDrainPerFrame = 64;
        var drained = 0;
        while (drained < maxDrainPerFrame && Relay.TryDequeue(out var ev) && ev is not null)
        {

            Log.Debug($"[relay] {ev.Type} #{ev.Id} stamped {ev.RelayStampMs}");
            if (ev.Type == "room_updated")
            {
                Rooms.RefreshNow();
            }
            else
            {
                Casts.Handle(ev);
            }
            drained++;
        }

        if (locNow is { } hereLoc)
        {
            FillScreensHere(hereLoc, relayScreensScratch);
            EvaluatePriorityGroups(relayScreensScratch);
            TickIdleTvAutoOff(hereLoc, relayScreensScratch);
            Boards.Tick(relayScreensScratch, Cast);
        }
        else
        {
            relayScreensScratch.Clear();
            priorityGroupMax.Clear();
        }

        Casts.Tick(locNow?.Id ?? 0,
                   locNow is null ? null : ch => ChannelContextFor(ch, relayScreensScratch));
        PollPrefetch();
    }

    private string? castRoom;

    private readonly HashSet<string> prefetchedSources = new(StringComparer.Ordinal);
    private readonly object prefetchLock = new();
    private readonly Dictionary<string, float> screenFade = new(StringComparer.Ordinal);
    private readonly Dictionary<string, float> screenPowerAnim = new(StringComparer.Ordinal);
    private ulong powerAnimHouseId;
    private readonly Dictionary<string, int> priorityGroupMax = new(StringComparer.Ordinal);
    private readonly List<ScreenPlacement> relayScreensScratch = new(16);
    private readonly HashSet<string> priorityActiveSources = new(StringComparer.Ordinal);
    private readonly HashSet<string> priorityPausedSources = new(StringComparer.Ordinal);
    private readonly HashSet<string> activeVideoChannels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ScreenPlacement> primaryVideoByChannel = new(StringComparer.Ordinal);

    private const long TvIdleAutoOffMs = 3_600_000L;
    private readonly Dictionary<string, long> tvLastActiveMs = new(StringComparer.Ordinal);
    private ulong tvIdleHouseId;
    private long nextTvIdleCheckTick;

    private void TickIdleTvAutoOff(GameView.HouseLocation here, List<ScreenPlacement> screens)
    {
        if (tvIdleHouseId != here.Id)
        {
            tvLastActiveMs.Clear();
            tvIdleHouseId = here.Id;
        }

        var nowTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        if (nowTicks < nextTvIdleCheckTick) return;
        nextTvIdleCheckTick = nowTicks + System.Diagnostics.Stopwatch.Frequency;

        var nowMs = Relay.Live ? Cast.RelayNowMs() : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var jitterMs = Math.Abs(StringComparer.Ordinal.GetHashCode(Relay.Tag ?? string.Empty)) % 5000;

        for (var i = 0; i < screens.Count; i++)
        {
            var s = screens[i];
            if (!s.Enabled || !s.Powered || s.Kind != ScreenPlacement.EmitterKind.Video || !s.IdleAutoOff)
                continue;

            var ch = ScreenPlacement.NormaliseChannel(s.Channel);
            var cs = Casts.ForChannel(ch);
            var isActive = cs.State is CastSync.Phase.Waiting or CastSync.Phase.Loading
                || (cs.State == CastSync.Phase.Running
                    && cs.Current is { HeldAtMs: null } cur
                    && (cur.TotalMs <= 0 || nowMs < cur.EpochMs + cur.TotalMs))
                || ReferenceEquals(Focus.FocusedScreen, s);

            if (!isActive)
            {
                var slides = ExpandSources(s);
                for (var j = 0; j < slides.Count; j++)
                {
                    if (content.TryGetValue(NormalisePath(slides[j]), out var ce)
                        && ce.Video is { Running: true, Finished: false })
                    {
                        isActive = true;
                        break;
                    }
                }
            }

            var key = VolumeControl.KeyFor(s);
            if (isActive)
            {
                tvLastActiveMs[key] = nowMs;
                continue;
            }

            if (!tvLastActiveMs.TryGetValue(key, out var lastActive))
            {
                var seeded = Math.Max(Cast.PowerUpdatedAt(s.Name) ?? 0L, cs.LastPlaybackActivityMs);
                if (seeded <= 0 || seeded > nowMs) seeded = nowMs;
                tvLastActiveMs[key] = seeded;
                lastActive = seeded;
            }

            if (nowMs - lastActive >= TvIdleAutoOffMs + jitterMs)
            {
                if (!CanDriveHere(Game.GetLocation())) continue;
                SetPower(s, false);
                tvLastActiveMs.Remove(key);
                Log.Information($"[tv] auto-off after 1h idle: \"{s.Name}\"");
            }
        }
    }

    private void RefreshVideoChannelIndex(List<ScreenPlacement> screens)
    {
        activeVideoChannels.Clear();
        primaryVideoByChannel.Clear();
        for (var i = 0; i < screens.Count; i++)
        {
            var s = screens[i];
            if (!s.Enabled || !s.Powered || s.Kind != ScreenPlacement.EmitterKind.Video) continue;
            var ch = ScreenPlacement.NormaliseChannel(s.Channel);
            activeVideoChannels.Add(ch);
            primaryVideoByChannel.TryAdd(ch, s);
        }
    }

    private bool TryGetBoostOverlay(ScreenPlacement s, out string boostCh, out List<string> sources)
    {
        boostCh = string.Empty;
        sources = null!;
        if (s.Kind != ScreenPlacement.EmitterKind.Music) return false;
        if (!ScreenPlacement.TryResolveBoostChannel(s.BoostChannel, out boostCh)) return false;

        var hasVideo = activeVideoChannels.Contains(boostCh);
        if (Casts.ForChannel(boostCh).ActiveChannelOverlay(s.HouseId, musicOnly: !hasVideo) is { Count: > 0 } castOverlay)
        {
            sources = castOverlay;
            return true;
        }

        if (primaryVideoByChannel.TryGetValue(boostCh, out var pv) && pv.Sources.Count > 0)
        {
            for (var i = 0; i < pv.Sources.Count; i++)
            {
                var src = pv.Sources[i];
                if (!IsVideoSource(src)) continue;
                if (content.TryGetValue(NormalisePath(src), out var ce)
                    && ce.Video is { Running: true, Finished: false })
                {
                    sources = pv.Sources;
                    return true;
                }
            }
        }

        return false;
    }

    private void EvaluatePriorityGroups(List<ScreenPlacement> screens)
    {
        RefreshVideoChannelIndex(screens);
        priorityGroupMax.Clear();
        for (var i = 0; i < screens.Count; i++)
        {
            var s = screens[i];
            s.BoostActive = s.Enabled && s.Powered && TryGetBoostOverlay(s, out _, out _);
            if (!s.Enabled || !s.Powered || s.BoostActive || s.PriorityGroup.Length == 0) continue;
            if (s.Kind is ScreenPlacement.EmitterKind.Info
                    or ScreenPlacement.EmitterKind.Dampener
                    or ScreenPlacement.EmitterKind.HouseLight
                    or ScreenPlacement.EmitterKind.PropSwap
                    or ScreenPlacement.EmitterKind.GlassPane
                    or ScreenPlacement.EmitterKind.SkySwap
                    or ScreenPlacement.EmitterKind.Whiteboard) continue;

            var ch = ScreenPlacement.NormaliseChannel(s.Channel);
            var cs = Casts.ForChannel(ch);
            bool active;
            if (cs.SourcesForChannel(s.HouseId, s.Name, ch, musicOnly: IsSilentSpeaker(s) && !activeVideoChannels.Contains(ch)) is not null)
            {
                active = cs.Current is { HeldAtMs: null }
                         && cs.State is CastSync.Phase.Running or CastSync.Phase.Waiting or CastSync.Phase.Loading;
            }
            else
            {
                active = false;
                var slides = ExpandSources(s);
                for (var j = 0; j < slides.Count; j++)
                {
                    if (content.TryGetValue(NormalisePath(slides[j]), out var ce)
                        && ce.Video is { Running: true, Finished: false })
                    {
                        active = true;
                        break;
                    }
                }
            }

            if (active)
            {
                priorityGroupMax[s.PriorityGroup] = priorityGroupMax.TryGetValue(s.PriorityGroup, out var cur)
                    ? Math.Max(cur, s.Priority)
                    : s.Priority;
            }
        }

        var dt = Math.Clamp(ImGui.GetIO().DeltaTime, 0f, 0.25f);
        var step = dt / 0.35f;
        for (var i = 0; i < screens.Count; i++)
        {
            var s = screens[i];
            if (s.BoostActive || s.PriorityGroup.Length == 0 || !s.Enabled || !s.Powered
                || s.Kind is ScreenPlacement.EmitterKind.Info
                    or ScreenPlacement.EmitterKind.Dampener
                    or ScreenPlacement.EmitterKind.HouseLight
                    or ScreenPlacement.EmitterKind.PropSwap
                    or ScreenPlacement.EmitterKind.GlassPane
                    or ScreenPlacement.EmitterKind.SkySwap
                    or ScreenPlacement.EmitterKind.Whiteboard)
            {
                s.PriorityDucked = false;
                s.PriorityGain = 1f;
                continue;
            }

            s.PriorityDucked = priorityGroupMax.TryGetValue(s.PriorityGroup, out var maxP) && s.Priority < maxP;
            var target = s.PriorityDucked ? 0f : 1f;
            s.PriorityGain = s.PriorityGain < target
                ? MathF.Min(target, s.PriorityGain + step)
                : MathF.Max(target, s.PriorityGain - step);
        }
    }

    private static (string? Target, bool Ducked, bool HasVideo) ChannelContextFor(string ch, List<ScreenPlacement> screens)
    {
        string? firstTarget = null;
        var allDucked = true;
        var hasVideo = false;
        for (var i = 0; i < screens.Count; i++)
        {
            var s = screens[i];
            if (!s.Enabled || !s.Powered) continue;
            if (s.Kind is ScreenPlacement.EmitterKind.Info
                    or ScreenPlacement.EmitterKind.Dampener
                    or ScreenPlacement.EmitterKind.HouseLight
                    or ScreenPlacement.EmitterKind.PropSwap
                    or ScreenPlacement.EmitterKind.GlassPane
                    or ScreenPlacement.EmitterKind.SkySwap
                    or ScreenPlacement.EmitterKind.Whiteboard) continue;
            if (!string.Equals(ScreenPlacement.NormaliseChannel(s.Channel), ch, StringComparison.Ordinal))
                continue;

            firstTarget ??= s.Name;
            if (s.Kind == ScreenPlacement.EmitterKind.Video) hasVideo = true;
            if (!s.PriorityDucked && !s.BoostActive) allDucked = false;
        }
        return (firstTarget, firstTarget is not null && allDucked, hasVideo);
    }

    private void PollPrefetch()
    {
        if (!Config.Enabled || !ClientState.IsLoggedIn || Game.GetLocation() is null) return;
        if (Deps.YtDlpPath is not { Length: > 0 }) return;

        var channels = Casts.All;
        for (var i = 0; i < channels.Count; i++)
        {
            var nextSrc = channels[i].PrefetchSource;
            if (string.IsNullOrEmpty(nextSrc)) continue;
            if (content.ContainsKey(nextSrc)) continue;

            lock (prefetchLock)
            {
                if (prefetchedSources.Contains(nextSrc)) continue;
                if (prefetchedSources.Count >= 32) prefetchedSources.Clear();
                prefetchedSources.Add(nextSrc);
            }

            var captured = nextSrc;
            _ = System.Threading.Tasks.Task.Run(async () =>
            {
                var ct = videoShutdown.Token;
                try
                {
                    if (ct.IsCancellationRequested) return;
                    var music = IsMusicSource(captured);
                    var page = MediaPageUrl(captured);
                    if (page.Length == 0) return;

                    var ffmpeg = Deps.FfmpegPath;
                    if (!music && string.IsNullOrEmpty(ffmpeg)) return;

                    if (MediaResolver.TryExtractYouTubeId(page) is { } ytId)
                    {
                        var earlyKey = MediaFetch.CacheKey(ytId);
                        if (MediaFetch.TryGetCached(VideoCacheDirectory, earlyKey, music) is not null
                            || MediaFetch.IsInFlight(earlyKey, music))
                            return;
                    }

                    var resolver = new MediaResolver(Deps, LogVideo, Config);
                    var (item, stream, fail) = await resolver
                        .ProbeAndResolveAsync(page, wantVideo: !music, ct).ConfigureAwait(false);
                    if (fail is not null || item is null || stream is null) return;
                    if (!music && item.IsDirectLink) return;

                    var key = MediaFetch.CacheKey(item.Id);
                    if (music)
                    {
                        if (stream.AudioUrl is { Length: > 0 } audioUrl)
                        {
                            await MediaFetch.EnsureAudioAsync(
                                VideoCacheDirectory, key, audioUrl, stream.AudioExt,
                                stream.Headers, LogVideo, null,
                                () => !ct.IsCancellationRequested, ct).ConfigureAwait(false);
                        }
                    }

                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    LogVideo($"prefetch: {LogScrub.Clean(ex.Message)}");
                }
            });
        }
    }

    internal string RelayRoomForHere { get; private set; } = string.Empty;

    private ulong lastRelayHouseId;
    private string lastRelayHouseIdStr = string.Empty;

    private string RelayRoomHere()
    {
        if (Game.GetLocation() is { } location)
        {
            if (location.Id != lastRelayHouseId)
            {
                lastRelayHouseId = location.Id;
                lastRelayHouseIdStr = location.Id.ToString();
            }

            var houseId = lastRelayHouseIdStr;

            if (Rooms.MyRoomIdFor(houseId) is { Length: > 0 } mine && !Config.IsPaused(mine))
                RelayRoomForHere = mine;
            else if (RoomFollowedHere(houseId) is { } followed)
                RelayRoomForHere = followed;
        }

        return RelayRoomForHere;
    }

    private string? RoomFollowedHere(string houseId)
    {
        string? bestId = null;
        var bestTier = -1;

        foreach (var room in Rooms.Rooms)
        {
            if (room.HouseId != houseId) continue;
            if (Config.IsPaused(room.Id)) continue;
            if (room.Mine) return room.Id;
            var tier = RoomService.TierOf(room);
            if (tier > bestTier)
            {
                bestTier = tier;
                bestId = room.Id;
            }
        }

        return bestId;
    }

    private void DropCastContent(string source)
    {
        var path = NormalisePath(source);
        if (path.Length == 0 || !content.Remove(path, out var stale)) return;

        stale.Dropped = true;
        stale.Video?.StopAudio();

        var corpse = stale.Video;
        stale.Video = null;
        stale.ReleaseContent();

        if (corpse is not null) _ = System.Threading.Tasks.Task.Run(() => corpse.Dispose());
    }

    private void OnUpdate(IFramework framework)
    {
        preUi.Tick();
        propSwap.Tick(
            Game,
            Condition[ConditionFlag.BetweenAreas] || Condition[ConditionFlag.BetweenAreas51],
            Condition[ConditionFlag.OccupiedSummoningBell]);

        if (!FrameCost.Armed)
        {
            UpdateFrame();
            return;
        }

        FrameCost.BeginUpdate();

        var opened = FrameCost.Open();
        try
        {
            UpdateFrame();
        }
        finally
        {
            FrameCost.Span(FrameCost.Slot.UpdateTotal, opened.Ticks, opened.Bytes);
        }
    }

    private void UpdateFrame()
    {

        RefreshVolumeTarget();
        VolumeControl.TickKeys();

        FrameCost.Mark(FrameCost.Slot.Keys);

        TickDynamicLights();
        TickYardPrefetch();
        UpdateFocusMute();
        SyncPropSwaps();
        SyncHouseSky();
        SyncCollisions();

        if (anyUnloadedInHouse && Config.Enabled && ClientState.IsLoggedIn && Dormancy.Awake
            && !Condition[ConditionFlag.BetweenAreas] && !Condition[ConditionFlag.BetweenAreas51])
        {
            var nowTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            var losIntervalTicks = (long)(System.Diagnostics.Stopwatch.Frequency * 0.12);
            if (nowTicks - lastLosRefreshTicks >= losIntervalTicks)
            {
                lastLosRefreshTicks = nowTicks;
                var losLoc = Game.GetLocation();
                var losEar = SpatialAudio.Ear();
                if (losLoc is not null && losEar is not null)
                {
                    FillScreensHere(losLoc.Value, updateScreensScratch, poweredOnly: true);
                    var count = updateScreensScratch.Count;
                    if (count > 0)
                    {
                        var probed = 0;
                        for (var k = 0; k < count && probed < 12; k++)
                        {
                            var idx = (losRefreshCursor + k) % count;
                            var s = updateScreensScratch[idx];
                            if (s.Kind is not (ScreenPlacement.EmitterKind.Info or ScreenPlacement.EmitterKind.Video))
                                continue;
                            s.LoadLosVisible = Spatial.HasDirectLineOfSight(s, losEar.Value);
                            probed++;
                        }
                        losRefreshCursor = (losRefreshCursor + Math.Max(probed, 1)) % count;
                    }
                }
            }
        }

        if (System.Threading.Volatile.Read(ref videosWithAudio) == 0) return;

        if (!Config.Enabled) { preUi.ClearFrameAndDeactivate(); return; }
        if (!ClientState.IsLoggedIn) { preUi.ClearFrameAndDeactivate(); return; }

        if (Dormancy.Awake
            && !Condition[ConditionFlag.BetweenAreas]
            && !Condition[ConditionFlag.BetweenAreas51]
            && (Game.Ready || Game.Initialise()))
        {
            if (!Renderer.Initialised) Renderer.Initialise();
            else if (!idleFramesBuilt) EnsureIdleFrames();
        }

        var location = Game.GetLocation();
        if (location is null) return;

        var ear = SpatialAudio.Ear();
        if (ear is null) return;

        try
        {
            FillScreensHere(location.Value, updateScreensScratch, poweredOnly: true);
            Spatial.Tick(ear.Value, updateScreensScratch, Game.InTheOpen());
        }
        catch (InvalidOperationException)
        {
        }
        catch (ArgumentOutOfRangeException)
        {
        }

        FrameCost.Mark(FrameCost.Slot.Spatial);
    }

    private bool CollectKnownPropSwapHouseMasks(ulong activeDraftHouseId, Dictionary<ulong, uint> into)
    {
        into.Clear();

        void AddEntry(ScreenPlacement s)
        {
            if (!s.Enabled || !s.Powered || s.Kind != ScreenPlacement.EmitterKind.PropSwap || s.HouseId == 0)
                return;
            var idx = PropSwapManager.PresetIndexOf(
                string.IsNullOrWhiteSpace(s.PropSwapId) ? PropSwapManager.DefaultPresetId : s.PropSwapId);
            if (idx < 0 || idx >= 32) return;
            var bit = 1u << idx;
            into[s.HouseId] = into.TryGetValue(s.HouseId, out var prev) ? (prev | bit) : bit;
        }

        var own = Config.Screens;
        for (var i = 0; i < own.Count; i++)
        {
            var s = own[i];
            if (s.HouseId == 0 || s.HouseId == activeDraftHouseId) continue;
            if (Rooms.HasOwnedRoomFor(s.HouseId.ToString())) continue;
            AddEntry(s);
        }

        var shared = Rooms.Screens;
        for (var i = 0; i < shared.Count; i++)
        {
            var s = shared[i];
            if (s.HouseId == 0 || s.HouseId == activeDraftHouseId) continue;
            AddEntry(s);
        }

        if (activeDraftHouseId != 0)
        {
            var draft = buildWindow.ActiveSharedDraftScreens;
            for (var i = 0; i < draft.Count; i++)
                AddEntry(draft[i]);
        }

        return into.Count > 0;
    }

    private void SyncPropSwaps()
    {
        if (!Config.Enabled || !ClientState.IsLoggedIn)
        {
            propSwapHouseMasksScratch.Clear();
            propSwap.UpdateKnownHouseSwaps(propSwapHouseMasksScratch);
            propSwap.SyncHouseSwaps(0, Array.Empty<string>(), keepHooksArmed: false);
            return;
        }

        if (Condition[ConditionFlag.BetweenAreas] || Condition[ConditionFlag.BetweenAreas51])
            return;

        var hasAnyKnown = Dormancy.Awake
            && CollectKnownPropSwapHouseMasks(buildWindow.ActiveSharedDraftHouseId, propSwapHouseMasksScratch);
        if (!hasAnyKnown)
            propSwapHouseMasksScratch.Clear();
        propSwap.UpdateKnownHouseSwaps(propSwapHouseMasksScratch);

        var loc = Game.GetLocation();
        if (loc is null)
        {
            if (hasAnyKnown)
            {
                var plot = Game.GetOutdoorPlot();
                if (plot is { } p)
                {
                    ulong matchedHouse = 0;
                    uint matchedMask = 0;
                    foreach (var kv in propSwapHouseMasksScratch)
                    {
                        if (kv.Value != 0 && p.MatchesHouseId(kv.Key))
                        {
                            matchedHouse = kv.Key;
                            matchedMask = kv.Value;
                            break;
                        }
                    }
                    propSwap.SetYardHint(matchedHouse, matchedMask);
                }
            }
            else
            {
                propSwap.SetYardHint(0, 0);
            }
            propSwap.SyncHouseSwaps(0, Array.Empty<string>(), keepHooksArmed: hasAnyKnown);
            return;
        }

        var here = loc.Value;
        propSwapIdsScratch.Clear();
        if (buildWindow.ActiveSharedDraftHouseId == here.Id)
        {
            var draft = buildWindow.ActiveSharedDraftScreens;
            for (var i = 0; i < draft.Count; i++)
            {
                var s = draft[i];
                if (s.Enabled && s.Powered && s.Kind == ScreenPlacement.EmitterKind.PropSwap && here.Matches(s))
                    propSwapIdsScratch.Add(s.PropSwapId);
            }
        }
        else
        {
            if (!Rooms.HasOwnedRoomFor(here.Id.ToString()))
            {
                var own = Config.Screens;
                for (var i = 0; i < own.Count; i++)
                {
                    var s = own[i];
                    if (s.Enabled && s.Powered && s.Kind == ScreenPlacement.EmitterKind.PropSwap && here.Matches(s))
                        propSwapIdsScratch.Add(s.PropSwapId);
                }
            }

            var shared = Rooms.Screens;
            for (var i = 0; i < shared.Count; i++)
            {
                var s = shared[i];
                if (s.Enabled && s.Powered && s.Kind == ScreenPlacement.EmitterKind.PropSwap && here.Matches(s))
                    propSwapIdsScratch.Add(s.PropSwapId);
            }
        }

        propSwap.SyncHouseSwaps(here.Id, propSwapIdsScratch, keepHooksArmed: hasAnyKnown);
    }

    private unsafe bool ShouldMuteUnfocused()
    {
        if (Config.UnfocusedAudio == Configuration.UnfocusedAudioMode.KeepPlaying)
            return false;

        var fw = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework.Instance();
        if (fw == null || !fw->WindowInactive)
            return false;

        if (Config.UnfocusedAudio == Configuration.UnfocusedAudioMode.AlwaysMute)
            return true;

        var playInBg = GameConfig.System.TryGetBool(nameof(Dalamud.Game.Config.SystemConfigOption.IsSoundAlways), out var a) && a;
        var bgmInBg = GameConfig.System.TryGetBool(nameof(Dalamud.Game.Config.SystemConfigOption.IsSoundBgmAlways), out var b) && b;
        return !(playInBg && bgmInBg);
    }

    private void UpdateFocusMute()
    {
        var muted = ShouldMuteUnfocused();
        VolumeControl.SetFocusMuted(muted);
        if (muted == lastFocusMuted) return;
        lastFocusMuted = muted;
        foreach (var e in content.Values)
            e.Video?.SetFocusMuted(muted);
    }

    private void SyncHouseSky()
    {
        if (!Config.Enabled || !ClientState.IsLoggedIn)
        {
            skyManager.SyncHouseSky(false, null, false, 21f, 1f, 0f, 0f);
            return;
        }

        var loc = Game.GetLocation();
        if (loc is null)
        {
            skyManager.SyncHouseSky(false, null, false, 21f, 1f, 0f, 0f);
            return;
        }

        var here = loc.Value;
        ScreenPlacement? active = null;
        void Consider(IReadOnlyList<ScreenPlacement> list)
        {
            for (var i = 0; i < list.Count; i++)
            {
                var s = list[i];
                if (!s.Enabled || !s.Powered || s.Kind != ScreenPlacement.EmitterKind.SkySwap || !here.Matches(s))
                    continue;
                if (active is null || s.Priority > active.Priority)
                    active = s;
            }
        }

        if (buildWindow.ActiveSharedDraftHouseId == here.Id)
        {
            Consider(buildWindow.ActiveSharedDraftScreens);
        }
        else
        {
            if (!Rooms.HasOwnedRoomFor(here.Id.ToString()))
                Consider(Config.Screens);
            Consider(Rooms.Screens);
        }

        if (active is null)
            skyManager.SyncHouseSky(false, null, false, 21f, 1f, 0f, 0f);
        else
            skyManager.SyncHouseSky(
                true,
                active.SkyPresetId,
                active.SkyTimeLocked,
                active.SkyTimeHour,
                active.SkyBrightness,
                active.SkyLightBlend,
                active.SkyFogBlend);
    }

    private void CancelYardPrefetch()
    {
        var cts = yardPrefetchCts;
        if (cts is null) return;
        yardPrefetchCts = null;
        try { cts.Cancel(); } catch { }
        try { cts.Dispose(); } catch { }
    }

    private void TickYardPrefetch()
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (now < nextYardPollTicks) return;
        nextYardPollTicks = now + YardPollIntervalTicks;

        if (!Dormancy.Awake || !Config.Enabled || !Config.PrefetchYardImages || !ClientState.IsLoggedIn)
        {
            CancelYardPrefetch();
            yardCandidatePlot = null;
            yardPrefetchedPlot = null;
            return;
        }

        var plot = Game.GetOutdoorPlot();
        if (plot is not { } p)
        {
            CancelYardPrefetch();
            yardCandidatePlot = null;
            yardPrefetchedPlot = null;
            return;
        }

        if (yardPrefetchedPlot == p) return;

        if (yardCandidatePlot != p)
        {
            CancelYardPrefetch();
            yardCandidatePlot = p;
            yardCandidateSinceTicks = now;
            return;
        }

        if (now - yardCandidateSinceTicks < YardDwellTicks) return;

        yardPrefetchedPlot = p;

        List<string>? sources = null;
        HashSet<string>? seen = null;
        try
        {
            void CollectFrom(IReadOnlyList<ScreenPlacement> list, bool checkOwned)
            {
                for (var i = 0; i < list.Count; i++)
                {
                    var s = list[i];
                    if (!s.Enabled || !s.Powered) continue;
                    if (s.Kind is ScreenPlacement.EmitterKind.Music
                        or ScreenPlacement.EmitterKind.Dampener
                        or ScreenPlacement.EmitterKind.HouseLight
                        or ScreenPlacement.EmitterKind.PropSwap
                        or ScreenPlacement.EmitterKind.GlassPane
                        or ScreenPlacement.EmitterKind.SkySwap
                        or ScreenPlacement.EmitterKind.Whiteboard) continue;
                    if (!p.MatchesHouseId(s.HouseId)) continue;
                    if (checkOwned && Rooms.HasOwnedRoomFor(s.HouseId.ToString())) continue;

                    for (var j = 0; j < s.Sources.Count; j++)
                    {
                        var norm = NormalisePath(s.Sources[j]);
                        if (norm.Length == 0 || !IsWebUrl(norm) || IsTextSource(norm) || IsPlayableMedia(norm))
                            continue;
                        seen ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        if (seen.Add(norm))
                        {
                            sources ??= new List<string>(16);
                            sources.Add(norm);
                        }
                    }
                }
            }

            CollectFrom(Rooms.Screens, checkOwned: false);
            CollectFrom(Config.Screens, checkOwned: true);
        }
        catch (InvalidOperationException)
        {
            yardPrefetchedPlot = null;
            return;
        }
        catch (ArgumentOutOfRangeException)
        {
            yardPrefetchedPlot = null;
            return;
        }

        if (sources is not { Count: > 0 }) return;

        CancelYardPrefetch();
        var cts = new System.Threading.CancellationTokenSource();
        yardPrefetchCts = cts;
        var ct = cts.Token;

        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            try
            {
                var urls = new List<string>(Math.Min(MaxYardPrefetchImages, sources.Count * 4));
                var urlSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                for (var i = 0; i < sources.Count && urls.Count < MaxYardPrefetchImages; i++)
                {
                    if (ct.IsCancellationRequested) return;
                    var src = sources[i];

                    if (Albums.IsAlbum(src))
                    {
                        try
                        {
                            var albumImages = await Albums.PrefetchAsync(src, ct).ConfigureAwait(false);
                            for (var j = 0; j < albumImages.Count && urls.Count < MaxYardPrefetchImages; j++)
                            {
                                var img = NormalisePath(albumImages[j]);
                                if (img.Length > 0 && IsWebUrl(img) && !IsTextSource(img) && !IsPlayableMedia(img) && urlSeen.Add(img))
                                    urls.Add(img);
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            return;
                        }
                        catch (Exception ex)
                        {
                            Log.Debug(LogScrub.Clean($"[prefetch] album skipped '{src}': {ex.Message}"));
                        }
                    }
                    else if (urlSeen.Add(src))
                    {
                        urls.Add(src);
                    }
                }

                for (var i = 0; i < urls.Count; i++)
                {
                    if (ct.IsCancellationRequested) return;
                    var url = urls[i];
                    if (Cache.IsFresh(url)) continue;

                    try
                    {
                        await FetchImageAsync(url).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        Log.Debug(LogScrub.Clean($"[prefetch] skipped '{url}': {ex.Message}"));
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    internal readonly SpatialAudio Spatial = new();
    internal readonly WorldLightManager Lights = new();
    internal readonly CollisionManager Collisions = new();
    internal readonly DoorManager Doors = new();
    internal readonly FocusCamera Focus = new();
    internal readonly WhiteboardManager Boards = new();
    internal readonly StoryboardManager Storyboards = new();
    private readonly List<ScreenPlacement> collisionScreensScratch = new(32);

    internal void ToggleDoor(ScreenPlacement? s)
    {
        if (s is null || !s.IsDoor) return;
        Doors.ToggleDoor(s, Cast);
    }

    private readonly object lightRequestsLock = new();
    private readonly List<WorldLightManager.LightRequest> lightRequestsStaging = new(WorldLightManager.MaxLights);
    private readonly List<WorldLightManager.LightRequest> lightRequestsSnapshot = new(WorldLightManager.MaxLights);
    private ulong lightRequestsHouseId;
    private long lastLightTickStamp;
    private ulong activeEntryHouseId;
    private long houseEnteredAtTicks;
    private const double HouseEntrySettleMs = 450.0;
    private const double HouseEntryFadeMs = 400.0;
    private const double EntrySlowWindowMs = 3500.0;
    private const double EntryContentLoadPaceMs = 115.0;
    private long nextContentLoadTicks;
    private const double ContentLoadPaceMs = 45.0;
    private int glowLoadsInFlight;
    private long nextGlowLoadTicks;
    private volatile bool anyUnloadedInHouse;
    private long lastLosRefreshTicks;
    private int losRefreshCursor;
    private bool entryPrewarmed;
    private bool entryDiagLogged;
    private double entryWorstDrawMs;
    private double entryWorstBuildMs;
    private double entryWorstRenderMs;
    private int entryPeakPanels;
    private int entryLoadsStarted;
    private int entryWarmStep;
    private int preUiMissStreak;
    private static int jitWarmedUp;

    private static void WarmUpJitAsync()
    {
        if (System.Threading.Interlocked.Exchange(ref jitWarmedUp, 1) != 0) return;
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            const System.Reflection.BindingFlags flags =
                System.Reflection.BindingFlags.Public
                | System.Reflection.BindingFlags.NonPublic
                | System.Reflection.BindingFlags.Instance
                | System.Reflection.BindingFlags.Static;

            static void PrepareType(Type t, params string[] names)
            {
                for (var i = 0; i < names.Length; i++)
                {
                    var methods = t.GetMethods(flags);
                    for (var m = 0; m < methods.Length; m++)
                    {
                        var mi = methods[m];
                        if (mi.Name != names[i] || mi.IsAbstract || mi.ContainsGenericParameters) continue;
                        try { System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(mi.MethodHandle); }
                        catch { }
                    }
                }
            }

            try
            {
                PrepareType(typeof(Plugin), "BuildPanels", "Composite", "PublishLightRequests", "RelayTick", "GetContentHandle", "SilenceUnwatchedAudio");
                PrepareType(typeof(DoorManager), "TickClickAndHover", "ComputeTransform", "AppendHandlePanels");
                PrepareType(typeof(FocusCamera), "DrawOverlay", "DrawHoldRingOverlay");
                PrepareType(typeof(CastSync), "Handle");
                PrepareType(typeof(PreUiComposite), "PublishFrame");
            }
            catch { }
        });
    }

    private int plateBuildInFlight;
    private readonly ConcurrentQueue<((int Aspect, string Label) Key, IDalamudTextureWrap? Wrap)> loadingPlateReady = new();
    private readonly HashSet<(int Aspect, string Label)> loadingPlatesPending = new();
    private readonly ConcurrentQueue<(int Key, IDalamudTextureWrap? Wrap)> noSourcePlateReady = new();
    private readonly HashSet<int> noSourcePlatesPending = new();
    private readonly ConcurrentQueue<((int Aspect, string Source) Key, TextPlateEntry Entry)> textPlateReady = new();
    private readonly HashSet<(int Aspect, string Source)> textPlatesPending = new();

    private double ActiveContentLoadPaceMs()
    {
        var entered = houseEnteredAtTicks;
        if (entered != 0)
        {
            var elapsedMs = (System.Diagnostics.Stopwatch.GetTimestamp() - entered)
                            * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            if (elapsedMs < EntrySlowWindowMs) return EntryContentLoadPaceMs;
        }
        return ContentLoadPaceMs;
    }

    private void ResetEntryTracking()
    {
        activeEntryHouseId = 0;
        houseEnteredAtTicks = 0;
        anyUnloadedInHouse = false;
        entryDiagLogged = false;
        entryPrewarmed = false;
        entryWorstDrawMs = 0.0;
        entryWorstBuildMs = 0.0;
        entryWorstRenderMs = 0.0;
        entryPeakPanels = 0;
        entryLoadsStarted = 0;
        entryWarmStep = 0;
        preUiMissStreak = 0;
    }

    private void SyncCollisions()
    {
        if (!Dormancy.Awake || !Config.Enabled || !ClientState.IsLoggedIn
            || Condition[ConditionFlag.BetweenAreas] || Condition[ConditionFlag.BetweenAreas51])
        {
            Collisions.ClearAll();
            return;
        }

        if (Game.GetLocation() is not { } loc)
        {
            Collisions.ClearAll();
            return;
        }

        FillScreensHere(loc, collisionScreensScratch, poweredOnly: true);
        Collisions.Sync(collisionScreensScratch, buildWindow.IsOpen ? buildWindow.SelectedScreen : null, SpatialAudio.Ear());
    }

    private bool interactCursorActive;
    private bool wantInteractCursor;

    private unsafe void ApplyInteractCursor(bool want)
    {
        try
        {
            var stage = FFXIVClientStructs.FFXIV.Component.GUI.AtkStage.Instance();
            if (stage == null) return;
            var cur = stage->AtkCursor.Type;
            if (want)
            {
                if (cur is FFXIVClientStructs.FFXIV.Component.GUI.AtkCursor.CursorType.Arrow
                    or FFXIVClientStructs.FFXIV.Component.GUI.AtkCursor.CursorType.Clickable)
                {
                    if (cur != FFXIVClientStructs.FFXIV.Component.GUI.AtkCursor.CursorType.Clickable)
                        stage->AtkCursor.SetCursorType(FFXIVClientStructs.FFXIV.Component.GUI.AtkCursor.CursorType.Clickable, true);
                    interactCursorActive = true;
                }
            }
            else if (interactCursorActive)
            {
                interactCursorActive = false;
                if (cur == FFXIVClientStructs.FFXIV.Component.GUI.AtkCursor.CursorType.Clickable)
                    stage->AtkCursor.SetCursorType(FFXIVClientStructs.FFXIV.Component.GUI.AtkCursor.CursorType.Arrow, true);
            }
        }
        catch { }
    }

    private void OnTerritoryChanged(uint _)
    {
        Lights.ClearAll();
        Collisions.ClearAll();
        Doors.Clear();
        Boards.ReleaseTextures();
        ResetEntryTracking();
    }

    private void OnLogout(int _, int __)
    {
        Lights.ClearAll();
        Collisions.ClearAll();
        Doors.Clear();
        Boards.ClearHouse();
        ResetEntryTracking();
    }

    private void TickDynamicLights()
    {
        if (!Dormancy.Awake || !Config.Enabled || !ClientState.IsLoggedIn
            || Condition[ConditionFlag.BetweenAreas] || Condition[ConditionFlag.BetweenAreas51])
        {
            Lights.ClearAll();
            Collisions.ClearAll();
            lastLightTickStamp = 0;
            return;
        }

        if (!Config.EnableDynamicLights)
        {
            Lights.ClearAll();
            lastLightTickStamp = 0;
            return;
        }

        var loc = Game.GetLocation();
        if (loc is not { } here)
        {
            Lights.ClearAll();
            Collisions.ClearAll();
            lastLightTickStamp = 0;
            return;
        }

        var nowTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        var dt = lastLightTickStamp == 0
            ? 1f / 60f
            : (float)((nowTicks - lastLightTickStamp) / (double)System.Diagnostics.Stopwatch.Frequency);
        lastLightTickStamp = nowTicks;

        lightRequestsSnapshot.Clear();
        lock (lightRequestsLock)
        {
            if (lightRequestsHouseId == here.Id)
            {
                for (var i = 0; i < lightRequestsStaging.Count; i++)
                    lightRequestsSnapshot.Add(lightRequestsStaging[i]);
            }
        }

        Lights.Tick(here.Id, lightRequestsSnapshot, dt);
    }

    private void PublishLightRequests(ulong houseId, List<ScreenPlacement> screens)
    {
        if (!Config.EnableDynamicLights)
        {
            lock (lightRequestsLock)
            {
                lightRequestsHouseId = 0;
                lightRequestsStaging.Clear();
            }
            return;
        }

        lock (lightRequestsLock)
        {
            lightRequestsHouseId = houseId;
            lightRequestsStaging.Clear();

            var nowMs = RelayNow().ToUnixTimeMilliseconds();

            for (var pass = 0; pass < 2; pass++)
            {
                for (var i = 0; i < screens.Count; i++)
                {
                    var s = screens[i];
                    if (!s.Enabled) continue;

                    if (pass == 0 && s.Kind == ScreenPlacement.EmitterKind.HouseLight)
                    {
                        var linkedCh = ScreenPlacement.NormaliseChannel(s.Channel);
                        var linkedPlaying = false;
                        for (var j = 0; j < screens.Count; j++)
                        {
                            var v = screens[j];
                            if (!v.Enabled || !v.Powered || v.Kind != ScreenPlacement.EmitterKind.Video) continue;
                            if (!string.Equals(ScreenPlacement.NormaliseChannel(v.Channel), linkedCh, StringComparison.Ordinal))
                                continue;

                            var cs = Casts.ForChannel(linkedCh);
                            if (cs.SourcesForChannel(v.HouseId, v.Name, linkedCh) is not null)
                            {
                                if (cs.Current is { HeldAtMs: null }
                                    && (cs.State is CastSync.Phase.Loading or CastSync.Phase.Waiting or CastSync.Phase.Running
                                        || (content.TryGetValue(NormalisePath(cs.Current.Source), out var lce)
                                            && lce.Video is { Running: true, Finished: false, AudioOnly: false })))
                                {
                                    linkedPlaying = true;
                                    break;
                                }
                            }
                            else
                            {
                                var vSlides = ExpandSources(v);
                                for (var k = 0; k < vSlides.Count; k++)
                                {
                                    if (content.TryGetValue(NormalisePath(vSlides[k]), out var vce)
                                        && vce.Video is { Running: true, Finished: false, AudioOnly: false })
                                    {
                                        linkedPlaying = true;
                                        break;
                                    }
                                }
                                if (linkedPlaying) break;
                            }
                        }

                        s.LightDimmed = linkedPlaying;
                        if (s.LightIntensity <= 0.001f) continue;

                        ScreenPlacement.EvaluateLightEffect(
                            s, nowMs, Config.AllowFlashingLights,
                            out var effRot, out var effColor, out var effLevelMult, out var fastMod);
                        var shape = s.LightShape switch
                        {
                            ScreenPlacement.HouseLightShape.Flat => RenderLightShape.FlatLight,
                            ScreenPlacement.HouseLightShape.Point => RenderLightShape.PointLight,
                            _ => RenderLightShape.SpotLight,
                        };
                        var rot = Quaternion.CreateFromRotationMatrix(effRot);
                        var scale = s.LightShape == ScreenPlacement.HouseLightShape.Flat
                            ? new Vector3(Math.Clamp(s.LightWidth, 0.2f, 20f), Math.Clamp(s.LightHeight, 0.2f, 20f), 1f)
                            : Vector3.One;
                        var targetLevel = (!s.Powered || linkedPlaying) ? 0f : effLevelMult;
                        var fadeUp = fastMod && !linkedPlaying && s.Powered ? 0.015f : s.LightFadeSeconds;
                        var fadeDown = fastMod && !linkedPlaying && s.Powered ? 0.015f : MathF.Min(1.5f, s.LightFadeSeconds);
                        lightRequestsStaging.Add(new WorldLightManager.LightRequest(
                            "hl:" + VolumeControl.KeyFor(s),
                            shape,
                            s.Position,
                            rot,
                            scale,
                            effColor,
                            IsAmbientBounce: false,
                            BaseIntensity: s.LightIntensity,
                            TargetLevel: targetLevel,
                            Range: s.LightRange,
                            SpotAngleDegrees: Math.Clamp(s.LightAngle, 1f, 180f),
                            AngularFalloffDegrees: s.LightSoftness,
                            FalloffFactor: s.LightFalloff,
                            Specular: s.LightSpecular,
                            CastShadows: s.LightShadows,
                            FadeUpSeconds: fadeUp,
                            FadeDownSeconds: fadeDown));
                    }
                    else if (pass == 1 && s.Kind is ScreenPlacement.EmitterKind.Video or ScreenPlacement.EmitterKind.Info && s.AmbientLight)
                    {
                        var isInfo = s.Kind == ScreenPlacement.EmitterKind.Info;
                        Vector3 rgb = Vector3.Zero;
                        var hasRgb = false;
                        if (s.Powered)
                        {
                            var slides = ExpandSources(s);
                            if (slides.Count > 0)
                            {
                                var active = SlideAt(slides, s, RelayNow(), 0);
                                if (isInfo)
                                {
                                    if (IsTextSource(active))
                                    {
                                        rgb = new Vector3(0.86f, 0.90f, 0.96f);
                                        hasRgb = true;
                                    }
                                    else if (active.Length > 0
                                        && content.TryGetValue(NormalisePath(active), out var ice)
                                        && !ice.Loading
                                        && (ice.Wrap is not null || ice.Animation is not null))
                                    {
                                        rgb = ice.AmbientRgb ?? new Vector3(0.86f, 0.90f, 0.96f);
                                        hasRgb = true;
                                    }
                                }
                                else if (active.Length > 0
                                    && content.TryGetValue(NormalisePath(active), out var ce)
                                    && ce.Video is { Running: true, AudioOnly: false } vid
                                    && vid.TryGetAmbientRgb(out var sampledRgb))
                                {
                                    rgb = sampledRgb;
                                    hasRgb = true;
                                }
                            }
                        }

                        if (hasRgb && isInfo)
                            rgb = Vector3.Clamp(rgb * Vector3.Clamp(s.Tint, Vector3.Zero, Vector3.One), Vector3.Zero, Vector3.One);

                        var rot = Quaternion.CreateFromRotationMatrix(s.RotationMatrix);
                        var level = s.Powered && hasRgb
                            ? (isInfo ? Math.Clamp(s.Opacity, 0f, 1f) : Math.Clamp(s.LastFade, 0f, 1f))
                            : 0f;
                        var baseIntensity = isInfo
                            ? s.LightIntensity * Math.Clamp(s.Brightness, 0.05f, 1.5f)
                            : s.LightIntensity;
                        lightRequestsStaging.Add(new WorldLightManager.LightRequest(
                            "amb:" + VolumeControl.KeyFor(s),
                            RenderLightShape.PointLight,
                            s.Position + s.Normal * s.LightOffset,
                            rot,
                            Vector3.One,
                            rgb,
                            IsAmbientBounce: true,
                            BaseIntensity: baseIntensity,
                            TargetLevel: level,
                            Range: s.LightRange,
                            SpotAngleDegrees: 180f,
                            AngularFalloffDegrees: 0f,
                            FalloffFactor: isInfo ? 1.8f : 1.5f,
                            Specular: false,
                            CastShadows: false,
                            FadeUpSeconds: isInfo ? 0.35f : 0.25f,
                            FadeDownSeconds: isInfo ? 0.35f : 0.25f));
                    }
                }
            }
        }
    }

    private void OnDraw()
    {

        Dormancy.Observe();

        if (!FrameCost.Armed)
        {
            DrawFrame();
            return;
        }

        var measuredAt = Game.GetLocation();

        FrameCost.BeginDraw(
            (ushort)Dormancy.Territory,
            measuredAt is not null,
            measuredAt is not null && AnyScreensHere(measuredAt.Value),
            Dormancy.PlaceName);

        var opened = FrameCost.Open();
        try
        {
            DrawFrame();
        }
        finally
        {
            FrameCost.Span(FrameCost.Slot.DrawTotal, opened.Ticks, opened.Bytes);
        }
    }

    private void DrawFrame()
    {

        Probe.TickOnRenderThread();
        FrameCost.Mark(FrameCost.Slot.Probe);

        Fonts.Tick();
        VolumeControl.Tick(GameGui.GameUiHidden);

        var canPlace = Dormancy.Awake && Config.Enabled && ClientState.IsLoggedIn && Game.CanPlaceHere();
        ScreenHint.Tick(
            Config, GameGui.GameUiHidden, wasInLayout, canPlace,
            !buildWindow.IsOpen || buildWindow.Minimized, remoteWindow.IsOpen || radioWindow.IsOpen,
            openRemoteTarget, openRadioTarget, openBuild, openMain, openSettings);

        FrameCost.Mark(FrameCost.Slot.Volume);

        if (!GameGui.GameUiHidden)
        {
            if (Config.Enabled && ClientState.IsLoggedIn && Dormancy.Awake)
                Deps.EnsureBackgroundCheck();

            var inCutscene = Condition[ConditionFlag.OccupiedInCutSceneEvent]
                          || Condition[ConditionFlag.WatchingCutscene]
                          || Condition[ConditionFlag.BetweenAreas]
                          || Condition[ConditionFlag.BetweenAreas51];
            var showOnboardingPill = Config.Enabled
                                  && ClientState.IsLoggedIn
                                  && Dormancy.Awake
                                  && !inCutscene
                                  && !(placementWindow.IsOpen && !placementWindow.Minimized)
                                  && (Deps.NeedsAttention || Deps.Busy);
            OnboardingPill.Draw(Deps, showOnboardingPill, ref onboardingDismissed, () =>
            {
                OpenMain();
                if (!Deps.Busy)
                    Deps.Begin();
            });

            Storyboards.DrainUploads();
            Focus.DrawCaptureSurface(false);
            windows.Draw();
            focusWindows.Draw();
            remoteWindow.DrawQueueManager();
            remoteWindow.DrawAdvancedSeekBar();
            settingsWindow.DrawOverlays();
        }
        else if (Focus.IsFocused)
        {
            Storyboards.DrainUploads();
            Focus.DrawCaptureSurface(true);
            focusWindows.Draw();
            remoteWindow.DrawAdvancedSeekBar();
        }
        FrameCost.Mark(FrameCost.Slot.Windows);

        SweepContent();
        FrameCost.Mark(FrameCost.Slot.Sweep);

        SilenceUnwatchedAudio();
        FrameCost.Mark(FrameCost.Slot.Silence);

        FollowLayoutMode();
        FrameCost.Mark(FrameCost.Slot.Layout);

        if (!Config.Enabled) { wantInteractCursor = false; ApplyInteractCursor(false); preUi.ClearFrameAndDeactivate(); return; }
        if (!ClientState.IsLoggedIn) { wantInteractCursor = false; ApplyInteractCursor(false); preUi.ClearFrameAndDeactivate(); return; }

        if (Dormancy.Awake
            && !Condition[ConditionFlag.BetweenAreas]
            && !Condition[ConditionFlag.BetweenAreas51]
            && (Game.Ready || Game.Initialise()))
        {
            if (!Renderer.Initialised) Renderer.Initialise();
            else if (!idleFramesBuilt) EnsureIdleFrames();
        }

        if (Dormancy.Awake)
        {
            Board.Tick();
            FrameCost.Mark(FrameCost.Slot.Board);

            RelayTick();
            FrameCost.Mark(FrameCost.Slot.Relay);
        }
        else if (Relay.State != RelayClient.Status.Off)
        {
            Relay.Disconnect();
        }

        var location = Game.GetLocation();
        buildWindow.SyncDraftHouse(location?.Id ?? 0);
        if (location is null)
        {
            wantInteractCursor = false;
            ApplyInteractCursor(false);
            preUiMissStreak = 0;
            preUi.ClearFrameAndDeactivate();
            activeEntryHouseId = 0;
            houseEnteredAtTicks = 0;
            priorityActiveSources.Clear();
            priorityPausedSources.Clear();
            lock (lightRequestsLock)
            {
                lightRequestsHouseId = 0;
                lightRequestsStaging.Clear();
            }
            FrameCost.Mark(FrameCost.Slot.Location);
            return;
        }

        var screensHere = AnyScreensHere(location.Value);
        FrameCost.Mark(FrameCost.Slot.Location);
        if (!screensHere)
        {
            wantInteractCursor = false;
            ApplyInteractCursor(false);
            preUiMissStreak = 0;
            preUi.ClearFrameAndDeactivate();
            activeEntryHouseId = 0;
            houseEnteredAtTicks = 0;
            priorityActiveSources.Clear();
            priorityPausedSources.Clear();
            lock (lightRequestsLock)
            {
                lightRequestsHouseId = 0;
                lightRequestsStaging.Clear();
            }
            return;
        }

        if (location.Value.Id != activeEntryHouseId)
        {
            activeEntryHouseId = location.Value.Id;
            houseEnteredAtTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            entryPrewarmed = Renderer.Initialised && idleFramesBuilt;
            entryDiagLogged = false;
            entryWorstDrawMs = 0.0;
            entryWorstBuildMs = 0.0;
            entryWorstRenderMs = 0.0;
            entryPeakPanels = 0;
            entryLoadsStarted = 0;
            entryWarmStep = 0;
            preUiMissStreak = 0;
        }
        var entryElapsedMs = (System.Diagnostics.Stopwatch.GetTimestamp() - houseEnteredAtTicks)
                             * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        if (entryElapsedMs < HouseEntrySettleMs)
        {
            wantInteractCursor = false;
            ApplyInteractCursor(false);
            preUiMissStreak = 0;
            preUi.ClearFrameAndDeactivate();
            if (Game.Ready)
            {
                if (entryWarmStep == 0 && entryElapsedMs >= 100.0)
                {
                    entryWarmStep = 1;
                    if (!Game.HasDepthCopy) Game.CaptureDepth();
                }
                else if (entryWarmStep == 1 && entryElapsedMs >= 220.0)
                {
                    entryWarmStep = 2;
                    if (!Game.HasSceneColorCopy) Game.CaptureSceneColor();
                }
            }
            lock (lightRequestsLock)
            {
                lightRequestsHouseId = 0;
                lightRequestsStaging.Clear();
            }
            return;
        }
        var entryFade = (float)Math.Clamp((entryElapsedMs - HouseEntrySettleMs) / HouseEntryFadeMs, 0.0, 1.0);

        var trackEntry = !entryDiagLogged && entryElapsedMs <= 3000.0;
        var built = FrameCost.Open();
        var entryBuildStart = trackEntry ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        var anyPanels = BuildPanels(location.Value, entryFade);
        var buildElapsedTicks = trackEntry ? System.Diagnostics.Stopwatch.GetTimestamp() - entryBuildStart : 0;
        FrameCost.Span(FrameCost.Slot.BuildPanels, built.Ticks, built.Bytes);
        long renderElapsedTicks = 0;
        if (anyPanels)
        {
            var composed = FrameCost.Open();
            var entryRenderStart = trackEntry ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            Composite();
            renderElapsedTicks = trackEntry ? System.Diagnostics.Stopwatch.GetTimestamp() - entryRenderStart : 0;
            FrameCost.Span(FrameCost.Slot.Render, composed.Ticks, composed.Bytes);
        }
        else
        {
            preUi.ClearFrameAndDeactivate();
        }

        if (trackEntry)
        {
            var freqMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            var bMs = buildElapsedTicks * freqMs;
            var rMs = renderElapsedTicks * freqMs;
            var totMs = bMs + rMs;
            if (totMs > entryWorstDrawMs)
            {
                entryWorstDrawMs = totMs;
                entryWorstBuildMs = bMs;
                entryWorstRenderMs = rMs;
            }
            if (drawList.Count > entryPeakPanels)
                entryPeakPanels = drawList.Count;
        }
        else if (!entryDiagLogged && entryElapsedMs >= 3000.0)
        {
            entryDiagLogged = true;
            Log.Information(
                $"DesHome entry[3s]: prewarmed={entryPrewarmed} worstDraw={entryWorstDrawMs:F1}ms "
                + $"(build={entryWorstBuildMs:F1}ms render={entryWorstRenderMs:F1}ms) "
                + $"panels={entryPeakPanels} loads={entryLoadsStarted}");
        }

        var doorInteract = false;
        if (!GameGui.GameUiHidden && drawScreensScratch.Count > 0 && !Focus.IsFocused)
        {
            doorInteract = Doors.TickClickAndHover(
                Game.GetCamera(),
                drawScreensScratch,
                SpatialAudio.Ear(),
                buildWindow.IsOpen ? buildWindow.SelectedScreen : null,
                GameGui.GameUiHidden,
                ToggleDoor);
        }

        if (drawScreensScratch.Count > 0 || Focus.IsFocused)
        {
            Focus.DrawOverlay(
                Game.GetCamera(),
                location,
                ClientState.TerritoryType,
                drawScreensScratch,
                buildWindow.IsOpen ? buildWindow.SelectedScreen : null,
                GameGui.GameUiHidden,
                Boards,
                Cast,
                IsHostOrEditorHere(location),
                SpatialAudio.Ear());
        }

        wantInteractCursor = !GameGui.GameUiHidden && !Focus.IsFocused && (doorInteract || Focus.HoveringInteractable);
        ApplyInteractCursor(wantInteractCursor);

        if (!GameGui.GameUiHidden)
        {
            buildWindow.DrawGizmo();
            if (buildWindow.IsOpen || wasInLayout)
            {
                DrawMusicMarkers(location.Value);
                DrawDampenerMarkers(location.Value);
                DrawHouseLightMarkers(location.Value);
            }
        }
    }

    internal bool IsHostOrEditorHere(GameView.HouseLocation? loc)
    {
        if (loc is { } activeLoc && RelayRoomForHere.Length > 0)
        {
            var activeHid = activeLoc.Id.ToString();
            var activeRoom = Rooms.FindRoom(RelayRoomForHere);
            if (activeRoom is not null && string.Equals(activeRoom.HouseId, activeHid, StringComparison.Ordinal))
                return activeRoom.Mine || activeRoom.CanEdit;
            if (string.Equals(Rooms.MyRoomIdFor(activeHid), RelayRoomForHere, StringComparison.Ordinal))
                return true;
        }
        if (Game.CanPlaceHere()) return true;
        if (loc is { } here)
        {
            var hid = here.Id.ToString();
            var list = Rooms.Rooms;
            for (var i = 0; i < list.Count; i++)
            {
                var r = list[i];
                if ((r.Mine || r.CanEdit) && string.Equals(r.HouseId, hid, StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }

    internal bool CanDriveHere(GameView.HouseLocation? loc)
        => IsHostOrEditorHere(loc) || Cast.RemotePassed;

    private void DrawHouseLightMarkers(GameView.HouseLocation location)
    {
        var dl = ImGui.GetBackgroundDrawList();
        var scale = UI.Chrome.Scale;
        var padX = 8f * scale;
        var padY = 4f * scale;
        var gap = 6f * scale;
        var iconText = FontAwesomeIcon.Lightbulb.ToIconString();

        foreach (var s in ScreensHere(location))
        {
            if (s.Kind != ScreenPlacement.EmitterKind.HouseLight) continue;
            var lightVec = new Vector4(s.LightColor.X, s.LightColor.Y, s.LightColor.Z, s.LightDimmed ? 0.45f : 0.95f);
            if (s.LightShape is ScreenPlacement.HouseLightShape.Spot or ScreenPlacement.HouseLightShape.Flat)
            {
                var beamCol = UI.Neon.U((s.Powered ? lightVec : UI.Neon.Dim) with { W = s.Powered ? 0.45f : 0.22f });
                DrawLightBeamGuide(dl, s, beamCol, scale);
            }
            if (!GameGui.WorldToScreen(s.Position, out var pt)) continue;

            var ch = ScreenPlacement.NormaliseChannel(s.Channel);
            var chTag = ch.Length > 0 ? ch : "Main";
            var label = $"{s.Name} [{chTag}]";
            var borderCol = UI.Neon.U(s.Powered ? lightVec : UI.Neon.Dim);

            Vector2 iconSize;
            using (Fonts.Icons.Push())
                iconSize = ImGui.CalcTextSize(iconText);

            Vector2 textSize;
            using (Fonts.Label.Push())
                textSize = ImGui.CalcTextSize(label);

            var pillW = padX * 2f + iconSize.X + gap + textSize.X;
            var contentH = MathF.Max(iconSize.Y, textSize.Y);
            var pillH = padY * 2f + contentH;
            var min = new Vector2(pt.X - pillW * 0.5f, pt.Y - pillH * 0.5f);
            var max = new Vector2(min.X + pillW, min.Y + pillH);

            dl.AddRectFilled(min, max, UI.Neon.U(UI.Neon.Chassis with { W = 0.90f }), 999f);
            dl.AddRect(min, max, borderCol, 999f, ImDrawFlags.None, MathF.Max(1f, scale));

            using (Fonts.Icons.Push())
                dl.AddText(new Vector2(min.X + padX, min.Y + (pillH - iconSize.Y) * 0.5f),
                           borderCol, iconText);

            using (Fonts.Label.Push())
                dl.AddText(new Vector2(min.X + padX + iconSize.X + gap, min.Y + (pillH - textSize.Y) * 0.5f),
                           UI.Neon.U(s.Powered && !s.LightDimmed ? UI.Neon.Body : UI.Neon.Dim), label);
        }
    }

    private void DrawLightBeamGuide(ImDrawListPtr dl, ScreenPlacement s, uint col, float scale)
    {
        var rot = s.RotationMatrix;
        var fwd = Vector3.Transform(Vector3.UnitZ, rot);
        var ux = Vector3.Transform(Vector3.UnitX, rot);
        var uy = Vector3.Transform(Vector3.UnitY, rot);
        var len = MathF.Min(Math.Clamp(s.LightRange, 0.5f, 30f), 3.5f);
        var thick = MathF.Max(1.2f, 1.35f * scale);

        if (GameGui.WorldToScreen(s.Position, out var p0)
            && GameGui.WorldToScreen(s.Position + fwd * len, out var p1))
        {
            dl.AddLine(p0, p1, col, thick);
        }

        if (s.LightShape == ScreenPlacement.HouseLightShape.Spot)
        {
            var halfRad = Math.Clamp(s.LightAngle, 1f, 160f) * 0.5f * (MathF.PI / 180f);
            var r = MathF.Min(len * MathF.Tan(halfRad), 6f);
            var ringCenter = s.Position + fwd * len;
            const int segs = 12;
            Span<Vector2> rim = stackalloc Vector2[segs];
            Span<bool> ok = stackalloc bool[segs];
            for (var i = 0; i < segs; i++)
            {
                var a = i * (2f * MathF.PI / segs);
                var pt3 = ringCenter + ux * (MathF.Cos(a) * r) + uy * (MathF.Sin(a) * r);
                ok[i] = GameGui.WorldToScreen(pt3, out rim[i]);
            }
            for (var i = 0; i < segs; i++)
            {
                var j = (i + 1) % segs;
                if (ok[i] && ok[j]) dl.AddLine(rim[i], rim[j], col, thick);
            }
            if (GameGui.WorldToScreen(s.Position, out var apex))
            {
                for (var i = 0; i < segs; i += 3)
                    if (ok[i]) dl.AddLine(apex, rim[i], col, thick);
            }
        }
        else if (s.LightShape == ScreenPlacement.HouseLightShape.Flat)
        {
            var hw = Math.Clamp(s.LightWidth, 0.2f, 20f) * 0.5f;
            var hh = Math.Clamp(s.LightHeight, 0.2f, 20f) * 0.5f;
            Span<Vector3> baseC = stackalloc Vector3[4];
            baseC[0] = s.Position - ux * hw - uy * hh;
            baseC[1] = s.Position + ux * hw - uy * hh;
            baseC[2] = s.Position + ux * hw + uy * hh;
            baseC[3] = s.Position - ux * hw + uy * hh;

            Span<Vector2> baseS = stackalloc Vector2[4];
            Span<bool> baseOk = stackalloc bool[4];
            Span<Vector2> farS = stackalloc Vector2[4];
            Span<bool> farOk = stackalloc bool[4];
            for (var i = 0; i < 4; i++)
            {
                baseOk[i] = GameGui.WorldToScreen(baseC[i], out baseS[i]);
                farOk[i] = GameGui.WorldToScreen(baseC[i] + fwd * len, out farS[i]);
            }
            for (var i = 0; i < 4; i++)
            {
                var j = (i + 1) % 4;
                if (baseOk[i] && baseOk[j]) dl.AddLine(baseS[i], baseS[j], col, thick);
                if (baseOk[i] && farOk[i]) dl.AddLine(baseS[i], farS[i], col, thick);
            }
        }
    }

    private void DrawDampenerMarkers(GameView.HouseLocation location)
    {
        var dl = ImGui.GetBackgroundDrawList();
        var scale = UI.Chrome.Scale;
        var padX = 8f * scale;
        var padY = 4f * scale;
        var gap = 6f * scale;
        var iconText = FontAwesomeIcon.VolumeMute.ToIconString();
        var ear = SpatialAudio.Ear();

        Span<Vector2> pts = stackalloc Vector2[8];
        Span<bool> vis = stackalloc bool[8];

        foreach (var s in ScreensHere(location))
        {
            if (s.Kind != ScreenPlacement.EmitterKind.Dampener) continue;
            if (ear is { } earPos)
                s.DampenerContainsEar = s.Enabled && s.Powered && s.ContainsPoint(earPos);

            var ax = s.AxisX;
            var ay = s.AxisY;
            var az = s.AxisZ;
            var c = s.Position;

            for (var idx = 0; idx < 8; idx++)
            {
                var sx = (idx & 1) == 0 ? -ax : ax;
                var sy = (idx & 2) == 0 ? -ay : ay;
                var sz = (idx & 4) == 0 ? -az : az;
                vis[idx] = GameGui.WorldToScreen(c + sx + sy + sz, out pts[idx]);
            }

            var col = UI.Neon.U(s.DampenerContainsEar
                ? UI.Neon.Green with { W = 0.75f }
                : UI.Neon.Amber with { W = 0.60f });
            var thick = MathF.Max(1.2f, 1.5f * scale);

            for (var edgeBit = 0; edgeBit < 3; edgeBit++)
            {
                var step = 1 << edgeBit;
                for (var a = 0; a < 8; a++)
                {
                    if ((a & step) != 0) continue;
                    var b = a | step;
                    if (vis[a] && vis[b])
                        dl.AddLine(pts[a], pts[b], col, thick);
                }
            }

            if (!GameGui.WorldToScreen(c, out var pt)) continue;

            var label = s.AllowedDevices.Count > 0
                ? $"{s.Name} ({s.AllowedDevices.Count} allowed)"
                : $"{s.Name} (mute all)";

            Vector2 iconSize;
            using (Fonts.Icons.Push())
                iconSize = ImGui.CalcTextSize(iconText);

            Vector2 textSize;
            using (Fonts.Label.Push())
                textSize = ImGui.CalcTextSize(label);

            var pillW = padX * 2f + iconSize.X + gap + textSize.X;
            var contentH = MathF.Max(iconSize.Y, textSize.Y);
            var pillH = padY * 2f + contentH;
            var min = new Vector2(pt.X - pillW * 0.5f, pt.Y - pillH * 0.5f);
            var max = new Vector2(min.X + pillW, min.Y + pillH);

            dl.AddRectFilled(min, max, UI.Neon.U(UI.Neon.Chassis with { W = 0.90f }), 999f);
            dl.AddRect(min, max, col, 999f, ImDrawFlags.None, MathF.Max(1f, scale));

            using (Fonts.Icons.Push())
                dl.AddText(new Vector2(min.X + padX, min.Y + (pillH - iconSize.Y) * 0.5f),
                           col, iconText);

            using (Fonts.Label.Push())
                dl.AddText(new Vector2(min.X + padX + iconSize.X + gap, min.Y + (pillH - textSize.Y) * 0.5f),
                           UI.Neon.U(s.Powered ? UI.Neon.Body : UI.Neon.Dim), label);
        }
    }

    private void DrawMusicMarkers(GameView.HouseLocation location)
    {
        var dl = ImGui.GetBackgroundDrawList();
        var scale = UI.Chrome.Scale;
        var padX = 8f * scale;
        var padY = 4f * scale;
        var gap = 6f * scale;
        var iconText = FontAwesomeIcon.Music.ToIconString();

        foreach (var s in ScreensHere(location))
        {
            if (s.Kind != ScreenPlacement.EmitterKind.Music && !IsSilentSpeaker(s)) continue;
            if (!GameGui.WorldToScreen(s.Position, out var pt)) continue;

            var ch = ScreenPlacement.NormaliseChannel(s.Channel);
            var label = ch.Length > 0 ? $"{s.Name} [{ch}]" : s.Name;

            Vector2 iconSize;
            using (Fonts.Icons.Push())
                iconSize = ImGui.CalcTextSize(iconText);

            Vector2 textSize;
            using (Fonts.Label.Push())
                textSize = ImGui.CalcTextSize(label);

            var pillW = padX * 2f + iconSize.X + gap + textSize.X;
            var contentH = MathF.Max(iconSize.Y, textSize.Y);
            var pillH = padY * 2f + contentH;
            var min = new Vector2(pt.X - pillW * 0.5f, pt.Y - pillH * 0.5f);
            var max = new Vector2(min.X + pillW, min.Y + pillH);

            dl.AddRectFilled(min, max, UI.Neon.U(UI.Neon.Chassis with { W = 0.90f }), 999f);
            dl.AddRect(min, max, UI.Neon.U(UI.Neon.Accent with { W = 0.85f }), 999f, ImDrawFlags.None, MathF.Max(1f, scale));

            using (Fonts.Icons.Push())
                dl.AddText(new Vector2(min.X + padX, min.Y + (pillH - iconSize.Y) * 0.5f),
                           UI.Neon.U(UI.Neon.Accent), iconText);

            using (Fonts.Label.Push())
                dl.AddText(new Vector2(min.X + padX + iconSize.X + gap, min.Y + (pillH - textSize.Y) * 0.5f),
                           UI.Neon.U(s.Powered ? UI.Neon.Body : UI.Neon.Dim), label);
        }
    }

    private bool BuildPanels(GameView.HouseLocation location, float entryFade = 1f)
    {
        if (!Game.Ready && !Game.Initialise()) return false;
        if (!Renderer.Initialised && !Renderer.Initialise()) return false;

        drawList.Clear();
        beamList.Clear();
        activeLightsScratch.Clear();
        sceneLightsScratch.Clear();
        anyReceiveLightingThisFrame = false;

        Lights.CopySnapshot(activeLightsScratch);
        for (var i = 0; i < activeLightsScratch.Count; i++)
        {
            var al = activeLightsScratch[i];
            if (al.Intensity <= 0.005f) continue;
            sceneLightsScratch.Add(new ScreenRenderer.SceneLightData(
                al.Position,
                al.Direction,
                al.Color,
                al.Intensity,
                al.Range,
                al.CosOuter,
                al.CosInner,
                al.FalloffFactor,
                al.Shape));
        }

        priorityActiveSources.Clear();
        priorityPausedSources.Clear();
        var migrated = false;
        foreach (var s in Config.Screens)
            if (s.Enabled && location.Matches(s))
                migrated |= location.MigrateIdentity(s);
        if (migrated) Config.Save();

        var relayNow = RelayNow();
        if (location.Id != powerAnimHouseId)
        {
            screenPowerAnim.Clear();
            powerAnimHouseId = location.Id;
        }
        FillScreensHere(location, drawScreensScratch);

        for (var i = 0; i < drawScreensScratch.Count; i++)
        {
            var ps = drawScreensScratch[i];
            if (ps.Kind is ScreenPlacement.EmitterKind.Dampener
                    or ScreenPlacement.EmitterKind.HouseLight
                    or ScreenPlacement.EmitterKind.PropSwap
                    or ScreenPlacement.EmitterKind.GlassPane
                    or ScreenPlacement.EmitterKind.SkySwap
                    or ScreenPlacement.EmitterKind.Whiteboard) continue;
            ApplySyncedPower(ps);
        }
        RefreshVideoChannelIndex(drawScreensScratch);
        DrainReadyPlates();

        var hasUnloaded = false;
        string? priorityLoadPath = null;
        var slotReady = loadsInFlight < MaxConcurrentLoads
                     && System.Diagnostics.Stopwatch.GetTimestamp() >= System.Threading.Interlocked.Read(ref nextContentLoadTicks);
        var bestTier = int.MaxValue;
        var bestDistSq = float.MaxValue;
        var prioCam = slotReady ? Game.GetCamera() : null;

        for (var i = 0; i < drawScreensScratch.Count; i++)
        {
            var ps = drawScreensScratch[i];
            if (!ps.Enabled || !ps.Powered) continue;
            if (ps.Kind is not (ScreenPlacement.EmitterKind.Info or ScreenPlacement.EmitterKind.Video or ScreenPlacement.EmitterKind.Music))
                continue;
            var psSlides = ExpandSources(ps);
            if (psSlides.Count == 0) continue;
            var psSlide = SlideAt(psSlides, ps, relayNow, 0);
            if (psSlide.Length == 0 || IsTextSource(psSlide)) continue;
            var psNorm = NormalisePath(psSlide);
            if (psNorm.Length == 0 || content.ContainsKey(psNorm)) continue;

            hasUnloaded = true;
            if (!slotReady) continue;

            var tier = 3;
            var distSq = 0f;
            if (prioCam is { } pc)
            {
                distSq = Vector3.DistanceSquared(ps.Position, pc.Position);
                var clip = Vector4.Transform(new Vector4(ps.Position, 1f), pc.ViewProjection);
                var inFrustum = clip.W > 0.05f
                             && MathF.Abs(clip.X) <= clip.W * 1.15f
                             && MathF.Abs(clip.Y) <= clip.W * 1.15f;
                tier = (inFrustum, ps.LoadLosVisible) switch
                {
                    (true, true) => 0,
                    (true, false) => 1,
                    (false, true) => 2,
                    _ => 3,
                };
            }

            if (tier < bestTier || (tier == bestTier && distSq < bestDistSq))
            {
                bestTier = tier;
                bestDistSq = distSq;
                priorityLoadPath = psNorm;
            }
        }
        anyUnloadedInHouse = hasUnloaded;

        for (var i = 0; i < drawScreensScratch.Count; i++)
        {
            var s = drawScreensScratch[i];
            var now = relayNow;

            if (s.Kind == ScreenPlacement.EmitterKind.HouseLight)
            {
                ScreenPlacement.EvaluateLightEffect(
                    s, now.ToUnixTimeMilliseconds(), Config.AllowFlashingLights,
                    out var effRot, out var effColor, out var effLevelMult, out _);

                float level;
                Vector3 fxColor;
                if (s.LightIntensity <= 0.001f)
                {
                    level = s.Powered && !s.LightDimmed ? effLevelMult : 0f;
                    fxColor = effColor;
                }
                else if (TryFindLightSnapshot("hl:" + VolumeControl.KeyFor(s), out var hlSnap))
                {
                    level = Math.Clamp(hlSnap.Level, 0f, 1f);
                    fxColor = hlSnap.Color;
                }
                else
                {
                    level = s.Powered && !s.LightDimmed ? effLevelMult : 0f;
                    fxColor = effColor;
                }

                var rot = s.RotationMatrix;
                if (s.LightFixture != ScreenPlacement.HouseLightFixture.None)
                {
                    var side = Math.Clamp(s.LightFixtureSize, 0.15f, 2.5f);
                    var half = side * 0.5f;
                    var fxAxisX = Vector3.Transform(Vector3.UnitX * half, rot);
                    var fxAxisY = Vector3.Transform(Vector3.UnitY * half, rot);
                    drawList.Add(new ScreenRenderer.Panel(
                        s.Position,
                        fxAxisX,
                        fxAxisY,
                        1f * entryFade,
                        1f, 1f, 1f,
                        fxColor,
                        0f,
                        Vector2.One,
                        false,
                        side * 0.095f,
                        new Vector3(0.088f, 0.092f, 0.100f),
                        0,
                        0,
                        Vector2.One,
                        0f,
                        0,
                        ReceiveLighting: true,
                        FixtureMode: (int)s.LightFixture,
                        FixtureLevel: level * entryFade));
                    anyReceiveLightingThisFrame = true;
                }

                if (s.LightShape == ScreenPlacement.HouseLightShape.Spot && s.LightVolumetric && level > 0.004f)
                {
                    var fwd = Vector3.Transform(Vector3.UnitZ, effRot);
                    var lenSq = fwd.LengthSquared();
                    fwd = lenSq > 1e-6f ? fwd / MathF.Sqrt(lenSq) : -Vector3.UnitY;
                    var halfRad = Math.Clamp(s.LightAngle, 1f, 175f) * 0.5f * (MathF.PI / 180f);
                    beamList.Add(new ScreenRenderer.VolumetricBeam(
                        s.Position,
                        fwd,
                        fxColor,
                        Math.Clamp(s.LightRange, 0.5f, 30f),
                        halfRad,
                        Math.Clamp(s.LightBeamDensity, 0.05f, 1.5f),
                        level * entryFade));
                }

                continue;
            }

            if (s.Kind == ScreenPlacement.EmitterKind.GlassPane)
            {
                if (!s.Powered) continue;
                DoorManager.ComputeTransform(s, s.Position, s.AxisX, s.AxisYFor(0f), out var gdPos, out var gdAx, out var gdAy);
                drawList.Add(new ScreenRenderer.Panel(
                    gdPos,
                    gdAx,
                    gdAy,
                    s.Opacity * entryFade,
                    1f, 1f, 1f,
                    s.Tint,
                    s.EdgeSoftness,
                    Vector2.One,
                    false,
                    s.Thickness,
                    s.GlassFrameColor,
                    0,
                    0,
                    Vector2.One,
                    0f,
                    0,
                    ReceiveLighting: true,
                    FixtureMode: 2,
                    MountParams: new Vector4(
                        Math.Clamp(s.GlassClarity, 0f, 0.95f),
                        Math.Clamp(s.GlassFrost, 0f, 1f),
                        Math.Clamp(s.GlassReflect, 0f, 1.5f),
                        Math.Clamp(s.GlassRain, 0f, 1f)),
                    GlassRainSpeed: Math.Clamp(s.GlassRainSpeed, 0.1f, 3.0f),
                    GlassRainSill: Math.Clamp(s.GlassRainSill, 0f, 0.5f),
                    GlassRainStatic: Math.Clamp(s.GlassRainStatic, 0f, 1f),
                    GlassFrameSides: s.GlassFrameSides & 15,
                    GlassFrameWidth: Math.Clamp(s.GlassFrameWidth, 0.01f, 0.15f),
                    GlassFrameStyle: (int)s.GlassFrameStyle,
                    CurveDegrees: Math.Clamp(s.CurveDegrees, -180f, 180f)));
                DoorManager.AppendHandlePanels(s, gdPos, gdAx, gdAy, entryFade, drawList);
                anyReceiveLightingThisFrame = true;
                continue;
            }

            if (s.Kind is ScreenPlacement.EmitterKind.Dampener or ScreenPlacement.EmitterKind.PropSwap or ScreenPlacement.EmitterKind.SkySwap) continue;

            if (s.Kind == ScreenPlacement.EmitterKind.Whiteboard)
            {
                var wbHandle = Boards.GetTextureHandle(s, isStandaloneWhiteboard: true);
                if (wbHandle == 0) continue;
                var wbEdgeCol = s.BoardFrame switch
                {
                    ScreenPlacement.BoardFrameStyle.Aluminum => new Vector3(0.68f, 0.71f, 0.75f),
                    ScreenPlacement.BoardFrameStyle.MatteBlack => new Vector3(0.11f, 0.12f, 0.14f),
                    ScreenPlacement.BoardFrameStyle.Wood => new Vector3(0.38f, 0.24f, 0.13f),
                    _ => s.EdgeColour,
                };
                var wbReceiveLight = !s.AmbientLight;
                if (wbReceiveLight) anyReceiveLightingThisFrame = true;
                drawList.Add(new ScreenRenderer.Panel(
                    s.Position,
                    s.AxisX,
                    s.AxisY,
                    s.Opacity * entryFade,
                    s.Brightness,
                    s.Contrast,
                    s.Saturation,
                    s.Tint,
                    s.EdgeSoftness,
                    Vector2.One,
                    false,
                    s.Thickness,
                    wbEdgeCol,
                    wbHandle,
                    0,
                    Vector2.One,
                    0f,
                    (int)ScreenPlacement.Transition.Cut,
                    BlackBacking: true,
                    ReceiveLighting: wbReceiveLight,
                    OffGlassSheen: wbReceiveLight && Math.Clamp(s.BoardSheen, 0f, 1.5f) > 0.005f,
                    CurveDegrees: Math.Clamp(s.CurveDegrees, -180f, 180f),
                    SheenStrength: Math.Clamp(s.BoardSheen, 0f, 1.5f)));
                continue;
            }

            var isNeonTubes = s.Kind == ScreenPlacement.EmitterKind.Info
                && s.Thickness > 0.0005f
                && s.EdgeStyle == ScreenPlacement.ThicknessStyle.NeonRelief;
            var receiveLight = s.Kind == ScreenPlacement.EmitterKind.Info && !s.AmbientLight && s.NeonGlow <= 0.001f && !isNeonTubes;

            var powerAnimLevel = s.Powered ? 1f : 0f;
            if (s.Kind == ScreenPlacement.EmitterKind.Video && !buildWindow.IsOpen)
            {
                var pKey = VolumeControl.KeyFor(s);
                if (!screenPowerAnim.TryGetValue(pKey, out powerAnimLevel))
                {
                    powerAnimLevel = s.Powered ? 1f : 0f;
                    screenPowerAnim[pKey] = powerAnimLevel;
                }
                else
                {
                    var targetPower = s.Powered ? 1f : 0f;
                    if (powerAnimLevel != targetPower)
                    {
                        var dtPower = Math.Clamp(ImGui.GetIO().DeltaTime, 0f, 0.25f);
                        powerAnimLevel = powerAnimLevel < targetPower
                            ? MathF.Min(1f, powerAnimLevel + dtPower / 0.42f)
                            : MathF.Max(0f, powerAnimLevel - dtPower / 0.34f);
                        screenPowerAnim[pKey] = powerAnimLevel;
                    }
                }
            }
            var offPowerAnim = s.Kind == ScreenPlacement.EmitterKind.Video && !buildWindow.IsOpen && powerAnimLevel > 0.001f
                ? -powerAnimLevel
                : 1f;
            var onPowerAnim = s.Kind == ScreenPlacement.EmitterKind.Video && !buildWindow.IsOpen && powerAnimLevel < 0.999f
                ? powerAnimLevel
                : 1f;

            if (!s.Powered)
            {
                s.LastFade = 0f;

                if (IsSilentSpeaker(s)) continue;

                var offHandle = IdleHandle(waiting: false);
                if (offHandle == 0) continue;

                var offPanelAspect = s.Width / MathF.Max(s.HeightFor(0f), 0.0001f);
                var (offUv, offClip) = FitUv(s.Fit, offPanelAspect, 0f);

                var offGlassSheen = s.Kind == ScreenPlacement.EmitterKind.Video && !buildWindow.IsOpen;
                DoorManager.ComputeTransform(s, s.Position, s.AxisX, s.AxisYFor(0f), out var offPos, out var offAx, out var offAy);
                var offHasHandle = DoorManager.AppendHandlePanels(s, offPos, offAx, offAy, entryFade, drawList);
                if (receiveLight || offGlassSheen || offHasHandle) anyReceiveLightingThisFrame = true;
                drawList.Add(new ScreenRenderer.Panel(
                    offPos,
                    offAx,
                    offAy,

                    s.Opacity * entryFade,
                    1f, 1f, 1f, Vector3.One,
                    s.EdgeSoftness,
                    offUv,
                    offClip,
                    s.Thickness,
                    s.EdgeColour,
                    offHandle,

                    0, offUv, 0f, (int)ScreenPlacement.Transition.Cut,
                    PowerAnim: offPowerAnim,
                    ReceiveLighting: receiveLight,
                    OffGlassSheen: offGlassSheen,
                    CurveDegrees: Math.Clamp(s.CurveDegrees, -180f, 180f),
                    OverlaySrv: s.Kind == ScreenPlacement.EmitterKind.Video ? Boards.GetTextureHandle(s, isStandaloneWhiteboard: false) : 0));
                continue;
            }

            var slides = ExpandSources(s);

            foreach (var slide in slides) TouchContent(slide);

            AimScreenAudio(s, slides);

            var blankAspect = s.Width / MathF.Max(s.HeightFor(0f), 0.0001f);

            var activeSlide = SlideAt(slides, s, now, 0);
            var activeAllowLoad = priorityLoadPath is null || NormalisePath(activeSlide) == priorityLoadPath;
            if (s.Kind == ScreenPlacement.EmitterKind.Music || IsSilentSpeaker(s))
            {
                if (activeSlide.Length > 0) _ = GetContentHandle(activeSlide, out _, out _, blankAspect, s.IdleMode, activeAllowLoad);
                continue;
            }

            var handle = GetContentHandle(
                activeSlide, out var imageAspect, out var isWaiting, blankAspect, s.IdleMode, activeAllowLoad);
            if (handle == 0) continue;

            if (dvdLogo is not null && handle == (nint)dvdLogo.Handle.Handle)
            {
                var key = VolumeControl.KeyFor(s);
                var currentFade = screenFade.TryGetValue(key, out var existing) ? existing : 1f;
                var dt = Math.Clamp(ImGui.GetIO().DeltaTime, 0f, 0.25f);
                currentFade = MathF.Min(1f, currentFade + dt / 0.90f);
                screenFade[key] = currentFade;
                s.LastFade = onPowerAnim < 0.999f ? onPowerAnim : 0f;

                var dvdAspect = s.Width / MathF.Max(s.Height, 0.0001f);
                var (dvdScale, dvdOffset, dvdColor) = IdleSplash.ComputeDvdBounce(now, dvdAspect);
                drawList.Add(new ScreenRenderer.Panel(
                    s.Position,
                    s.AxisX,
                    s.AxisY,
                    s.Opacity * entryFade,
                    currentFade, 1f, 1f,
                    dvdColor,
                    s.EdgeSoftness,
                    dvdScale,
                    false,
                    s.Thickness,
                    s.EdgeColour,
                    handle,
                    0,
                    Vector2.One,
                    0f,
                    (int)ScreenPlacement.Transition.Cut,
                    VolumeControl.OsdFor(s, dvdAspect),
                    BlackBacking: false,
                    UvOffset: dvdOffset,
                    Screensaver: true,
                    PowerAnim: onPowerAnim,
                    CurveDegrees: Math.Clamp(s.CurveDegrees, -180f, 180f),
                    OverlaySrv: s.Kind == ScreenPlacement.EmitterKind.Video ? Boards.GetTextureHandle(s, isStandaloneWhiteboard: false) : 0));
                continue;
            }

            var isVideo = IsVideoSource(activeSlide);

            CastSync? activeCast = null;
            var csDriven = false;
            var hasReadyVideo = false;
            var everPlayed = false;
            if (isVideo && s.Kind != ScreenPlacement.EmitterKind.Info)
            {
                var ch = ScreenPlacement.NormaliseChannel(s.Channel);
                var cs = Casts.ForChannel(ch);
                if (cs.SourcesForChannel(s.HouseId, s.Name, ch) is not null)
                {
                    activeCast = cs;
                    csDriven = true;
                    if (content.TryGetValue(NormalisePath(activeSlide), out var ce) && ce.Video is { } cv)
                    {
                        hasReadyVideo = cv.Running;
                        everPlayed = cv.EverPlayed;
                    }
                }
            }

            var showLoading = PlacementCardHandle() == 0
                && (isWaiting || (csDriven && !everPlayed && activeCast!.State is CastSync.Phase.Loading or CastSync.Phase.Waiting));
            if (showLoading)
            {
                var (loadLabel, loadProgress) = ResolveLoadingStatus(activeSlide, activeCast, csDriven, hasReadyVideo);
                var loadHandle = LoadingPlateHandle(loadLabel, blankAspect);
                if (loadHandle != 0)
                {
                    screenFade[VolumeControl.KeyFor(s)] = 0f;
                    s.LastFade = 0f;
                    var loadTime = (float)(now.ToUnixTimeMilliseconds() % 600_000L) / 1000f;
                    DoorManager.ComputeTransform(s, s.Position, s.AxisX, s.AxisYFor(0f), out var loadPos, out var loadAx, out var loadAy);
                    if (DoorManager.AppendHandlePanels(s, loadPos, loadAx, loadAy, entryFade, drawList))
                        anyReceiveLightingThisFrame = true;
                    drawList.Add(new ScreenRenderer.Panel(
                        loadPos,
                        loadAx,
                        loadAy,
                        s.Opacity * entryFade,
                        1f, 1f, 1f,
                        Vector3.One,
                        s.EdgeSoftness,
                        Vector2.One,
                        false,
                        s.Thickness,
                        s.EdgeColour,
                        loadHandle,
                        0,
                        Vector2.One,
                        0f,
                        (int)ScreenPlacement.Transition.Cut,
                        VolumeControl.OsdFor(s, blankAspect),
                        BlackBacking: false,
                        LoadBar: new Vector4(loadProgress, 1f, loadTime, blankAspect),
                        PowerAnim: onPowerAnim,
                        CurveDegrees: Math.Clamp(s.CurveDegrees, -180f, 180f),
                        OverlaySrv: s.Kind == ScreenPlacement.EmitterKind.Video ? Boards.GetTextureHandle(s, isStandaloneWhiteboard: false) : 0));
                    continue;
                }
            }

            var panelAspect = s.WidthFor(imageAspect) / MathF.Max(s.HeightFor(imageAspect), 0.0001f);
            var effectiveFit = s.FitToImage ? ScreenPlacement.Fitting.Letterbox : s.Fit;
            var (uvScale, clipOutside) = FitUv(effectiveFit, panelAspect, imageAspect);

            var next = SlideAt(slides, s, now, 1);
            var nextAspect = 0f;
            var nextHandle = next.Length > 0
                ? GetContentHandle(next, out nextAspect, out _, blankAspect, s.IdleMode, allowLoad: priorityLoadPath is null)
                : 0;

            var progress = s.ChangeProgressAt(now, slides.Count);
            var (nextUv, _) = FitUv(effectiveFit, panelAspect, nextAspect);

            var axisX = s.AxisXFor(imageAspect);
            var axisY = s.AxisYFor(imageAspect);

            var fade = 1f;
            if (csDriven && activeCast is not null)
            {
                var lastInQueue = activeCast.IsLastInQueue;
                var endWindowMs = lastInQueue ? 900 : 450;
                var ending = activeCast.RemainingMs >= 0
                          && activeCast.RemainingMs <= endWindowMs;
                var targetFade = ending ? 0f : 1f;
                var key = VolumeControl.KeyFor(s);
                var currentFade = screenFade.TryGetValue(key, out var existing) ? existing : targetFade;
                var dt = Math.Clamp(ImGui.GetIO().DeltaTime, 0f, 0.25f);
                var fadeDur = (ending && lastInQueue) ? 0.70f : 0.35f;
                var step = dt / fadeDur;
                currentFade = currentFade < targetFade
                    ? MathF.Min(targetFade, currentFade + step)
                    : MathF.Max(targetFade, currentFade - step);
                screenFade[key] = currentFade;
                fade = currentFade;
            }
            else if (activeSlide.Length == 0 && s.Kind == ScreenPlacement.EmitterKind.Video)
            {
                var key = VolumeControl.KeyFor(s);
                if (screenFade.TryGetValue(key, out var existing) && existing < 0.999f)
                {
                    var dt = Math.Clamp(ImGui.GetIO().DeltaTime, 0f, 0.25f);
                    existing = MathF.Min(1f, existing + dt / 0.90f);
                    screenFade[key] = existing;
                    fade = existing;
                }
            }
            s.LastFade = fade * (onPowerAnim < 0.999f ? onPowerAnim : 1f);

            if (receiveLight) anyReceiveLightingThisFrame = true;
            nint glowSrv = 0;
            var glowStrength = 0f;
            var cardHandle = PlacementCardHandle();
            if (s.Kind == ScreenPlacement.EmitterKind.Info && s.NeonGlow > 0.001f
                && !receiveLight && activeSlide.Length > 0 && handle != cardHandle)
            {
                glowSrv = GetGlowHandle(activeSlide);
                if (glowSrv != 0) glowStrength = Math.Clamp(s.NeonGlow, 0f, 1f) * entryFade;
            }

            DoorManager.ComputeTransform(s, s.Position, axisX, axisY, out var panelPos, out var panelAx, out var panelAy);
            if (DoorManager.AppendHandlePanels(s, panelPos, panelAx, panelAy, entryFade, drawList))
                anyReceiveLightingThisFrame = true;

            drawList.Add(new ScreenRenderer.Panel(
                panelPos,
                panelAx,
                panelAy,
                s.Opacity * entryFade,
                s.Brightness * fade,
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
                (int)s.Change,
                VolumeControl.OsdFor(s, panelAspect),
                BlackBacking: isVideo,
                PowerAnim: onPowerAnim,
                ReceiveLighting: receiveLight,
                GlowSrv: glowSrv,
                GlowStrength: glowStrength,
                ExtrudeMode: s.Kind == ScreenPlacement.EmitterKind.Info && handle != cardHandle ? (int)s.EdgeStyle : 0,
                MountMode: s.Kind == ScreenPlacement.EmitterKind.Info && handle != cardHandle && s.EdgeStyle != ScreenPlacement.ThicknessStyle.Box ? (int)s.Mount : 0,
                MountBounds: s.Kind == ScreenPlacement.EmitterKind.Info && handle != cardHandle && s.EdgeStyle != ScreenPlacement.ThicknessStyle.Box && s.Mount != ScreenPlacement.MountStyle.None && activeSlide.Length > 0
                    ? GetOpaqueBounds(activeSlide)
                    : new Vector4(0f, 0f, 1f, 1f),
                MountParams: new Vector4(
                    Math.Clamp(s.MountWidth, 0.15f, 1.15f),
                    Math.Clamp(s.MountHeight, 0.15f, 1.15f),
                    Math.Clamp(s.MountAngle, -90f, 90f) * (MathF.PI / 180f),
                    Math.Clamp(s.MountRungs, 0, 6)),
                MountStandoff: Math.Clamp(s.MountStandoff, 0f, 0.30f),
                CurveDegrees: (s.Kind == ScreenPlacement.EmitterKind.Info
                    && s.Thickness > 0.0005f
                    && s.EdgeStyle != ScreenPlacement.ThicknessStyle.Box)
                    ? 0f
                    : Math.Clamp(s.CurveDegrees, -180f, 180f),
                OverlaySrv: s.Kind == ScreenPlacement.EmitterKind.Video ? Boards.GetTextureHandle(s, isStandaloneWhiteboard: false) : 0));
        }

        PublishLightRequests(location.Id, drawScreensScratch);

        return drawList.Count > 0 || beamList.Count > 0;
    }

    private void Composite()
    {
        var timeSec = (float)(RelayNow().ToUnixTimeMilliseconds() % 3_600_000L) / 1000f;
        var roomAmbient = SkyManager.SampleRoomAmbient();
        var wantPreUi = Config.AvoidGameUi && preUi.Available && preUi.Error is null;
        var curCam = Game.GetCamera();
        var fallbackCam = Game.StepCompositeCamera(curCam);
        if (wantPreUi)
        {
            if (curCam is not null)
            {
                preUi.PublishFrame(
                    drawList, beamList, sceneLightsScratch,
                    curCam.Value, anyReceiveLightingThisFrame,
                    Config.DisableOcclusion, timeSec, roomAmbient);
            }
            if (preUi.ConsumeDidCompositeThisFrame())
            {
                preUiMissStreak = 0;
                return;
            }
            preUiMissStreak++;
            if (preUiMissStreak <= 2)
                return;
        }
        else
        {
            preUiMissStreak = 0;
            preUi.ClearFrameAndDeactivate();
        }

        Game.CaptureDepth();
        if (anyReceiveLightingThisFrame)
            Game.CaptureSceneColor();

        var cam = fallbackCam;
        if (cam is null) return;

        var viewport = ImGui.GetMainViewport();
        var size = viewport.Size;

        if (!Renderer.Render(
                (int)size.X, (int)size.Y,
                cam.Value,
                System.Runtime.InteropServices.CollectionsMarshal.AsSpan(drawList),

                reverseDepth: true,
                Config.DisableOcclusion,

                Config.AvoidGameUi && !GameGui.GameUiHidden,
                System.Runtime.InteropServices.CollectionsMarshal.AsSpan(beamList),
                System.Runtime.InteropServices.CollectionsMarshal.AsSpan(sceneLightsScratch),
                timeSec,
                envAmbient: roomAmbient))
            return;

        var output = Renderer.OutputHandle;
        if (output == 0) return;

        ImGui.GetBackgroundDrawList(viewport)
             .AddImage(new ImTextureID(output), viewport.Pos, viewport.Pos + size);
    }

    private List<string> ExpandSources(ScreenPlacement s)
    {

        if (s.Kind == ScreenPlacement.EmitterKind.Music
            && TryGetBoostOverlay(s, out _, out var boosted))
            return boosted;

        if (s.Kind != ScreenPlacement.EmitterKind.Info)
        {
            var channel = ScreenPlacement.NormaliseChannel(s.Channel);
            var musicOnly = s.Kind == ScreenPlacement.EmitterKind.Music && !activeVideoChannels.Contains(channel);
            if (Casts.ForChannel(channel).SourcesForChannel(
                    s.HouseId, s.Name, channel,
                    musicOnly: musicOnly) is { Count: > 0 } cast)
                return cast;
        }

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

    private static readonly TimeSpan VideoRevivalFloor = TimeSpan.FromSeconds(30);

    private static bool VideoEntryNeedsRevival(string path, ContentEntry e)
    {

        if (!IsPlayableMedia(path)) return false;

        if (e.VideoSupervised || e.VideoFinal || e.Loading) return false;

        if (DateTimeOffset.UtcNow - e.VideoRevivedAt < VideoRevivalFloor) return false;

        return e.Video is not { } v || v.Error is not null || !v.Running;
    }

    private Vector4 GetOpaqueBounds(string rawPath)
    {
        var path = NormalisePath(rawPath);
        if (string.IsNullOrWhiteSpace(path)) return new Vector4(0f, 0f, 1f, 1f);
        return content.TryGetValue(path, out var entry) ? entry.OpaqueBounds : new Vector4(0f, 0f, 1f, 1f);
    }

    private nint GetGlowHandle(string rawPath)
    {
        var path = NormalisePath(rawPath);
        if (string.IsNullOrWhiteSpace(path)) return 0;
        if (IsTextSource(path) || IsVideoSource(path) || IsMusicSource(path)) return 0;
        if (!content.TryGetValue(path, out var entry)) return 0;

        if (entry.GlowWrap is { } ready) return (nint)ready.Handle.Handle;
        if (entry.Wrap is null || entry.Animation is not null || entry.Video is not null || entry.GlowRequested)
            return 0;
        if (System.Threading.Volatile.Read(ref glowLoadsInFlight) >= 1
            || System.Diagnostics.Stopwatch.GetTimestamp() < System.Threading.Interlocked.Read(ref nextGlowLoadTicks))
            return 0;

        entry.GlowRequested = true;
        System.Threading.Interlocked.Increment(ref glowLoadsInFlight);
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            try
            {
                var bytes = IsWebUrl(path)
                    ? await FetchImageAsync(path).ConfigureAwait(false)
                    : await System.IO.File.ReadAllBytesAsync(path).ConfigureAwait(false);

                var glowBgra = ImageDecode.TryBuildGlowMap(bytes, out var gw, out var gh);
                if (glowBgra is null || gw <= 0 || gh <= 0) return;

                var wrap = ImageDecode.Upload(glowBgra, gw, gh, $"DesCast glow {System.IO.Path.GetFileName(path)}");
                if (entry.Dropped)
                {
                    wrap.Dispose();
                    return;
                }

                entry.GlowWrap = wrap;
            }
            catch (Exception ex)
            {
                Log.Warning(LogScrub.Clean($"Could not build glow map for '{path}': {ex.Message}"));
            }
            finally
            {
                System.Threading.Interlocked.Decrement(ref glowLoadsInFlight);
                System.Threading.Interlocked.Exchange(
                    ref nextGlowLoadTicks,
                    System.Diagnostics.Stopwatch.GetTimestamp()
                    + (long)(System.Diagnostics.Stopwatch.Frequency * (ContentLoadPaceMs / 1000.0)));
            }
        });

        return 0;
    }

    private nint GetContentHandle(
        string rawPath, out float aspect, float panelAspect = 0f,
        ScreenPlacement.IdleScreenMode idleMode = ScreenPlacement.IdleScreenMode.NoSource)
        => GetContentHandle(rawPath, out aspect, out _, panelAspect, idleMode);

    private nint GetContentHandle(
        string rawPath, out float aspect, out bool isWaiting, float panelAspect = 0f,
        ScreenPlacement.IdleScreenMode idleMode = ScreenPlacement.IdleScreenMode.NoSource,
        bool allowLoad = true)
    {
        aspect = 0f;
        isWaiting = false;

        var path = NormalisePath(rawPath);
        if (string.IsNullOrWhiteSpace(path))
        {

            return NoSourceHandle(panelAspect, idleMode);
        }

        if (IsTextSource(path)) return TextHandle(path, panelAspect, out isWaiting);

        if (content.TryGetValue(path, out var dead) && VideoEntryNeedsRevival(path, dead))
        {
            dead.VideoRevivedAt = DateTimeOffset.UtcNow;
            dead.Dropped = true;
            content.Remove(path);

            LogVideo("the stream is dead and nothing is supervising it; "
                     + $"dropping the entry so it starts again — last error: {dead.Error ?? "(none)"}");

            dead.Video?.StopAudio();

            var corpse = dead.Video;
            dead.Video = null;
            if (corpse is not null)
                _ = System.Threading.Tasks.Task.Run(() => corpse.Dispose());
        }

        if (content.TryGetValue(path, out var entry))
        {

            if (entry.Video is { } vid)
            {

                if (vid.AudioOnly) return PlacementCardHandle();

                var handle = vid.PumpOnRenderThread();
                if (handle != 0)
                {
                    aspect = vid.Aspect;
                    return handle;
                }

                isWaiting = !entry.VideoFinal;
                return IdleHandle(waiting: isWaiting);
            }

            if (IsMusicSource(path)) return PlacementCardHandle();

            if (entry.Animation is { Frames.Length: > 0 } anim)
            {
                aspect = entry.Aspect;
                return anim.HandleAt(DateTimeOffset.UtcNow);
            }

            if (entry.VideoGaveUp) return NoSourceHandle(panelAspect, idleMode);

            var stillComing = IsPlayableMedia(path) ? !entry.VideoFinal : entry.Error is null;
            if (entry.Wrap is not { } w)
            {
                isWaiting = stillComing;
                return IdleHandle(waiting: stillComing);
            }
            aspect = entry.Aspect;
            return (nint)w.Handle.Handle;
        }

        if (!allowLoad
            || loadsInFlight >= MaxConcurrentLoads
            || System.Diagnostics.Stopwatch.GetTimestamp() < System.Threading.Interlocked.Read(ref nextContentLoadTicks))
        {
            isWaiting = true;
            return IdleHandle(waiting: true);
        }

        entry = new ContentEntry { Loading = true };
        content[path] = entry;
        entryLoadsStarted++;
        System.Threading.Interlocked.Increment(ref loadsInFlight);
        System.Threading.Interlocked.Exchange(
            ref nextContentLoadTicks,
            System.Diagnostics.Stopwatch.GetTimestamp()
            + (long)(System.Diagnostics.Stopwatch.Frequency * (ActiveContentLoadPaceMs() / 1000.0)));

        if (IsPlayableMedia(path))
        {
            BeginVideo(path, entry);
            if (IsMusicSource(path)) return PlacementCardHandle();
            isWaiting = true;
            return IdleHandle(waiting: true);
        }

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

                var animation = AnimatedImage.IsAnimatedCandidate(bytes)
                    ? AnimatedImage.Decode(bytes, System.IO.Path.GetFileName(path),
                                           AnimatedImage.DefaultBudgetBytes, maxEdge)
                    : null;

                if (animation != null)
                {
                    entry.Aspect = animation.Aspect;
                    entry.Bytes = animation.Bytes;
                    entry.Note = animation.Compromise;
                    entry.AmbientRgb = ImageDecode.TrySampleAmbientRgb(bytes);
                    entry.OpaqueBounds = ImageDecode.TrySampleOpaqueBounds(bytes);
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
                        entry.AmbientRgb = ImageDecode.SampleBgraAmbientRgb(scaled, sw, sh);
                        entry.OpaqueBounds = ImageDecode.SampleBgraOpaqueBounds(scaled, sw, sh);
                        wrap = ImageDecode.Upload(scaled, sw, sh, $"DesCast {System.IO.Path.GetFileName(path)}");
                        if (sw != ow || sh != oh)
                            entry.Note = $"Scaled from {ow}×{oh} to {sw}×{sh} — "
                                       + $"{(long)ow * oh * 4 / (1024 * 1024)} MB down to {(long)sw * sh * 4 / (1024 * 1024)} MB.";
                    }
                    else
                    {
                        entry.AmbientRgb = ImageDecode.TrySampleAmbientRgb(bytes);
                        entry.OpaqueBounds = ImageDecode.TrySampleOpaqueBounds(bytes);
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

                entry.Error = LogScrub.Clean(ex.Message);
                entry.Loading = false;
                Log.Warning(LogScrub.Clean($"Could not load screen image '{path}': {ex.Message}"));
            }
            finally
            {
                System.Threading.Interlocked.Decrement(ref loadsInFlight);
                System.Threading.Interlocked.Exchange(
                    ref nextContentLoadTicks,
                    System.Diagnostics.Stopwatch.GetTimestamp()
                    + (long)(System.Diagnostics.Stopwatch.Frequency * (ActiveContentLoadPaceMs() / 1000.0)));
            }
        });

        isWaiting = true;
        return IdleHandle(waiting: true);
    }

    private static readonly System.Net.Http.HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(20),
    };

    private const long MaxImageBytes = 32L * 1024 * 1024;

    internal static bool IsWebUrl(string s)
        => s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
        || s.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    internal const string VideoPrefix = "video:";

    internal const string MusicPrefix = "music:";

    internal const string TextPrefix = "text:";

    internal const string BoardToken = "@board";

    internal static bool IsTextSource(string s)
        => s.StartsWith(TextPrefix, StringComparison.OrdinalIgnoreCase);

    private static bool IsBoardSource(string s)
        => s.Length == TextPrefix.Length + BoardToken.Length
           && IsTextSource(s)
           && s.AsSpan(TextPrefix.Length).Equals(BoardToken, StringComparison.OrdinalIgnoreCase);

    private string NoticeFrom(string source)
    {
        var body = source.Length > TextPrefix.Length
            ? source[TextPrefix.Length..].Trim()
            : string.Empty;

        return body.Equals(BoardToken, StringComparison.OrdinalIgnoreCase)
            ? Board.Announcement
            : body;
    }

    internal static bool IsVideoSource(string s)
        => s.StartsWith(VideoPrefix, StringComparison.OrdinalIgnoreCase);

    internal static bool IsMusicSource(string s)
        => s.StartsWith(MusicPrefix, StringComparison.OrdinalIgnoreCase);

    internal static bool IsPlayableMedia(string s) => IsVideoSource(s) || IsMusicSource(s);

    internal static string MediaPageUrl(string source)
    {
        if (IsVideoSource(source))
            return source.Length > VideoPrefix.Length
                ? source[VideoPrefix.Length..].Trim() : string.Empty;

        if (IsMusicSource(source))
            return source.Length > MusicPrefix.Length
                ? source[MusicPrefix.Length..].Trim() : string.Empty;

        return string.Empty;
    }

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

        entry.Dropped = true;

        entry.ReleaseContent();
    }

    private static readonly string[] LayoutAddons =
    {
        "HousingLayout", "HousingGoods", "HousingFurniture",
        "HousingSelectBlock", "HousingEditInterior", "HousingEditExterior",
    };

    private bool buildOpenedByLayout;
    private bool wasInLayout;

    private void FollowLayoutMode()
    {
        var inLayout = Dormancy.Awake && Game.CanPlaceHere() && AnyLayoutAddonVisible();

        if (inLayout && !wasInLayout)
        {
            if (!BuildWindowOpen)
            {
                BuildWindowOpen = true;
                buildWindow.Minimized = true;
                buildOpenedByLayout = true;
            }
        }
        else if (!inLayout && wasInLayout && buildOpenedByLayout)
        {
            BuildWindowOpen = false;
            buildOpenedByLayout = false;
        }

        wasInLayout = inLayout;
    }

    private bool AnyLayoutAddonVisible()
    {
        foreach (var name in LayoutAddons)
        {

            var addon = GameGui.GetAddonByName(name, 1);
            if (addon.Address == nint.Zero || !addon.IsVisible) continue;
            return true;
        }

        return false;
    }

    private void TouchContent(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return;
        if (content.TryGetValue(NormalisePath(rawPath), out var entry))
            entry.LastWanted = DateTimeOffset.UtcNow;
    }

    private static readonly TimeSpan ContentIdleTimeout = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan AudioWatchedGrace = TimeSpan.FromMilliseconds(250);

    private void SilenceUnwatchedAudio()
    {

        if (content.Count == 0)
        {
            System.Threading.Volatile.Write(ref videosWithAudio, 0);
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var withAudio = 0;
        foreach (var (source, entry) in content)
        {
            if (entry.Video is not { } video) continue;
            withAudio++;

            var watched = now - entry.LastWanted <= AudioWatchedGrace;

            var held = Casts.Holds(source);
            var priorityPaused = priorityPausedSources.Contains(source)
                                 && !priorityActiveSources.Contains(source);
            var audibleNow = watched && !held && !priorityPaused;
            video.SetWatched(audibleNow);

            Casts.Observe(source, video, audibleNow);

            video.TickSpatial();
        }

        System.Threading.Volatile.Write(ref videosWithAudio, withAudio);
    }

    private int videosWithAudio;

    private IEnumerable<string> DescribeSpatialAudio()
    {
        var lines = new List<string>();

        var location = Game.GetLocation();

        var mode = location is null
            ? "no curve (nothing in earshot)"
            : Game.InTheOpen() ? "outdoor (inverse-square)" : "indoor (reverberant)";

        lines.Add($"DesCast audio: {mode}; sampler {Spatial.Probes} rays over {Spatial.Ticks} ticks, "
                  + $"mean {Spatial.AverageMicroseconds:0.0} us/tick, worst {Spatial.WorstMicroseconds:0.0} us");

        if (Spatial.OcclusionError is { } err)
            lines.Add($"  occlusion OFF for this session: {err}");

        if (location is null)
        {
            lines.Add("  not in a house, so nothing is being sampled.");
        }
        else
        {
            var any = false;
            foreach (var s in ScreensHere(location.Value))
            {
                any = true;
                if (s.Audio is not { Sampled: true } aim)
                {
                    lines.Add($"  {s.Name}: not sampled yet");
                    continue;
                }

                var db = aim.Gain <= 0.0001f
                    ? "-inf"
                    : (20f * MathF.Log10(aim.Gain)).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);

                lines.Add($"  {s.Name}: {aim.Distance:0.0} yalms, occlusion {aim.Occlusion:0.00}"
                          + $" ({aim.Primed}/{SpatialAudio.ProbePoints} rays), target gain {aim.Gain:0.000} ({db} dB)");

                foreach (var slide in ExpandSources(s))
                    if (content.TryGetValue(NormalisePath(slide), out var entry) && entry.Video is { } v)
                        lines.Add("    " + v.DescribeSpatial());
            }

            if (!any) lines.Add("  no screens in this room.");
        }

        lines.Add(VolumeControl.Aimed is { } aimedAt
            ? $"  aimed at: {aimedAt.Name} — volume {aimedAt.Percent}%"
            : "  aimed at: nothing (volume keys and the remote's volume row do nothing)");
        lines.Add($"  loudness: {Loudness.Fetched} fetched, {Loudness.Hits} from cache, "
                  + $"{Loudness.Failures} failed, {Loudness.Unsupported} not a YouTube page");

        var row = new System.Text.StringBuilder("  curve:");
        foreach (var d in new[] { 0f, 5f, 10f, 15f, 25f, 35f, 45f, 55f })
        {
            var g = SpatialAudio.DistanceGain(d);
            var db = g <= 0.0001f ? "-inf" : (20f * MathF.Log10(g)).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
            row.Append($" {d:0}y={db}dB");
        }
        lines.Add(row.ToString());

        try
        {
            if (!PluginInterface.ConfigDirectory.Exists) PluginInterface.ConfigDirectory.Create();
            var path = System.IO.Path.Combine(PluginInterface.ConfigDirectory.FullName, "audio.log");
            System.IO.File.AppendAllLines(path,
                new[] { $"--- {DateTimeOffset.Now:u} ---" }, System.Text.Encoding.UTF8);

            var scrubbed = new List<string>(lines.Count);
            foreach (var l in lines) scrubbed.Add(LogScrub.Clean(l));
            System.IO.File.AppendAllLines(path, scrubbed, System.Text.Encoding.UTF8);
            lines.Add($"  (also written to {path})");
        }
        catch (Exception ex)
        {
            lines.Add($"  could not write audio.log: {ex.Message}");
        }

        return lines;
    }

    private float ResolveEffectiveUserGain(ScreenPlacement s)
    {
        var uGain = VolumeControl.GainFor(s);
        if (s.Kind == ScreenPlacement.EmitterKind.Music)
        {
            if (s.BoostActive
                && ScreenPlacement.TryResolveBoostChannel(s.BoostChannel, out var bCh)
                && primaryVideoByChannel.TryGetValue(bCh, out var bPrimary))
            {
                uGain = VolumeControl.GainFor(bPrimary);
            }
            else if (primaryVideoByChannel.TryGetValue(
                         ScreenPlacement.NormaliseChannel(s.Channel), out var sameChPrimary))
            {
                uGain = VolumeControl.GainFor(sameChPrimary);
            }
        }
        return uGain;
    }

    private void AimScreenAudio(ScreenPlacement s, List<string> slides)
    {
        if (s.Audio is not { Sampled: true } aim) return;

        var dull = SpatialAudio.DistanceDull(aim.Distance);
        var userGain = ResolveEffectiveUserGain(s);
        var effectiveGain = aim.Gain * s.PriorityGain;
        var pausePriority = s.PriorityDucked && s.PriorityGain <= 0.005f;

        foreach (var slide in slides)
        {
            var key = NormalisePath(slide);
            if (key.Length > 0)
            {
                if (pausePriority) priorityPausedSources.Add(key);
                else priorityActiveSources.Add(key);
            }
            if (content.TryGetValue(key, out var entry))
                entry.Video?.AimSpatial(effectiveGain, aim.Muffle, dull, userGain);
        }
    }

    private DateTimeOffset lastSweep = DateTimeOffset.MinValue;

    private void SweepContent()
    {
        if (content.Count == 0 && textPlates.Count == 0) return;

        var now = DateTimeOffset.UtcNow;
        if (now - lastSweep < TimeSpan.FromSeconds(10)) return;
        lastSweep = now;

        SweepTextPlates(now);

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

            entry.Dropped = true;

            entry.ReleaseContent();
        }

        Log.Debug($"DesCast released {drop.Count} cached picture(s).");
    }

    internal System.Threading.Tasks.Task<(bool Ok, string Message)> TestYouTubeAuthAsync()
        => new MediaResolver(Deps, LogVideo, Config).TestYouTubeAuthAsync(videoShutdown.Token);

    internal void ForgetAllContent()
    {
        preUi.ClearFrameAndDeactivate();
        foreach (var e in content.Values)
        {
            e.Dropped = true;
            e.ReleaseContent();
        }

        content.Clear();
    }

    private void PlayCommand(string url, bool music)
    {
        var location = Game.GetLocation();

        var mine = new List<ScreenPlacement>();
        foreach (var s in Config.Screens)
            if (location is null || location.Value.Matches(s)) mine.Add(s);

        if (url.Length == 0)
        {
            var any = false;
            foreach (var s in mine)
            {
                var src = s.CurrentSource(RelayNow());

                if (!IsPlayableMedia(src)) continue;

                any = true;
                content.TryGetValue(NormalisePath(src), out var e);

                if (e?.Video is { Error: null } v && v.Running)
                    Chat.Print($"DesHome: {s.Name} — {v.Describe()}");
                else if (e?.VideoState is { Length: > 0 } state)
                    Chat.Print($"DesHome: {s.Name} — {state}");
                else if (e?.Video is { } dead)
                    Chat.Print($"DesHome: {s.Name} — {dead.Describe()}");
                else if (e?.Error is { } err)
                    Chat.Print($"DesHome: {s.Name} — {err}");
                else
                    Chat.Print($"DesHome: {s.Name} — starting.");
            }

            if (!any) Chat.Print("DesHome: no screen in this room is playing anything. "
                                 + "Use /deshome play <link> for a video, or /deshome music "
                                 + "<link> for sound with no picture.");

            Chat.Print("DesHome: full detail in "
                       + System.IO.Path.Combine(PluginInterface.ConfigDirectory.FullName, "video.log"));
            return;
        }

        if (!IsWebUrl(url))
        {
            Chat.Print("DesHome: that does not look like a link. Paste a YouTube address.");
            return;
        }

        var target = buildWindow.SelectedScreen;

        if (ResolveTarget(target, mine, location) is not { } chosen) return;
        target = chosen;

        var previous = NormalisePath(target.CurrentSource(RelayNow()));
        if (previous.Length > 0 && content.Remove(previous, out var stale))
        {
            stale.Dropped = true;
            stale.ReleaseContent();
        }

        target.Sources.Clear();
        target.Sources.Add((music ? MusicPrefix : VideoPrefix) + url);
        Config.Save();

        Chat.Print(music
            ? $"DesHome: {target.Name} is now a music source — it will not draw anything, and "
              + "the sound starts once the track is fetched. Walk around it to hear the "
              + "distance and the walls."
            : $"DesHome: {target.Name} is now playing that link. "
              + "The screen stays dark, with a faint pulse, until the first frame arrives.");
    }

    private ScreenPlacement? ResolveTarget(
        ScreenPlacement? highlighted, List<ScreenPlacement> here, GameView.HouseLocation? location,
        bool quiet = false)
    {

        if (highlighted is not null && location is not null && !location.Value.Matches(highlighted))
            highlighted = null;

        if (highlighted is not null) return highlighted;
        if (here.Count == 1) return here[0];

        if (here.Count == 0)
        {
            if (!quiet)
                Chat.Print("DesHome: there are no screens of yours in this room. "
                           + "Place one first with /deshome build.");
            return null;
        }

        if (!quiet)
            Chat.Print($"DesHome: {here.Count} screens here — open /deshome build and click "
                       + "the one you mean, then run this again.");
        return null;
    }

    private List<ScreenPlacement> CommandCandidates(GameView.HouseLocation? location)
    {
        var list = new List<ScreenPlacement>();
        if (location is { } loc)
        {
            foreach (var s in DevicesHere(loc)) list.Add(s);
        }
        else
        {
            list.AddRange(Config.Screens);
        }
        return list;
    }

    internal ScreenPlacement? TargetHere(
        out GameView.HouseLocation? location, out int screensHere)
    {
        location = Game.GetLocation();

        var mine = CommandCandidates(location);

        screensHere = mine.Count;
        return ResolveTarget(buildWindow.SelectedScreen, mine, location, quiet: true);
    }

    private void PowerCommand(string verb)
    {
        var location = Game.GetLocation();
        if (!CanDriveHere(location))
        {
            Chat.Print("DesHome: only the room owner or an editor can switch devices on or off (unless the remote is passed).");
            return;
        }

        var mine = CommandCandidates(location);

        if (ResolveTarget(buildWindow.SelectedScreen, mine, location) is not { } screen) return;

        var wanted = verb.ToLowerInvariant() switch
        {
            "on" => true,
            "off" => false,
            _ => !screen.Powered,
        };

        if (!SetPower(screen, wanted))
        {
            Chat.Print($"DesHome: {screen.Name} is already {(wanted ? "on" : "off")}.");
            return;
        }

        Chat.Print(wanted
            ? $"DesHome: {screen.Name} is on."
            : $"DesHome: {screen.Name} is off — dark and silent, and it stays off through a "
              + "reload or a trip out of the house, the way a television does.");
    }

    private void CastCommand(string args)
    {
        if (args.Length == 0)
        {
            foreach (var line in Cast.Describe()) Chat.Print(line);
            Chat.Print("DesHome: /deshome cast <link> | cast music <link> | cast pause | "
                       + "cast resume | cast seek <m:ss> | cast stop");
            Chat.Print("DesHome: /deshome cast queue <link> | cast queue music <link> | "
                       + "cast queue | cast queue clear | cast play | cast next");
            return;
        }

        var verb = args.Split(' ', 2);
        var rest = verb.Length > 1 ? verb[1].Trim() : string.Empty;

        switch (verb[0].ToLowerInvariant())
        {
            case "pause":
                if (!CanDriveHere(Game.GetLocation()))
                {
                    Chat.Print("DesHome: only the room owner or an editor can control playback (unless the remote is passed).");
                    return;
                }
                Report(Cast.PauseCast(), "paused for the room.");
                return;

            case "resume":
                if (!CanDriveHere(Game.GetLocation()))
                {
                    Chat.Print("DesHome: only the room owner or an editor can control playback (unless the remote is passed).");
                    return;
                }
                Report(Cast.ResumeCast(), "starting the room's clock again.");
                return;

            case "stop":
                if (!CanDriveHere(Game.GetLocation()))
                {
                    Chat.Print("DesHome: only the room owner or an editor can control playback (unless the remote is passed).");
                    return;
                }
                Report(Cast.StopCast(), "taken off the wall for everybody.");
                return;

            case "seek":
                if (!CanDriveHere(Game.GetLocation()))
                {
                    Chat.Print("DesHome: only the room owner or an editor can control playback (unless the remote is passed).");
                    return;
                }
                if (!TryParseTime(rest, out var ms))
                {
                    Chat.Print("DesHome: give a time, like 1:23 or 83.");
                    return;
                }

                Report(Cast.SeekCast(ms), $"the room's clock now starts at {rest}.");
                return;

            case "next":
                if (!CanDriveHere(Game.GetLocation()))
                {
                    Chat.Print("DesHome: only the room owner or an editor can control playback (unless the remote is passed).");
                    return;
                }
                Report(Cast.NextInQueue(), "moving on to the next one in the list.");
                return;

            case "play":
            case "queue":
                QueueCommand(verb[0], rest);
                return;
        }

        if (!CanDriveHere(Game.GetLocation()))
        {
            Chat.Print("DesHome: only the room owner or an editor can control playback (unless the remote is passed).");
            return;
        }

        var music = verb[0].Equals("music", StringComparison.OrdinalIgnoreCase);
        var url = music ? rest : args;

        if (!IsWebUrl(url))
        {
            Chat.Print("DesHome: that does not look like a link. Paste a YouTube address.");
            return;
        }

        if (!TryCastTargetHere(out var target, out var house)) return;

        QueueFromLink((music ? MusicPrefix : VideoPrefix) + url, target.Name, house, start: true);

        Chat.Print($"DesHome: reading that link, then asking the room to get ready on "
                   + $"\"{target.Name}\". Nobody starts until everybody has fetched it, or "
                   + "until the 20-second cap gives up on whoever has not — they catch up on "
                   + "their own.");
    }

    private bool TryCastTargetHere(
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ScreenPlacement? target,
        out ulong house)
    {
        target = null;
        house = 0;

        var location = Game.GetLocation();
        if (location is null)
        {
            Chat.Print("DesHome: you are not in a house, so there is no room to cast to.");
            return false;
        }

        var candidates = CommandCandidates(location.Value);
        var mine = candidates.Count;
        ScreenPlacement? only = mine == 1 ? candidates[0] : null;

        target = buildWindow.SelectedScreen;
        if (target is not null && !location.Value.Matches(target)) target = null;

        if (target is null)
        {
            if (mine == 1)
            {
                target = only;
            }
            else if (mine == 0)
            {
                Chat.Print("DesHome: there are no screens of yours in this room. "
                           + "Place one first with /deshome build.");
                return false;
            }
            else
            {
                Chat.Print($"DesHome: {mine} screens here — open /deshome build and click "
                           + "the one you mean, then run this again.");
                return false;
            }
        }

        if (RelayRoomForHere.Length == 0)
        {
            Chat.Print("DesHome: nobody can join this room yet. Share it first — "
                       + "/deshome build lets you publish this room.");
            return false;
        }

        house = location.Value.Id;
        return target is not null;
    }

    private void Report(string error, string ok)
        => Chat.Print("DesHome: " + (error.Length > 0 ? error : ok));

    private void QueueCommand(string verb, string rest)
    {
        var play = verb.Equals("play", StringComparison.OrdinalIgnoreCase);
        var queue = Cast.Queue;

        if (!play && rest.Equals("clear", StringComparison.OrdinalIgnoreCase))
        {
            if (!CanDriveHere(Game.GetLocation()))
            {
                Chat.Print("DesHome: only the room owner or an editor can clear the queue (unless the remote is passed).");
                return;
            }
            queue.Clear();
            Chat.Print("DesHome: the list is empty.");
            return;
        }

        if (!play && rest.Length == 0)
        {
            if (queue.Items.Count == 0)
            {
                Chat.Print("DesHome: nothing is queued.");
                return;
            }

            var at = Cast.Current is { } cur ? queue.IndexOf(cur.Source) : -1;
            foreach (var item in queue.Items)
                Chat.Print("DesHome: " + item.Label
                           + (queue.IndexOf(item.Source) == at ? "  (on now)" : string.Empty));

            if (queue.Bucket) Chat.Print("DesHome: anybody in the room may add to this.");
            return;
        }

        if (play && !CanDriveHere(Game.GetLocation()))
        {
            Chat.Print("DesHome: only the room owner or an editor can control playback (unless the remote is passed).");
            return;
        }

        if (!play && !CanDriveHere(Game.GetLocation()) && !queue.Bucket)
        {
            Chat.Print("DesHome: only the room owner or an editor can add to the queue right now.");
            return;
        }

        if (!TryCastTargetHere(out var target, out var house)) return;

        if (play)
        {
            if (!target.Powered)
            {
                Chat.Print("DesHome: that device is off — turn it on first.");
                return;
            }

            Report(Cast.PlayQueue(target.Name, house), "starting the list from the top.");
            return;
        }

        var music = rest.StartsWith("music ", StringComparison.OrdinalIgnoreCase);
        var link = music ? rest[6..].Trim() : rest;

        if (!IsWebUrl(link))
        {
            Chat.Print("DesHome: that does not look like a link. Paste a YouTube address.");
            return;
        }

        QueueFromLink((music ? MusicPrefix : VideoPrefix) + link, target.Name, house,
                      start: false);
        Chat.Print("DesHome: reading that link; the list fills in when it comes back.");
    }

    private MediaResolver? queueResolver;

    internal void QueueFromLink(string source, string target, ulong house, bool start)
    {
        var page = MediaPageUrl(source);
        if (page.Length == 0) return;

        var prefix = IsMusicSource(source) ? MusicPrefix : VideoPrefix;

        System.Threading.Interlocked.Increment(ref queueReading);

        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            try
            {
                queueResolver ??= new MediaResolver(Deps, LogVideo, Config);

                var (listing, failure) = await queueResolver
                    .ProbeAsync(page, videoShutdown.Token).ConfigureAwait(false);

                if (failure is not null || listing is null || listing.Items.Count == 0)
                {
                    var why = failure?.Message ?? "That link held nothing playable.";
                    await Framework.RunOnFrameworkThread(
                        () => Chat.Print("DesHome: " + why)).ConfigureAwait(false);
                    return;
                }

                var items = new List<QueueItem>(listing.Items.Count);
                foreach (var entry in listing.Items)
                {
                    var link = entry.PageUrl.Length > 0 ? entry.PageUrl : entry.Id;
                    if (link.Length == 0) continue;

                    items.Add(new QueueItem
                    {
                        Source = prefix + link,
                        Title = entry.Title,
                        DurationSeconds = entry.DurationSeconds ?? 0,
                    });
                }

                await Framework.RunOnFrameworkThread(
                    () => ApplyQueueListing(items, source, target, house, start))
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {

            }
            catch (Exception ex)
            {

                Log.Warning(LogScrub.Clean($"Queue listing failed: {ex.Message}"));
            }
            finally
            {
                System.Threading.Interlocked.Decrement(ref queueReading);
            }
        });
    }

    private int queueReading;

    internal sealed class LinkPreview
    {

        internal volatile bool Reading = true;

        internal string? Failure;

        internal string Heading = string.Empty;

        internal string Summary = string.Empty;

        internal List<string> Rows = new();

        internal List<QueueItem> Items = new();

        internal string Source = string.Empty;

        internal int Count => Items.Count;
    }

    internal LinkPreview? Preview { get; private set; }

    internal void ClearLinkPreview() => Preview = null;

    internal void BeginLinkPreview(string url, bool music)
    {
        var prefix = music ? MusicPrefix : VideoPrefix;
        var preview = new LinkPreview { Source = prefix + url };
        Preview = preview;

        System.Threading.Interlocked.Increment(ref queueReading);

        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            try
            {
                queueResolver ??= new MediaResolver(Deps, LogVideo, Config);

                var (listing, failure) = await queueResolver
                    .ProbeAsync(url, videoShutdown.Token).ConfigureAwait(false);

                if (failure is not null || listing is null || listing.Items.Count == 0)
                {
                    preview.Failure = failure?.Message ?? "That link held nothing playable.";
                    return;
                }

                var items = new List<QueueItem>(listing.Items.Count);
                var rows = new List<string>(listing.Items.Count);

                foreach (var entry in listing.Items)
                {
                    var link = entry.PageUrl.Length > 0 ? entry.PageUrl : entry.Id;
                    if (link.Length == 0) continue;

                    items.Add(new QueueItem
                    {
                        Source = prefix + link,
                        Title = entry.Title,
                        DurationSeconds = entry.DurationSeconds ?? 0,
                    });

                    var title = entry.Title.Length > 0 ? entry.Title : "(untitled)";
                    rows.Add(entry.DurationSeconds is { } secs && secs > 0
                        ? $"{rows.Count + 1}.  {title}   {Span(secs)}"
                        : $"{rows.Count + 1}.  {title}   live");
                }

                preview.Items = items;
                preview.Rows = items.Count > 1 ? rows : new List<string>();
                preview.Heading = listing.PlaylistTitle
                                  ?? (listing.Items.Count > 0 ? listing.Items[0].Title : string.Empty);

                preview.Summary = items.Count > 1
                    ? listing.TotalSeconds > 0
                        ? $"{items.Count} videos · {Span(listing.TotalSeconds)}"
                        : $"{items.Count} videos"
                    : listing.Items[0].DurationSeconds is { } one && one > 0
                        ? Span(one)
                        : "live";
            }
            catch (OperationCanceledException)
            {

            }
            catch (Exception ex)
            {

                preview.Failure = "That link could not be read.";
                Log.Warning(LogScrub.Clean($"Link preview failed: {ex.Message}"));
            }
            finally
            {
                preview.Reading = false;
                System.Threading.Interlocked.Decrement(ref queueReading);
            }
        });
    }

    internal void CommitLinkPreview(
        LinkPreview preview, bool start, string target, ulong house, string? channel = null)
    {
        if (preview.Reading || preview.Items.Count == 0) return;

        ApplyQueueListing(preview.Items, preview.Source, target, house, start, channel);
        Preview = null;
    }

    private static string Span(int seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return t.TotalHours >= 1.0
            ? string.Format(System.Globalization.CultureInfo.InvariantCulture,
                            "{0} h {1:00} m", (int)t.TotalHours, t.Minutes)
            : string.Format(System.Globalization.CultureInfo.InvariantCulture,
                            "{0}:{1:00}", t.Minutes, t.Seconds);
    }

    internal bool QueueReading => System.Threading.Volatile.Read(ref queueReading) > 0;

    internal void ApplyQueueListing(
        List<QueueItem> items, string source, string target, ulong house, bool start, string? channel = null)
    {
        var targetCast = CastFor(channel);
        var queue = targetCast.Queue;

        if (start && items.Count > 1)
        {
            queue.Replace(items);
            Report(targetCast.PlayQueue(target, house),
                   $"{items.Count} from that playlist, starting at the top.");
            return;
        }

        if (start)
        {
            var first = items.Count > 0
                ? new QueueItem
                {
                    Source = source,
                    Title = items[0].Title,
                    DurationSeconds = items[0].DurationSeconds,
                }
                : new QueueItem { Source = source };
            queue.InsertFirst(first);
            Report(targetCast.Cast(first.Source, target, house),
                   "added to the top of the queue and asking the room to get ready.");
            return;
        }

        var added = queue.Add(items);
        Report(added == 0
                   ? $"the list is full at {CastQueue.MaxItems}; nothing was added."
                   : string.Empty,
               added == items.Count
                   ? $"{added} added to the list."
                   : $"{added} of {items.Count} added — the list is full at "
                     + $"{CastQueue.MaxItems}.");
    }

    internal string NameForTag(string tag)
    {
        if (tag.Length == 0) return string.Empty;

        var room = Relay.Room ?? string.Empty;
        if (room.Length == 0) return string.Empty;

        if (tagNamesRoom != room || tagNamesCount != Config.RoomNames.Count)
        {
            tagNames.Clear();
            tagNamesRoom = room;
            tagNamesCount = Config.RoomNames.Count;

            foreach (var (id, name) in Config.RoomNames)
            {
                if (string.IsNullOrWhiteSpace(name)) continue;

                var bytes = System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(room + "|" + id));
                tagNames[Convert.ToHexString(bytes, 0, 4).ToLowerInvariant()] = name;
            }
        }

        return tagNames.TryGetValue(tag, out var who) ? who : string.Empty;
    }

    private readonly Dictionary<string, string> tagNames = new(StringComparer.Ordinal);
    private string tagNamesRoom = string.Empty;
    private int tagNamesCount = -1;

    internal void ForgetTagNames() => tagNamesCount = -1;

    internal static bool TryParseTime(string raw, out long ms)
    {
        ms = 0;
        var parts = raw.Trim().Split(':');
        if (parts.Length is < 1 or > 3) return false;

        long total = 0;
        foreach (var part in parts)
        {
            if (!long.TryParse(part, out var v) || v < 0) return false;
            total = total * 60 + v;
        }

        ms = total * 1000;
        return true;
    }

    private string VideoCacheDirectory
        => System.IO.Path.Combine(PluginInterface.ConfigDirectory.FullName, "video-cache");

    internal void LogVideo(string line)
    {
        try
        {
            var path = System.IO.Path.Combine(PluginInterface.ConfigDirectory.FullName, "video.log");
            if (!PluginInterface.ConfigDirectory.Exists) PluginInterface.ConfigDirectory.Create();

            System.IO.File.AppendAllText(
                path,
                $"{DateTimeOffset.Now:HH:mm:ss.fff}  {LogScrub.Clean(line)}{Environment.NewLine}");
        }
        catch {  }
    }

    private static readonly TimeSpan SiteSettleDelay = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan MeasuredForbiddenWindow = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan FreshUrlSettleDelay =
        MeasuredForbiddenWindow > SiteSettleDelay ? MeasuredForbiddenWindow : SiteSettleDelay;

    private const int VideoBackoffBaseMs = 2000;

    private static readonly TimeSpan VideoBackoffCeiling = TimeSpan.FromSeconds(60);

    private static TimeSpan VideoBackoffAfter(int failures)
    {

        var shift = Math.Clamp(failures - 1, 0, 5);
        var ms = Math.Min((long)VideoBackoffBaseMs << shift,
                          (long)VideoBackoffCeiling.TotalMilliseconds);
        return TimeSpan.FromMilliseconds(ms);
    }

    private static readonly TimeSpan TransientGiveUpBudget = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan VideoHealthyRun = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan VideoHealthPoll = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan VideoHeartbeat = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan UrlRenewalMargin = TimeSpan.FromMinutes(5);

    private void BeginVideo(string source, ContentEntry entry)
    {

        entry.VideoSupervised = true;
        entry.VideoFinal = false;

        entry.VideoGaveUp = false;
        entry.VideoState = "starting";

        var page = MediaPageUrl(source);
        var music = IsMusicSource(source);
        _ = System.Threading.Tasks.Task.Run(() => SuperviseVideoAsync(source, page, entry, music));
    }

    internal DateTimeOffset RelayNow()
        => DateTimeOffset.FromUnixTimeMilliseconds(Relay.RelayNowMs());

    internal static double ScheduledOffsetSeconds(double totalSeconds, DateTimeOffset now)
    {
        if (totalSeconds <= 0.5) return 0;

        var totalMs = (long)(totalSeconds * 1000.0);
        if (totalMs <= 0) return 0;

        var elapsedMs = now.ToUnixTimeMilliseconds();
        var intoTrackMs = ((elapsedMs % totalMs) + totalMs) % totalMs;
        return intoTrackMs / 1000.0;
    }

    private async System.Threading.Tasks.Task SuperviseVideoAsync(
        string source, string page, ContentEntry entry, bool music)
    {

        var slotHeld = true;

        var failures = 0;

        var trouble = new System.Diagnostics.Stopwatch();

        MediaResolver? resolver = null;
        MediaItem? item = null;
        ResolvedStream? stream = null;
        var issuedAt = default(DateTimeOffset);
        var needFreshUrl = false;

        var preferStreaming = false;
        VlcVideo? current = null;

        var loggedTools = false;

        try
        {
            LogVideo($"==== play requested: {MediaResolver.Redact(page)} ====");

            if (page.Length == 0)
            {

                const string nothing = "No link after \"video:\".";
                LogVideo("nothing to play: " + nothing);
                await UpdateVideoEntryAsync(entry, nothing, nothing, loading: false,
                                            final: true, gaveUp: true)
                    .ConfigureAwait(false);
                return;
            }

            while (!entry.Dropped)
            {
                var attempt = failures + 1;
                string? failure = null;
                var attemptedFetch = false;

                var permanent = false;

                try
                {
                    if (failures > 0)
                        await UpdateVideoEntryAsync(entry, "resolving").ConfigureAwait(false);

                    if (Deps.FfmpegPath is null || Deps.YtDlpPath is null
                        || Deps.LibVlcPath is null)
                    {
                        if (!Deps.Busy)
                        {
                            LogVideo("tools missing; starting the installer");
                            _ = Deps.Begin(announceInChat: false);
                        }

                        var waited = TimeSpan.Zero;
                        var step = TimeSpan.FromSeconds(1);
                        while (Deps.Busy && waited < TimeSpan.FromMinutes(20) && !entry.Dropped)
                        {
                            await System.Threading.Tasks.Task.Delay(step).ConfigureAwait(false);
                            waited += step;
                        }

                        LogVideo($"installer finished after {waited.TotalSeconds:F0}s; "
                                 + $"ffmpeg={Deps.FfmpegPath is not null}, "
                                 + $"ytdlp={Deps.YtDlpPath is not null}, "
                                 + $"libvlc={Deps.LibVlcPath is not null}");
                    }

                    if (entry.Dropped) return;

                    if (Deps.FfmpegPath is not { } ffmpeg)
                        throw new InvalidOperationException(
                            "The video tools could not be installed. Type /deshome deps for detail.");

                    if (!loggedTools)
                    {
                        loggedTools = true;
                        LogVideo($"ffmpeg at {ffmpeg}");
                        LogVideo($"yt-dlp at {Deps.YtDlpPath ?? "(none)"}");
                        LogVideo($"libvlc at {Deps.LibVlcPath ?? "(none)"}");
                        LogVideo($"js runtime arg: {Deps.JsRuntimeArgument ?? "(none)"}");
                    }

                    resolver ??= new MediaResolver(Deps, LogVideo, Config);

                    string? cachedDirect = null;
                    if (failures == 0 && !preferStreaming && stream is null)
                    {
                        var candidateId = item?.Id is { Length: > 0 } existingId
                            ? existingId
                            : MediaResolver.TryExtractYouTubeId(page);

                        if (candidateId is { Length: > 0 })
                        {
                            var ck = MediaFetch.CacheKey(candidateId);
                            if (MediaFetch.TryGetCached(VideoCacheDirectory, ck, music) is { } hit)
                            {
                                if (item is null)
                                {
                                    item = MediaResolver.TryGetKnownItem(candidateId);
                                    if (item is null)
                                    {
                                        var dur = await MediaFetch
                                            .ProbeLocalDurationSecondsAsync(ffmpeg, hit, videoShutdown.Token)
                                            .ConfigureAwait(false);
                                        item = new MediaItem
                                        {
                                            Id = candidateId,
                                            PageUrl = page,
                                            Title = candidateId,
                                            DurationSeconds = dur,
                                            Shape = MediaShape.Timelined,
                                            IsDirectLink = false,
                                        };
                                    }
                                }

                                cachedDirect = hit;
                                LogVideo($"fetch: already have {System.IO.Path.GetFileName(hit)}; skipping yt-dlp and playing straight away");
                            }
                        }
                    }

                    if (cachedDirect is null)
                    {
                        if (item is null)
                        {
                            var (probedItem, fresh, resolveFail) = await resolver
                                .ProbeAndResolveAsync(page, wantVideo: !music, videoShutdown.Token)
                                .ConfigureAwait(false);

                            if (resolveFail is not null)
                            {
                                LogVideo($"probe+resolve FAILED (local={resolveFail.IsLocal}, "
                                         + $"permanent={resolveFail.Permanent}): "
                                         + resolveFail.Message);
                                throw Explain(resolveFail);
                            }

                            if (probedItem is null)
                            {
                                LogVideo("probe returned nothing playable; that will not change, "
                                         + "so the ladder is not entered");
                                throw new PermanentMediaFailure("That link held nothing playable.");
                            }

                            if (music)
                            {
                                if (fresh?.AudioUrl is not { Length: > 0 })
                                {
                                    LogVideo("resolve ok but no audio track");
                                    throw new InvalidOperationException("That link has no sound in it.");
                                }
                            }
                            else if (fresh?.VideoUrl is not { Length: > 0 })
                            {
                                LogVideo("resolve ok but no video track; "
                                         + $"audio={fresh?.AudioUrl is not null}");
                                throw new InvalidOperationException("That link has no video track.");
                            }

                            item = probedItem;
                            stream = fresh;
                            issuedAt = DateTimeOffset.UtcNow;
                            needFreshUrl = false;

                            LogVideo($"probe+resolve ok: {item.DurationSeconds?.ToString() ?? "?"}s, "
                                     + $"{stream.Width}x{stream.Height}, "
                                     + $"live={stream.IsLive}, "
                                     + $"headers=[{string.Join(",", stream.Headers.Keys)}], "
                                     + $"expires {stream.ExpiresAt?.ToString("HH:mm:ss") ?? "unknown"}");
                        }
                        else if (stream is null || needFreshUrl
                            || VideoUrlLooksStale(stream, DateTimeOffset.UtcNow))
                        {
                            if (stream is not null)
                                LogVideo($"attempt {attempt}: re-resolving — the URL looks expired "
                                         + "or refused");

                            var (fresh, resolveFail) = await resolver
                                .ResolveAsync(item, wantVideo: !music, videoShutdown.Token)
                                .ConfigureAwait(false);

                            if (resolveFail is not null)
                            {
                                LogVideo($"resolve FAILED (local={resolveFail.IsLocal}, "
                                         + $"permanent={resolveFail.Permanent}): "
                                         + resolveFail.Message);
                                throw Explain(resolveFail);
                            }

                            if (music)
                            {
                                if (fresh?.AudioUrl is not { Length: > 0 })
                                {
                                    LogVideo("resolve ok but no audio track");
                                    throw new InvalidOperationException("That link has no sound in it.");
                                }
                            }
                            else if (fresh?.VideoUrl is not { Length: > 0 })
                            {
                                LogVideo("resolve ok but no video track; "
                                         + $"audio={fresh?.AudioUrl is not null}");
                                throw new InvalidOperationException("That link has no video track.");
                            }

                            stream = fresh;
                            issuedAt = DateTimeOffset.UtcNow;
                            needFreshUrl = false;

                            LogVideo($"resolve ok: {stream.Width}x{stream.Height}, "
                                     + $"live={stream.IsLive}, "
                                     + $"headers=[{string.Join(",", stream.Headers.Keys)}], "
                                     + $"expires {stream.ExpiresAt?.ToString("HH:mm:ss") ?? "unknown"}");
                        }
                        else
                        {
                            LogVideo($"attempt {attempt}: reusing the resolved URL — the failure "
                                     + "did not look like the URL's fault");
                        }
                    }

                    if (item is null)
                        throw new InvalidOperationException("Media item could not be resolved.");

                    var loudnessTask = Loudness.FetchTrimAsync(item.PageUrl, item.Id, LogVideo);

                    if (Deps.LibVlcPath is not { } vlcDirectory)
                        throw new InvalidOperationException(
                            "LibVLC could not be installed. Type /deshome deps for detail.");

                    if (VlcVideo.Prepare(vlcDirectory, LogVideo) is { } vlcFailure)
                        throw new InvalidOperationException(vlcFailure);

                    var streaming = !music && (preferStreaming || item.IsDirectLink);

                    string mediaPath = string.Empty;
                    string? slave = null;
                    SlidingStreamProxy? streamProxy = null;

                    var startAt = 0.0;

                    if (cachedDirect is not null)
                    {
                        mediaPath = cachedDirect;
                    }
                    else if (streaming)
                    {
                        LogVideo(item.IsDirectLink
                            ? "streaming a direct link"
                            : "streaming the resolved URLs, audio attached as a slave input");

                        mediaPath = stream!.VideoUrl!;
                        slave = string.Equals(stream.AudioUrl, stream.VideoUrl, StringComparison.Ordinal)
                            ? null
                            : stream.AudioUrl;
                    }
                    else
                    {
                        var resolvedItem = item;
                        if (!music && !string.IsNullOrEmpty(ffmpeg) && stream?.VideoUrl is { Length: > 0 } proxyVideoUrl)
                        {
                            var candidateProxy = new SlidingStreamProxy(
                                ffmpeg,
                                proxyVideoUrl,
                                stream.AudioUrl,
                                stream.Headers,
                                async ct =>
                                {
                                    var (fresh, _) = await resolver
                                        .ResolveAsync(resolvedItem, wantVideo: true, ct)
                                        .ConfigureAwait(false);
                                    if (fresh?.VideoUrl is not { Length: > 0 })
                                        return null;
                                    return (fresh.VideoUrl, fresh.AudioUrl, fresh.Headers);
                                },
                                LogVideo);

                            if (await candidateProxy.StartAsync(videoShutdown.Token).ConfigureAwait(false))
                            {
                                streamProxy = candidateProxy;
                            }
                            else
                            {
                                candidateProxy.Dispose();
                                LogVideo("proxy: upstream does not support byte ranges — falling back to local fetch");
                            }
                        }

                        if (streamProxy is null)
                        {
                            if (!music) attemptedFetch = true;

                            var key = MediaFetch.CacheKey(item.Id);

                            await UpdateVideoEntryAsync(
                                entry, music ? "starting — fetching the track"
                                             : "starting — fetching the video").ConfigureAwait(false);

                            void Progress(long done)
                            {
                                var mb = done / (1024 * 1024);

                                _ = Framework.RunOnFrameworkThread(() =>
                                {
                                    entry.DownloadMb = mb;
                                    entry.VideoState = $"downloading — {mb} MB so far";
                                });
                            }

                            var earlyCastAt = Casts.StartOffsetSeconds(source, item.DurationSeconds ?? 0);
                            var waitForComplete = !music && earlyCastAt >= 5.0
                                               && (item.DurationSeconds ?? 0) <= 1800;

                            var fetched = music
                                ? await MediaFetch.EnsureAudioAsync(
                                    VideoCacheDirectory, key, stream!.AudioUrl!, stream.AudioExt,
                                    stream.Headers, LogVideo, Progress,
                                    () => !entry.Dropped,
                                    videoShutdown.Token).ConfigureAwait(false)

                                : await MediaFetch.EnsureAsync(
                                    ffmpeg, VideoCacheDirectory, key,
                                    stream!.VideoUrl!, stream.AudioUrl, stream.Headers, LogVideo,
                                    Progress,

                                    () => !entry.Dropped,
                                    videoShutdown.Token,
                                    waitForComplete: waitForComplete).ConfigureAwait(false);

                            if (fetched is null)
                                throw new InvalidOperationException(
                                    music ? "the track could not be fetched — see video.log"
                                          : "the video could not be fetched — see video.log");

                            if (entry.Dropped)
                            {
                                LogVideo("the screen was swept while it was downloading; "
                                         + "the file is kept for next time");
                                return;
                            }

                            mediaPath = fetched;
                        }
                        else if (entry.Dropped)
                        {
                            streamProxy.Dispose();
                            streamProxy = null;
                            LogVideo("the screen was swept while starting the stream");
                            return;
                        }
                    }

                    var castAt = Casts.StartOffsetSeconds(source, item.DurationSeconds ?? 0);
                    if (castAt >= 0)
                    {
                        startAt = castAt;
                        LogVideo($"cast: the shared clock says {startAt:F3}s into this, "
                                 + "so it opens there");
                    }
                    else if (music && item.DurationSeconds is { } seconds and > 0)
                    {
                        startAt = ScheduledOffsetSeconds(seconds, RelayNow());
                        LogVideo($"schedule: the track is {seconds}s long, so the clock says "
                                 + $"{startAt:F3}s into it — opening there");
                    }
                    else if (music)
                    {

                        LogVideo("schedule: no duration for this track, so it starts at the "
                                 + "beginning — this client will not be in step with one that "
                                 + "joined earlier");
                    }

                    if (!loudnessTask.IsCompleted)
                        await System.Threading.Tasks.Task.WhenAny(
                            loudnessTask,
                            System.Threading.Tasks.Task.Delay(500, videoShutdown.Token)).ConfigureAwait(false);
                    var preTrim = loudnessTask.IsCompletedSuccessfully && loudnessTask.Result is { } pt ? pt : 0f;
                    var initAudio = await SnapshotInitialAudioAsync(source, preTrim).ConfigureAwait(false);

                    if (stream?.Storyboard is { } sb)
                        Storyboards.Register(source, sb);

                    var video = new VlcVideo(Game, LogVideo);
                    video.KnownDurationSeconds = item.DurationSeconds ?? 0;

                    if (!video.Start(mediaPath, isUrl: streaming, slave, stream?.Headers,
                                     volumePercent: 0,
                                     audioOnly: music, startAtSeconds: startAt,
                                     initialAudio: initAudio,
                                     proxy: streamProxy))
                    {
                        var why = video.Error ?? "VLC would not start";
                        video.Dispose();
                        throw new InvalidOperationException(why);
                    }

                    current = video;

                    if (!loudnessTask.IsCompleted)
                        Loudness.Apply(item.PageUrl, item.Id, video, LogVideo);

                    if (!await PublishVideoAsync(source, entry, video).ConfigureAwait(false))
                    {

                        LogVideo("entry was swept while resolving; dropping the stream");
                        current = null;
                        await System.Threading.Tasks.Task
                            .Run(() => video.Dispose()).ConfigureAwait(false);
                        return;
                    }

                    if (slotHeld)
                    {
                        System.Threading.Interlocked.Decrement(ref loadsInFlight);
                        slotHeld = false;
                    }

                    Log.Info(music
                        ? $"DesCast: music started at {startAt:F1}s, "
                          + $"source {MediaResolver.Redact(page)}"
                        : $"DesCast: video started, {video.Width}x{video.Height}, "
                          + $"source {MediaResolver.Redact(page)}");

                    Casts.ReportReady(source);

                    var ended = false;
                    var ran = System.Diagnostics.Stopwatch.StartNew();
                    failure = await WatchVideoAsync(entry, video, music, e => ended = e)
                        .ConfigureAwait(false);
                    ran.Stop();

                    if (video.EverPlayed && ran.Elapsed >= VideoHealthyRun)
                    {
                        if (failures > 0 || trouble.IsRunning)
                            LogVideo($"it played for {ran.Elapsed.TotalSeconds:F0}s, so the link "
                                     + "works — the back-off ladder and the give-up budget both "
                                     + "start again from nothing");

                        failures = 0;
                        trouble.Reset();
                    }

                    if (ended && music && !entry.Dropped)
                    {
                        LogVideo("the track wrapped; the clock says where the next play starts");

                        if (current is not null)
                        {
                            await RetireVideoAsync(entry, current).ConfigureAwait(false);
                            current = null;
                        }

                        if (slotHeld)
                        {
                            System.Threading.Interlocked.Decrement(ref loadsInFlight);
                            slotHeld = false;
                        }

                        await System.Threading.Tasks.Task.Delay(500).ConfigureAwait(false);
                        continue;
                    }

                    if (failure is null) return;
                }
                catch (Exception ex)
                {

                    LogVideo("EXCEPTION: " + ex);
                    failure = ex.Message;

                    permanent = ex is PermanentMediaFailure or MediaFetch.PermanentMediaException;
                }

                if (entry.Dropped) return;

                failures++;

                if (!trouble.IsRunning) trouble.Restart();

                if (permanent || failures >= 3 || trouble.Elapsed >= TimeSpan.FromSeconds(25))
                    Casts.ReportLoadFailed(source, LogScrub.Clean(failure));

                if (!preferStreaming && attemptedFetch && item is { IsDirectLink: false })
                {
                    preferStreaming = true;
                    LogVideo("that attempt fetched a file and failed; the next one will stream "
                             + "it live instead, which needs no disk but stutters more");
                }

                if (current is not null)
                {
                    await RetireVideoAsync(entry, current).ConfigureAwait(false);
                    current = null;
                }

                if (slotHeld)
                {
                    System.Threading.Interlocked.Decrement(ref loadsInFlight);
                    slotHeld = false;
                }

                if (permanent || trouble.Elapsed >= TransientGiveUpBudget)
                {
                    var minutes = trouble.Elapsed.TotalMinutes;

                    LogVideo(permanent
                        ? $"stopping after {failures} attempt(s): {failure} No retry can change "
                          + "that, so the ladder stops here"
                        : $"giving up after {minutes:F1} minutes and {failures} attempts, which "
                          + $"is past the {TransientGiveUpBudget.TotalMinutes:F0}-minute budget. "
                          + $"Last failure: {failure}");

                    await UpdateVideoEntryAsync(
                        entry,
                        permanent
                            ? $"{failure} — stopped; nothing more to try"
                            : $"{failure} — gave up after {minutes:F0} min and {failures} attempts",
                        failure,
                        loading: false,
                        final: true,
                        gaveUp: true).ConfigureAwait(false);

                    return;
                }

                needFreshUrl = VideoFailureNeedsFreshUrl(failure);

                var delay = VideoBackoffAfter(failures);
                LogVideo($"attempt {failures} failed: {failure}; next attempt in "
                         + $"{delay.TotalSeconds:F0}s"
                         + (needFreshUrl ? ", with a fresh resolve" : ", reusing the URL"));

                var retryStatus = failures == 1 && failure.Contains("sign in", StringComparison.OrdinalIgnoreCase)
                    ? "resolving — waiting on YouTube"
                    : $"{failure} — retrying in {delay.TotalSeconds:F0}s (attempt {failures + 1})";

                await UpdateVideoEntryAsync(
                    entry,
                    retryStatus,
                    failure,
                    loading: false).ConfigureAwait(false);

                await System.Threading.Tasks.Task.Delay(delay).ConfigureAwait(false);
            }

            LogVideo("the screen no longer wants this video; the retry ladder is stopping");
        }
        catch (Exception ex)
        {

            LogVideo("SUPERVISOR EXCEPTION: " + ex);
        }
        finally
        {
            if (slotHeld) System.Threading.Interlocked.Decrement(ref loadsInFlight);

            try
            {
                await Framework.RunOnFrameworkThread(() => entry.VideoSupervised = false)
                    .ConfigureAwait(false);
            }
            catch {  }
        }
    }

    private async System.Threading.Tasks.Task<string?> WatchVideoAsync(
        ContentEntry entry, VlcVideo video, bool music, Action<bool> reachedEnd)
    {
        await UpdateVideoEntryAsync(entry, "playing").ConfigureAwait(false);

        var beat = System.Diagnostics.Stopwatch.StartNew();

        while (true)
        {
            await System.Threading.Tasks.Task.Delay(VideoHealthPoll).ConfigureAwait(false);

            if (entry.Dropped) return null;

            if (beat.Elapsed >= VideoHeartbeat)
            {
                beat.Restart();
                LogVideo(video.Heartbeat());
            }

            if (video.Error is { } said) return said;

            if (video.StallFailure() is { } crawling) return crawling;

            if (video.Finished)
            {
                reachedEnd(true);

                if (music)
                {
                    LogVideo($"the track ended after {video.Elapsed.TotalSeconds:F0}s of "
                             + $"playing; VLC measured it as {video.LengthSeconds:F1}s long");
                    return null;
                }

                LogVideo($"reached the end after {video.Elapsed.TotalSeconds:F0}s, "
                         + $"{video.FramesShown} frames shown — nothing to retry");

                await UpdateVideoEntryAsync(entry, "finished", final: true)
                    .ConfigureAwait(false);
                return null;
            }

            if (!video.Running)
                return music
                    ? $"playback stopped early at {video.PresentedSeconds:F0}s"
                    : $"playback stopped early after {video.FramesShown} frames";

            if (video.WatchdogFailure() is { } stalled)
            {
                LogVideo($"watchdog tripped: {stalled} — {video.FramesShown} frames, "
                         + $"{video.Elapsed.TotalSeconds:F0}s elapsed");
                return stalled;
            }
        }
    }

    private sealed class PermanentMediaFailure : Exception
    {
        public PermanentMediaFailure(string message) : base(message) { }
    }

    private static Exception Explain(ResolveFailure failure) =>
        failure.Permanent
            ? new PermanentMediaFailure(failure.Message)
            : new InvalidOperationException(failure.Message);

    private static string Sentence(string? text)
    {
        var s = text?.Trim();
        if (string.IsNullOrEmpty(s)) return "It would not play.";

        if (char.IsLower(s[0])) s = char.ToUpperInvariant(s[0]) + s[1..];

        return s[^1] is '.' or '!' or '?' ? s : s + ".";
    }

    private static bool VideoUrlLooksStale(ResolvedStream stream, DateTimeOffset now) =>
        stream.NeedsRenewalBefore(now)
        || (stream.ExpiresAt is { } expiry && now >= expiry - UrlRenewalMargin);

    private static bool VideoFailureNeedsFreshUrl(string? why)
    {
        if (why is null) return true;

        var lower = why.ToLowerInvariant();

        foreach (var mark in new[]
                 {

                     "403", "forbidden", "access denied",
                     "401", "unauthorized",
                     "400", "bad request",
                     "410", "gone",
                     "4xx", "expire",

                     "no first frame",
                 })
            if (lower.Contains(mark)) return true;

        return false;
    }

    private async System.Threading.Tasks.Task<bool> PublishVideoAsync(
        string source, ContentEntry entry, VlcVideo video)
    {
        var attached = false;

        await Framework.RunOnFrameworkThread(() =>
        {

            if (entry.Dropped
                || !content.TryGetValue(source, out var live)
                || !ReferenceEquals(live, entry)) return;

            entry.Video = video;
            entry.Aspect = video.Aspect;
            entry.Loading = false;
            entry.Error = null;
            entry.VideoState = "playing";
            attached = true;
        }).ConfigureAwait(false);

        return attached;
    }

    private async System.Threading.Tasks.Task<VlcVideo.InitialAudio> SnapshotInitialAudioAsync(
        string source, float trimDb)
    {
        var bestGain = 0f;
        var bestMuffle = 1f;
        var bestDull = 1f;
        var bestUserGain = VolumeControl.FocusMuted ? 0f : VolumeControl.Gain * VolumeControl.MasterGain;
        var found = false;

        try
        {
            await Framework.RunOnFrameworkThread(() =>
            {
                if (Game.GetLocation() is not { } loc) return;
                foreach (var s in ScreensHere(loc))
                {
                    if (!s.Enabled || !s.Powered) continue;
                    if (s.Kind is ScreenPlacement.EmitterKind.Info
                            or ScreenPlacement.EmitterKind.Dampener
                            or ScreenPlacement.EmitterKind.HouseLight
                            or ScreenPlacement.EmitterKind.PropSwap
                            or ScreenPlacement.EmitterKind.GlassPane
                            or ScreenPlacement.EmitterKind.Whiteboard) continue;
                    if (s.Audio is not { Sampled: true } aim) continue;

                    var slides = ExpandSources(s);
                    var wants = false;
                    for (var i = 0; i < slides.Count; i++)
                    {
                        if (string.Equals(NormalisePath(slides[i]), source, StringComparison.Ordinal))
                        {
                            wants = true;
                            break;
                        }
                    }
                    if (!wants) continue;

                    var effGain = aim.Gain * s.PriorityGain;
                    var dull = SpatialAudio.DistanceDull(aim.Distance);
                    var uGain = ResolveEffectiveUserGain(s);

                    if (!found)
                    {
                        found = true;
                        bestGain = effGain;
                        bestMuffle = aim.Muffle;
                        bestDull = dull;
                        bestUserGain = uGain;
                    }
                    else
                    {
                        if (effGain > bestGain) bestGain = effGain;
                        if (aim.Muffle < bestMuffle) bestMuffle = aim.Muffle;
                        if (dull < bestDull) bestDull = dull;
                        if (uGain > bestUserGain) bestUserGain = uGain;
                    }
                }
            }).ConfigureAwait(false);
        }
        catch {  }

        return found
            ? new VlcVideo.InitialAudio(bestGain, bestMuffle, bestDull, bestUserGain, trimDb, Primed: true)
            : new VlcVideo.InitialAudio(0f, 0f, 0f, bestUserGain, trimDb, Primed: false);
    }

    private async System.Threading.Tasks.Task RetireVideoAsync(ContentEntry entry, VlcVideo video)
    {
        try
        {

            await Framework.RunOnFrameworkThread(() =>
            {
                if (!ReferenceEquals(entry.Video, video)) return;
                entry.Video = null;

                video.StopAudio();
            }).ConfigureAwait(false);
        }
        catch {  }

        await System.Threading.Tasks.Task.Run(() => video.Dispose()).ConfigureAwait(false);
    }

    private async System.Threading.Tasks.Task UpdateVideoEntryAsync(
        ContentEntry entry, string state, string? error = null,
        bool? loading = null, bool final = false, bool gaveUp = false)
    {
        try
        {
            await Framework.RunOnFrameworkThread(() =>
            {
                entry.VideoState = state;
                if (!state.StartsWith("downloading", StringComparison.OrdinalIgnoreCase))
                    entry.DownloadMb = 0;
                if (error is not null) entry.Error = error;

                if (loading is { } l) entry.Loading = l;

                if (gaveUp) entry.VideoGaveUp = true;
                if (final) entry.VideoFinal = true;
            }).ConfigureAwait(false);
        }
        catch {  }
    }

    private nint PlacementCardHandle()
        => BuildWindowOpen && !buildWindow.Minimized && !GameGui.GameUiHidden
            ? (nint)(EnsureTestCard()?.Handle.Handle ?? 0)
            : 0;

    private readonly Dictionary<int, IDalamudTextureWrap?> noSourcePlates = new();
    private IDalamudTextureWrap? dvdLogo;
    private IDalamudTextureWrap? dvdLogoReady;
    private int dvdLogoBuildInFlight;
    private bool dvdLogoFailed;

    private const int MaxNoSourcePlates = 6;

    private nint DvdLogoHandle()
    {
        if (dvdLogo is not null) return (nint)dvdLogo.Handle.Handle;
        if (dvdLogoFailed) return 0;

        if (System.Threading.Interlocked.CompareExchange(ref dvdLogoBuildInFlight, 1, 0) == 0)
        {
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    var px = IdleSplash.RenderDvdLogo(out var w, out var h);
                    var built = Textures.CreateFromRaw(
                        RawImageSpecification.Bgra32(w, h), px, $"DesCast dvd logo {w}x{h}");
                    var old = System.Threading.Interlocked.Exchange(ref dvdLogoReady, built);
                    old?.Dispose();
                }
                catch (Exception ex)
                {
                    dvdLogoFailed = true;
                    Log.Error($"Could not build the DVD logo texture: {ex.Message}");
                }
                finally
                {
                    System.Threading.Interlocked.Exchange(ref dvdLogoBuildInFlight, 0);
                }
            });
        }
        return 0;
    }

    private nint NoSourceHandle(
        float panelAspect,
        ScreenPlacement.IdleScreenMode idleMode = ScreenPlacement.IdleScreenMode.NoSource)
    {
        var card = PlacementCardHandle();
        if (card != 0) return card;

        if (idleMode == ScreenPlacement.IdleScreenMode.DvdBounce)
        {
            var dvd = DvdLogoHandle();
            if (dvd != 0) return dvd;
            if (!dvdLogoFailed) return IdleHandle(waiting: true);
        }

        var aspect = panelAspect > 0.01f && panelAspect < 100f ? panelAspect : 1f;
        var key = (int)MathF.Round(aspect * 100f);

        if (noSourcePlates.TryGetValue(key, out var cached))
            return (nint)(cached?.Handle.Handle ?? 0);

        if (noSourcePlates.Count >= MaxNoSourcePlates)
        {

            var best = 0;
            var bestGap = int.MaxValue;
            foreach (var k in noSourcePlates.Keys)
                if (Math.Abs(k - key) < bestGap) { bestGap = Math.Abs(k - key); best = k; }

            return (nint)(noSourcePlates[best]?.Handle.Handle ?? 0);
        }

        if (noSourcePlatesPending.Contains(key))
            return IdleHandle(waiting: true);

        if (System.Threading.Interlocked.CompareExchange(ref plateBuildInFlight, 1, 0) != 0)
            return IdleHandle(waiting: true);

        noSourcePlatesPending.Add(key);
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            IDalamudTextureWrap? plate = null;
            try
            {
                var px = IdleSplash.Render(aspect, out var w, out var h);
                plate = Textures.CreateFromRaw(
                    RawImageSpecification.Bgra32(w, h), px, $"DesCast no-source plate {w}x{h}");
            }
            catch (Exception ex)
            {
                Log.Error($"Could not build the no-source plate: {ex.Message}");
            }
            finally
            {
                noSourcePlateReady.Enqueue((key, plate));
                System.Threading.Interlocked.Exchange(ref plateBuildInFlight, 0);
            }
        });

        return IdleHandle(waiting: true);
    }

    private readonly Dictionary<(int Aspect, string Label), IDalamudTextureWrap?> loadingPlates = new();
    private const int MaxLoadingPlates = 24;

    private (string Label, float Progress) ResolveLoadingStatus(
        string activeSlide, CastSync? cs, bool csDriven, bool hasReadyVideo)
    {
        if (Deps.Busy) return ("PREPARING", -1f);

        if (csDriven && cs is not null)
        {
            if (cs.State == CastSync.Phase.Waiting) return ("STARTING", 0.95f);
            if (cs.BarrierActive && hasReadyVideo && cs.BarrierTotalCount > 1)
            {
                var p = 0.75f + 0.20f * Math.Clamp(cs.BarrierReadyCount / (float)cs.BarrierTotalCount, 0f, 1f);
                return ("WAITING ON ROOM", p);
            }
        }

        if (content.TryGetValue(NormalisePath(activeSlide), out var entry))
        {
            var vs = entry.VideoState ?? string.Empty;
            if (vs.StartsWith("downloading", StringComparison.OrdinalIgnoreCase))
            {
                var mb = entry.DownloadMb;
                var p = mb > 0 ? 0.15f + 0.65f * (1f - MathF.Exp(-mb / 18f)) : -1f;
                return ("BUFFERING", p);
            }
            if (vs.Contains("retry", StringComparison.OrdinalIgnoreCase)
                || vs.Contains("again", StringComparison.OrdinalIgnoreCase)
                || vs.Contains("back-off", StringComparison.OrdinalIgnoreCase))
                return ("RETRYING", -1f);
            if (vs.StartsWith("resolving", StringComparison.OrdinalIgnoreCase)
                || vs.StartsWith("starting", StringComparison.OrdinalIgnoreCase)
                || vs.StartsWith("installing", StringComparison.OrdinalIgnoreCase))
                return ("PREPARING", -1f);
        }

        return ("LOADING", -1f);
    }

    private nint LoadingPlateHandle(string label, float panelAspect)
    {
        var card = PlacementCardHandle();
        if (card != 0) return card;

        var aspect = panelAspect > 0.01f && panelAspect < 100f ? panelAspect : 1f;
        var aspectKey = (int)MathF.Round(aspect * 100f);
        var normLabel = string.IsNullOrWhiteSpace(label) ? "LOADING" : label;
        var key = (aspectKey, normLabel);

        if (loadingPlates.TryGetValue(key, out var cached))
            return (nint)(cached?.Handle.Handle ?? 0);

        if (loadingPlates.Count >= MaxLoadingPlates)
        {
            var bestKey = default((int Aspect, string Label));
            var bestGap = int.MaxValue;
            (int Aspect, string Label)? firstKey = null;
            foreach (var k in loadingPlates.Keys)
            {
                firstKey ??= k;
                if (k.Label == normLabel)
                {
                    var gap = Math.Abs(k.Aspect - aspectKey);
                    if (gap < bestGap) { bestGap = gap; bestKey = k; }
                }
            }

            if (bestGap < int.MaxValue)
                return (nint)(loadingPlates[bestKey]?.Handle.Handle ?? 0);

            if (firstKey is { } evict && loadingPlates.Remove(evict, out var old))
                old?.Dispose();
        }

        if (loadingPlatesPending.Contains(key))
            return 0;

        if (System.Threading.Interlocked.CompareExchange(ref plateBuildInFlight, 1, 0) != 0)
            return 0;

        loadingPlatesPending.Add(key);
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            IDalamudTextureWrap? plate = null;
            try
            {
                var px = IdleSplash.RenderLoadingPlate(aspect, normLabel, out var w, out var h);
                plate = Textures.CreateFromRaw(
                    RawImageSpecification.Bgra32(w, h), px, $"DesCast loading plate {normLabel} {w}x{h}");
            }
            catch (Exception ex)
            {
                Log.Error($"Could not build the loading plate '{normLabel}': {ex.Message}");
            }
            finally
            {
                loadingPlateReady.Enqueue((key, plate));
                System.Threading.Interlocked.Exchange(ref plateBuildInFlight, 0);
            }
        });

        return 0;
    }

    private sealed class TextPlateEntry
    {
        public IDalamudTextureWrap? Wrap;
        public int Bytes;
        public DateTimeOffset LastUsed = DateTimeOffset.UtcNow;

        public bool Truncated;

        public int BoardVersion;
    }

    private readonly Dictionary<(int Aspect, string Source), TextPlateEntry> textPlates = new();

    private const int MaxTextPlateBytes = 24 * 1024 * 1024;

    private void DrainReadyPlates()
    {
        var readyDvd = System.Threading.Interlocked.Exchange(ref dvdLogoReady, null);
        if (readyDvd is not null)
        {
            dvdLogo?.Dispose();
            dvdLogo = readyDvd;
        }
        if (noSourcePlateReady.TryDequeue(out var ns))
        {
            noSourcePlatesPending.Remove(ns.Key);
            if (noSourcePlates.TryGetValue(ns.Key, out var oldNs)) oldNs?.Dispose();
            noSourcePlates[ns.Key] = ns.Wrap;
        }
        if (loadingPlateReady.TryDequeue(out var lp))
        {
            loadingPlatesPending.Remove(lp.Key);
            if (loadingPlates.TryGetValue(lp.Key, out var oldLp)) oldLp?.Dispose();
            loadingPlates[lp.Key] = lp.Wrap;
        }
        if (textPlateReady.TryDequeue(out var tp))
        {
            textPlatesPending.Remove(tp.Key);
            if (textPlates.TryGetValue(tp.Key, out var replaced)) replaced.Wrap?.Dispose();
            textPlates[tp.Key] = tp.Entry;
            TrimTextPlates();
        }
    }

    private nint TextHandle(string source, float panelAspect, out bool isWaiting)
    {
        isWaiting = false;

        var card = PlacementCardHandle();
        if (card != 0) return card;

        var aspect = panelAspect > 0.01f && panelAspect < 100f ? panelAspect : 1f;
        var key = ((int)MathF.Round(aspect * 100f), source);

        var fromBoard = IsBoardSource(source);
        if (textPlates.TryGetValue(key, out var cached)
            && (!fromBoard || cached.BoardVersion == Board.Version))
        {
            cached.LastUsed = DateTimeOffset.UtcNow;
            return (nint)(cached.Wrap?.Handle.Handle ?? 0);
        }

        var notice = NoticeFrom(source);

        if (string.IsNullOrWhiteSpace(notice)) return NoSourceHandle(panelAspect);

        if (textPlatesPending.Contains(key)
            || System.Threading.Interlocked.CompareExchange(ref plateBuildInFlight, 1, 0) != 0)
        {
            isWaiting = true;
            return IdleHandle(waiting: true);
        }

        var boardVer = Board.Version;
        textPlatesPending.Add(key);
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            var entry = new TextPlateEntry { BoardVersion = boardVer };
            try
            {
                var px = TextPlate.Render(notice, aspect, out var w, out var h, out var truncated);
                if (px is not null)
                {
                    entry.Truncated = truncated;
                    entry.Bytes = px.Length;
                    entry.Wrap = Textures.CreateFromRaw(
                        RawImageSpecification.Bgra32(w, h), px, $"DesCast notice {w}x{h}");
                }
            }
            catch (Exception ex)
            {
                Log.Error($"Could not rasterise a notice: {ex.Message}");
            }
            finally
            {
                textPlateReady.Enqueue((key, entry));
                System.Threading.Interlocked.Exchange(ref plateBuildInFlight, 0);
            }
        });

        isWaiting = true;
        return IdleHandle(waiting: true);
    }

    private void SweepTextPlates(DateTimeOffset now)
    {
        List<(int, string)>? drop = null;

        foreach (var (key, entry) in textPlates)
            if (now - entry.LastUsed >= ContentIdleTimeout)
                (drop ??= new List<(int, string)>()).Add(key);

        if (drop is null) return;

        foreach (var key in drop)
            if (textPlates.Remove(key, out var entry))
                entry.Wrap?.Dispose();
    }

    private void TrimTextPlates()
    {
        var total = 0;
        foreach (var e in textPlates.Values) total += e.Bytes;
        if (total <= MaxTextPlateBytes) return;

        while (total > MaxTextPlateBytes && textPlates.Count > 1)
        {
            (int, string) oldestKey = default;
            var oldest = DateTimeOffset.MaxValue;
            foreach (var (k, e) in textPlates)
                if (e.LastUsed < oldest) { oldest = e.LastUsed; oldestKey = k; }

            if (!textPlates.Remove(oldestKey, out var victim)) break;

            total -= victim.Bytes;
            victim.Wrap?.Dispose();
        }
    }

    private void CollectTextNotes(Dictionary<string, string> into)
    {
        foreach (var (key, entry) in textPlates)
        {
            if (!entry.Truncated || into.ContainsKey(key.Source)) continue;

            into[key.Source] = "Too long for this panel — the end is cut off. "
                               + "Shorten it, or make the screen bigger.";
        }
    }

    private nint IdleHandle(bool waiting)
    {
        var card = PlacementCardHandle();
        if (card != 0) return card;

        EnsureIdleFrames();
        if (idleFrames is not { Length: > 0 }) return 0;

        var step = 0;
        if (waiting)
        {

            var steps = IdleFrameCount * 2 - 2;
            var ms = StandbyPulsePeriod.TotalMilliseconds / steps;
            var raw = (int)(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / ms % steps);
            step = raw < IdleFrameCount ? raw : steps - raw;
        }

        return (nint)(idleFrames[step]?.Handle.Handle
                      ?? idleFrames[0]?.Handle.Handle
                      ?? 0);
    }

    private void EnsureIdleFrames()
    {
        if (idleFramesBuilt) return;
        idleFramesBuilt = true;

        var frames = new IDalamudTextureWrap?[IdleFrameCount];
        const int w = IdleFrameEdge, h = IdleFrameEdge;

        for (var f = 0; f < IdleFrameCount; f++)
        {

            var t = (1f - MathF.Cos(f / (float)(IdleFrameCount - 1) * MathF.PI)) * 0.5f;
            var grey = (byte)MathF.Round(StandbyPeakGrey * t);

            var px = new byte[w * h * 4];
            for (var i = 0; i < px.Length; i += 4)
            {
                px[i] = grey; px[i + 1] = grey; px[i + 2] = grey;

                px[i + 3] = 255;
            }

            try
            {
                frames[f] = Textures.CreateFromRaw(
                    RawImageSpecification.Bgra32(w, h), px, $"DesCast idle {f} (grey {grey})");
            }
            catch (Exception ex)
            {
                Log.Error($"Could not build the idle panel texture: {ex.Message}");
            }
        }

        idleFrames = frames;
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

        try { videoShutdown.Cancel(); } catch { }
        wantInteractCursor = false;
        ApplyInteractCursor(false);
        CancelYardPrefetch();

        ClientState.TerritoryChanged -= OnTerritoryChanged;
        ClientState.Logout -= OnLogout;
        try { Lights.ClearAll(); } catch { }
        try { Focus.Dispose(); } catch { }
        try { Boards.Dispose(); } catch { }
        try { Storyboards.Dispose(); } catch { }
        try { Collisions.Dispose(); } catch { }
        preUi.ClearFrameAndDeactivate();
        preUi.Dispose();
        skyManager.Dispose();
        propSwap.Dispose();

        PluginInterface.UiBuilder.Draw -= OnDraw;
        Framework.Update -= OnUpdate;
        Commands.RemoveHandler(CommandName);
        Commands.RemoveHandler(LegacyCommandName);
        windows.RemoveAllWindows();
        focusWindows.RemoveAllWindows();

        ScreenHint.Forget();
        UiConfig = null;
        Fonts.Dispose();

        foreach (var e in content.Values)
        {

            e.Dropped = true;
            e.ReleaseContent();
        }
        content.Clear();
        testCard?.Dispose();

        if (idleFrames is { } frames)
            foreach (var frame in frames) frame?.Dispose();
        idleFrames = null;

        foreach (var plate in noSourcePlates.Values) plate?.Dispose();
        noSourcePlates.Clear();
        foreach (var plate in loadingPlates.Values) plate?.Dispose();
        loadingPlates.Clear();
        dvdLogo?.Dispose();
        dvdLogo = null;
        System.Threading.Interlocked.Exchange(ref dvdLogoReady, null)?.Dispose();

        foreach (var notice in textPlates.Values) notice.Wrap?.Dispose();
        textPlates.Clear();
        while (noSourcePlateReady.TryDequeue(out var ns)) ns.Wrap?.Dispose();
        while (loadingPlateReady.TryDequeue(out var lp)) lp.Wrap?.Dispose();
        while (textPlateReady.TryDequeue(out var tp)) tp.Entry.Wrap?.Dispose();
        noSourcePlatesPending.Clear();
        loadingPlatesPending.Clear();
        textPlatesPending.Clear();

        VlcVideo.Shutdown();

        Deps.Dispose();

        Relay.Dispose();
        Board.Dispose();
        Renderer.Dispose();
        Game.Dispose();

        try { MediaFetch.TidyAtShutdown(VideoCacheDirectory, LogVideo); } catch { }

        try { videoShutdown.Dispose(); } catch { }
    }
}
