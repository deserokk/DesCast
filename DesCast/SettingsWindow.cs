using System;
using System.IO;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Windowing;
using DesCast.UI;

namespace DesCast;

public sealed class SettingsWindow : Window
{
    private readonly Plugin plugin;
    private readonly Chrome.WindowScaler scaler = new(new Vector2(640, 420), new Vector2(720, 540), new Vector2(1100, 1200), persistKey: "settings");
    private Section section = Section.General;
    private string restoreBuffer = string.Empty;
    private string creatorBuffer = string.Empty;
    private bool creatorsAutoFetched;
    private bool startOverOpen;
    private float? pendingScale;
    private DateTimeOffset copiedAt = DateTimeOffset.MinValue;
    private string copiedWhat = string.Empty;
    private readonly object ytAuthLock = new();
    private bool ytAuthTesting;
    private string ytAuthStatus = string.Empty;
    private bool ytAuthOk;
    private readonly FileDialogManager fileDialogs = new();
    private string ytImportNotice = string.Empty;
    private bool ytImportError;

    private static readonly string[] YouTubeAuthLabels =
    {
        "Off (Anonymous)",
        "Firefox (Recommended)",
        "Chrome (Often blocked on Windows)",
        "Edge (Often blocked on Windows)",
        "Brave (Often blocked on Windows)",
        "cookies.txt file",
    };

    private enum Section
    {
        General,
        Interface,
        Sound,
        Server,
        Diagnostics,
    }

    private static readonly (Section Id, string NavId, FontAwesomeIcon Icon, string Label)[] Sections =
    {
        (Section.General,     "nav_0", FontAwesomeIcon.SlidersH,    "General"),
        (Section.Interface,   "nav_1", FontAwesomeIcon.Palette,     "Interface"),
        (Section.Sound,       "nav_2", FontAwesomeIcon.VolumeUp,    "Sound"),
        (Section.Server,      "nav_3", FontAwesomeIcon.Server,      "Server & Privacy"),
        (Section.Diagnostics, "nav_4", FontAwesomeIcon.Stethoscope, "Diagnostics"),
    };

    private static readonly int[] EdgeValues = { 0, 4096, 2048, 1536, 1024 };
    private static readonly string[] EdgeLabels =
    {
        "Original",
        "Very High (~35 MB)",
        "High (~9 MB)",
        "Medium (~5 MB)",
        "Low (~2 MB)",
    };

    private static readonly string[] SwatchIds = CreateSwatchIds();

    private static string[] CreateSwatchIds()
    {
        var ids = new string[Neon.Presets.Length];
        for (var i = 0; i < ids.Length; i++)
            ids[i] = $"sw_{i}";
        return ids;
    }

    public SettingsWindow(Plugin plugin)
        : base("DesHome Settings##descast-settings")
    {
        this.plugin = plugin;
        RespectCloseHotkey = true;
        Flags = ImGuiWindowFlags.NoTitleBar
              | ImGuiWindowFlags.NoCollapse
              | ImGuiWindowFlags.NoBackground
              | ImGuiWindowFlags.NoScrollbar
              | ImGuiWindowFlags.NoScrollWithMouse;
    }

    internal void ShowTrouble() => section = Section.Diagnostics;

    internal void DrawOverlays() => fileDialogs.Draw();

    private static string ManagedCookiesPath()
        => Path.Combine(Plugin.PluginInterface.ConfigDirectory.FullName, "yt-cookies.txt");

    private void ImportCookiesFile(string sourcePath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            {
                ytImportError = true;
                ytImportNotice = "Import failed: selected file does not exist.";
                return;
            }

            var dest = ManagedCookiesPath();
            var dir = Path.GetDirectoryName(dest);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var fullSrc = Path.GetFullPath(sourcePath);
            var fullDest = Path.GetFullPath(dest);
            if (!string.Equals(fullSrc, fullDest, StringComparison.OrdinalIgnoreCase))
                File.Copy(fullSrc, fullDest, overwrite: true);

            plugin.Config.YouTubeCookiesPath = dest;
            plugin.Config.Save();
            lock (ytAuthLock) ytAuthStatus = string.Empty;
            ytImportError = false;
            ytImportNotice = "Imported into DesHome config folder (safe to delete the original download).";
        }
        catch (Exception ex)
        {
            ytImportError = true;
            ytImportNotice = $"Import failed: {ex.Message}";
        }
    }

    internal bool Minimized { get; set; }

    public override void PreDraw()
    {
        Neon.Push();
        scaler.PreDraw(Minimized);
    }

    public override void PostDraw() => Neon.Pop();

    public override void Draw()
    {
        using var surface = Chrome.PushSurface();
        var pos = ImGui.GetWindowPos();
        var size = ImGui.GetWindowSize();
        scaler.Record(size, Minimized);
        Chrome.PaintShell(pos, size);

        if (Minimized)
        {
            var min = true;
            if (Chrome.WindowHeader("Settings", null, ref min, out _, out _))
                IsOpen = false;
            Minimized = min;
            return;
        }

        var draw = ImGui.GetWindowDrawList();
        var railW = Chrome.RailWidth;
        var stroke = MathF.Max(1f, Chrome.Scale);

        draw.AddRectFilled(
            pos + new Vector2(stroke, stroke),
            new Vector2(pos.X + railW, pos.Y + size.Y - stroke),
            Neon.U(Neon.Panel),
            MathF.Max(0f, Chrome.WindowRounding - stroke),
            ImDrawFlags.RoundCornersLeft);
        draw.AddRectFilled(
            new Vector2(pos.X + railW, pos.Y + stroke),
            new Vector2(pos.X + railW + stroke, pos.Y + size.Y - stroke),
            Neon.U(Neon.Edge));

        ImGui.SetCursorPos(Vector2.Zero);
        var railOpen = ImGui.BeginChild(
            "##rail",
            new Vector2(railW, size.Y),
            false,
            ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        if (railOpen)
        {
            var pad = Chrome.Pad;
            var railPadX = pad * 0.75f;
            var railRowW = railW - railPadX * 2f;
            var y = pos.Y + pad;

            using (Chrome.PushTitleFont())
            {
                Chrome.TrackedCaps(new Vector2(pos.X + pad, y), "DESHOME", Neon.Accent, tracking: 0.08f);
                y += ImGui.GetTextLineHeight() + 2f * Chrome.Scale;
            }

            using (Chrome.PushLabelFont())
            {
                Chrome.TrackedCaps(new Vector2(pos.X + pad, y), "SETTINGS", Neon.Dim, tracking: 0.12f);
                y += ImGui.GetTextLineHeight() + 10f * Chrome.Scale;
            }

            Chrome.Rule(new Vector2(pos.X + railPadX, y), railRowW);
            ImGui.SetCursorScreenPos(new Vector2(pos.X + railPadX, y + 10f * Chrome.Scale));

            foreach (var (id, navId, icon, label) in Sections)
            {
                ImGui.SetCursorPosX(railPadX);
                if (Chrome.NavRow(navId, icon, label, section == id, railRowW))
                    section = id;
            }
        }
        ImGui.EndChild();

        var padR = Chrome.Pad;
        var rightLocalX = railW + stroke;
        var rightW = MathF.Max(100f, size.X - rightLocalX);
        var headerH = Chrome.HeaderHeight;
        var rightPos = new Vector2(pos.X + rightLocalX, pos.Y);

        var activeLabel = Sections[(int)section].Label;
        using (Chrome.PushTitleFont())
        {
            var titleSize = ImGui.CalcTextSize(activeLabel);
            var titleY = pos.Y + (headerH - titleSize.Y) * 0.5f;
            draw.AddText(new Vector2(rightPos.X + padR, titleY), Neon.U(Neon.Body), activeLabel);
        }

        var btnBox = Chrome.HeaderButtonBox;
        var closeLocalX = size.X - padR - btnBox;
        var minLocalX = closeLocalX - 4f * Chrome.Scale - btnBox;
        var closeLocalY = MathF.Round((headerH - btnBox) * 0.5f);
        ImGui.SetCursorPos(new Vector2(minLocalX, closeLocalY));
        if (Chrome.IconPill("##win_min", FontAwesomeIcon.ChevronUp, btnBox, Neon.Accent, subtle: true))
            Minimized = true;
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Minimize");

        ImGui.SetCursorPos(new Vector2(closeLocalX, closeLocalY));
        if (Chrome.IconPill("##win_close", FontAwesomeIcon.Times, btnBox, Neon.Accent, subtle: true))
            IsOpen = false;
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Close");

        Chrome.Rule(new Vector2(rightPos.X + padR, pos.Y + headerH), rightW - padR * 2f);

        ImGui.SetCursorPos(new Vector2(rightLocalX + padR, headerH + padR * 0.75f));
        var contentOpen = ImGui.BeginChild(
            "##content",
            new Vector2(MathF.Max(60f, rightW - padR * 2f), MathF.Max(60f, size.Y - headerH - padR * 1.5f)),
            false);
        if (contentOpen)
        {
            switch (section)
            {
                case Section.General: DrawGeneral(); break;
                case Section.Interface: DrawInterface(); break;
                case Section.Sound: DrawSound(); break;
                case Section.Server: DrawServer(); break;
                case Section.Diagnostics: DrawDiagnostics(); break;
            }
        }
        ImGui.EndChild();
    }

    private void DrawGeneral()
    {
        var cfg = plugin.Config;

        Chrome.BeginCard();
        Chrome.SectionLabel("Devices");
        ImGui.Spacing();

        var enabled = cfg.Enabled;
        if (ToggleRow("##enabled", "Enable DesHome", ref enabled, "Master switch for all screens and audio."))
        {
            cfg.Enabled = enabled;
            cfg.Save();
        }

        var avoidUi = cfg.AvoidGameUi;
        if (ToggleRow("##avoidui", "Avoid Game UI", ref avoidUi, "Keep screens from drawing over hotbars and chat."))
        {
            cfg.AvoidGameUi = avoidUi;
            cfg.Save();
        }

        var dynLights = cfg.EnableDynamicLights;
        if (ToggleRow("##dyn-lights", "Dynamic World Lights", ref dynLights,
                      "Cast screen ambient bounce and dimming house point lights into the room."))
        {
            cfg.EnableDynamicLights = dynLights;
            cfg.Save();
            if (!dynLights) plugin.Lights.ClearAll();
        }

        var allowFlash = cfg.AllowFlashingLights;
        if (ToggleRow("##allow-flashing", "Allow Flashing / Strobe Lights", ref allowFlash,
                      "When off, strobing club lights soften into a slow gentle pulse."))
        {
            cfg.AllowFlashingLights = allowFlash;
            cfg.Save();
        }

        var prefetchYard = cfg.PrefetchYardImages;
        if (ToggleRow("##prefetch-yard", "Prefetch Interior Images in Yard", ref prefetchYard,
                      "Silently warms static images and albums for the house while standing in its yard to cut pop-in when entering. Uses no VRAM outdoors."))
        {
            cfg.PrefetchYardImages = prefetchYard;
            cfg.Save();
        }

        if (plugin.Lights.Error is { } lightErr)
            Ui.ErrorText($"Dynamic lights paused: {lightErr}");

        ImGui.Spacing();
        ImGui.TextUnformatted("Image Quality");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Maximum image resolution in VRAM.");

        var edgeIndex = Array.IndexOf(EdgeValues, cfg.MaxImageEdge);
        if (edgeIndex < 0) edgeIndex = 3;

        ImGui.SetNextItemWidth(MathF.Min(260f * Chrome.Scale, Chrome.CardInnerWidth));
        if (ImGui.Combo("##img-quality", ref edgeIndex, EdgeLabels, EdgeLabels.Length))
        {
            cfg.MaxImageEdge = EdgeValues[edgeIndex];
            cfg.Save();
            plugin.ForgetAllContent();
        }
        Chrome.EndCard();

        Chrome.BeginCard();
        Chrome.SectionLabel("Audio");
        ImGui.Spacing();

        var masterVol = Math.Clamp(cfg.MasterVolumePercent, 0, 100);
        ImGui.SetNextItemWidth(MathF.Min(260f * Chrome.Scale, Chrome.CardInnerWidth));
        if (Chrome.SliderInt("Room Device Volume##master-vol", ref masterVol, 0, 100, "%d%%"))
            VolumeControl.SetMasterPercent(masterVol);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Global local volume multiplier for all DesHome devices in the room (your ears only).");

        var defVol = Math.Clamp(cfg.VolumePercent, 0, 100);
        ImGui.SetNextItemWidth(MathF.Min(260f * Chrome.Scale, Chrome.CardInnerWidth));
        if (Chrome.SliderInt("New Device Default##default-vol", ref defVol, 0, 100, "%d%%"))
            VolumeControl.SetDefaultPercent(defVol);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Starting volume for newly placed screens and radios you haven't adjusted yet.");

        ImGui.Spacing();
        var unfocusedIdx = (int)cfg.UnfocusedAudio;
        string[] unfocusedLabels = { "Follow FFXIV (BGM)", "Always Mute", "Keep Playing" };
        ImGui.SetNextItemWidth(MathF.Min(260f * Chrome.Scale, Chrome.CardInnerWidth));
        if (ImGui.Combo("When Unfocused##unfocused-audio", ref unfocusedIdx, unfocusedLabels, unfocusedLabels.Length))
        {
            cfg.UnfocusedAudio = (Configuration.UnfocusedAudioMode)Math.Clamp(unfocusedIdx, 0, unfocusedLabels.Length - 1);
            cfg.Save();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Controls DesHome video and music audio when FFXIV is not the active window. Follow FFXIV obeys System Configuration -> Play sounds when window is not active -> BGM.");

        Chrome.EndCard();

        Chrome.BeginCard();
        Chrome.SectionLabel("Media Tools");
        ImGui.Spacing();

        var deps = plugin.Deps;
        if (deps.AllReady && !deps.Busy)
        {
            if (deps.UpdateAvailable)
            {
                var upd = deps.InstalledYtDlpVersion is { Length: > 0 } cur
                       && deps.LatestYtDlpVersion is { Length: > 0 } lat
                    ? $"yt-dlp update available ({cur} -> {lat})"
                    : "yt-dlp update available";
                ImGui.TextColored(Neon.Amber, upd);
            }
            else
            {
                ImGui.TextColored(Neon.Green, "yt-dlp, Deno, ffmpeg, LibVLC — ready");
            }
        }
        else
        {
            foreach (var item in deps.Snapshot)
            {
                if (item.State == DependencyState.Failed)
                    Ui.ErrorText(item.Describe());
                else if (item.State == DependencyState.Ready)
                    ImGui.TextColored(Neon.Green, $"{item.Label}: ready");
                else
                    ImGui.TextUnformatted(item.Describe());
            }
        }

        ImGui.Spacing();
        var toolBtnLabel = deps.Busy
            ? "Working…"
            : deps.UpdateAvailable ? "Update Media Tools" : "Check / Repair Tools";
        if (Chrome.NeonButton(toolBtnLabel, Neon.Accent, disabled: deps.Busy))
            deps.Begin();
        Chrome.EndCard();

        Chrome.BeginCard();
        Chrome.SectionLabel("YouTube Sign-In (Optional)");
        ImGui.Spacing();
        ImGui.PushTextWrapPos(0f);
        ImGui.TextColored(
            Neon.Dim,
            "Only needed if YouTube asks you to sign in to confirm you're not a bot. Stays 100% local to this PC (never synced). A throwaway YouTube account is recommended.");
        ImGui.PopTextWrapPos();
        ImGui.Spacing();

        var authIdx = Math.Clamp((int)cfg.YouTubeAuthMode, 0, YouTubeAuthLabels.Length - 1);
        ImGui.SetNextItemWidth(MathF.Min(320f * Chrome.Scale, Chrome.CardInnerWidth));
        if (ImGui.Combo("##yt-auth-mode", ref authIdx, YouTubeAuthLabels, YouTubeAuthLabels.Length))
        {
            cfg.YouTubeAuthMode = (YouTubeCookieMode)authIdx;
            cfg.Save();
            lock (ytAuthLock) ytAuthStatus = string.Empty;
            ytImportNotice = string.Empty;
            ytImportError = false;
        }

        if (cfg.YouTubeAuthMode is YouTubeCookieMode.Chrome or YouTubeCookieMode.Edge or YouTubeCookieMode.Brave)
        {
            ImGui.Spacing();
            ImGui.PushTextWrapPos(0f);
            ImGui.TextColored(
                Neon.Amber,
                "Windows Chrome, Edge, and Brave encrypt and lock live cookies. If Test Sign-In fails, use cookies.txt file (step-by-step guide inside) or Firefox.");
            ImGui.PopTextWrapPos();
            ImGui.Spacing();
            if (Chrome.NeonButton("Switch to cookies.txt##yt-switch-file", Neon.Accent))
            {
                cfg.YouTubeAuthMode = YouTubeCookieMode.CookiesFile;
                cfg.Save();
                lock (ytAuthLock) ytAuthStatus = string.Empty;
                ytImportNotice = string.Empty;
                ytImportError = false;
            }
        }
        else if (cfg.YouTubeAuthMode == YouTubeCookieMode.CookiesFile)
        {
            ImGui.Spacing();
            if (Chrome.NeonButton("Import cookies.txt...##yt-import", Neon.Accent, primary: true))
            {
                var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
                var startDir = Directory.Exists(downloads) ? downloads : null;
                fileDialogs.OpenFileDialog(
                    "Import YouTube cookies.txt",
                    "Cookie files (*.txt){.txt},.*",
                    (ok, paths) =>
                    {
                        if (ok && paths.Count > 0)
                            ImportCookiesFile(paths[0]);
                    },
                    1,
                    startDir,
                    isModal: false);
            }

            if (!string.IsNullOrWhiteSpace(cfg.YouTubeCookiesPath))
            {
                ImGui.SameLine();
                if (Chrome.NeonButton("Clear##yt-clear-path", Neon.Dim))
                {
                    var current = cfg.YouTubeCookiesPath.Trim().Trim('"');
                    try
                    {
                        if (current.Length > 0
                            && string.Equals(Path.GetFullPath(current), Path.GetFullPath(ManagedCookiesPath()), StringComparison.OrdinalIgnoreCase)
                            && File.Exists(current))
                        {
                            File.Delete(current);
                        }
                    }
                    catch
                    {

                    }

                    cfg.YouTubeCookiesPath = string.Empty;
                    cfg.Save();
                    lock (ytAuthLock) ytAuthStatus = string.Empty;
                    ytImportNotice = string.Empty;
                    ytImportError = false;
                }
            }

            ImGui.Spacing();
            var cookiesPath = cfg.YouTubeCookiesPath;
            ImGui.SetNextItemWidth(Chrome.CardInnerWidth);
            if (ImGui.InputTextWithHint("##yt-cookies-path", @"Or paste path: C:\path\to\cookies.txt", ref cookiesPath, 512))
            {
                cfg.YouTubeCookiesPath = cookiesPath;
                cfg.Save();
                lock (ytAuthLock) ytAuthStatus = string.Empty;
                ytImportNotice = string.Empty;
                ytImportError = false;
            }

            var cleanedPath = cookiesPath.Trim().Trim('"');
            if (ytImportNotice.Length > 0)
            {
                ImGui.PushTextWrapPos(0f);
                ImGui.TextColored(ytImportError ? Neon.Red : Neon.Green, ytImportNotice);
                ImGui.PopTextWrapPos();
            }
            else if (cleanedPath.Length > 0)
            {
                if (File.Exists(cleanedPath))
                    ImGui.TextColored(Neon.Green, "File found");
                else
                    ImGui.TextColored(Neon.Amber, "File not found");
            }

            ImGui.Spacing();
            ImGui.Spacing();
            Chrome.SectionLabel("How to Export (Chrome / Edge / Brave)");
            ImGui.Spacing();
            ImGui.PushTextWrapPos(0f);
            ImGui.TextColored(Neon.Dim, "1. Install the \"Get cookies.txt LOCALLY\" extension in your browser.");
            ImGui.TextColored(Neon.Dim, "2. Open an Incognito / Private window and sign into YouTube (a throwaway account is recommended).");
            ImGui.TextColored(Neon.Dim, "3. In that same private tab, open https://www.youtube.com/robots.txt, click the extension, and click Export (Netscape format).");
            ImGui.TextColored(Neon.Dim, "4. Close the Incognito window immediately so YouTube does not rotate the session, then click Import cookies.txt above.");
            ImGui.PopTextWrapPos();
            ImGui.Spacing();
            if (Chrome.NeonButton("Copy youtube.com/robots.txt##yt-copy-robots", Neon.Accent))
            {
                ImGui.SetClipboardText("https://www.youtube.com/robots.txt");
                Copied("URL");
            }
            DrawCopiedNote();
        }

        if (cfg.YouTubeAuthMode != YouTubeCookieMode.Off)
        {
            bool testingNow;
            string statusNow;
            bool okNow;
            lock (ytAuthLock)
            {
                testingNow = ytAuthTesting;
                statusNow = ytAuthStatus;
                okNow = ytAuthOk;
            }

            ImGui.Spacing();
            if (Chrome.NeonButton(testingNow ? "Testing…" : "Test Sign-In##yt-auth-test",
                                  Neon.Accent, disabled: testingNow || !deps.AllReady))
            {
                lock (ytAuthLock)
                {
                    ytAuthTesting = true;
                    ytAuthStatus = string.Empty;
                }
                _ = Task.Run(async () =>
                {
                    var (ok, msg) = await plugin.TestYouTubeAuthAsync().ConfigureAwait(false);
                    lock (ytAuthLock)
                    {
                        ytAuthOk = ok;
                        ytAuthStatus = msg;
                        ytAuthTesting = false;
                    }
                });
            }

            if (statusNow.Length > 0)
            {
                ImGui.SameLine();
                ImGui.PushTextWrapPos(0f);
                ImGui.TextColored(okNow ? Neon.Green : Neon.Red, statusNow);
                ImGui.PopTextWrapPos();
            }
        }
        Chrome.EndCard();
    }

    private void DrawInterface()
    {
        var cfg = plugin.Config;

        Chrome.BeginCard();
        Chrome.SectionLabel("Theme & Scale");
        ImGui.Spacing();

        Chrome.SectionLabel("Accent Colour");
        var swatchSize = 26f * Chrome.Scale;
        var swatchGap = 8f * Chrome.Scale;
        for (var i = 0; i < Neon.Presets.Length; i++)
        {
            var (name, rgb) = Neon.Presets[i];
            if (i > 0) ImGui.SameLine(0f, swatchGap);
            if (Chrome.ColorSwatch(SwatchIds[i], rgb, cfg.UiAccentRgb == rgb, swatchSize))
            {
                cfg.UiAccentRgb = rgb;
                cfg.Save();
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(name);
        }

        ImGui.Spacing();
        ImGui.TextUnformatted("UI Scale");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Scales all DesHome windows, remote, buttons, and text. World screens are unaffected. Applied on release.");

        var scale = pendingScale ?? Math.Clamp(cfg.UiScale, 0.70f, 2.00f);
        ImGui.SetNextItemWidth(MathF.Min(240f * Chrome.Scale, Chrome.CardInnerWidth));
        if (Chrome.SliderFloat("##ui-scale", ref scale, 0.70f, 2.00f, "%.2f x"))
            pendingScale = scale;

        if (ImGui.IsItemDeactivatedAfterEdit() || Chrome.LastSliderStepped)
        {
            cfg.UiScale = Math.Clamp(pendingScale ?? scale, 0.70f, 2.00f);
            cfg.Save();
            pendingScale = null;
        }
        else if (pendingScale.HasValue && !ImGui.IsItemActive())
        {
            pendingScale = null;
        }

        if (MathF.Abs(cfg.UiScale - 1f) > 0.01f)
        {
            ImGui.SameLine(0f, 8f * Chrome.Scale);
            if (Chrome.NeonButton("Reset##ui-scale-rst", Neon.Dim))
            {
                cfg.UiScale = 1f;
                cfg.Save();
                pendingScale = null;
            }
        }
        Chrome.EndCard();

        Chrome.BeginCard();
        Chrome.SectionLabel("Quick Buttons & Keybind");
        ImGui.Spacing();

        var hint = cfg.ScreenHint;
        if (ToggleRow("##hint", "Show Screen & Radio Buttons", ref hint, "Show quick-open buttons near screens and radios."))
        {
            cfg.ScreenHint = hint;
            cfg.Save();
        }

        if (cfg.ScreenHint)
        {
            var unlocked = !cfg.HintLocked;
            if (ToggleRow("##unlock", "Unlock Buttons to Move", ref unlocked))
            {
                cfg.HintLocked = !unlocked;
                cfg.Save();
            }

            if (unlocked)
                ImGui.TextDisabled("Drag either button, then lock them again.");

            if (Chrome.NeonButton("Reset Positions", Neon.Accent))
            {
                cfg.RemoteButtonFx = -1f;
                cfg.RemoteButtonFy = -1f;
                cfg.NoteButtonFx = -1f;
                cfg.NoteButtonFy = -1f;
                cfg.Save();
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Reset both quick buttons to their default positions.");
        }

        ImGui.Spacing();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Open Remote");
        ImGui.SameLine(MathF.Max(140f * Chrome.TextScale, ImGui.CalcTextSize("Open Remote").X + 18f * Chrome.Scale));
        if (KeybindPicker.Draw("descast-remote-key", cfg.RemoteKey))
            cfg.Save();
        Chrome.EndCard();
    }

    private void DrawSound()
    {
        var cfg = plugin.Config;

        Chrome.BeginCard();
        Chrome.SectionLabel("Volume");
        ImGui.Spacing();

        var filled = VolumeControl.Segments;
        var total = VolumeControl.SegmentCount;
        var readout = VolumeControl.Aimed is { } aimed
            ? $"{aimed.Name} — {aimed.Percent}%"
            : $"Default — {VolumeControl.Percent}%";

        ImGui.TextUnformatted(readout);
        ImGui.SameLine(0f, 12f * Chrome.Scale);
        ImGui.TextDisabled(new string('|', filled) + new string('.', total - filled));

        ImGui.Spacing();
        var labelCol = MathF.Max(120f * Chrome.TextScale, ImGui.CalcTextSize("Volume Down").X + 18f * Chrome.Scale);

        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Volume Up");
        ImGui.SameLine(labelCol);
        if (KeybindPicker.Draw("descast-vol-up", cfg.VolumeUpKey))
            cfg.Save();

        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Volume Down");
        ImGui.SameLine(labelCol);
        if (KeybindPicker.Draw("descast-vol-down", cfg.VolumeDownKey))
            cfg.Save();

        if (cfg.VolumeUpKey.IsBound || cfg.VolumeDownKey.IsBound)
        {
            ImGui.Spacing();
            ImGui.TextUnformatted("Hold Repeat");
            var seconds = Math.Max(50, cfg.VolumeUpKey.RepeatMs) / 1000f;
            ImGui.SetNextItemWidth(MathF.Min(220f * Chrome.Scale, Chrome.CardInnerWidth));
            if (Chrome.SliderFloat("##vol-repeat", ref seconds, 0.05f, 1f, "%.2f s"))
            {
                var ms = (int)Math.Round(seconds * 1000f);
                cfg.VolumeUpKey.RepeatMs = ms;
                cfg.VolumeDownKey.RepeatMs = ms;
            }
            if (ImGui.IsItemDeactivatedAfterEdit() || Chrome.LastSliderStepped)
                cfg.Save();
        }
        Chrome.EndCard();
    }

    private void DrawServer()
    {
        var cfg = plugin.Config;
        var relay = plugin.Relay;

        Chrome.BeginCard();
        Chrome.SectionLabel("Server Connection");
        ImGui.Spacing();

        ImGui.TextUnformatted("Server URL");
        ImGui.SetNextItemWidth(MathF.Min(360f * Chrome.Scale, Chrome.CardInnerWidth));
        var url = cfg.RelayUrl;
        if (ImGui.InputTextWithHint("##relay-url", "https://...", ref url, 256))
        {
            cfg.RelayUrl = url;
            cfg.Save();
        }

        DrawPlaintextWarning();

        ImGui.Spacing();
        var (statusLabel, statusColour) = relay.State switch
        {
            RelayClient.Status.Live => ("Connected", Neon.Green),
            RelayClient.Status.Connecting => ("Connecting…", Neon.Amber),
            RelayClient.Status.Retrying => ("Reconnecting…", Neon.Amber),
            RelayClient.Status.Refused => ("Identity refused", Neon.Red),
            _ => ("Disconnected", Neon.Dim),
        };

        var dotPos = ImGui.GetCursorScreenPos();
        var lineH = ImGui.GetTextLineHeight();
        var dotR = 4f * Chrome.Scale;
        ImGui.GetWindowDrawList().AddCircleFilled(
            new Vector2(dotPos.X + dotR, dotPos.Y + lineH * 0.5f),
            dotR,
            Neon.U(statusColour));
        ImGui.Dummy(new Vector2(dotR * 2f, lineH));
        ImGui.SameLine(0f, 8f * Chrome.Scale);
        ImGui.TextColored(statusColour, statusLabel);

        if (relay.ClockMeasuredUtc is not null)
        {
            var cached = relay.ClockFromCache ? " (cached)" : string.Empty;
            ImGui.TextUnformatted(
                $"Clock offset {relay.ClockOffsetMs:+0;-0;0} ms (~{relay.RoundTripMs / 2} ms accuracy){cached}");
        }

        var joined = plugin.RelayRoomForHere;
        if (joined.Length == 0)
        {
            ImGui.TextDisabled("Room: none");
        }
        else
        {
            var roomLabel = cfg.NameFor(joined);
            if (roomLabel.Length == 0)
                foreach (var r in plugin.Rooms.Rooms)
                    if (r.Id == joined && r.Name.Length > 0) { roomLabel = r.Name; break; }

            ImGui.TextDisabled("Room: " + (roomLabel.Length > 0 ? roomLabel : joined));
        }

        ImGui.TextDisabled($"{relay.EventsReceived} in · {relay.EventsPublished} out");
        if (relay.PublishRetries > 0 || relay.PublishesDropped > 0)
            ImGui.TextDisabled($"{relay.PublishRetries} retried · {relay.PublishesDropped} dropped");

        if (relay.LastError is { } err)
        {
            ImGui.Spacing();
            Ui.ErrorText(err);
        }

        ImGui.Spacing();
        if (Chrome.NeonButton("Test Ping", Neon.Accent))
            relay.Publish("ping");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Sends one test ping to everyone connected to the current room.");
        Chrome.EndCard();

        Chrome.BeginCard();
        Chrome.SectionLabel("Identity & Privacy");
        ImGui.Spacing();
        DrawIdentity();
        Chrome.EndCard();

        if (plugin.Rooms.IsServerAdmin)
        {
            if (!plugin.Rooms.ServerCreatorsLoaded && !creatorsAutoFetched && !plugin.Rooms.Busy)
            {
                creatorsAutoFetched = true;
                plugin.Rooms.RefreshCreators();
            }
            DrawServerCreators();
        }
        else
        {
            creatorsAutoFetched = false;
        }
    }

    private void DrawServerCreators()
    {
        var rooms = plugin.Rooms;
        Chrome.BeginCard();
        Chrome.SectionLabel("Server Creators");
        ImGui.Spacing();

        ImGui.TextColored(
            rooms.InviteOnlyCreate ? Neon.Amber : Neon.Dim,
            rooms.InviteOnlyCreate
                ? "Mode: Invite-only (whitelisted creators + admins)"
                : "Mode: Open to everyone (pass --invite-only-create on server to enforce)");
        ImGui.Spacing();

        var allowW = ImGui.CalcTextSize("Allow").X + 24f * Chrome.Scale;
        var refreshW = ImGui.CalcTextSize("Refresh").X + 24f * Chrome.Scale;
        var gap = 6f * Chrome.Scale;
        ImGui.SetNextItemWidth(MathF.Max(100f, Chrome.CardInnerWidth - allowW - refreshW - gap * 2f));
        var entered = ImGui.InputTextWithHint("##add-creator", "8-char Sharing ID...", ref creatorBuffer, 16,
            ImGuiInputTextFlags.EnterReturnsTrue | ImGuiInputTextFlags.CharsUppercase);
        ImGui.SameLine(0f, gap);
        var trimmed = creatorBuffer.Trim();
        if ((Chrome.NeonButton("Allow", Neon.Green, primary: true, disabled: trimmed.Length == 0 || rooms.Busy)
             || entered) && trimmed.Length > 0 && !rooms.Busy)
        {
            rooms.GrantCreator(trimmed);
            creatorBuffer = string.Empty;
        }
        ImGui.SameLine(0f, gap);
        if (Chrome.NeonButton("Refresh##creators", Neon.Accent, disabled: rooms.Busy))
            rooms.RefreshCreators();

        ImGui.Spacing();
        var creators = rooms.ServerCreators;
        if (creators.Count == 0)
        {
            ImGui.TextDisabled(rooms.ServerCreatorsLoaded ? "No whitelisted creators yet." : "Loading creator list…");
        }
        else
        {
            for (var i = 0; i < creators.Count; i++)
            {
                var uid = creators[i];
                ImGui.AlignTextToFramePadding();
                ImGui.TextColored(Neon.Accent, uid);
                ImGui.SameLine(0f, 12f * Chrome.Scale);
                if (Chrome.NeonButton($"Remove##cr-{i}", Neon.Red, disabled: rooms.Busy))
                    rooms.RevokeCreator(uid);
            }
        }

        if (rooms.LastError is { } rErr)
        {
            ImGui.Spacing();
            Ui.ErrorText(rErr);
        }
        else if (rooms.Message is { } rMsg)
        {
            ImGui.Spacing();
            ImGui.TextColored(Neon.Green, rMsg);
        }

        Chrome.EndCard();
    }

    private void DrawPlaintextWarning()
    {
        var url = plugin.Config.RelayUrl.Trim();
        if (url.Length == 0 || !LooksPlaintextAndRemote(url)) return;

        ImGui.Spacing();
        Ui.ErrorText("Unencrypted http:// address sends your recovery key in plaintext. Use https:// over the internet.");
    }

    private static bool LooksPlaintextAndRemote(string url)
    {
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return false;

        var rest = url.Substring("http://".Length);
        var cut = rest.IndexOfAny(new[] { '/', ':', '?' });
        var host = (cut < 0 ? rest : rest.Substring(0, cut)).Trim().ToLowerInvariant();
        if (host.Length == 0) return false;

        if (host == "localhost" || host.StartsWith("127.") || host == "::1") return false;
        if (host.EndsWith(".local") || !host.Contains('.')) return false;
        if (host.StartsWith("10.") || host.StartsWith("192.168.")) return false;

        if (host.StartsWith("172."))
        {
            var parts = host.Split('.');
            if (parts.Length > 1 && int.TryParse(parts[1], out var second)
                && second >= 16 && second <= 31) return false;
        }

        return true;
    }

    private void DrawIdentity()
    {
        var cfg = plugin.Config;
        var id = plugin.Identity;

        if (!id.Have)
        {
            ImGui.TextDisabled(id.Busy ? "Registering sharing ID…" : "No sharing ID yet");

            if (id.Message is { } waiting)
            {
                if (id.MessageIsError) Ui.ErrorText(waiting);
                else ImGui.TextDisabled(waiting);
            }

            if (!id.Busy && id.MessageIsError && cfg.RelayUrl.Trim().Length > 0)
            {
                ImGui.Spacing();
                if (Chrome.NeonButton("Retry", Neon.Accent))
                    id.RetryNow(cfg.RelayUrl);
            }

            DrawRestoreBox();
        }
        else
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted("Sharing ID:");
            ImGui.SameLine(0f, 8f * Chrome.Scale);
            ImGui.TextColored(Neon.Accent, id.Uid);
            ImGui.SameLine(0f, 10f * Chrome.Scale);
            if (Chrome.NeonButton("Copy##uid", Neon.Accent))
            {
                ImGui.SetClipboardText(id.Uid);
                Copied("Sharing ID");
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Copy your anonymous sharing ID.");
            DrawCopiedNote();

            ImGui.TextDisabled("Anonymous ID — safe to share with friends so they can whitelist you.");

            if (id.FreshToken is { } fresh && !cfg.RelaySecretAcknowledged)
            {
                ImGui.Spacing();
                Ui.ErrorText("Save this recovery key now. It is shown once and cannot be recovered if lost.");

                ImGui.SetNextItemWidth(MathF.Min(420f * Chrome.Scale, Chrome.CardInnerWidth));
                var shown = fresh;
                ImGui.InputText("##fresh-token", ref shown, 160, ImGuiInputTextFlags.ReadOnly);

                if (Chrome.NeonButton("Copy Key", Neon.Accent))
                {
                    ImGui.SetClipboardText(fresh);
                    Copied("Recovery key");
                }
                DrawCopiedNote();
                ImGui.SameLine();
                if (Chrome.NeonButton("I've Saved It", Neon.Green, primary: true))
                {
                    id.Acknowledge();
                    startOverOpen = false;
                }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("Hides the key from screen while keeping it saved locally.");
            }
            else if (id.Message is { } msg)
            {
                if (id.MessageIsError) Ui.ErrorText(msg);
                else ImGui.TextDisabled(msg);
            }

            DrawRestoreBox();

            if (plugin.Relay.State == RelayClient.Status.Refused)
            {
                ImGui.Spacing();
                if (!startOverOpen)
                {
                    if (Chrome.NeonButton("Start Over", Neon.Red))
                        startOverOpen = true;
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip("Only if restoring your saved recovery key failed.");
                }
                else
                {
                    Ui.ErrorText(
                        "Starting over creates a new sharing ID and abandons your old rooms and whitelists. " +
                        "This cannot be undone.");
                    if (Chrome.NeonButton("Confirm New Identity", Neon.Red, primary: true))
                    {
                        plugin.Identity.StartOverDeliberately(cfg.RelayUrl);
                        startOverOpen = false;
                    }
                    ImGui.SameLine();
                    if (Chrome.NeonButton("Cancel##startover", Neon.Accent))
                        startOverOpen = false;
                }
            }
        }
    }

    private void DrawRestoreBox()
    {
        var cfg = plugin.Config;
        var id = plugin.Identity;

        ImGui.Spacing();
        if (ImGui.TreeNode("Restore Recovery Key"))
        {
            ImGui.TextDisabled("Paste a saved recovery key to restore an existing identity.");
            ImGui.SetNextItemWidth(MathF.Min(420f * Chrome.Scale, Chrome.CardInnerWidth));
            ImGui.InputTextWithHint("##restore", "Paste recovery key...", ref restoreBuffer, 160);

            var blank = restoreBuffer.Trim().Length == 0;
            if (Chrome.NeonButton("Use This Identity", Neon.Accent, disabled: blank || id.Busy))
            {
                id.Restore(cfg.RelayUrl, restoreBuffer);
                restoreBuffer = string.Empty;
            }

            ImGui.TreePop();
        }
    }

    private void DrawDiagnostics()
    {
        var cfg = plugin.Config;

        Chrome.BeginCard();
        Chrome.SectionLabel("Troubleshooting");
        ImGui.Spacing();

        var noOcclude = cfg.DisableOcclusion;
        if (ToggleRow("##noocclude", "Show Screens Through Walls", ref noOcclude, "Bypass depth occlusion to locate hidden screens."))
        {
            cfg.DisableOcclusion = noOcclude;
            cfg.Save();
        }

        ImGui.Spacing();
        if (Chrome.NeonButton("Refresh All", Neon.Accent))
        {
            plugin.Albums.RefreshNow();
            plugin.Rooms.RefreshNow();
            plugin.ForgetAllContent();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Same as /deshome refresh.");

        if (plugin.Game.Error is { } gerr)
        {
            ImGui.Spacing();
            Ui.ErrorText(gerr);
        }

        if (plugin.Renderer.Error is { } rerr)
        {
            ImGui.Spacing();
            Ui.ErrorText(rerr);
        }
        Chrome.EndCard();

        Chrome.BeginCard();
        Chrome.SectionLabel("Storage");
        ImGui.Spacing();

        var mem = plugin.ContentMemory;
        if (mem.Bytes > 0)
        {
            var mb = mem.Bytes / (1024.0 * 1024.0);
            var what = mem.Animations > 0
                ? $"{Ui.Count(mem.Images, "image")}, {Ui.Count(mem.Animations, "GIF")}"
                : Ui.Count(mem.Images, "image");

            if (mem.Bytes >= Plugin.MemoryWarnBytes)
            {
                ImGui.TextColored(Neon.Amber, $"VRAM: {mb:N0} MB ({what}) — high");
                ImGui.TextDisabled("High video memory usage for guests on weaker hardware.");
            }
            else
            {
                ImGui.TextUnformatted($"VRAM: {mb:N0} MB ({what})");
            }
        }
        else
        {
            ImGui.TextDisabled("VRAM: nothing loaded");
        }

        var cache = Plugin.Cache.Size();
        ImGui.TextUnformatted(cache.Files > 0
            ? $"Disk Cache: {cache.Bytes / (1024.0 * 1024.0):N0} MB ({Ui.Count(cache.Files, "file")})"
            : "Disk Cache: empty");

        if (cache.Files > 0)
        {
            ImGui.Spacing();
            if (Chrome.NeonButton("Clear Cache", Neon.Accent))
                Plugin.Cache.Clear();
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Deletes cached downloads; images will re-download if needed.");
        }
        Chrome.EndCard();

        Chrome.BeginCard();
        Chrome.SectionLabel("Log Export");
        ImGui.Spacing();
        DrawLogUpload();
        Chrome.EndCard();
    }

    private void DrawLogUpload()
    {
        var cfg = plugin.Config;
        var bytes = LogUpload.ReadyBytes;

        if (bytes == 0)
        {
            if (Chrome.NeonButton("Prepare Log", Neon.Accent))
                LogUpload.Build(cfg, plugin.ConfigDirectory);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Same as /deshome log. Nothing is sent until you confirm.");

            ImGui.SameLine();
            if (Chrome.NeonButton("Open Folder", Neon.Accent))
                Ui.OpenLink(plugin.ConfigDirectory);

            ImGui.Spacing();
            ImGui.TextDisabled("Builds a local preview first. Excludes Windows username, character names, housing plot/ward, and URLs.");
        }
        else
        {
            ImGui.TextUnformatted($"Ready ({bytes / 1024} KB). Includes:");
            foreach (var line in LogUpload.Describes())
            {
                ImGui.Bullet();
                ImGui.TextUnformatted(line);
            }

            ImGui.TextDisabled("Privacy: no Windows username, no character names, no housing plot/ward, scrubbed URLs.");
            ImGui.Spacing();

            var logOpen = ImGui.BeginChild(
                "descast-log-head",
                new Vector2(-1f, 180f * Chrome.Scale),
                true,
                ImGuiWindowFlags.HorizontalScrollbar);
            if (logOpen)
            {
                foreach (var line in LogUpload.Head.Split('\n'))
                    ImGui.TextUnformatted(line.Length == 0 ? " " : line);
                if (LogUpload.HiddenLines > 0)
                {
                    ImGui.Spacing();
                    ImGui.TextDisabled($"... {LogUpload.HiddenLines} more lines. Use Open Preview to inspect all.");
                }
            }
            ImGui.EndChild();

            ImGui.Spacing();

            if (LogUpload.PreviewPath is { Length: > 0 } preview)
            {
                if (Chrome.NeonButton("Open Preview", Neon.Accent))
                    Ui.OpenLink(preview);
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("Opens the exact scrubbed file that will be sent.");
                ImGui.SameLine();
            }

            if (Chrome.NeonButton("Open Folder", Neon.Accent))
                Ui.OpenLink(plugin.ConfigDirectory);

            ImGui.Spacing();

            var ready = cfg.RelayUrl.Trim().Length > 0 && cfg.RelayToken.Trim().Length > 0;
            if (Chrome.NeonButton(LogUpload.Busy ? "Sending…" : "Send Log", Neon.Green, primary: true, disabled: !ready || LogUpload.Busy))
                LogUpload.Send(cfg);
            if (!ready && !LogUpload.Busy)
            {
                ImGui.SameLine();
                ImGui.TextDisabled("(Server URL & ID required)");
            }

            ImGui.SameLine();
            if (Chrome.NeonButton("Copy", Neon.Accent))
            {
                ImGui.SetClipboardText(LogUpload.Ready ?? string.Empty);
                Copied("Log");
            }
            DrawCopiedNote();

            ImGui.SameLine();
            if (Chrome.NeonButton("Discard", Neon.Red))
                LogUpload.Forget();

            if (LogUpload.Message.Length > 0)
            {
                ImGui.Spacing();
                if (LogUpload.MessageIsError) Ui.ErrorText(LogUpload.Message);
                else ImGui.TextUnformatted(LogUpload.Message);
            }
        }
    }

    private static bool ToggleRow(string id, string label, ref bool value, string? tooltip = null)
    {
        var changed = Chrome.Toggle(id, ref value);
        if (tooltip is not null && ImGui.IsItemHovered())
            ImGui.SetTooltip(tooltip);

        ImGui.SameLine(0f, 10f * Chrome.Scale);
        var lineH = MathF.Max(20f * Chrome.TextScale, ImGui.GetTextLineHeight());
        var offsetY = (lineH - ImGui.GetTextLineHeight()) * 0.5f;
        if (offsetY > 0.5f)
            ImGui.SetCursorPosY(ImGui.GetCursorPosY() + offsetY);
        ImGui.TextUnformatted(label);
        if (tooltip is not null && ImGui.IsItemHovered())
            ImGui.SetTooltip(tooltip);

        return changed;
    }

    private void Copied(string what)
    {
        copiedAt = DateTimeOffset.UtcNow;
        copiedWhat = what;
    }

    private void DrawCopiedNote()
    {
        if (DateTimeOffset.UtcNow - copiedAt > TimeSpan.FromSeconds(2)) return;
        ImGui.SameLine();
        ImGui.TextColored(Neon.Green, $"{copiedWhat} copied");
    }
}
