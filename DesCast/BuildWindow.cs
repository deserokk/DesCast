using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Windowing;
using DesCast.UI;

namespace DesCast;

public sealed class BuildWindow : Window
{
    private readonly Plugin plugin;
    private readonly ScreenGizmo gizmo = new();
    private readonly Chrome.WindowScaler scaler = new(new Vector2(410, 420), new Vector2(460, 720), new Vector2(960, 1400), persistKey: "build");
    private int selected = -1;
    private bool showAppearance;
    private bool showChannelAdvanced;
    private bool showLightAdvanced;
    private bool showLightMoods;
    private float posStep = 0.05f;
    private float rotStep = 5.0f;
    private float lastNonZeroLightIntensity = 1.8f;
    private DateTimeOffset copiedAt = DateTimeOffset.MinValue;

    private string draftRoomId = string.Empty;
    private ulong draftHouseId;
    private int draftBaseRevision;
    private readonly List<ScreenPlacement> draftScreens = new();
    private volatile IReadOnlyList<ScreenPlacement> activeDraftSnapshot = Array.Empty<ScreenPlacement>();
    private int draftSelected = -1;
    private bool editingShared;
    private bool draftDirty;
    private bool draftConflict;
    private int saveSucceededFlag;
    private int saveConflictFlag;
    private int saveFailedFlag;
    private int savedRevisionValue;
    private long publishedHouseFlag;
    private bool pendingClosePrompt;
    private bool closeAfterSave;
    private bool closeConfirmed;

    private bool publishingRoom;
    private string publishName = string.Empty;
    private int publishVisibility;

    private static readonly string[] PublishVisibilityLabels = { "Private", "Public", "Whitelist" };
    private static readonly RoomVisibility[] PublishVisibilityValues =
    {
        RoomVisibility.Private,
        RoomVisibility.Public,
        RoomVisibility.Whitelist,
    };
    private static readonly string[] PublishNameSuggestions =
    {
        "My Home",
        "Private Chambers",
        "Apartment",
        "Venue",
    };

    internal bool Minimized { get; set; }

    internal ulong ActiveSharedDraftHouseId => draftRoomId.Length > 0 ? draftHouseId : 0;

    internal IReadOnlyList<ScreenPlacement> ActiveSharedDraftScreens => activeDraftSnapshot;

    private void PublishDraftSnapshot()
        => activeDraftSnapshot = draftScreens.Count == 0 ? Array.Empty<ScreenPlacement>() : draftScreens.ToArray();

    internal void SyncDraftHouse(ulong currentHouseId)
    {
        if (draftHouseId != 0 && draftHouseId != currentHouseId)
            ClearSharedDraft();
    }

    private const int RecommendedMaxLights = 16;
    private const int RecommendedMaxShadowLights = 4;

    private const string NoticeTooltip =
        "Add a text sign (type after text:, use \\n for new lines, or text:" + Plugin.BoardToken + ").";

    private static readonly string[] KindLabels =
    {
        "Video Screen",
        "Poster / Sign",
        "Music Player",
        "Sound Dampener",
        "House Light",
        "Prop Swap",
        "Glass Pane",
        "Exterior Sky",
        "Whiteboard",
    };

    private static readonly (ScreenPlacement.EmitterKind Kind, string Label, string Description, string DefaultName)[]
        AddDeviceOptions =
        {
            (ScreenPlacement.EmitterKind.Video,      "Video Screen",   "Movies, YouTube, and streams",             "Video Screen"),
            (ScreenPlacement.EmitterKind.Info,       "Poster / Sign",  "Images, neon signs, and notices",          "Poster"),
            (ScreenPlacement.EmitterKind.Music,      "Music Player",   "Background radio and room audio",          "Music Player"),
            (ScreenPlacement.EmitterKind.HouseLight, "House Light",    "Lamps, spotlights, lasers, and stage lights", "House Light"),
            (ScreenPlacement.EmitterKind.Dampener,   "Sound Dampener", "3D quiet zone box",                        "Sound Dampener"),
            (ScreenPlacement.EmitterKind.PropSwap,   "Prop Swap",      "Swap vanilla housing props (Everkeep Bell)", "Prop Swap"),
            (ScreenPlacement.EmitterKind.GlassPane,  "Glass Pane",     "Clear, tinted, frosted, or rainy window glass", "Glass Pane"),
            (ScreenPlacement.EmitterKind.SkySwap,    "Exterior Sky",   "Live vanilla skybox outside your windows", "Exterior Sky"),
            (ScreenPlacement.EmitterKind.Whiteboard, "Whiteboard",     "Drawable shared board with markers & eraser", "Whiteboard"),
        };

    private static readonly float[] PosStepPresets = { 0.01f, 0.05f, 0.25f };
    private static readonly float[] RotStepPresets = { 1f, 5f, 15f, 90f };

    private readonly record struct LightFixturePreset(
        string Name,
        string Tooltip,
        ScreenPlacement.HouseLightShape Shape,
        Vector3 Color,
        float Intensity,
        float Range,
        float Angle,
        float Softness,
        float Falloff,
        bool Volumetric,
        float BeamDensity,
        ScreenPlacement.HouseLightFixture Fixture,
        ScreenPlacement.HouseLightEffect Effect,
        float Bpm,
        float SweepAngle,
        float FlatWidth = 2.0f,
        float FlatHeight = 2.0f,
        float? PitchOverride = null);

    private static readonly LightFixturePreset[] LightPresets =
    {
        new("Ceiling Lamp", "Warm overhead room light with Square Ceiling Lamp housing",
            ScreenPlacement.HouseLightShape.Spot, new Vector3(1.00f, 0.90f, 0.74f),
            1.8f, 10f, 95f, 55f, 1.4f, false, 0.35f,
            ScreenPlacement.HouseLightFixture.SquareCeilingLamp,
            ScreenPlacement.HouseLightEffect.None, 120f, 30f, PitchOverride: 90f),
        new("Spotlight", "Focused cone light with a soft volumetric haze beam",
            ScreenPlacement.HouseLightShape.Spot, new Vector3(1.00f, 0.96f, 0.88f),
            2.4f, 12f, 40f, 25f, 1.5f, true, 0.45f,
            ScreenPlacement.HouseLightFixture.None,
            ScreenPlacement.HouseLightEffect.None, 120f, 30f),
        new("Laser", "Razor-thin beam-only laser (uses zero room light slots)",
            ScreenPlacement.HouseLightShape.Spot, new Vector3(0.15f, 0.95f, 1.00f),
            0.0f, 18f, 2f, 2f, 1.0f, true, 1.20f,
            ScreenPlacement.HouseLightFixture.None,
            ScreenPlacement.HouseLightEffect.None, 120f, 35f),
        new("Moving Head", "Animated stage beam sweeping in a synced figure-8 pattern",
            ScreenPlacement.HouseLightShape.Spot, new Vector3(1.00f, 0.22f, 0.85f),
            1.4f, 14f, 16f, 10f, 1.3f, true, 0.75f,
            ScreenPlacement.HouseLightFixture.None,
            ScreenPlacement.HouseLightEffect.Orbit, 120f, 35f),
        new("LED Bar", "Wide color-cycling LED bar wash for stages and walls",
            ScreenPlacement.HouseLightShape.Flat, new Vector3(0.45f, 0.35f, 1.00f),
            2.0f, 8f, 60f, 35f, 1.5f, false, 0.35f,
            ScreenPlacement.HouseLightFixture.None,
            ScreenPlacement.HouseLightEffect.ColorCycle, 120f, 30f,
            FlatWidth: 2.4f, FlatHeight: 0.4f),
    };

    private static readonly (string Name, Vector3 Color)[] LightColorSwatches =
    {
        ("Warm",     new Vector3(1.00f, 0.88f, 0.70f)),
        ("Daylight", new Vector3(0.96f, 0.98f, 1.00f)),
        ("Cyan",     new Vector3(0.15f, 0.92f, 1.00f)),
        ("Magenta",  new Vector3(1.00f, 0.22f, 0.85f)),
        ("Red",      new Vector3(1.00f, 0.18f, 0.18f)),
        ("Purple",   new Vector3(0.55f, 0.28f, 1.00f)),
    };

    private static readonly string[] KindGroupLabels =
    {
        "Video Screens",
        "Information Screens",
        "Music Players",
        "Sound Dampeners",
        "House Lights",
        "Prop Swaps",
        "Glass Panes",
        "Exterior Skies",
        "Whiteboards",
    };

    private readonly bool[] kindExpanded = new bool[KindGroupLabels.Length];
    private readonly List<int> groupIndicesScratch = new();

    private static readonly string[] PriorityLabels = { "Low", "Normal", "High", "Top" };
    private static readonly string[] IdleModeLabels = { "No Source", "Bouncing DVD" };
    private static readonly string[] LightShapeLabels = { "Spot (Cone)", "Flat (Area Beam)", "Point (Sphere)" };
    private static readonly string[] LightFixtureLabels = { "None", "Square Ceiling Lamp" };
    private static readonly string[] LightEffectLabels =
    {
        "None (Static)",
        "Pulse (Beat)",
        "Strobe",
        "Color Cycle (Rainbow)",
        "Sweep (Moving Head)",
        "Orbit (Figure-8)",
    };
    private bool syncLightGroup = true;
    private string presetNameBuffer = string.Empty;
    private readonly List<string> lightGroupScratch = new();
    private readonly List<string> boostPresetScratch = new();

    private static readonly (string Label, string Value)[] ChannelPresets =
    {
        ("Main", ""),
        ("Lounge", "lounge"),
        ("Stage", "stage"),
        ("BGM", "bgm"),
    };

    private static readonly string[] FitLabels = { "Stretch", "Crop to Fill", "Letterbox" };

    private static readonly string[] ChangeLabels =
        { "Cut", "Crossfade", "Wipe down", "Wipe up", "Wipe right", "Wipe left" };

    private static readonly (string Name, float Brightness, float Contrast, float Saturation, Vector3 Tint)[]
        SurfacePresets =
        {
            ("Backlit Screen", 1.00f, 1.00f, 1.00f, new Vector3(1.00f, 1.00f, 1.00f)),
            ("Matte Poster",   0.82f, 0.95f, 0.92f, new Vector3(1.00f, 0.99f, 0.96f)),
            ("Faded Sign",     0.74f, 0.82f, 0.62f, new Vector3(1.00f, 0.96f, 0.88f)),
            ("Stone Tablet",   0.68f, 0.86f, 0.30f, new Vector3(0.96f, 0.93f, 0.86f)),
        };

    internal ScreenPlacement? SelectedScreen
    {
        get
        {
            if (editingShared)
                return draftSelected >= 0 && draftSelected < draftScreens.Count
                    ? draftScreens[draftSelected]
                    : null;
            return selected >= 0 && selected < plugin.Config.Screens.Count
                ? plugin.Config.Screens[selected]
                : null;
        }
    }

    public BuildWindow(Plugin plugin)
        : base("Edit Devices##descast-build")
    {
        this.plugin = plugin;
        RespectCloseHotkey = true;
        Flags = ImGuiWindowFlags.NoTitleBar
              | ImGuiWindowFlags.NoCollapse
              | ImGuiWindowFlags.NoBackground
              | ImGuiWindowFlags.NoScrollbar
              | ImGuiWindowFlags.NoScrollWithMouse;
    }

    public override void PreDraw()
    {
        Neon.Push();
        scaler.PreDraw(Minimized);
    }

    public override void PostDraw() => Neon.Pop();

    public override void OnClose()
    {
        if (!closeConfirmed
            && draftDirty
            && draftRoomId.Length > 0
            && plugin.Game.GetLocation() is { } loc
            && loc.Id == draftHouseId
            && plugin.Game.CanPlaceHere())
        {
            IsOpen = true;
            Minimized = false;
            pendingClosePrompt = true;
            return;
        }

        closeConfirmed = false;
        closeAfterSave = false;
        pendingClosePrompt = false;
        gizmo.Reset();
        if (!draftDirty) ClearSharedDraft();
    }

    internal void DrawGizmo()
    {
        if (!IsOpen || Minimized || SelectedScreen is not { } s) { gizmo.Reset(); return; }
        if (s.Kind is ScreenPlacement.EmitterKind.PropSwap or ScreenPlacement.EmitterKind.SkySwap) { gizmo.Reset(); return; }
        if (plugin.Game.GetLocation() is not { } loc || !loc.Matches(s) || !plugin.Game.CanPlaceHere())
        {
            gizmo.Reset();
            return;
        }
        gizmo.Draw(plugin.Game, s, out var finishedDrag);
        if (finishedDrag)
        {
            if (editingShared) draftDirty = true;
            else plugin.Config.Save();
        }
    }

    public override void Draw()
    {
        using var surface = Chrome.PushSurface();
        var pos = ImGui.GetWindowPos();
        var size = ImGui.GetWindowSize();
        scaler.Record(size, Minimized);
        Chrome.PaintShell(pos, size);

        var location = plugin.Game.GetLocation();
        var canPlace = location is not null && plugin.Game.CanPlaceHere();

        var prunedHid = (ulong)Interlocked.Exchange(ref publishedHouseFlag, 0);
        if (prunedHid != 0)
            plugin.PruneLocalScreensForHouse(prunedHid);

        var editableRoom = location is { } syncLoc && canPlace
            ? plugin.Rooms.EditableRoomFor(syncLoc.Id.ToString())
            : null;

        if (Interlocked.Exchange(ref saveSucceededFlag, 0) != 0)
        {
            draftDirty = false;
            draftConflict = false;
            var returnedRev = Volatile.Read(ref savedRevisionValue);
            var latestRev = plugin.Rooms.FindRoom(draftRoomId)?.Revision ?? 0;
            draftBaseRevision = Math.Max(draftBaseRevision, Math.Max(returnedRev, latestRev));
            if (editableRoom is { Mine: true } && draftRoomId == editableRoom.Id)
                plugin.PruneLocalScreensForHouse(draftHouseId);
            if (closeAfterSave)
            {
                closeAfterSave = false;
                closeConfirmed = true;
                IsOpen = false;
            }
        }
        if (Interlocked.Exchange(ref saveConflictFlag, 0) != 0)
        {
            draftConflict = true;
            closeAfterSave = false;
        }
        if (Interlocked.Exchange(ref saveFailedFlag, 0) != 0)
        {
            closeAfterSave = false;
        }

        if (location is { } activeLoc && editableRoom is not null)
        {
            if (draftRoomId != editableRoom.Id || draftHouseId != activeLoc.Id)
                LoadSharedDraft(editableRoom, activeLoc.Id);
            else if (editableRoom.Revision != draftBaseRevision)
            {
                if (!draftDirty)
                    LoadSharedDraft(editableRoom, activeLoc.Id);
                else
                    draftConflict = true;
            }
            plugin.Rooms.SuppressedRoomId = draftRoomId;
        }
        else if (!draftDirty || editableRoom is null)
        {
            ClearSharedDraft();
        }

        var min = Minimized;
        if (Chrome.WindowHeader("Edit Devices", null, ref min, out var actionsRightX, out var bodyTopY))
        {
            if (draftDirty && editableRoom is not null)
            {
                min = false;
                pendingClosePrompt = true;
            }
            else
            {
                closeConfirmed = true;
                IsOpen = false;
            }
        }
        Minimized = min;

        if (Minimized)
        {
            if (pendingClosePrompt) Minimized = false;
            else return;
        }

        var cfg = plugin.Config;
        var mineCount = 0;
        if (location is { } countLoc)
        {
            for (var i = 0; i < cfg.Screens.Count; i++)
            {
                if (countLoc.Matches(cfg.Screens[i])) mineCount++;
            }
        }

        DrawHeaderActions(actionsRightX, location, canPlace, mineCount, editableRoom);

        var viewerOnly = plugin.Rooms.InviteOnlyCreate && !plugin.Rooms.CanCreateRooms && editableRoom is null;
        var pad = Chrome.Pad;
        ImGui.SetCursorPos(new Vector2(pad, bodyTopY));
        var bodySize = new Vector2(
            MathF.Max(1f, size.X - pad * 2f),
            MathF.Max(1f, size.Y - bodyTopY - pad));

        if (ImGui.BeginChild("##body", bodySize, false))
        {
            if (location is not { } loc)
            {
                Chrome.BeginCard();
                ImGui.TextColored(Neon.Amber, "Step inside a house to arrange devices.");
                Chrome.EndCard();
            }
            else if (viewerOnly)
            {
                DrawViewerModeNotice(loc);
            }
            else
            {
                DrawBody(cfg, loc, canPlace, mineCount, editableRoom);
            }
        }
        ImGui.EndChild();

        DrawQPopup(editableRoom, location);
    }

    private void BeginSaveSharedDraft(ServerRoom editableRoom, bool closeOnSuccess = false)
    {
        closeAfterSave = closeOnSuccess;
        var payload = new List<ManifestScreen>(draftScreens.Count);
        for (var i = 0; i < draftScreens.Count; i++)
            payload.Add(ManifestScreen.From(draftScreens[i], string.Empty));
        plugin.Rooms.SaveScreens(editableRoom, payload, (ok, conflict, newRev) =>
        {
            if (ok)
            {
                Volatile.Write(ref savedRevisionValue, newRev);
                Interlocked.Exchange(ref saveSucceededFlag, 1);
            }
            else if (conflict)
            {
                Interlocked.Exchange(ref saveConflictFlag, 1);
            }
            else
            {
                Interlocked.Exchange(ref saveFailedFlag, 1);
            }
        });
    }

    private void DrawQPopup(ServerRoom? editableRoom, GameView.HouseLocation? location)
    {
        const string popupId = "##q_popup";

        if (pendingClosePrompt)
        {
            pendingClosePrompt = false;
            if (!draftDirty || editableRoom is null)
            {
                closeConfirmed = true;
                IsOpen = false;
                return;
            }
            ImGui.OpenPopup(popupId);
        }

        var center = ImGui.GetMainViewport().GetCenter();
        ImGui.SetNextWindowPos(center, ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
        ImGui.PushStyleColor(ImGuiCol.PopupBg, Neon.Chassis with { W = 0.98f });
        ImGui.PushStyleColor(ImGuiCol.Border, Neon.EdgeStrong);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(18f, 14f) * Chrome.Scale);
        ImGui.PushStyleVar(ImGuiStyleVar.PopupRounding, 8f * Chrome.Scale);
        ImGui.PushStyleVar(ImGuiStyleVar.PopupBorderSize, 1f);

        if (ImGui.BeginPopup(popupId, ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoMove))
        {
            Chrome.SectionLabel("Save Changes?");
            ImGui.Spacing();
            ImGui.TextUnformatted("You have unsaved changes in this room.");
            ImGui.Spacing();
            ImGui.Spacing();

            var busy = plugin.Rooms.Busy;
            if (Chrome.NeonButton("Save##unsaved_save", Neon.Green, primary: true, disabled: busy || editableRoom is null))
            {
                BeginSaveSharedDraft(editableRoom!, closeOnSuccess: true);
                ImGui.CloseCurrentPopup();
            }

            ImGui.SameLine(0f, 8f * Chrome.Scale);
            if (Chrome.NeonButton("Discard##unsaved_discard", Neon.Red, disabled: busy))
            {
                if (editableRoom is not null && location is { } loc)
                    LoadSharedDraft(editableRoom, loc.Id);
                else
                    ClearSharedDraft();
                closeConfirmed = true;
                IsOpen = false;
                ImGui.CloseCurrentPopup();
            }

            ImGui.SameLine(0f, 8f * Chrome.Scale);
            if (Chrome.NeonButton("Cancel##unsaved_cancel", Neon.Dim))
                ImGui.CloseCurrentPopup();

            ImGui.EndPopup();
        }

        ImGui.PopStyleVar(3);
        ImGui.PopStyleColor(2);
    }

    private void DrawViewerModeNotice(GameView.HouseLocation loc)
    {
        ImGui.TextColored(Neon.Dim, plugin.DescribeLocation(loc));
        ImGui.Spacing();
        Chrome.BeginCard();
        Chrome.SectionLabel("Viewer Mode");
        ImGui.Spacing();
        ImGui.TextWrapped(
            "Room creation on this server is invite-only. You can watch and control shared rooms, "
            + "and edit rooms where an owner appointed you as an Editor.");
        ImGui.Spacing();
        ImGui.TextDisabled($"Your Sharing ID: {plugin.Identity.Uid}");
        Chrome.EndCard();
    }

    private void DrawHeaderActions(
        float closeLocalX, GameView.HouseLocation? location, bool canPlace, int mineCount,
        ServerRoom? editableRoom)
    {
        var scale = Chrome.Scale;
        var headerH = Chrome.HeaderHeight;
        var gap = 6f * scale;
        var btnBox = Chrome.HeaderButtonBox;

        const string addLabel = "+ Add";
        var addTextSize = ImGui.CalcTextSize(addLabel);
        var addW = addTextSize.X + 24f * scale;
        var addH = MathF.Max(ImGui.GetFrameHeight(), addTextSize.Y + 12f * scale);

        var addX = closeLocalX - gap - addW;
        var addY = MathF.Round((headerH - addH) * 0.5f);

        var exportX = addX - gap - btnBox;
        var exportY = MathF.Round((headerH - btnBox) * 0.5f);

        var hasExportable = editableRoom is not null ? draftScreens.Count > 0 : mineCount > 0;
        ImGui.SetCursorPos(new Vector2(exportX, exportY));
        if (Chrome.IconPill("##export", FontAwesomeIcon.Copy, btnBox, Neon.Accent,
                            disabled: !hasExportable, subtle: true)
            && location is { } exportLoc)
        {
            var sourceList = editableRoom is not null
                ? new List<ScreenPlacement>(draftScreens)
                : plugin.Config.Screens.FindAll(s => exportLoc.Matches(s));
            ImGui.SetClipboardText(plugin.ExportManifest(sourceList, plugin.DescribeLocation(exportLoc)));
            copiedAt = DateTimeOffset.UtcNow;
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Export room JSON");

        var viewerOnly = plugin.Rooms.InviteOnlyCreate && !plugin.Rooms.CanCreateRooms && editableRoom is null;
        ImGui.SetCursorPos(new Vector2(addX, addY));
        if (Chrome.NeonButton(addLabel, Neon.Green, primary: true, disabled: !canPlace || viewerOnly))
            ImGui.OpenPopup("##add_device_popup");
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(viewerOnly
                ? "Viewer mode — room creation is invite-only on this server"
                : (canPlace ? "Add a new device in front of you (aligned to nearest 90 deg wall)" : "No build permission here"));

        ImGui.PushStyleColor(ImGuiCol.PopupBg, Neon.Chassis with { W = 0.97f });
        ImGui.PushStyleColor(ImGuiCol.Border, Neon.EdgeStrong);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(10f * scale, 10f * scale));
        ImGui.PushStyleVar(ImGuiStyleVar.PopupRounding, 8f * scale);
        if (ImGui.BeginPopup("##add_device_popup"))
        {
            ImGui.TextColored(Neon.Dim, "Place New Device");
            ImGui.Spacing();
            var itemW = 248f * scale;
            var padX = 10f * scale;
            var padY = 6f * scale;
            var draw = ImGui.GetWindowDrawList();
            for (var i = 0; i < AddDeviceOptions.Length; i++)
            {
                var opt = AddDeviceOptions[i];
                var titleSz = ImGui.CalcTextSize(opt.Label);
                var descSz = ImGui.CalcTextSize(opt.Description);
                var rowH = titleSz.Y + descSz.Y + padY * 2f + 2f * scale;
                var rowPos = ImGui.GetCursorScreenPos();
                var clicked = ImGui.InvisibleButton($"##add_opt_{i}", new Vector2(itemW, rowH));
                var hovered = ImGui.IsItemHovered();
                var held = ImGui.IsItemActive();

                var fill = held ? Neon.Accent with { W = 0.24f }
                         : hovered ? Neon.WellHover
                         : Neon.Well;
                var edge = hovered || held ? Neon.Accent with { W = 0.85f } : Neon.Edge;
                draw.AddRectFilled(rowPos, rowPos + new Vector2(itemW, rowH), Neon.U(fill), 6f * scale);
                draw.AddRect(rowPos, rowPos + new Vector2(itemW, rowH), Neon.U(edge), 6f * scale,
                             ImDrawFlags.None, MathF.Max(1f, scale));
                draw.AddText(rowPos + new Vector2(padX, padY),
                             Neon.U(hovered ? Neon.Accent : Neon.Body), opt.Label);
                draw.AddText(rowPos + new Vector2(padX, padY + titleSz.Y + 2f * scale),
                             Neon.U(Neon.Dim), opt.Description);

                if (clicked)
                {
                    PlaceInFrontOfPlayer(location, addToShared: editableRoom is not null, opt.Kind);
                    ImGui.CloseCurrentPopup();
                }

                if (i + 1 < AddDeviceOptions.Length)
                    ImGui.Spacing();
            }
            ImGui.EndPopup();
        }
        ImGui.PopStyleVar(2);
        ImGui.PopStyleColor(2);
    }

    private void DrawBody(
        Configuration cfg, GameView.HouseLocation loc, bool canPlace, int mineCount, ServerRoom? editableRoom)
    {
        ImGui.TextColored(Neon.Dim, plugin.DescribeLocation(loc));
        if (DateTimeOffset.UtcNow - copiedAt < TimeSpan.FromSeconds(2))
        {
            ImGui.SameLine();
            ImGui.TextColored(Neon.Green, "Copied");
        }
        ImGui.Spacing();

        if (editableRoom is not null && draftRoomId == editableRoom.Id)
        {
            Chrome.BeginCard();
            var roleLabel = editableRoom.Mine ? "Owner" : "Editor";
            Chrome.SectionLabel($"{editableRoom.Name} ({roleLabel})");

            if (cfg.IsPaused(editableRoom.Id))
            {
                ImGui.TextColored(Neon.Dim, "Room is paused in DesHome — devices hidden locally.");
                ImGui.Spacing();
            }

            if (draftConflict)
            {
                Ui.ErrorText("Updated by another editor — reload latest or update to overwrite.");
                if (Chrome.NeonButton("Reload Latest", Neon.Amber))
                    LoadSharedDraft(editableRoom, loc.Id);
                ImGui.Spacing();
            }

            if (draftScreens.Count == 0)
            {
                ImGui.TextColored(Neon.Dim, "No devices in this room.");
            }
            else
            {
                DrawGroupedDeviceList(draftScreens, filterLoc: null, isShared: true);
                DrawLightBudgetWarnings(draftScreens, filterLoc: null);
            }

            ImGui.Spacing();
            var busy = plugin.Rooms.Busy;
            if (Chrome.NeonButton("Update", Neon.Green, primary: true, disabled: !draftDirty || busy))
                BeginSaveSharedDraft(editableRoom);
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(draftDirty ? "Push changes to this room" : "No unsaved changes");

            ImGui.SameLine();
            if (Chrome.NeonButton("Discard", Neon.Dim, disabled: !draftDirty || busy))
                LoadSharedDraft(editableRoom, loc.Id);
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(draftDirty ? "Discard unsaved changes and reload from room" : "No unsaved changes");

            DrawReadOnlyOthers(loc, "Other shared (read-only):");

            if (plugin.Rooms.LastError is { } roomErr)
            {
                ImGui.Spacing();
                Ui.ErrorText(roomErr);
            }
            else if (plugin.Rooms.Message is { } roomMsg)
            {
                ImGui.Spacing();
                ImGui.TextColored(Neon.Green, roomMsg);
            }

            Chrome.EndCard();
        }
        else
        {
            Chrome.BeginCard();
            Chrome.SectionLabel("Devices");

            if (!DrawGroupedDeviceList(cfg.Screens, loc, isShared: false))
                ImGui.TextColored(Neon.Dim, "No local devices in this room.");
            DrawLightBudgetWarnings(cfg.Screens, loc);

            DrawReadOnlyOthers(loc, "Shared (read-only):");

            Chrome.EndCard();

            if (canPlace)
                DrawPublishCard(loc, mineCount);
        }

        if (SelectedScreen is { } targetScreen && loc.Matches(targetScreen))
        {
            if (!canPlace)
            {
                ImGui.TextColored(Neon.Amber, "No build permission here — read-only.");
                ImGui.Spacing();
                ImGui.BeginDisabled();
            }

            DrawEditor(targetScreen, cfg, isSharedDraft: editingShared);

            if (!canPlace)
                ImGui.EndDisabled();
        }
    }

    private bool DrawGroupedDeviceList(
        IReadOnlyList<ScreenPlacement> list, GameView.HouseLocation? filterLoc, bool isShared)
    {
        var any = false;
        var scale = Chrome.Scale;
        var availW = MathF.Max(60f, ImGui.GetContentRegionAvail().X);
        var lineH = ImGui.GetTextLineHeight();
        var rowH = lineH + 6f * scale;
        var draw = ImGui.GetWindowDrawList();
        var idOffset = isShared ? 10000 : 0;

        for (var kindIdx = 0; kindIdx < KindGroupLabels.Length; kindIdx++)
        {
            groupIndicesScratch.Clear();
            for (var i = 0; i < list.Count; i++)
            {
                var item = list[i];
                if (filterLoc is { } loc && !loc.Matches(item)) continue;
                if ((int)item.Kind == kindIdx) groupIndicesScratch.Add(i);
            }

            if (groupIndicesScratch.Count == 0) continue;
            any = true;

            var expanded = kindExpanded[kindIdx];
            var origin = ImGui.GetCursorScreenPos();
            ImGui.PushID(idOffset + 5000 + kindIdx);
            ImGui.InvisibleButton("##grp", new Vector2(availW, rowH));
            var hovered = ImGui.IsItemHovered();
            if (ImGui.IsItemClicked())
            {
                expanded = !expanded;
                kindExpanded[kindIdx] = expanded;
            }
            ImGui.PopID();

            if (hovered)
                draw.AddRectFilled(origin, origin + new Vector2(availW, rowH), Neon.U(Neon.WellHover), 4f * scale);

            var caret = expanded ? FontAwesomeIcon.CaretDown : FontAwesomeIcon.CaretRight;
            var caretSz = Chrome.IconSize(caret);
            var padX = 4f * scale;
            Chrome.Icon(
                new Vector2(origin.X + padX, origin.Y + (rowH - caretSz.Y) * 0.5f),
                caret,
                (hovered || expanded) ? Neon.Accent : Neon.Dim);

            var textX = origin.X + padX + MathF.Max(caretSz.X, 12f * scale) + 6f * scale;
            var textY = origin.Y + (rowH - lineH) * 0.5f;
            var label = KindGroupLabels[kindIdx];
            draw.AddText(new Vector2(textX, textY), Neon.U(Neon.Body), label);

            var labelW = ImGui.CalcTextSize(label).X;
            draw.AddText(
                new Vector2(textX + labelW + 6f * scale, textY),
                Neon.U(Neon.Dim),
                $"({groupIndicesScratch.Count})");

            if (expanded)
            {
                ImGui.Indent(16f * scale);
                for (var gi = 0; gi < groupIndicesScratch.Count; gi++)
                {
                    var idx = groupIndicesScratch[gi];
                    var item = list[idx];
                    var isSel = isShared
                        ? (editingShared && draftSelected == idx)
                        : (!editingShared && selected == idx);
                    ImGui.PushID(idOffset + idx);
                    if (ImGui.Selectable($"{item.Name}##sel", isSel) && !isSel)
                    {
                        if (isShared)
                        {
                            editingShared = true;
                            draftSelected = idx;
                            selected = -1;
                        }
                        else
                        {
                            editingShared = false;
                            selected = idx;
                            draftSelected = -1;
                        }
                        gizmo.Reset();
                    }
                    ImGui.PopID();
                }
                ImGui.Unindent(16f * scale);
            }
        }

        return any;
    }

    private static void DrawLightBudgetWarnings(
        IReadOnlyList<ScreenPlacement> list, GameView.HouseLocation? filterLoc)
    {
        var lightSources = 0;
        var shadowLights = 0;
        for (var i = 0; i < list.Count; i++)
        {
            var item = list[i];
            if (!item.Enabled) continue;
            if (filterLoc is { } loc && !loc.Matches(item)) continue;

            if (item.Kind == ScreenPlacement.EmitterKind.HouseLight)
            {
                lightSources++;
                if (item.LightShadows) shadowLights++;
            }
            else if (item.Kind is ScreenPlacement.EmitterKind.Video or ScreenPlacement.EmitterKind.Info
                     && item.AmbientLight)
            {
                lightSources++;
            }
        }

        if (lightSources > RecommendedMaxLights)
        {
            ImGui.Spacing();
            ImGui.PushTextWrapPos(0f);
            ImGui.TextColored(
                Neon.Amber,
                $"{lightSources} light sources in this room ({RecommendedMaxLights} recommended) — heavy overlap may clip or flicker in FFXIV's lighting engine.");
            ImGui.PopTextWrapPos();
        }

        if (shadowLights > RecommendedMaxShadowLights)
        {
            if (lightSources <= RecommendedMaxLights) ImGui.Spacing();
            ImGui.PushTextWrapPos(0f);
            ImGui.TextColored(
                Neon.Amber,
                $"{shadowLights} shadow-casting lights ({RecommendedMaxShadowLights} recommended) — extra shadow lights hurt FPS and may drop shadows.");
            ImGui.PopTextWrapPos();
        }
    }

    private void DrawReadOnlyOthers(GameView.HouseLocation loc, string heading)
    {
        var shared = 0;
        foreach (var sh in plugin.Rooms.Screens)
        {
            if (!loc.Matches(sh)) continue;
            if (shared++ == 0)
            {
                ImGui.Spacing();
                ImGui.TextColored(Neon.Dim, heading);
            }
            ImGui.TextColored(Neon.Dim, $"  {sh.Name}");
        }
        if (shared > 0 && ImGui.IsItemHovered())
            ImGui.SetTooltip("Published by another room owner.");
    }

    private void DrawPublishCard(GameView.HouseLocation loc, int mineCount)
    {
        var rooms = plugin.Rooms;
        var houseId = loc.Id.ToString();
        var existing = rooms.MyRoomIdFor(houseId);

        Chrome.BeginCard();
        Chrome.SectionLabel("Publish Room");

        if (existing is { } held && rooms.LoadedAt is not null && !HoldsRoom(rooms.Rooms, held))
        {
            Ui.ErrorText("This house's published room is no longer on the server.");
            if (Chrome.NeonButton("Reset Room Link", Neon.Accent))
                rooms.ForgetMyRoomId(houseId);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Unlinks the missing room so you can publish a new one.");
        }
        else if (mineCount == 0)
        {
            ImGui.TextDisabled("Add a device to publish this room.");
        }
        else if (!publishingRoom)
        {
            if (Chrome.NeonButton("Publish Room", Neon.Green, primary: true))
            {
                publishingRoom = true;
                publishName = RoomNameOf(existing);
                publishVisibility = RoomVisibilityOf(existing, rooms);
            }

            if (rooms.LastError is { } err)
            {
                ImGui.Spacing();
                Ui.ErrorText(err);
            }
            else if (rooms.Message is { } said)
            {
                ImGui.SameLine();
                ImGui.TextColored(Neon.Green, said);
            }
        }
        else
        {
            var innerW = Chrome.CardInnerWidth;
            var gap = 6f * Chrome.Scale;
            var comboW = MathF.Min(120f * Chrome.Scale, innerW * 0.42f);
            var nameW = MathF.Max(80f, innerW - comboW - gap);

            ImGui.SetNextItemWidth(nameW);
            var go = ImGui.InputTextWithHint("##sharename", "Room name", ref publishName,
                RoomService.MaxNameChars, ImGuiInputTextFlags.EnterReturnsTrue);

            ImGui.SameLine(0f, gap);
            ImGui.SetNextItemWidth(comboW);
            ImGui.Combo("##sharewho", ref publishVisibility, PublishVisibilityLabels, PublishVisibilityLabels.Length);

            if (publishName.Trim().Length == 0)
            {
                ImGui.Spacing();
                var curX = 0f;
                for (var i = 0; i < PublishNameSuggestions.Length; i++)
                {
                    var suggestion = PublishNameSuggestions[i];
                    var btnW = ImGui.CalcTextSize(suggestion).X + 24f * Chrome.Scale;
                    if (i > 0 && curX + btnW <= innerW)
                        ImGui.SameLine(0f, gap);
                    else
                        curX = 0f;

                    if (Chrome.NeonButton(suggestion, Neon.Accent))
                        publishName = suggestion;
                    curX += btnW + gap;
                }
            }

            ImGui.Spacing();
            if (Chrome.NeonButton("Publish", Neon.Green, primary: true, disabled: rooms.Busy))
                go = true;

            ImGui.SameLine();
            if (Chrome.NeonButton("Cancel##pub_cancel", Neon.Dim))
            {
                publishingRoom = false;
                publishName = string.Empty;
            }

            var payload = LocalScreensPayload(loc);
            if (RoomService.WhyUnpublishable(payload) is { } problem)
                Ui.ErrorText(problem);

            if (go && !rooms.Busy)
            {
                var targetHouseId = loc.Id;
                plugin.Rooms.Publish(houseId, publishName, PublishVisibilityValues[publishVisibility], payload, ok =>
                {
                    if (ok) Interlocked.Exchange(ref publishedHouseFlag, (long)targetHouseId);
                });
                publishingRoom = false;
            }
        }

        Chrome.EndCard();
    }

    private List<ManifestScreen> LocalScreensPayload(GameView.HouseLocation location)
    {
        var screens = new List<ManifestScreen>();
        foreach (var s in plugin.Config.Screens)
            if (location.Matches(s)) screens.Add(ManifestScreen.From(s, string.Empty));
        return screens;
    }

    private static bool HoldsRoom(IReadOnlyList<ServerRoom> rooms, string id)
    {
        foreach (var room in rooms)
            if (room.Id == id) return true;
        return false;
    }

    private string RoomNameOf(string? roomId)
    {
        if (roomId is null) return string.Empty;
        foreach (var room in plugin.Rooms.Rooms)
            if (room.Id == roomId) return room.Name;
        return string.Empty;
    }

    private static int RoomVisibilityOf(string? roomId, RoomService rooms)
    {
        if (roomId is null) return 0;
        foreach (var room in rooms.Rooms)
        {
            if (room.Id != roomId) continue;
            var at = Array.IndexOf(PublishVisibilityValues, room.Visibility);
            return at < 0 ? 0 : at;
        }
        return 0;
    }

    private void DrawEditor(ScreenPlacement s, Configuration cfg, bool isSharedDraft)
    {
        var dirty = false;
        var scale = Chrome.Scale;
        var innerW = Chrome.CardInnerWidth;
        var gap = 6f * scale;
        var controlW = MathF.Min(180f * scale, innerW * 0.55f);
        var halfW = MathF.Max(80f, (innerW - gap) * 0.5f);
        var frameH = ImGui.GetFrameHeight();
        var toggleLine = MathF.Max(20f * Chrome.TextScale, ImGui.GetTextLineHeight());
        var textOffsetY = MathF.Max(0f, (toggleLine - ImGui.GetTextLineHeight()) * 0.5f);
        var activeList = isSharedDraft ? draftScreens : cfg.Screens;

        Chrome.BeginCard();

        var copyW = frameH;
        var modeW = MathF.Min(142f * scale, MathF.Max(104f * scale, innerW * 0.34f));
        var nameW = MathF.Max(80f, innerW - modeW - copyW - gap * 2f);

        var name = s.Name;
        ImGui.SetNextItemWidth(nameW);
        if (ImGui.InputTextWithHint("##dev_name", "Device name", ref name, 64))
        {
            s.Name = name;
            dirty = true;
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Name shown in the device list");

        ImGui.SameLine(0f, gap);
        var kindIdx = (int)s.Kind;
        ImGui.SetNextItemWidth(modeW);
        if (ImGui.Combo("##dev_mode", ref kindIdx, KindLabels, KindLabels.Length))
        {
            var nextKind = (ScreenPlacement.EmitterKind)kindIdx;
            ApplyKindDefaults(s, nextKind, s.Kind);
            s.Kind = nextKind;
            if ((uint)kindIdx < (uint)kindExpanded.Length)
                kindExpanded[kindIdx] = true;
            dirty = true;
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Video Screen: synced video + audio · Poster / Sign: images, neon & notices · Music Player: room audio · Sound Dampener: 3D quiet zone · House Light: dimmable room light & lasers · Prop Swap: replace vanilla housing props · Glass Pane: window and partition glass · Exterior Sky: live vanilla skybox · Whiteboard: drawable board");

        ImGui.SameLine(0f, gap);
        var roomAtCap = isSharedDraft && draftScreens.Count >= plugin.Rooms.ServerMaxScreensPerRoom;
        if (Chrome.IconPill("##copy_dev", FontAwesomeIcon.Clone, copyW, Neon.Accent, disabled: roomAtCap))
            DuplicateDevice(s, isSharedDraft);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(roomAtCap
                ? $"Room limit reached ({plugin.Rooms.ServerMaxScreensPerRoom} devices)"
                : "Copy Device: create a new device with all settings from this one");

        ImGui.Spacing();
        var rowY = ImGui.GetCursorPosY();

        var powered = s.Powered;
        if (Chrome.Toggle("##pwr", ref powered)) plugin.SetPower(s, powered);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Power on/off (off shows black and mutes audio)");
        ImGui.SameLine(0f, 6f * scale);
        ImGui.SetCursorPosY(rowY + textOffsetY);
        ImGui.TextUnformatted("Power");

        ImGui.SameLine(0f, 16f * scale);
        ImGui.SetCursorPosY(rowY);
        var present = s.Enabled;
        if (Chrome.Toggle("##vis", ref present)) { s.Enabled = present; dirty = true; }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Show or hide this device in the room");
        ImGui.SameLine(0f, 6f * scale);
        ImGui.SetCursorPosY(rowY + textOffsetY);
        ImGui.TextUnformatted("Visible");

        ImGui.SameLine(0f, 16f * scale);
        ImGui.SetCursorPosY(rowY + textOffsetY);
        var (statusText, statusCol) = DescribeDeviceStatus(s);
        ImGui.TextColored(statusCol, Chrome.Fit(statusText, MathF.Max(40f, innerW - ImGui.GetCursorPosX() + Chrome.Pad)));

        Chrome.EndCard();

        if (s.Kind == ScreenPlacement.EmitterKind.PropSwap)
        {
            Chrome.BeginCard();
            Chrome.SectionLabel("Prop Swap");

            var presets = PropSwapManager.Presets;
            var presetLabels = new string[presets.Length];
            for (var i = 0; i < presets.Length; i++) presetLabels[i] = presets[i].Label;
            var presetIdx = Math.Max(0, PropSwapManager.PresetIndexOf(s.PropSwapId));

            ImGui.SetNextItemWidth(controlW);
            if (ImGui.Combo("Preset##prop_swap_preset", ref presetIdx, presetLabels, presetLabels.Length))
            {
                s.PropSwapId = presets[presetIdx].Id;
                dirty = true;
            }

            var activePreset = presets[presetIdx];
            ImGui.Spacing();
            ImGui.PushTextWrapPos(0f);
            ImGui.TextColored(Neon.Dim, activePreset.Description);
            ImGui.PopTextWrapPos();

            if (plugin.PropSwaps.Error is { } psErr)
            {
                ImGui.Spacing();
                ImGui.PushTextWrapPos(0f);
                ImGui.TextColored(Neon.Amber, $"Prop swap hooks unavailable: {psErr}");
                ImGui.PopTextWrapPos();
            }
            else if (!plugin.PropSwaps.IsPresetAvailable(activePreset.Id))
            {
                ImGui.Spacing();
                ImGui.PushTextWrapPos(0f);
                ImGui.TextColored(Neon.Amber, "Target vanilla asset is missing on this client install.");
                ImGui.PopTextWrapPos();
            }
            else if (!plugin.PropSwaps.AreAllPresetAssetsAvailable(activePreset.Id))
            {
                ImGui.Spacing();
                ImGui.PushTextWrapPos(0f);
                ImGui.TextColored(Neon.Amber, "Model active; optional sound asset not found on this client install.");
                ImGui.PopTextWrapPos();
            }

            ImGui.Spacing();
            if (Chrome.NeonButton("Refresh Prop##ps_refresh", Neon.Accent))
                plugin.PropSwaps.RedrawPresets(activePreset.Id);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Force matching indoor furniture to reload right now");

            Chrome.EndCard();
        }
        else if (s.Kind == ScreenPlacement.EmitterKind.SkySwap)
        {
            Chrome.BeginCard();
            Chrome.SectionLabel("Exterior Sky");

            var presets = SkyManager.Presets;
            var presetLabels = new string[presets.Length];
            for (var i = 0; i < presets.Length; i++) presetLabels[i] = presets[i].Label;
            var presetIdx = Math.Max(0, SkyManager.PresetIndexOf(s.SkyPresetId));

            ImGui.SetNextItemWidth(controlW);
            if (ImGui.Combo("Preset##sky_swap_preset", ref presetIdx, presetLabels, presetLabels.Length))
            {
                s.SkyPresetId = presets[presetIdx].Id;
                dirty = true;
            }

            var activePreset = presets[presetIdx];
            ImGui.Spacing();
            ImGui.PushTextWrapPos(0f);
            ImGui.TextColored(Neon.Dim, activePreset.Description);
            ImGui.PopTextWrapPos();

            if (plugin.Skies.Error is { } skyErr)
            {
                ImGui.Spacing();
                ImGui.PushTextWrapPos(0f);
                ImGui.TextColored(Neon.Amber, $"Exterior sky hook unavailable: {skyErr}");
                ImGui.PopTextWrapPos();
            }
            else if (!plugin.Skies.IsPresetAvailable(activePreset.Id))
            {
                ImGui.Spacing();
                ImGui.PushTextWrapPos(0f);
                ImGui.TextColored(Neon.Amber, "Target vanilla sky asset is missing on this client install.");
                ImGui.PopTextWrapPos();
            }

            ImGui.Spacing();
            var skyRowY = ImGui.GetCursorPosY();
            var skyLock = s.SkyTimeLocked;
            if (Chrome.Toggle("##sky_lock_time", ref skyLock))
            {
                s.SkyTimeLocked = skyLock;
                dirty = true;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Hold the sky at a fixed Eorzea hour instead of following the live 24-hour cycle.");
            ImGui.SameLine(0f, 6f * scale);
            ImGui.SetCursorPosY(skyRowY + textOffsetY);
            ImGui.TextUnformatted("Lock Sky Time");

            if (s.SkyTimeLocked)
            {
                ImGui.Spacing();
                var timeGap = 4f * scale;
                if (Chrome.NeonButton("Dawn##sky_t_dawn", Neon.Accent)) { s.SkyTimeHour = 5.25f; dirty = true; }
                ImGui.SameLine(0f, timeGap);
                if (Chrome.NeonButton("Noon##sky_t_noon", Neon.Accent)) { s.SkyTimeHour = 12.0f; dirty = true; }
                ImGui.SameLine(0f, timeGap);
                if (Chrome.NeonButton("Dusk##sky_t_dusk", Neon.Accent)) { s.SkyTimeHour = 18.25f; dirty = true; }
                ImGui.SameLine(0f, timeGap);
                if (Chrome.NeonButton("Night##sky_t_night", Neon.Accent)) { s.SkyTimeHour = 22.0f; dirty = true; }

                ImGui.Spacing();
                var totalMins = (int)MathF.Round(((s.SkyTimeHour % 24f) + 24f) % 24f * 60f) % 1440;
                var hh = totalMins / 60;
                var mm = totalMins % 60;
                ImGui.TextColored(Neon.Dim, $"Locked Hour ({hh:00}:{mm:00} ET)");
                var skyHr = Math.Clamp(s.SkyTimeHour, 0f, 24f);
                ImGui.SetNextItemWidth(controlW);
                if (Chrome.SliderFloat("##sky_hour", ref skyHr, 0f, 24f, $"{hh:00}:{mm:00}"))
                {
                    s.SkyTimeHour = Math.Clamp(skyHr, 0f, 24f);
                    dirty = true;
                }
            }

            ImGui.Spacing();
            BeginTwoCol("##sky_row1", halfW, gap);
            ImGui.TextColored(Neon.Dim, "Sky Brightness");
            var skyBr = s.SkyBrightness * 100f;
            ImGui.SetNextItemWidth(halfW);
            if (Chrome.SliderFloat("##sky_bright", ref skyBr, 0f, 150f, "%.0f%%"))
            {
                s.SkyBrightness = Math.Clamp(skyBr / 100f, 0f, 1.5f);
                dirty = true;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Dim the sky dome, clouds, and stars without fogging the room.");

            NextTwoCol(halfW, gap);
            ImGui.TextColored(Neon.Dim, "Room Light");
            var skyLt = s.SkyLightBlend * 100f;
            ImGui.SetNextItemWidth(halfW);
            if (Chrome.SliderFloat("##sky_light", ref skyLt, 0f, 100f, "%.0f%%"))
            {
                s.SkyLightBlend = Math.Clamp(skyLt / 100f, 0f, 1f);
                dirty = true;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("0% keeps vanilla indoor lighting untouched; raise to blend outdoor sun/moonlight into the room.");
            EndTwoCol();

            ImGui.Spacing();
            ImGui.TextColored(Neon.Dim, "Room Haze");
            var skyFog = s.SkyFogBlend * 100f;
            ImGui.SetNextItemWidth(controlW);
            if (Chrome.SliderFloat("##sky_fog", ref skyFog, 0f, 100f, "%.0f%%"))
            {
                s.SkyFogBlend = Math.Clamp(skyFog / 100f, 0f, 1f);
                dirty = true;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("0% keeps indoor air clear; raise to blend outdoor atmospheric fog into the room.");

            Chrome.EndCard();
        }
        else if (s.Kind == ScreenPlacement.EmitterKind.Whiteboard)
        {
            Chrome.BeginCard();
            Chrome.SectionLabel("Whiteboard");

            var surfaces = new[] { "Matte White", "Chalkboard", "Dark Slate" };
            var surfIdx = (int)s.BoardStyle;
            ImGui.SetNextItemWidth(controlW);
            if (ImGui.Combo("Surface##wb_surf", ref surfIdx, surfaces, surfaces.Length))
            {
                var prevSurf = s.BoardStyle;
                var nextSurf = (ScreenPlacement.BoardSurface)Math.Clamp(surfIdx, 0, surfaces.Length - 1);
                s.BoardStyle = nextSurf;
                if (nextSurf == ScreenPlacement.BoardSurface.Chalkboard)
                    s.BoardSheen = 0f;
                else if (prevSurf == ScreenPlacement.BoardSurface.Chalkboard && s.BoardSheen < 0.01f)
                    s.BoardSheen = 0.55f;
                if (s.BoardInk == ScreenPlacement.DefaultInkForSurface(prevSurf))
                    s.BoardInk = ScreenPlacement.DefaultInkForSurface(nextSurf);
                dirty = true;
            }

            var inks = new[] { "None", "Marker", "Chalk" };
            var inkIdx = Math.Clamp((int)s.BoardInk, 0, inks.Length - 1);
            ImGui.SetNextItemWidth(controlW);
            if (ImGui.Combo("Ink Finish##wb_ink", ref inkIdx, inks, inks.Length))
            {
                s.BoardInk = (ScreenPlacement.BoardInkStyle)inkIdx;
                dirty = true;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Drawn line finish: None (flat vector), Marker (glossy dry-erase), Chalk (light uneven chalk)");

            var frames = new[] { "None (Frameless)", "Aluminum", "Matte Black", "Wood" };
            var frameIdx = Math.Clamp((int)s.BoardFrame, 0, frames.Length - 1);
            ImGui.SetNextItemWidth(controlW);
            if (ImGui.Combo("Frame##wb_frame", ref frameIdx, frames, frames.Length))
            {
                s.BoardFrame = (ScreenPlacement.BoardFrameStyle)frameIdx;
                dirty = true;
            }

            if (s.BoardFrame != ScreenPlacement.BoardFrameStyle.None)
            {
                var showTray = s.BoardTray;
                if (ImGui.Checkbox("Marker Tray##wb_tray", ref showTray))
                {
                    s.BoardTray = showTray;
                    dirty = true;
                }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("Show lower tray with markers and eraser (or chalk on Chalkboard)");
            }

            var sheenPct = Math.Clamp(s.BoardSheen, 0f, 1.5f) * 100f;
            ImGui.SetNextItemWidth(controlW);
            if (ImGui.SliderFloat("Glare / Sheen##wb_sheen", ref sheenPct, 0f, 150f, "%.0f%%"))
            {
                s.BoardSheen = Math.Clamp(sheenPct / 100f, 0f, 1.5f);
                dirty = true;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Surface reflection and overhead glare (0% = dead matte, 100%+ = glossy glass board)");

            var shared = s.BoardShared;
            if (ImGui.Checkbox("Shared with room##wb_shared", ref shared))
            {
                s.BoardShared = shared;
                dirty = true;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("On: everyone sees the same strokes live. Off: local only to each viewer.");

            var perms = new[] { "Off", "Editors Only", "Everyone" };
            var permIdx = (int)s.DrawMode;
            ImGui.SetNextItemWidth(controlW);
            if (ImGui.Combo("Who Can Draw##wb_perm", ref permIdx, perms, perms.Length))
            {
                s.DrawMode = (ScreenPlacement.DrawPermission)Math.Clamp(permIdx, 0, 2);
                plugin.Cast.SetDrawMode(s.BoardStateKey(), s.DrawMode);
                dirty = true;
            }

            var wbRange = s.EffectiveEngageRange();
            ImGui.SetNextItemWidth(controlW);
            if (ImGui.SliderFloat("Engage Range##wb_er", ref wbRange, 0f, 15f, wbRange < 0.05f ? "Unlimited" : "%.1f y"))
            {
                s.EngageRange = wbRange < 0.25f ? 0f : MathF.Round(wbRange, 1);
                dirty = true;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Max distance from your character to hold-click into Focus Mode (0 = unlimited).");

            ImGui.Spacing();
            if (Chrome.NeonButton("Draw Now##wb_draw", Neon.Green))
            {
                plugin.Focus.TryFocus(s, plugin.Game.GetLocation(), Plugin.ClientState.TerritoryType, plugin.Game.GetCamera(), out _);
            }
            ImGui.SameLine(0f, 8f * scale);
            var hasStrokes = plugin.Boards.HasStrokes(s);
            var clearCtrl = ImGui.GetIO().KeyCtrl;
            var clearArmed = clearCtrl && hasStrokes;
            if (Chrome.NeonButton("Clear Board##wb_clr", Neon.Red, primary: clearArmed, disabled: !clearArmed))
                plugin.Boards.ClearBoard(s, plugin.Cast);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(!hasStrokes ? "Board is already clear"
                    : clearCtrl ? "Clear board"
                    : "Hold Ctrl to clear board");

            Chrome.EndCard();
        }
        else if (s.Kind == ScreenPlacement.EmitterKind.GlassPane)
        {
            Chrome.BeginCard();
            Chrome.SectionLabel("Glass Pane");

            var presetGap = 4f * scale;
            if (Chrome.NeonButton("Clear##gl_pre_clr", Neon.Accent))
            {
                s.Tint = new Vector3(0.82f, 0.91f, 0.96f);
                s.GlassClarity = 0.06f;
                s.GlassFrost = 0f;
                s.GlassReflect = 0.65f;
                s.GlassRain = 0f;
                dirty = true;
            }
            ImGui.SameLine(0f, presetGap);
            if (Chrome.NeonButton("Tinted##gl_pre_tnt", Neon.Accent))
            {
                s.Tint = new Vector3(0.14f, 0.18f, 0.22f);
                s.GlassClarity = 0.45f;
                s.GlassFrost = 0f;
                s.GlassReflect = 0.85f;
                s.GlassRain = 0f;
                dirty = true;
            }
            ImGui.SameLine(0f, presetGap);
            if (Chrome.NeonButton("Frosted##gl_pre_frs", Neon.Accent))
            {
                s.Tint = new Vector3(0.84f, 0.90f, 0.94f);
                s.GlassClarity = 0.18f;
                s.GlassFrost = 0.75f;
                s.GlassReflect = 0.45f;
                s.GlassRain = 0f;
                dirty = true;
            }
            ImGui.SameLine(0f, presetGap);
            if (Chrome.NeonButton("Rainy##gl_pre_rn", Neon.Accent))
            {
                s.Tint = new Vector3(0.74f, 0.85f, 0.95f);
                s.GlassClarity = 0.06f;
                s.GlassFrost = 0.08f;
                s.GlassReflect = 0.85f;
                s.GlassRain = 0.85f;
                s.GlassRainSpeed = 1.0f;
                s.GlassRainStatic = 0.15f;
                dirty = true;
            }

            ImGui.Spacing();
            var glTint = s.Tint;
            ImGui.SetNextItemWidth(controlW);
            if (ImGui.ColorEdit3("Tint##gl_tint", ref glTint))
            {
                s.Tint = glTint;
                dirty = true;
            }

            ImGui.Spacing();
            BeginTwoCol("##gl_row1", halfW, gap);
            ImGui.TextColored(Neon.Dim, "Tint Opacity");
            var glClar = s.GlassClarity * 100f;
            ImGui.SetNextItemWidth(halfW);
            if (Chrome.SliderFloat("##gl_clar", ref glClar, 0f, 95f, "%.0f%%"))
            {
                s.GlassClarity = Math.Clamp(glClar / 100f, 0f, 0.95f);
                dirty = true;
            }

            NextTwoCol(halfW, gap);
            ImGui.TextColored(Neon.Dim, "Frost (Blur)");
            var glFrost = s.GlassFrost * 100f;
            ImGui.SetNextItemWidth(halfW);
            if (Chrome.SliderFloat("##gl_frost", ref glFrost, 0f, 100f, "%.0f%%"))
            {
                s.GlassFrost = Math.Clamp(glFrost / 100f, 0f, 1f);
                dirty = true;
            }
            EndTwoCol();

            BeginTwoCol("##gl_row2", halfW, gap);
            ImGui.TextColored(Neon.Dim, "Reflection");
            var glRefl = s.GlassReflect * 100f;
            ImGui.SetNextItemWidth(halfW);
            if (Chrome.SliderFloat("##gl_refl", ref glRefl, 0f, 150f, "%.0f%%"))
            {
                s.GlassReflect = Math.Clamp(glRefl / 100f, 0f, 1.5f);
                dirty = true;
            }

            NextTwoCol(halfW, gap);
            ImGui.TextColored(Neon.Dim, "Rain Streaks");
            var glRain = s.GlassRain * 100f;
            ImGui.SetNextItemWidth(halfW);
            if (Chrome.SliderFloat("##gl_rain", ref glRain, 0f, 100f, "%.0f%%"))
            {
                s.GlassRain = Math.Clamp(glRain / 100f, 0f, 1f);
                dirty = true;
            }
            EndTwoCol();

            if (s.GlassRain > 0.005f)
            {
                BeginTwoCol("##gl_rain_extra", halfW, gap);
                ImGui.TextColored(Neon.Dim, "Rain Speed");
                var glSpeed = s.GlassRainSpeed;
                ImGui.SetNextItemWidth(halfW);
                if (Chrome.SliderFloat("##gl_rspd", ref glSpeed, 0.10f, 3.00f, "%.2fx"))
                {
                    s.GlassRainSpeed = Math.Clamp(glSpeed, 0.10f, 3.00f);
                    dirty = true;
                }

                NextTwoCol(halfW, gap);
                ImGui.TextColored(Neon.Dim, "Sill Pool");
                var sillPct = s.GlassRainSill * 100f;
                var sillFmt = sillPct <= 0.05f ? "Off" : "%.1f%%";
                ImGui.SetNextItemWidth(halfW);
                if (Chrome.SliderFloat("##gl_rsill", ref sillPct, 0f, 50f, sillFmt))
                {
                    s.GlassRainSill = sillPct <= 0.05f ? 0f : Math.Clamp(sillPct / 100f, 0.001f, 0.5f);
                    dirty = true;
                }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("Height from the bottom edge where rain pools along a windowsill (0 = off).");
                EndTwoCol();

                ImGui.TextColored(Neon.Dim, "Moving / Static");
                var glStaticPct = s.GlassRainStatic * 100f;
                var glStaticFmt = glStaticPct <= 1f ? "All Moving" : (glStaticPct >= 99f ? "Mostly Static" : "%.0f%% Static");
                ImGui.SetNextItemWidth(controlW);
                if (Chrome.SliderFloat("##gl_rstatic", ref glStaticPct, 0f, 100f, glStaticFmt))
                {
                    s.GlassRainStatic = Math.Clamp(glStaticPct / 100f, 0f, 1f);
                    dirty = true;
                }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("Balance between driving moving streaks (0%) and clinging static condensation beads (100%). Sill Pool still gathers splash beads near the bottom.");
            }

            BeginTwoCol("##gl_row3", halfW, gap);
            ImGui.TextColored(Neon.Dim, "Thickness");
            var glThick = s.Thickness;
            ImGui.SetNextItemWidth(halfW);
            if (Chrome.SliderFloat("##gl_thick", ref glThick, 0f, 0.15f, "%.3f m"))
            {
                s.Thickness = Math.Clamp(glThick, 0f, 0.15f);
                dirty = true;
            }

            NextTwoCol(halfW, gap);
            ImGui.TextColored(Neon.Dim, "Opacity");
            var glOpa = s.Opacity * 100f;
            ImGui.SetNextItemWidth(halfW);
            if (Chrome.SliderFloat("##gl_opa", ref glOpa, 0f, 100f, "%.0f%%"))
            {
                s.Opacity = Math.Clamp(glOpa / 100f, 0f, 1f);
                dirty = true;
            }
            EndTwoCol();

            var glCurve = s.CurveDegrees;
            var glCurveFmt = MathF.Abs(glCurve) < 0.5f ? "Flat" : (glCurve > 0f ? "+%.0f deg" : "%.0f deg");
            ImGui.SetNextItemWidth(controlW);
            if (Chrome.SliderFloat("Curve##gl_curve", ref glCurve, -180f, 180f, glCurveFmt))
            {
                s.CurveDegrees = MathF.Abs(glCurve) < 0.5f ? 0f : Math.Clamp(glCurve, -180f, 180f);
                dirty = true;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Bend horizontally into a cylinder (-180 to +180 deg). Positive curves edges toward the viewer (curved TV or wrap-around window backdrop); negative curves away.");

            ImGui.Spacing();
            ImGui.TextColored(Neon.Dim, "Frame / Border");
            var fSides = s.GlassFrameSides & 15;
            var fGap = 4f * scale;
            if (Chrome.NeonButton("Top##gl_ft", (fSides & 1) != 0 ? Neon.Accent : Neon.Dim, primary: (fSides & 1) != 0))
            {
                s.GlassFrameSides = fSides ^ 1;
                dirty = true;
            }
            ImGui.SameLine(0f, fGap);
            if (Chrome.NeonButton("Bottom##gl_fb", (fSides & 2) != 0 ? Neon.Accent : Neon.Dim, primary: (fSides & 2) != 0))
            {
                s.GlassFrameSides = fSides ^ 2;
                dirty = true;
            }
            ImGui.SameLine(0f, fGap);
            if (Chrome.NeonButton("Left##gl_fl", (fSides & 4) != 0 ? Neon.Accent : Neon.Dim, primary: (fSides & 4) != 0))
            {
                s.GlassFrameSides = fSides ^ 4;
                dirty = true;
            }
            ImGui.SameLine(0f, fGap);
            if (Chrome.NeonButton("Right##gl_fr", (fSides & 8) != 0 ? Neon.Accent : Neon.Dim, primary: (fSides & 8) != 0))
            {
                s.GlassFrameSides = fSides ^ 8;
                dirty = true;
            }
            ImGui.SameLine(0f, fGap * 2f);
            if (Chrome.NeonButton("All##gl_fall", fSides == 15 ? Neon.Green : Neon.Dim))
            {
                s.GlassFrameSides = 15;
                dirty = true;
            }
            ImGui.SameLine(0f, fGap);
            if (Chrome.NeonButton("None##gl_fnone", fSides == 0 ? Neon.Dim : Neon.Red))
            {
                s.GlassFrameSides = 0;
                dirty = true;
            }

            if ((s.GlassFrameSides & 15) != 0)
            {
                ImGui.Spacing();
                BeginTwoCol("##gl_frame_row", halfW, gap);
                ImGui.TextColored(Neon.Dim, "Material");
                var isMetal = s.GlassFrameStyle == ScreenPlacement.GlassFrameMaterial.Metal;
                if (Chrome.NeonButton("Metal##gl_fmet", isMetal ? Neon.Accent : Neon.Dim, primary: isMetal))
                {
                    s.GlassFrameStyle = ScreenPlacement.GlassFrameMaterial.Metal;
                    dirty = true;
                }
                ImGui.SameLine(0f, fGap);
                if (Chrome.NeonButton("Wood##gl_fwod", !isMetal ? Neon.Accent : Neon.Dim, primary: !isMetal))
                {
                    s.GlassFrameStyle = ScreenPlacement.GlassFrameMaterial.Wood;
                    dirty = true;
                }

                NextTwoCol(halfW, gap);
                ImGui.TextColored(Neon.Dim, "Width");
                var glFwCm = s.GlassFrameWidth * 100f;
                ImGui.SetNextItemWidth(halfW);
                if (Chrome.SliderFloat("##gl_fw", ref glFwCm, 1.0f, 12.0f, "%.1f cm"))
                {
                    s.GlassFrameWidth = Math.Clamp(glFwCm / 100f, 0.01f, 0.15f);
                    dirty = true;
                }
                EndTwoCol();

                var glFCol = s.GlassFrameColor;
                ImGui.SetNextItemWidth(controlW);
                if (ImGui.ColorEdit3("Frame Color##gl_fcol", ref glFCol))
                {
                    s.GlassFrameColor = new Vector3(
                        Math.Clamp(glFCol.X, 0f, 1f),
                        Math.Clamp(glFCol.Y, 0f, 1f),
                        Math.Clamp(glFCol.Z, 0f, 1f));
                    dirty = true;
                }
                if (Chrome.NeonButton("Black##gl_fp_blk", Neon.Dim))
                {
                    s.GlassFrameStyle = ScreenPlacement.GlassFrameMaterial.Metal;
                    s.GlassFrameColor = new Vector3(0.08f, 0.08f, 0.09f);
                    dirty = true;
                }
                ImGui.SameLine(0f, fGap);
                if (Chrome.NeonButton("Steel##gl_fp_stl", Neon.Dim))
                {
                    s.GlassFrameStyle = ScreenPlacement.GlassFrameMaterial.Metal;
                    s.GlassFrameColor = new Vector3(0.58f, 0.60f, 0.63f);
                    dirty = true;
                }
                ImGui.SameLine(0f, fGap);
                if (Chrome.NeonButton("Bronze##gl_fp_brz", Neon.Dim))
                {
                    s.GlassFrameStyle = ScreenPlacement.GlassFrameMaterial.Metal;
                    s.GlassFrameColor = new Vector3(0.46f, 0.34f, 0.21f);
                    dirty = true;
                }
                ImGui.SameLine(0f, fGap);
                if (Chrome.NeonButton("Oak##gl_fp_oak", Neon.Dim))
                {
                    s.GlassFrameStyle = ScreenPlacement.GlassFrameMaterial.Wood;
                    s.GlassFrameColor = new Vector3(0.36f, 0.23f, 0.13f);
                    dirty = true;
                }
            }

            ImGui.Spacing();
            DrawCollisionToggle(s, "##gl_coll", scale, ref dirty);

            DrawDoorSection(s, "gl", halfW, controlW, gap, scale, ref dirty);

            Chrome.EndCard();
        }
        else if (s.Kind == ScreenPlacement.EmitterKind.Dampener)
        {
            Chrome.BeginCard();
            Chrome.SectionLabel("Quiet Zone");
            ImGui.TextWrapped(s.DampenerContainInside
                ? "2-way acoustic room: outside audio fades out when you enter, and speakers placed inside stay contained here."
                : "1-way quiet zone: when your ears are inside this box, non-whitelisted audio fades down smoothly.");
            ImGui.Spacing();

            BeginTwoCol("##damp_sliders", halfW, gap);
            ImGui.TextColored(Neon.Dim, "Strength");
            var strength = s.DampenerStrength;
            ImGui.SetNextItemWidth(halfW);
            if (Chrome.SliderFloat("##damp_str", ref strength, 0f, 100f, "%.0f%%"))
            {
                s.DampenerStrength = Math.Clamp(strength, 0f, 100f);
                dirty = true;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("How much non-whitelisted audio is dampened (0% = none, 100% = full mute)");

            NextTwoCol(halfW, gap);
            ImGui.TextColored(Neon.Dim, "Aggression");
            var aggro = s.DampenerAggression;
            ImGui.SetNextItemWidth(halfW);
            if (Chrome.SliderFloat("##damp_agg", ref aggro, 0f, 100f, "%.0f%%"))
            {
                s.DampenerAggression = Math.Clamp(aggro, 0f, 100f);
                dirty = true;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("How fast audio fades when crossing this zone (0% = 10.0s gentle fade, 100% = instant)");
            EndTwoCol();

            var ramp = ScreenPlacement.DampenerRampSeconds(s.DampenerAggression);
            ImGui.TextColored(Neon.Dim, ramp <= 0.001f ? "Fade time: Instant" : $"Fade time: {ramp:0.00} s");
            ImGui.SameLine(0f, 14f * scale);
            ImGui.TextColored(s.DampenerContainsEar ? Neon.Green : Neon.Dim,
                              s.DampenerContainsEar ? "Listener INSIDE" : "Listener outside");
            ImGui.Spacing();

            var containRowY = ImGui.GetCursorPosY();
            var contain = s.DampenerContainInside;
            if (Chrome.Toggle("##damp_contain", ref contain))
            {
                s.DampenerContainInside = contain;
                dirty = true;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("When ON, speakers physically inside this box automatically play inside without manual whitelisting, and fade to silence outside so room music does not bleed into the rest of the house.");
            ImGui.SameLine(0f, 6f * scale);
            ImGui.SetCursorPosY(containRowY + textOffsetY);
            ImGui.TextUnformatted("Keep Inside Sounds In (2-Way Room)");
            ImGui.Spacing();

            var candidates = new List<ScreenPlacement>();
            if (isSharedDraft)
            {
                for (var i = 0; i < draftScreens.Count; i++)
                {
                    var d = draftScreens[i];
                    if (d.Kind is ScreenPlacement.EmitterKind.Video or ScreenPlacement.EmitterKind.Music)
                        candidates.Add(d);
                }
            }
            else if (plugin.Game.GetLocation() is { } hereLoc)
            {
                foreach (var d in plugin.DevicesHere(hereLoc))
                {
                    if (d.Kind is ScreenPlacement.EmitterKind.Video or ScreenPlacement.EmitterKind.Music)
                        candidates.Add(d);
                }
            }

            if (s.DampenerContainInside)
            {
                var insideNames = new List<string>();
                for (var i = 0; i < candidates.Count; i++)
                {
                    if (s.ContainsPoint(candidates[i].Position))
                        insideNames.Add(candidates[i].Name);
                }
                ImGui.PushStyleColor(ImGuiCol.Text, Neon.Dim);
                ImGui.TextWrapped(insideNames.Count > 0
                    ? $"Inside this room: {string.Join(", ", insideNames)}"
                    : "Inside this room: none (move a speaker inside this box)");
                ImGui.PopStyleColor();
                ImGui.Spacing();
            }

            var previewText = s.AllowedDevices.Count == 0
                ? (s.DampenerContainInside ? "Auto (inside speakers only)" : "None (mutes all)")
                : Ui.Count(s.AllowedDevices.Count, "device") + " allowed";

            ImGui.TextColored(Neon.Dim, s.DampenerContainInside ? "Extra Allowed Devices (Overrides)" : "Allowed Devices");
            ImGui.SetNextItemWidth(innerW);
            if (ImGui.BeginCombo("##damp_whitelist", previewText))
            {
                if (candidates.Count == 0)
                {
                    ImGui.TextDisabled("No audio/video devices in this room.");
                }
                else
                {
                    for (var i = 0; i < candidates.Count; i++)
                    {
                        var dev = candidates[i];
                        var allowed = s.AllowedDevices.Exists(n =>
                            string.Equals(n, dev.Name, StringComparison.OrdinalIgnoreCase));
                        var kindWord = dev.Kind == ScreenPlacement.EmitterKind.Music ? "Music" : "Video";
                        var chWord = dev.Channel.Length > 0 ? $" · {dev.Channel}" : string.Empty;
                        if (ImGui.Checkbox($"{dev.Name} ({kindWord}{chWord})##wl_{i}", ref allowed))
                        {
                            s.AllowedDevices.RemoveAll(n =>
                                string.Equals(n, dev.Name, StringComparison.OrdinalIgnoreCase));
                            if (allowed) s.AllowedDevices.Add(dev.Name);
                            dirty = true;
                        }
                    }
                }
                ImGui.EndCombo();
            }

            if (s.AllowedDevices.Count > 0)
            {
                ImGui.Spacing();
                for (var i = s.AllowedDevices.Count - 1; i >= 0; i--)
                {
                    var allowedName = s.AllowedDevices[i];
                    ImGui.PushID($"wl_chip_{i}");
                    if (Chrome.IconPill("rm", FontAwesomeIcon.Times, frameH, Neon.Red))
                    {
                        s.AllowedDevices.RemoveAt(i);
                        dirty = true;
                    }
                    ImGui.SameLine(0f, 6f * scale);
                    ImGui.AlignTextToFramePadding();
                    ImGui.TextUnformatted(allowedName);
                    ImGui.PopID();
                }

                ImGui.Spacing();
                if (Chrome.NeonButton("Mute All (Clear)##wl_clear", Neon.Dim))
                {
                    s.AllowedDevices.Clear();
                    dirty = true;
                }
            }

            Chrome.EndCard();
        }
        else if (s.Kind == ScreenPlacement.EmitterKind.HouseLight)
        {
            var lightChanged = false;

            Chrome.BeginCard();
            Chrome.SectionLabel("House Light");

            var curX = 0f;
            for (var pi = 0; pi < LightPresets.Length; pi++)
            {
                var preset = LightPresets[pi];
                var btnW = ImGui.CalcTextSize(preset.Name).X + 24f * scale;
                if (pi > 0 && curX + btnW <= innerW)
                    ImGui.SameLine(0f, gap);
                else
                    curX = 0f;

                var isMatch = MatchesLightPreset(s, preset);
                if (Chrome.NeonButton($"{preset.Name}##hl_fixpreset_{pi}", Neon.Accent, primary: isMatch))
                {
                    ApplyLightPreset(s, preset);
                    if (preset.Intensity > 0.001f) lastNonZeroLightIntensity = preset.Intensity;
                    dirty = true;
                    lightChanged = true;
                }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(preset.Tooltip);
                curX += btnW + gap;
            }

            ImGui.Spacing();

            var lCol = s.LightColor;
            var swatchSize = frameH;
            var swatchGap = 4f * scale;
            var swatchesTotalW = LightColorSwatches.Length * (swatchSize + swatchGap);
            var colEditW = innerW - swatchesTotalW > 130f * scale
                ? innerW - swatchesTotalW - gap
                : innerW;

            ImGui.SetNextItemWidth(colEditW);
            if (ImGui.ColorEdit3("##hlcol", ref lCol))
            {
                s.LightColor = lCol;
                dirty = true;
                lightChanged = true;
            }

            if (colEditW < innerW)
                ImGui.SameLine(0f, gap);

            for (var si = 0; si < LightColorSwatches.Length; si++)
            {
                if (si > 0) ImGui.SameLine(0f, swatchGap);
                var (swName, swCol) = LightColorSwatches[si];
                if (ImGui.ColorButton($"{swName}##hl_sw_{si}", new Vector4(swCol, 1f),
                                      ImGuiColorEditFlags.NoTooltip | ImGuiColorEditFlags.NoDragDrop,
                                      new Vector2(swatchSize, swatchSize)))
                {
                    s.LightColor = swCol;
                    dirty = true;
                    lightChanged = true;
                }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(swName);
            }

            var isBeamOnly = s.LightShape == ScreenPlacement.HouseLightShape.Spot && s.LightIntensity <= 0.001f;
            if (s.LightShape == ScreenPlacement.HouseLightShape.Spot)
            {
                ImGui.Spacing();
                var boY = ImGui.GetCursorPosY();
                var boVal = isBeamOnly;
                if (Chrome.Toggle("##hl_beamonly", ref boVal))
                {
                    if (boVal)
                    {
                        if (s.LightIntensity > 0.05f) lastNonZeroLightIntensity = s.LightIntensity;
                        s.LightIntensity = 0f;
                        s.LightVolumetric = true;
                    }
                    else
                    {
                        s.LightIntensity = MathF.Max(0.2f, lastNonZeroLightIntensity);
                    }
                    isBeamOnly = boVal;
                    dirty = true;
                    lightChanged = true;
                }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("Laser mode: shows the volumetric beam without casting floor light (uses zero world light slots)");
                ImGui.SameLine(0f, 6f * scale);
                ImGui.SetCursorPosY(boY + textOffsetY);
                ImGui.TextUnformatted("Beam Only (no room light)");
            }

            ImGui.Spacing();

            if (isBeamOnly)
            {
                BeginTwoCol("##hl_main_bo", halfW, gap);
                ImGui.TextColored(Neon.Dim, "Beam Range (m)");
                var lRng = s.LightRange;
                ImGui.SetNextItemWidth(halfW);
                if (Chrome.SliderFloat("##hl_rng", ref lRng, 1.5f, 30.0f, "%.1f"))
                {
                    s.LightRange = lRng;
                    dirty = true;
                    lightChanged = true;
                }

                NextTwoCol(halfW, gap);
                ImGui.TextColored(Neon.Dim, "Beam Density");
                var bDens = s.LightBeamDensity;
                ImGui.SetNextItemWidth(halfW);
                if (Chrome.SliderFloat("##hl_vdens", ref bDens, 0.05f, 1.50f, "%.2f"))
                {
                    s.LightBeamDensity = Math.Clamp(bDens, 0.05f, 1.50f);
                    dirty = true;
                    lightChanged = true;
                }
                EndTwoCol();
            }
            else
            {
                BeginTwoCol("##hl_main", halfW, gap);
                ImGui.TextColored(Neon.Dim, "Brightness");
                var lInt = s.LightIntensity;
                var minInt = s.LightShape == ScreenPlacement.HouseLightShape.Spot ? 0.1f : 0.0f;
                ImGui.SetNextItemWidth(halfW);
                if (Chrome.SliderFloat("##hl_int", ref lInt, minInt, 8.0f, "%.2f"))
                {
                    s.LightIntensity = Math.Clamp(lInt, 0f, 8.0f);
                    if (s.LightIntensity > 0.05f) lastNonZeroLightIntensity = s.LightIntensity;
                    dirty = true;
                    lightChanged = true;
                }

                NextTwoCol(halfW, gap);
                ImGui.TextColored(Neon.Dim, "Range (m)");
                var lRng = s.LightRange;
                ImGui.SetNextItemWidth(halfW);
                if (Chrome.SliderFloat("##hl_rng", ref lRng, 1.5f, 30.0f, "%.1f"))
                {
                    s.LightRange = lRng;
                    dirty = true;
                    lightChanged = true;
                }
                EndTwoCol();
            }

            ImGui.Spacing();

            var hasFx = s.LightEffect != ScreenPlacement.HouseLightEffect.None;
            if (hasFx)
            {
                BeginTwoCol("##hl_fx_row", halfW, gap);
                ImGui.TextColored(Neon.Dim, "Effect");
                var fxIdx = Math.Clamp((int)s.LightEffect, 0, LightEffectLabels.Length - 1);
                ImGui.SetNextItemWidth(halfW);
                if (ImGui.Combo("##hl_fx", ref fxIdx, LightEffectLabels, LightEffectLabels.Length))
                {
                    ApplyLightEffectWithGuard(s, (ScreenPlacement.HouseLightEffect)fxIdx);
                    dirty = true;
                    lightChanged = true;
                }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("Synced BPM animation driven by the shared room clock (zero extra network traffic)");

                NextTwoCol(halfW, gap);
                ImGui.TextColored(Neon.Dim, "BPM");
                var bpm = s.LightEffectSpeed;
                ImGui.SetNextItemWidth(halfW);
                if (Chrome.SliderFloat("##hl_bpm", ref bpm, 20f, 240f, "%.0f BPM"))
                {
                    s.LightEffectSpeed = Math.Clamp(bpm, 20f, 240f);
                    dirty = true;
                    lightChanged = true;
                }
                EndTwoCol();

                var isMovingFx = s.LightEffect is ScreenPlacement.HouseLightEffect.Sweep or ScreenPlacement.HouseLightEffect.Orbit;
                ImGui.Spacing();
                if (isMovingFx)
                {
                    BeginTwoCol("##hl_fx_extra", halfW, gap);
                    ImGui.TextColored(Neon.Dim, "Phase Offset");
                    var phase = s.LightPhaseOffset;
                    ImGui.SetNextItemWidth(halfW);
                    if (Chrome.SliderFloat("##hl_phase", ref phase, 0.0f, 1.0f, "%.2f"))
                    {
                        s.LightPhaseOffset = Math.Clamp(phase, 0f, 1f);
                        dirty = true;
                    }
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip("Stagger beat phase across lights in a group (e.g. 0.50 = alternating). Kept per light.");

                    NextTwoCol(halfW, gap);
                    ImGui.TextColored(Neon.Dim, "Sweep Angle");
                    var swp = s.LightSweepAngle;
                    ImGui.SetNextItemWidth(halfW);
                    if (Chrome.SliderFloat("##hl_sweep", ref swp, 5f, 85f, "%.0f deg"))
                    {
                        s.LightSweepAngle = Math.Clamp(swp, 5f, 85f);
                        dirty = true;
                        lightChanged = true;
                    }
                    EndTwoCol();
                }
                else
                {
                    ImGui.TextColored(Neon.Dim, "Phase Offset");
                    var phase = s.LightPhaseOffset;
                    ImGui.SetNextItemWidth(halfW);
                    if (Chrome.SliderFloat("##hl_phase", ref phase, 0.0f, 1.0f, "%.2f"))
                    {
                        s.LightPhaseOffset = Math.Clamp(phase, 0f, 1f);
                        dirty = true;
                    }
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip("Stagger beat phase across lights in a group (e.g. 0.50 = alternating). Kept per light.");
                }
            }
            else
            {
                ImGui.TextColored(Neon.Dim, "Effect");
                var fxIdx = 0;
                ImGui.SetNextItemWidth(innerW);
                if (ImGui.Combo("##hl_fx", ref fxIdx, LightEffectLabels, LightEffectLabels.Length))
                {
                    ApplyLightEffectWithGuard(s, (ScreenPlacement.HouseLightEffect)fxIdx);
                    dirty = true;
                    lightChanged = true;
                }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("Synced BPM animation driven by the shared room clock. Picking Sweep or Orbit automatically switches to a visible Spot beam.");
            }

            ImGui.Spacing();
            var myGroup = ScreenPlacement.NormaliseChannel(s.LightGroup);
            var applyBtnW = myGroup.Length > 0 ? ImGui.CalcTextSize("Apply").X + 24f * scale : 0f;
            var syncTogW = myGroup.Length > 0 ? 36f * Chrome.TextScale + ImGui.CalcTextSize("Sync").X + 12f * scale : 0f;
            var grpInputW = myGroup.Length > 0
                ? MathF.Max(80f, innerW - applyBtnW - syncTogW - gap * 2f)
                : innerW;

            ImGui.TextColored(Neon.Dim, "Light Group");
            var grpRowY = ImGui.GetCursorPosY();
            var grpBuf = s.LightGroup;
            ImGui.SetNextItemWidth(grpInputW);
            if (ImGui.InputTextWithHint("##hl_grp", "Optional tag (e.g. stage, ceiling)", ref grpBuf, 32))
            {
                s.LightGroup = ScreenPlacement.NormaliseChannel(grpBuf);
                myGroup = s.LightGroup;
                dirty = true;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Lights sharing a group tag can be edited and themed together");

            if (myGroup.Length > 0 && grpInputW < innerW)
            {
                ImGui.SameLine(0f, gap);
                ImGui.SetCursorPosY(grpRowY + MathF.Max(0f, (frameH - toggleLine) * 0.5f));
                if (Chrome.Toggle("##hl_gsync", ref syncLightGroup)) { }
                ImGui.SameLine(0f, 5f * scale);
                ImGui.SetCursorPosY(grpRowY + MathF.Max(0f, (frameH - ImGui.GetTextLineHeight()) * 0.5f));
                ImGui.TextUnformatted("Sync");

                ImGui.SameLine(0f, gap);
                ImGui.SetCursorPosY(grpRowY);
                if (Chrome.NeonButton("Apply##hl_gapply", Neon.Accent))
                {
                    PropagateLightGroup(s, activeList);
                    if (isSharedDraft) PublishDraftSnapshot();
                    dirty = true;
                }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip($"Push this light's settings to every light in \"{myGroup}\"");
            }

            lightGroupScratch.Clear();
            for (var gi = 0; gi < activeList.Count; gi++)
            {
                var other = activeList[gi];
                if (other.HouseId != s.HouseId || other.Kind != ScreenPlacement.EmitterKind.HouseLight) continue;
                var norm = ScreenPlacement.NormaliseChannel(other.LightGroup);
                if (norm.Length == 0) continue;
                if (!lightGroupScratch.Contains(norm))
                    lightGroupScratch.Add(norm);
            }
            if (lightGroupScratch.Count > 0)
            {
                var chipCount = Math.Min(lightGroupScratch.Count, 6);
                var gX = 0f;
                for (var ci = 0; ci < chipCount; ci++)
                {
                    var gName = lightGroupScratch[ci];
                    var cw = ImGui.CalcTextSize(gName).X + 24f * scale;
                    if (ci > 0 && gX + cw <= innerW) ImGui.SameLine(0f, 4f * scale);
                    else gX = 0f;
                    var isCur = string.Equals(myGroup, gName, StringComparison.Ordinal);
                    if (Chrome.NeonButton($"{gName}##hl_gchip_{ci}", Neon.Accent, primary: isCur))
                    {
                        s.LightGroup = isCur ? string.Empty : gName;
                        myGroup = s.LightGroup;
                        dirty = true;
                    }
                    gX += cw + 4f * scale;
                }
            }

            if (lightChanged && syncLightGroup && myGroup.Length > 0)
            {
                PropagateLightGroup(s, activeList);
                if (isSharedDraft) PublishDraftSnapshot();
            }

            Chrome.EndCard();

            Chrome.BeginCard();
            var beamSummary = s.LightShape == ScreenPlacement.HouseLightShape.Spot
                ? $"Spot · {s.LightAngle:0} deg{(s.LightVolumetric ? " · Volumetric" : string.Empty)}"
                : LightShapeShort(s.LightShape);
            if (Chrome.NeonButton(
                    $"Beam & Fine Tuning  ({beamSummary})  {(showLightAdvanced ? "v" : ">")}##hl_adv",
                    Neon.Accent, width: innerW))
                showLightAdvanced = !showLightAdvanced;

            if (showLightAdvanced)
            {
                ImGui.Spacing();

                var shapeIdx = (int)s.LightShape;
                ImGui.SetNextItemWidth(controlW);
                if (ImGui.Combo("Type##hl_shape", ref shapeIdx, LightShapeLabels, LightShapeLabels.Length))
                {
                    s.LightShape = (ScreenPlacement.HouseLightShape)shapeIdx;
                    dirty = true;
                    lightChanged = true;
                }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("Spot casts a focused cone, Flat projects a rectangular beam, Point emits in all directions");

                ImGui.Spacing();
                if (s.LightShape == ScreenPlacement.HouseLightShape.Spot)
                {
                    BeginTwoCol("##hl_spot_adv", halfW, gap);
                    ImGui.TextColored(Neon.Dim, "Cone Angle");
                    var lAng = s.LightAngle;
                    ImGui.SetNextItemWidth(halfW);
                    if (Chrome.SliderFloat("##hl_ang", ref lAng, 1f, 180f, "%.0f deg"))
                    {
                        s.LightAngle = Math.Clamp(lAng, 1f, 180f);
                        dirty = true;
                        lightChanged = true;
                    }

                    NextTwoCol(halfW, gap);
                    ImGui.TextColored(Neon.Dim, "Edge Softness");
                    var lSoft = s.LightSoftness;
                    ImGui.SetNextItemWidth(halfW);
                    if (Chrome.SliderFloat("##hl_soft", ref lSoft, 0f, 180f, "%.0f deg"))
                    {
                        s.LightSoftness = Math.Clamp(lSoft, 0f, 180f);
                        dirty = true;
                        lightChanged = true;
                    }
                    EndTwoCol();

                    ImGui.Spacing();
                    var volY = ImGui.GetCursorPosY();
                    var lVol = s.LightVolumetric;
                    if (Chrome.Toggle("##hl_vol", ref lVol)) { s.LightVolumetric = lVol; dirty = true; lightChanged = true; }
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip("Render a soft volumetric light beam and subtle drifting dust motes");
                    ImGui.SameLine(0f, 6f * scale);
                    ImGui.SetCursorPosY(volY + textOffsetY);
                    ImGui.TextUnformatted("Volumetric Beam");

                    if (s.LightVolumetric && !isBeamOnly)
                    {
                        var bDens = s.LightBeamDensity;
                        ImGui.SetNextItemWidth(controlW);
                        if (Chrome.SliderFloat("Beam Density##hl_vdens_adv", ref bDens, 0.05f, 1.50f, "%.2f"))
                        {
                            s.LightBeamDensity = Math.Clamp(bDens, 0.05f, 1.50f);
                            dirty = true;
                            lightChanged = true;
                        }
                    }
                }
                else if (s.LightShape == ScreenPlacement.HouseLightShape.Flat)
                {
                    BeginTwoCol("##hl_flat_adv", halfW, gap);
                    ImGui.TextColored(Neon.Dim, "Beam Width (m)");
                    var lWid = s.LightWidth;
                    ImGui.SetNextItemWidth(halfW);
                    if (Chrome.SliderFloat("##hl_bw", ref lWid, 0.2f, 20f, "%.2f"))
                    {
                        s.LightWidth = Math.Clamp(lWid, 0.2f, 20f);
                        dirty = true;
                        lightChanged = true;
                    }

                    NextTwoCol(halfW, gap);
                    ImGui.TextColored(Neon.Dim, "Beam Length (m)");
                    var lHgt = s.LightHeight;
                    ImGui.SetNextItemWidth(halfW);
                    if (Chrome.SliderFloat("##hl_bh", ref lHgt, 0.2f, 20f, "%.2f"))
                    {
                        s.LightHeight = Math.Clamp(lHgt, 0.2f, 20f);
                        dirty = true;
                        lightChanged = true;
                    }
                    EndTwoCol();

                    var lSoft = s.LightSoftness;
                    ImGui.SetNextItemWidth(controlW);
                    if (Chrome.SliderFloat("Edge Softness##hl_soft", ref lSoft, 0f, 180f, "%.0f deg"))
                    {
                        s.LightSoftness = Math.Clamp(lSoft, 0f, 180f);
                        dirty = true;
                        lightChanged = true;
                    }
                }

                ImGui.Spacing();
                BeginTwoCol("##hl_fall_fade", halfW, gap);
                ImGui.TextColored(Neon.Dim, "Falloff");
                var lFall = s.LightFalloff;
                ImGui.SetNextItemWidth(halfW);
                if (Chrome.SliderFloat("##hl_fall", ref lFall, 0.2f, 8.0f, "%.2f"))
                {
                    s.LightFalloff = Math.Clamp(lFall, 0.2f, 8.0f);
                    dirty = true;
                    lightChanged = true;
                }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("Higher falloff cuts light off closer to the fixture so it does not bleed through distant walls");

                NextTwoCol(halfW, gap);
                ImGui.TextColored(Neon.Dim, "Fade Up (s)");
                var lFade = s.LightFadeSeconds;
                ImGui.SetNextItemWidth(halfW);
                if (Chrome.SliderFloat("##hl_fade", ref lFade, 0.5f, 5.0f, "%.1f"))
                {
                    s.LightFadeSeconds = lFade;
                    dirty = true;
                    lightChanged = true;
                }
                EndTwoCol();

                ImGui.Spacing();
                var specY = ImGui.GetCursorPosY();
                var lSpec = s.LightSpecular;
                if (Chrome.Toggle("##hl_spec", ref lSpec)) { s.LightSpecular = lSpec; dirty = true; lightChanged = true; }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("Enable glossy specular highlights / floor glare");
                ImGui.SameLine(0f, 6f * scale);
                ImGui.SetCursorPosY(specY + textOffsetY);
                ImGui.TextUnformatted("Reflections / Glare");

                ImGui.SameLine(0f, 16f * scale);
                ImGui.SetCursorPosY(specY);
                var lShad = s.LightShadows;
                if (Chrome.Toggle("##hl_shad", ref lShad)) { s.LightShadows = lShad; dirty = true; lightChanged = true; }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("Experimental native FFXIV dynamic shadow casting");
                ImGui.SameLine(0f, 6f * scale);
                ImGui.SetCursorPosY(specY + textOffsetY);
                ImGui.TextUnformatted("Cast Shadows");

                ImGui.Spacing();
                var fixIdx = (int)s.LightFixture;
                ImGui.SetNextItemWidth(controlW);
                if (ImGui.Combo("Fixture##hl_fix", ref fixIdx, LightFixtureLabels, LightFixtureLabels.Length))
                {
                    s.LightFixture = (ScreenPlacement.HouseLightFixture)fixIdx;
                    dirty = true;
                    lightChanged = true;
                }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("Optional ephemeral lamp housing that dims cleanly with the light");

                if (s.LightFixture != ScreenPlacement.HouseLightFixture.None)
                {
                    var fSize = s.LightFixtureSize;
                    ImGui.SetNextItemWidth(controlW);
                    if (Chrome.SliderFloat("Fixture Size (m)##hl_fsize", ref fSize, 0.15f, 2.50f, "%.2f"))
                    {
                        s.LightFixtureSize = Math.Clamp(fSize, 0.15f, 2.50f);
                        dirty = true;
                        lightChanged = true;
                    }
                }

                ImGui.Spacing();
                var dimCh = s.Channel;
                ImGui.SetNextItemWidth(controlW);
                if (ImGui.InputTextWithHint("Auto-Dim Channel##hl_ch", "Main", ref dimCh, 32))
                {
                    var norm = ScreenPlacement.NormaliseChannel(dimCh);
                    if (!string.Equals(norm, s.Channel, StringComparison.Ordinal))
                    {
                        s.Channel = norm;
                        dirty = true;
                    }
                }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("Dim this light automatically whenever video plays on this channel");
                DrawChannelPresetChips(s, scale, ref dirty);

                if (lightChanged && syncLightGroup && myGroup.Length > 0)
                {
                    PropagateLightGroup(s, activeList);
                    if (isSharedDraft) PublishDraftSnapshot();
                }
            }
            Chrome.EndCard();

            Chrome.BeginCard();
            var presets = cfg.LightingPresets;
            var moodsLabel = presets.Count > 0
                ? $"Lighting Moods  ({presets.Count} saved)  {(showLightMoods ? "v" : ">")}##hl_moods"
                : $"Lighting Moods  {(showLightMoods ? "v" : ">")}##hl_moods";
            if (Chrome.NeonButton(moodsLabel, Neon.Accent, width: innerW))
                showLightMoods = !showLightMoods;

            if (showLightMoods)
            {
                ImGui.Spacing();
                var saveBtnW = ImGui.CalcTextSize("Save Mood").X + 24f * scale;
                var presetInputW = MathF.Max(80f, innerW - saveBtnW - gap);
                ImGui.SetNextItemWidth(presetInputW);
                var enterSave = ImGui.InputTextWithHint(
                    "##hl_preset_name", "Mood name (e.g. Chill, Rave, Movie)",
                    ref presetNameBuffer, 48, ImGuiInputTextFlags.EnterReturnsTrue);
                ImGui.SameLine(0f, gap);
                var trimmedPreset = presetNameBuffer.Trim();
                if (Chrome.NeonButton("Save Mood##hl_preset_save", Neon.Green, disabled: trimmedPreset.Length == 0)
                    || (enterSave && trimmedPreset.Length > 0))
                {
                    SaveLightingPreset(trimmedPreset, activeList, s.HouseId);
                    presetNameBuffer = string.Empty;
                }

                if (presets.Count > 0)
                {
                    ImGui.Spacing();
                    var delPresetAt = -1;
                    for (var pi = 0; pi < presets.Count; pi++)
                    {
                        ImGui.PushID(pi);
                        var preset = presets[pi];
                        var label = string.IsNullOrWhiteSpace(preset.Name) ? $"Mood {pi + 1}" : preset.Name;
                        var rowW = MathF.Max(80f, innerW - frameH - gap);
                        if (Chrome.NeonButton(label + "##hl_papply", Neon.Accent, width: rowW))
                        {
                            if (ApplyLightingPreset(preset, activeList, s.HouseId))
                            {
                                if (isSharedDraft) PublishDraftSnapshot();
                                dirty = true;
                            }
                        }
                        ImGui.SameLine(0f, gap);
                        if (Chrome.NeonButton("X##hl_pdel", Neon.Red, width: frameH))
                            delPresetAt = pi;
                        ImGui.PopID();
                    }

                    if (delPresetAt >= 0)
                    {
                        presets.RemoveAt(delPresetAt);
                        cfg.Save();
                    }
                }
            }
            Chrome.EndCard();
        }
        else
        {

            Chrome.BeginCard();
            Chrome.SectionLabel(s.Kind == ScreenPlacement.EmitterKind.Music ? "Audio & Radio"
                : s.Kind == ScreenPlacement.EmitterKind.Info ? "Media & Glow"
                : "Media");

            var removeAt = -1;
            var now = plugin.RelayNow();
            var showing = s.SlideIndexAt(now);
            var itemGap = 4f * scale;

            for (var i = 0; i < s.Sources.Count; i++)
            {
                ImGui.PushID(i);

                var entry = s.Sources[i];
                var isWeb = Plugin.IsWebUrl(entry);
                var markerW = s.Sources.Count > 1 ? ImGui.CalcTextSize(">").X + itemGap : 0f;
                var btnsW = frameH + itemGap + (isWeb ? frameH + itemGap : 0f);
                var inputW = MathF.Max(80f, innerW - markerW - btnsW);

                if (s.Sources.Count > 1)
                {
                    ImGui.AlignTextToFramePadding();
                    ImGui.TextColored(i == showing ? Neon.Green : Neon.Muted, i == showing ? ">" : " ");
                    ImGui.SameLine(0f, itemGap);
                }

                ImGui.SetNextItemWidth(inputW);
                if (ImGui.InputText("##src", ref entry, 512))
                {
                    s.Sources[i] = Plugin.NormalisePath(entry);
                    dirty = true;
                }

                if (isWeb)
                {
                    ImGui.SameLine(0f, itemGap);
                    if (Chrome.IconPill("rl", FontAwesomeIcon.Sync, frameH, Neon.Accent))
                        plugin.ForgetContent(s.Sources[i]);
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip("Reload cached media");
                }

                ImGui.SameLine(0f, itemGap);
                if (Chrome.IconPill("rm", FontAwesomeIcon.Times, frameH, Neon.Red))
                    removeAt = i;
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("Remove source");

                if (plugin.ContentErrors.TryGetValue(s.Sources[i], out var err))
                    Ui.ErrorText(err, 12f * scale);

                if (plugin.ContentNotes.TryGetValue(s.Sources[i], out var note))
                {
                    ImGui.Indent(12f * scale);
                    ImGui.TextColored(Neon.Dim, note);
                    ImGui.Unindent(12f * scale);
                }

                if (Albums.IsAlbum(s.Sources[i]))
                {
                    var n = plugin.Albums.CountFor(s.Sources[i]);
                    var albumErr = plugin.Albums.ErrorFor(s.Sources[i]);
                    if (albumErr is not null)
                        Ui.ErrorText(albumErr, 12f * scale);
                    else
                        ImGui.TextColored(Neon.Dim, n == 0 ? "  Album — loading..." : $"  Album — {Ui.Count(n, "image")}");
                }

                ImGui.PopID();
            }

            if (removeAt >= 0) { s.Sources.RemoveAt(removeAt); dirty = true; }

            if (Chrome.NeonButton("+ Media", Neon.Accent)) { s.Sources.Add(string.Empty); dirty = true; }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Add a local file path, direct URL, or Imgur album link.");

            if (s.Kind != ScreenPlacement.EmitterKind.Music)
            {
                ImGui.SameLine(0f, 8f * scale);
                if (Chrome.NeonButton("+ Notice", Neon.Accent)) { s.Sources.Add(Plugin.TextPrefix); dirty = true; }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(NoticeTooltip);
            }

            ImGui.SameLine(0f, 8f * scale);
            if (Chrome.IconPill("##build-sources-help", FontAwesomeIcon.InfoCircle, frameH, Neon.Accent))
                plugin.OpenSourcesHelp(s.Kind == ScreenPlacement.EmitterKind.Music
                    ? SourcesHelpWindow.Tab.Casting
                    : SourcesHelpWindow.Tab.Images);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("What links & image formats work?");

            var rotates = s.Sources.Count > 1
                          || (s.Sources.Count == 1 && Albums.IsAlbum(s.Sources[0])
                              && plugin.Albums.CountFor(s.Sources[0]) > 1);
            if (rotates)
            {
                ImGui.Spacing();
                BeginTwoCol("##rot_media", halfW, gap);
                ImGui.TextColored(Neon.Dim, "Interval (s)");
                var dwell = s.DwellSeconds;
                ImGui.SetNextItemWidth(halfW);
                if (ImGui.DragFloat("##dwell", ref dwell, 0.5f, 1f, 600f, "%.1f"))
                {
                    s.DwellSeconds = Math.Clamp(dwell, 1f, 600f);
                    dirty = true;
                }

                NextTwoCol(halfW, gap);
                ImGui.TextColored(Neon.Dim, "Transition");
                var change = (int)s.Change;
                ImGui.SetNextItemWidth(halfW);
                if (ImGui.Combo("##change", ref change, ChangeLabels, ChangeLabels.Length))
                {
                    s.Change = (ScreenPlacement.Transition)change;
                    dirty = true;
                }
                EndTwoCol();

                if (s.Change != ScreenPlacement.Transition.Cut)
                {
                    var fade = s.ChangeSeconds;
                    ImGui.SetNextItemWidth(controlW);
                    if (Chrome.SliderFloat("Duration (s)", ref fade, 0.1f, 5f, "%.1f"))
                    {
                        s.ChangeSeconds = fade;
                        dirty = true;
                    }
                }
            }

            if (s.Kind == ScreenPlacement.EmitterKind.Info)
            {
                ImGui.Spacing();
                var glowPct = Math.Clamp(s.NeonGlow * 100f, 0f, 100f);
                ImGui.SetNextItemWidth(controlW);
                if (Chrome.SliderFloat("Neon Glow##info_glow", ref glowPct, 0f, 100f, "%.0f%%"))
                {
                    s.NeonGlow = Math.Clamp(glowPct / 100f, 0f, 1f);
                    dirty = true;
                }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("Soft colored bloom halo around bright strokes (great for transparent neon PNGs). Works with or without Ambient Bounce.");
            }

            if (s.Kind is ScreenPlacement.EmitterKind.Video or ScreenPlacement.EmitterKind.Info)
            {
                ImGui.Spacing();
                var amb = s.AmbientLight;
                var ambY = ImGui.GetCursorPosY();
                if (Chrome.Toggle("##amb_tog", ref amb)) { s.AmbientLight = amb; dirty = true; }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(s.Kind == ScreenPlacement.EmitterKind.Info
                        ? "Cast a soft forward glow (best for backlit panels). Off = matte poster that receives dynamic room lighting."
                        : "Cast a real-time light in front of this screen matched to the video's colors");
                ImGui.SameLine(0f, 6f * scale);
                ImGui.SetCursorPosY(ambY + textOffsetY);
                ImGui.TextUnformatted("Ambient Bounce");

                if (s.AmbientLight)
                {
                    ImGui.Spacing();
                    BeginTwoCol("##amb_sliders", halfW, gap);
                    ImGui.TextColored(Neon.Dim, "Intensity");
                    var ambInt = s.LightIntensity;
                    ImGui.SetNextItemWidth(halfW);
                    if (Chrome.SliderFloat("##amb_int", ref ambInt, 0.1f, 6.0f, "%.2f"))
                    {
                        s.LightIntensity = ambInt;
                        dirty = true;
                    }

                    NextTwoCol(halfW, gap);
                    ImGui.TextColored(Neon.Dim, "Radius (m)");
                    var ambRng = s.LightRange;
                    ImGui.SetNextItemWidth(halfW);
                    if (Chrome.SliderFloat("##amb_rng", ref ambRng, 2.0f, 25.0f, "%.1f"))
                    {
                        s.LightRange = ambRng;
                        dirty = true;
                    }
                    EndTwoCol();

                    var ambOff = s.LightOffset;
                    ImGui.SetNextItemWidth(controlW);
                    if (Chrome.SliderFloat("Front Offset (m)##amb_off", ref ambOff, 0.1f, 4.0f, "%.2f"))
                    {
                        s.LightOffset = ambOff;
                        dirty = true;
                    }
                }
            }

            Chrome.EndCard();
        }

        if (s.Kind is not (ScreenPlacement.EmitterKind.PropSwap or ScreenPlacement.EmitterKind.SkySwap))
        {
        Chrome.BeginCard();
        Chrome.SectionLabel(s.Kind is ScreenPlacement.EmitterKind.Music or ScreenPlacement.EmitterKind.HouseLight
            ? "Placement"
            : "Placement & Size");

        var gizmoRowY = ImGui.GetCursorPosY();
        var gizmoOn = gizmo.Enabled;
        if (Chrome.Toggle("##gizmo", ref gizmoOn))
        {
            gizmo.Enabled = gizmoOn;
            if (!gizmoOn) gizmo.Reset();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Toggle 3D viewport gizmo");
        ImGui.SameLine(0f, 6f * scale);
        ImGui.SetCursorPosY(gizmoRowY + textOffsetY);
        ImGui.TextUnformatted("Gizmo");

        var btnH = MathF.Max(frameH, ImGui.GetTextLineHeight() + 12f * scale);
        var btnPadY = MathF.Max(0f, (btnH - toggleLine) * 0.5f);
        ImGui.SameLine(0f, 10f * scale);
        ImGui.SetCursorPosY(gizmoRowY - btnPadY);
        if (Chrome.NeonButton("Move##gmove", Neon.Accent, primary: !gizmo.RotateMode))
            gizmo.RotateMode = false;

        ImGui.SameLine(0f, 4f * scale);
        if (Chrome.NeonButton("Rotate##grot", Neon.Accent, primary: gizmo.RotateMode))
            gizmo.RotateMode = true;

        ImGui.SameLine(0f, 4f * scale);
        if (Chrome.NeonButton(gizmo.LocalSpace ? "Local##gspace" : "World##gspace", Neon.Accent))
            gizmo.LocalSpace = !gizmo.LocalSpace;
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Toggle World / Local gizmo orientation");

        ImGui.SameLine(0f, 4f * scale);
        if (Chrome.NeonButton("Snap##gsnap", Neon.Accent, primary: gizmo.Snap))
            gizmo.Snap = !gizmo.Snap;
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Snap gizmo movement (0.1 m) and rotation (5 deg)");

        var alignX = 0f;
        var snap90W = ImGui.CalcTextSize("Snap 90 deg").X + 24f * scale;
        if (Chrome.NeonButton("Snap 90 deg##gsnap90", Neon.Accent))
        {
            s.SnapYawTo90();
            dirty = true;
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Snap yaw to the nearest 90-degree wall angle");
        alignX += snap90W + gap;

        var faceW = ImGui.CalcTextSize("Face Me").X + 24f * scale;
        if (alignX + faceW <= innerW) ImGui.SameLine(0f, gap);
        else alignX = 0f;
        if (Chrome.NeonButton("Face Me##gface", Neon.Accent))
        {
            var player = Plugin.Objects.LocalPlayer;
            if (player is not null)
            {
                s.FaceToward(player.Position);
                dirty = true;
            }
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Turn device to face your character");
        alignX += faceW + gap;

        if (s.Kind == ScreenPlacement.EmitterKind.HouseLight && s.LightShape != ScreenPlacement.HouseLightShape.Point)
        {
            var downW = ImGui.CalcTextSize("Point Down").X + 24f * scale;
            if (alignX + downW <= innerW) ImGui.SameLine(0f, gap);
            else alignX = 0f;
            if (Chrome.NeonButton("Point Down##hl_down", Neon.Accent))
            {
                s.RotationDegrees = new Vector3(90f, s.RotationDegrees.Y, 0f);
                dirty = true;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Aim straight down (ceiling light)");
            alignX += downW + gap;

            var aimW = ImGui.CalcTextSize("Aim at Me").X + 24f * scale;
            if (alignX + aimW <= innerW) ImGui.SameLine(0f, gap);
            if (Chrome.NeonButton("Aim at Me##hl_aim", Neon.Accent))
            {
                var player = Plugin.Objects.LocalPlayer;
                if (player is not null)
                {
                    s.AimToward(player.Position + new Vector3(0f, 1.0f, 0f));
                    dirty = true;
                }
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Aim beam directly at your character's current position");
        }

        if (s.Kind == ScreenPlacement.EmitterKind.Dampener)
        {
            ImGui.Spacing();
            ImGui.TextColored(Neon.Dim, "Zone Size (m)");
            var thirdW = MathF.Max(60f, (innerW - gap * 2f) / 3f);

            var dw = s.Width;
            ImGui.SetNextItemWidth(thirdW);
            if (ImGui.DragFloat("##dzw", ref dw, 0.05f, 0.5f, 40f, "W %.2f"))
            {
                s.Width = Math.Clamp(dw, 0.5f, 40f);
                dirty = true;
            }

            ImGui.SameLine(0f, gap);
            var dh = s.Height;
            ImGui.SetNextItemWidth(thirdW);
            if (ImGui.DragFloat("##dzh", ref dh, 0.05f, 0.5f, 40f, "H %.2f"))
            {
                s.Height = Math.Clamp(dh, 0.5f, 40f);
                dirty = true;
            }

            ImGui.SameLine(0f, gap);
            var dd = s.Depth;
            ImGui.SetNextItemWidth(thirdW);
            if (ImGui.DragFloat("##dzd", ref dd, 0.05f, 0.5f, 40f, "D %.2f"))
            {
                s.Depth = Math.Clamp(dd, 0.5f, 40f);
                dirty = true;
            }
        }
        else if (s.Kind is ScreenPlacement.EmitterKind.GlassPane or ScreenPlacement.EmitterKind.Whiteboard)
        {
            ImGui.Spacing();
            BeginTwoCol("##glass_wh", halfW, gap);
            ImGui.TextColored(Neon.Dim, "Width (m)");
            var gw = s.Width;
            ImGui.SetNextItemWidth(halfW);
            if (ImGui.DragFloat("##glw", ref gw, 0.02f, 0.1f, 30f, "%.2f"))
            {
                s.Width = Math.Clamp(gw, 0.1f, 30f);
                dirty = true;
            }

            NextTwoCol(halfW, gap);
            ImGui.TextColored(Neon.Dim, "Height (m)");
            var gh = s.Height;
            ImGui.SetNextItemWidth(halfW);
            if (ImGui.DragFloat("##glh", ref gh, 0.02f, 0.1f, 30f, "%.2f"))
            {
                s.Height = Math.Clamp(gh, 0.1f, 30f);
                dirty = true;
            }
            EndTwoCol();
        }
        else if (s.Kind is ScreenPlacement.EmitterKind.Video or ScreenPlacement.EmitterKind.Info)
        {
            ImGui.Spacing();
            if (s.FitToImage)
            {
                ImGui.TextColored(Neon.Dim, "Size (m)");
                var w = s.Width;
                ImGui.SetNextItemWidth(halfW);
                if (ImGui.DragFloat("##sw_fit", ref w, 0.02f, 0.2f, 30f, "W %.2f"))
                {
                    w = Math.Clamp(w, 0.2f, 30f);
                    var ratio = s.Height / MathF.Max(s.Width, 0.0001f);
                    s.Height = Math.Clamp(w * ratio, 0.2f, 30f);
                    s.Width = w;
                    dirty = true;
                }
                ImGui.SameLine(0f, gap);
                ImGui.AlignTextToFramePadding();
                ImGui.TextColored(Neon.Dim, $"{plugin.HeightOf(s):0.00} m  ({s.DescribeAspect(plugin.AspectOf(s))})");

                var smartSize = s.FitToImage;
                var smartRowY = ImGui.GetCursorPosY();
                if (Chrome.Toggle("##smartsize", ref smartSize)) { s.FitToImage = smartSize; dirty = true; }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("This will change sizes based on what is being displayed.");
                ImGui.SameLine(0f, 6f * scale);
                ImGui.SetCursorPosY(smartRowY + textOffsetY);
                ImGui.TextUnformatted("Smart Size");
                ImGui.TextColored(Neon.Amber, "This will change sizes based on what is being displayed.");
            }
            else
            {
                BeginTwoCol("##size_wh", halfW, gap);
                ImGui.TextColored(Neon.Dim, "Width (m)");
                var w = s.Width;
                ImGui.SetNextItemWidth(halfW);
                if (ImGui.DragFloat("##sw", ref w, 0.02f, 0.2f, 30f, "%.2f"))
                {
                    w = Math.Clamp(w, 0.2f, 30f);
                    var ratio = s.Height / MathF.Max(s.Width, 0.0001f);
                    s.Height = Math.Clamp(w * ratio, 0.2f, 30f);
                    s.Width = w;
                    dirty = true;
                }

                NextTwoCol(halfW, gap);
                ImGui.TextColored(Neon.Dim, "Height (m)");
                var h = s.Height;
                ImGui.SetNextItemWidth(halfW);
                if (ImGui.DragFloat("##sh", ref h, 0.02f, 0.2f, 30f, "%.2f"))
                {
                    s.Height = Math.Clamp(h, 0.2f, 30f);
                    dirty = true;
                }
                EndTwoCol();

                var aspectW = MathF.Max(110f, innerW * 0.58f);
                var szRowY = ImGui.GetCursorPosY();
                ImGui.SetNextItemWidth(aspectW);
                if (ImGui.BeginCombo("##auto_aspect", s.DescribeAspect(0f)))
                {
                    foreach (var (shapeName, pw, ph) in ScreenPlacement.AspectPresets)
                    {
                        if (!ImGui.Selectable(shapeName)) continue;
                        s.Height = s.Width * ph / pw;
                        dirty = true;
                    }
                    ImGui.EndCombo();
                }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("Automatically size this screen to a common display aspect ratio.");

                ImGui.SameLine(0f, 10f * scale);
                ImGui.SetCursorPosY(szRowY + MathF.Max(0f, (frameH - toggleLine) * 0.5f));
                var smartSize = s.FitToImage;
                if (Chrome.Toggle("##smartsize", ref smartSize)) { s.FitToImage = smartSize; dirty = true; }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("This will change sizes based on what is being displayed.");
                ImGui.SameLine(0f, 6f * scale);
                ImGui.SetCursorPosY(szRowY + MathF.Max(0f, (frameH - ImGui.GetTextLineHeight()) * 0.5f));
                ImGui.TextUnformatted("Smart Size");
            }
        }

        ImGui.Spacing();
        ImGui.TextColored(Neon.Dim, "Position");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Adjust step size for fine or coarse +/- nudging (hold Shift to force 0.01 m)");
        ImGui.SameLine(0f, 8f * scale);
        var stepSliderW = MathF.Min(110f * scale, MathF.Max(70f, innerW * 0.30f));
        ImGui.SetNextItemWidth(stepSliderW);
        Chrome.SliderFloat("##pstep", ref posStep, 0.01f, 1.00f, "%.2f m");
        posStep = Math.Clamp(posStep, 0.01f, 1.00f);
        for (var i = 0; i < PosStepPresets.Length; i++)
        {
            var pv = PosStepPresets[i];
            var pLbl = pv.ToString("0.00");
            ImGui.SameLine(0f, 4f * scale);
            var isAct = MathF.Abs(posStep - pv) < 0.001f;
            if (Chrome.NeonButton($"{pLbl}##psp_{i}", Neon.Accent, primary: isAct))
                posStep = pv;
        }

        var shift = ImGui.GetIO().KeyShift;
        var effPosStep = shift ? MathF.Min(posStep, 0.01f) : posStep;
        var posDragSpeed = MathF.Max(0.005f, effPosStep * 0.25f);

        var p = s.Position;
        if (AxisRow("px", "X", p.X, effPosStep, posDragSpeed, out var nx)) { s.Position = p with { X = nx }; dirty = true; }
        p = s.Position;
        if (AxisRow("py", "Y", p.Y, effPosStep, posDragSpeed, out var ny)) { s.Position = p with { Y = ny }; dirty = true; }
        p = s.Position;
        if (AxisRow("pz", "Z", p.Z, effPosStep, posDragSpeed, out var nz)) { s.Position = p with { Z = nz }; dirty = true; }

        ImGui.Spacing();
        ImGui.TextColored(Neon.Dim, "Rotation");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Adjust step size for fine or coarse +/- nudging (hold Shift to force 0.25 deg)");
        ImGui.SameLine(0f, 8f * scale);
        ImGui.SetNextItemWidth(stepSliderW);
        Chrome.SliderFloat("##rstep", ref rotStep, 0.5f, 45f, "%.1f deg");
        rotStep = Math.Clamp(rotStep, 0.5f, 45f);
        for (var i = 0; i < RotStepPresets.Length; i++)
        {
            var rv = RotStepPresets[i];
            var rLbl = rv.ToString("0");
            ImGui.SameLine(0f, 4f * scale);
            var isAct = MathF.Abs(rotStep - rv) < 0.05f;
            if (Chrome.NeonButton($"{rLbl}##rsp_{i}", Neon.Accent, primary: isAct))
                rotStep = rv;
        }

        var effRotStep = shift ? MathF.Min(rotStep, 0.25f) : rotStep;
        var rotDragSpeed = MathF.Max(0.05f, effRotStep * 0.20f);

        var r = s.RotationDegrees;
        if (AxisRow("ry", "Yaw", r.Y, effRotStep, rotDragSpeed, out var nyaw))
        {
            s.RotationDegrees = r with { Y = nyaw };
            dirty = true;
        }
        r = s.RotationDegrees;
        if (AxisRow("rx", "Pitch", r.X, effRotStep, rotDragSpeed, out var npitch))
        {
            s.RotationDegrees = r with { X = Math.Clamp(npitch, -90f, 90f) };
            dirty = true;
        }
        r = s.RotationDegrees;
        if (AxisRow("rz", "Roll", r.Z, effRotStep, rotDragSpeed, out var nroll))
        {
            s.RotationDegrees = r with { Z = nroll };
            dirty = true;
        }

        Chrome.EndCard();
        }

        if (s.Kind == ScreenPlacement.EmitterKind.Video)
        {
            Chrome.BeginCard();
            Chrome.SectionLabel("Telestrator (TV Drawing)");
            var perms = new[] { "Off", "Editors Only", "Everyone" };
            var permIdx = (int)s.DrawMode;
            ImGui.SetNextItemWidth(controlW);
            if (ImGui.Combo("Default Drawing##tv_dperm", ref permIdx, perms, perms.Length))
            {
                s.DrawMode = (ScreenPlacement.DrawPermission)Math.Clamp(permIdx, 0, 2);
                plugin.Cast.SetDrawMode(s.BoardStateKey(), s.DrawMode);
                dirty = true;
            }
            var clearOnTrack = s.ClearDrawingOnTrackChange;
            if (ImGui.Checkbox("Clear drawings when video changes##tv_dclr", ref clearOnTrack))
            {
                s.ClearDrawingOnTrackChange = clearOnTrack;
                dirty = true;
            }

            var tvRange = s.EffectiveEngageRange();
            ImGui.SetNextItemWidth(controlW);
            if (ImGui.SliderFloat("Engage Range##tv_er", ref tvRange, 0f, 15f, tvRange < 0.05f ? "Unlimited" : "%.1f y"))
            {
                s.EngageRange = tvRange < 0.25f ? 0f : MathF.Round(tvRange, 1);
                dirty = true;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Max distance from your character to hold-click onto the TV (0 = unlimited; Remote Pen always works from anywhere).");

            Chrome.EndCard();
        }

        if (s.Kind is ScreenPlacement.EmitterKind.Video or ScreenPlacement.EmitterKind.Info or ScreenPlacement.EmitterKind.Whiteboard)
        {
            Chrome.BeginCard();
            Chrome.SectionLabel("Focus Camera");
            ImGui.TextColored(
                s.HasFocusCameraPreset ? Neon.Green : Neon.Dim,
                s.HasFocusCameraPreset ? "Custom angle saved" : "Auto (straight-on)");

            if (Chrome.NeonButton("Save Current Camera##fc_save", Neon.Accent))
            {
                if (FocusCamera.TryCaptureCurrentCamera(out var cPos, out var cLook))
                {
                    s.HasFocusCameraPreset = true;
                    s.FocusCameraPos = cPos;
                    s.FocusCameraLookAt = cLook;
                    dirty = true;
                }
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Position your camera where you want viewers to look from, then click Save.");

            ImGui.SameLine(0f, 6f * scale);
            if (Chrome.NeonButton("Preview##fc_prev", Neon.Green))
                plugin.Focus.TryFocus(s, plugin.Game.GetLocation(), Plugin.ClientState.TerritoryType, plugin.Game.GetCamera(), out _);

            if (s.HasFocusCameraPreset)
            {
                ImGui.SameLine(0f, 6f * scale);
                if (Chrome.NeonButton("Reset Auto##fc_rst", Neon.Amber))
                {
                    s.HasFocusCameraPreset = false;
                    s.FocusCameraPos = Vector3.Zero;
                    s.FocusCameraLookAt = Vector3.Zero;
                    dirty = true;
                }
            }
            Chrome.EndCard();
        }

        if (s.Kind is ScreenPlacement.EmitterKind.Video
                or ScreenPlacement.EmitterKind.Music
                or ScreenPlacement.EmitterKind.Info)
        {
            Chrome.BeginCard();
            var chSummary = s.Kind switch
            {
                ScreenPlacement.EmitterKind.Video =>
                    $"Channel & Playback  ({DisplayChannel(s.Channel)} · {FitLabels[(int)s.Fit]})  {(showChannelAdvanced ? "v" : ">")}##ch_adv",
                ScreenPlacement.EmitterKind.Music =>
                    $"Channel & Audio  ({DisplayChannel(s.Channel)}{(s.BoostChannel.Length > 0 ? $" · Boost: {s.BoostChannel}" : string.Empty)})  {(showChannelAdvanced ? "v" : ">")}##ch_adv",
                _ =>
                    $"Display Fit  ({FitLabels[(int)s.Fit]})  {(showChannelAdvanced ? "v" : ">")}##ch_adv",
            };
            if (Chrome.NeonButton(chSummary, Neon.Accent, width: innerW))
                showChannelAdvanced = !showChannelAdvanced;

            if (showChannelAdvanced)
            {
                ImGui.Spacing();
                if (s.Kind is ScreenPlacement.EmitterKind.Video or ScreenPlacement.EmitterKind.Music)
                {
                    var chan = s.Channel;
                    ImGui.SetNextItemWidth(controlW);
                    if (ImGui.InputTextWithHint("Channel", "Main", ref chan, 32))
                    {
                        var norm = ScreenPlacement.NormaliseChannel(chan);
                        if (!string.Equals(norm, s.Channel, StringComparison.Ordinal))
                        {
                            s.Channel = norm;
                            dirty = true;
                        }
                    }
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip("Devices sharing a channel play together (leave blank for Main)");
                    DrawChannelPresetChips(s, scale, ref dirty);
                    ImGui.Spacing();
                }

                if (s.Kind == ScreenPlacement.EmitterKind.Video)
                {
                    var idleIdx = Math.Clamp((int)s.IdleMode, 0, IdleModeLabels.Length - 1);
                    ImGui.SetNextItemWidth(controlW);
                    if (ImGui.Combo("Idle Screen", ref idleIdx, IdleModeLabels, IdleModeLabels.Length))
                    {
                        s.IdleMode = (ScreenPlacement.IdleScreenMode)idleIdx;
                        dirty = true;
                    }
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip("What this screen displays when powered on with nothing playing");

                    var autoOff = s.IdleAutoOff;
                    if (ImGui.Checkbox("Auto-off when idle (1h)", ref autoOff))
                    {
                        s.IdleAutoOff = autoOff;
                        dirty = true;
                    }
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip("Automatically switch this TV off after 1 hour with nothing playing");
                }
                else if (s.Kind == ScreenPlacement.EmitterKind.Music)
                {
                    var boost = s.BoostChannel;
                    ImGui.SetNextItemWidth(controlW);
                    if (ImGui.InputTextWithHint("Boost Channel", "Off (radio only)", ref boost, 32))
                    {
                        var normBoost = ScreenPlacement.NormaliseChannel(boost);
                        if (!string.Equals(normBoost, s.BoostChannel, StringComparison.Ordinal))
                        {
                            s.BoostChannel = normBoost;
                            dirty = true;
                        }
                    }
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip("Mirror audio from a Video channel (e.g. movie or main) with zero echo whenever it plays; returns to this speaker's own playlist when idle.");

                    boostPresetScratch.Clear();
                    if (isSharedDraft)
                    {
                        for (var i = 0; i < draftScreens.Count; i++)
                        {
                            var d = draftScreens[i];
                            if (d.Kind != ScreenPlacement.EmitterKind.Video) continue;
                            var ch = ScreenPlacement.NormaliseChannel(d.Channel);
                            var token = ch.Length == 0 ? "main" : ch;
                            if (!boostPresetScratch.Contains(token)) boostPresetScratch.Add(token);
                        }
                    }
                    else if (plugin.Game.GetLocation() is { } hereLoc)
                    {
                        foreach (var d in plugin.DevicesHere(hereLoc))
                        {
                            if (d.Kind != ScreenPlacement.EmitterKind.Video) continue;
                            var ch = ScreenPlacement.NormaliseChannel(d.Channel);
                            var token = ch.Length == 0 ? "main" : ch;
                            if (!boostPresetScratch.Contains(token)) boostPresetScratch.Add(token);
                        }
                    }

                    var offActive = s.BoostChannel.Length == 0;
                    if (Chrome.NeonButton("Off##boost_off", Neon.Accent, primary: offActive) && !offActive)
                    {
                        s.BoostChannel = string.Empty;
                        dirty = true;
                    }
                    for (var bi = 0; bi < boostPresetScratch.Count; bi++)
                    {
                        var token = boostPresetScratch[bi];
                        var label = string.Equals(token, "main", StringComparison.Ordinal) ? "Main" : token;
                        var isCur = string.Equals(s.BoostChannel, token, StringComparison.Ordinal);
                        ImGui.SameLine(0f, gap);
                        if (Chrome.NeonButton($"{label}##boost_{bi}", Neon.Accent, primary: isCur) && !isCur)
                        {
                            s.BoostChannel = token;
                            dirty = true;
                        }
                    }

                    if (s.BoostActive)
                    {
                        var activeName = string.Equals(s.BoostChannel, "main", StringComparison.Ordinal) ? "Main" : s.BoostChannel;
                        ImGui.TextColored(Neon.Green, $"Boosting {activeName} audio");
                    }
                    ImGui.Spacing();
                }

                if (s.Kind is ScreenPlacement.EmitterKind.Video or ScreenPlacement.EmitterKind.Info && !s.FitToImage)
                {
                    var fitting = (int)s.Fit;
                    ImGui.SetNextItemWidth(controlW);
                    if (ImGui.Combo("Fit Mode", ref fitting, FitLabels, FitLabels.Length))
                    {
                        s.Fit = (ScreenPlacement.Fitting)fitting;
                        dirty = true;
                    }
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip("How mismatched media fits inside this fixed screen (Letterbox adds black bars).");
                }

                if (s.Kind is ScreenPlacement.EmitterKind.Video or ScreenPlacement.EmitterKind.Music)
                {
                    var pGroup = s.PriorityGroup;
                    ImGui.SetNextItemWidth(controlW);
                    if (ImGui.InputTextWithHint("Priority Group", "None", ref pGroup, 32))
                    {
                        var normPg = ScreenPlacement.NormaliseChannel(pGroup);
                        if (!string.Equals(normPg, s.PriorityGroup, StringComparison.Ordinal))
                        {
                            s.PriorityGroup = normPg;
                            dirty = true;
                        }
                    }
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip("Higher priority active devices in the same group automatically fade out lower tiers");

                    if (s.PriorityGroup.Length > 0)
                    {
                        var tierIdx = Math.Clamp(s.Priority + 1, 0, PriorityLabels.Length - 1);
                        ImGui.SetNextItemWidth(controlW);
                        if (ImGui.Combo("Priority Tier", ref tierIdx, PriorityLabels, PriorityLabels.Length))
                        {
                            s.Priority = tierIdx - 1;
                            dirty = true;
                        }
                    }
                }
            }
            Chrome.EndCard();
        }

        if (s.Kind is ScreenPlacement.EmitterKind.Video or ScreenPlacement.EmitterKind.Info)
        {
            Chrome.BeginCard();
            var surface = MatchSurface(s);
            var surfaceLabel = surface >= 0 ? SurfacePresets[surface].Name : "Custom";

            if (Chrome.NeonButton(
                    $"Appearance  ({surfaceLabel})  {(showAppearance ? "v" : ">")}##app_hdr",
                    Neon.Accent, width: innerW))
                showAppearance = !showAppearance;

            if (showAppearance)
            {
                ImGui.Spacing();

                ImGui.SetNextItemWidth(controlW);
                if (ImGui.BeginCombo("Surface", surfaceLabel))
                {
                    for (var i = 0; i < SurfacePresets.Length; i++)
                    {
                        if (!ImGui.Selectable(SurfacePresets[i].Name, i == surface)) continue;

                        var preset = SurfacePresets[i];
                        s.Brightness = preset.Brightness;
                        s.Contrast = preset.Contrast;
                        s.Saturation = preset.Saturation;
                        s.Tint = preset.Tint;
                        if (s.Kind == ScreenPlacement.EmitterKind.Info)
                            s.AmbientLight = i == 0;
                        dirty = true;
                    }
                    ImGui.EndCombo();
                }

                ImGui.Spacing();
                BeginTwoCol("##app_bo", halfW, gap);
                ImGui.TextColored(Neon.Dim, "Brightness");
                var brightness = s.Brightness;
                ImGui.SetNextItemWidth(halfW);
                if (Chrome.SliderFloat("##app_bri", ref brightness, 0.05f, 2f, "%.2f"))
                {
                    s.Brightness = brightness;
                    dirty = true;
                }

                NextTwoCol(halfW, gap);
                ImGui.TextColored(Neon.Dim, "Opacity");
                var opacity = s.Opacity;
                ImGui.SetNextItemWidth(halfW);
                if (Chrome.SliderFloat("##app_opa", ref opacity, 0f, 1f, "%.2f"))
                {
                    s.Opacity = opacity;
                    dirty = true;
                }
                EndTwoCol();

                ImGui.Spacing();
                BeginTwoCol("##app_cs", halfW, gap);
                ImGui.TextColored(Neon.Dim, "Contrast");
                var contrast = s.Contrast;
                ImGui.SetNextItemWidth(halfW);
                if (Chrome.SliderFloat("##app_con", ref contrast, 0f, 2f, "%.2f"))
                {
                    s.Contrast = contrast;
                    dirty = true;
                }

                NextTwoCol(halfW, gap);
                ImGui.TextColored(Neon.Dim, "Saturation");
                var saturation = s.Saturation;
                ImGui.SetNextItemWidth(halfW);
                if (Chrome.SliderFloat("##app_sat", ref saturation, 0f, 2f, "%.2f"))
                {
                    s.Saturation = saturation;
                    dirty = true;
                }
                EndTwoCol();

                ImGui.Spacing();
                var thickness = s.Thickness;
                ImGui.SetNextItemWidth(controlW);
                if (Chrome.SliderFloat("Thickness", ref thickness, 0f, 0.30f, "%.3f m"))
                {
                    s.Thickness = thickness;
                    dirty = true;
                }

                if (s.Thickness > 0.0005f)
                {
                    if (s.Kind == ScreenPlacement.EmitterKind.Info)
                    {
                        var styleIdx = (int)s.EdgeStyle;
                        ImGui.SetNextItemWidth(controlW);
                        if (ImGui.Combo("Depth Style", ref styleIdx, "Canvas Box\0Cutout Extrude\0Neon Tubes\0"))
                        {
                            s.EdgeStyle = (ScreenPlacement.ThicknessStyle)styleIdx;
                            dirty = true;
                        }
                        if (ImGui.IsItemHovered())
                            ImGui.SetTooltip(
                                "Canvas Box: solid rectangular frame around the panel.\n"
                                + "Cutout Extrude: extrudes opaque pixels, ignoring transparency.\n"
                                + "Neon Tubes: floats rounded glowing glass tubes off the wall (best with bar-free transparent neon PNGs).");

                        if (s.EdgeStyle != ScreenPlacement.ThicknessStyle.Box)
                        {
                            var mountIdx = (int)s.Mount;
                            ImGui.SetNextItemWidth(controlW);
                            if (ImGui.Combo("Mount", ref mountIdx, "None\0Metal Rails\0Acrylic Sheet\0"))
                            {
                                var prevMount = s.Mount;
                                s.Mount = (ScreenPlacement.MountStyle)mountIdx;
                                if (s.Mount == ScreenPlacement.MountStyle.AcrylicSheet
                                    && MathF.Abs(s.MountWidth - 0.85f) < 0.005f
                                    && MathF.Abs(s.MountHeight - 0.85f) < 0.005f)
                                {
                                    s.MountWidth = 1.05f;
                                    s.MountHeight = 1.05f;
                                }
                                else if (s.Mount == ScreenPlacement.MountStyle.MetalRails)
                                {
                                    if (MathF.Abs(s.MountWidth - 1.05f) < 0.005f
                                        && MathF.Abs(s.MountHeight - 1.05f) < 0.005f)
                                    {
                                        s.MountWidth = 0.85f;
                                        s.MountHeight = 0.85f;
                                    }
                                    if (prevMount == ScreenPlacement.MountStyle.None
                                        && s.Height > s.Width * 1.1f
                                        && MathF.Abs(s.MountAngle) < 0.1f)
                                    {
                                        s.MountAngle = 90f;
                                    }
                                }
                                dirty = true;
                            }
                            if (ImGui.IsItemHovered())
                                ImGui.SetTooltip(
                                    "None: floating tubes/cutout only.\n"
                                    + "Metal Rails: tunable welded steel ladder + 4 wall standoffs behind the sign.\n"
                                    + "Acrylic Sheet: auto-fitted clear plexiglass backing + 4 metallic corner bolts.");

                            if (s.Mount != ScreenPlacement.MountStyle.None)
                            {
                                BeginTwoCol("##mnt_sz", halfW, gap);
                                ImGui.TextColored(Neon.Dim, "Mount Width");
                                var mwPct = s.MountWidth * 100f;
                                ImGui.SetNextItemWidth(halfW);
                                if (Chrome.SliderFloat("##mnt_w", ref mwPct, 15f, 115f, "%.0f%%"))
                                {
                                    s.MountWidth = Math.Clamp(mwPct / 100f, 0.15f, 1.15f);
                                    dirty = true;
                                }

                                NextTwoCol(halfW, gap);
                                ImGui.TextColored(Neon.Dim, "Mount Height");
                                var mhPct = s.MountHeight * 100f;
                                ImGui.SetNextItemWidth(halfW);
                                if (Chrome.SliderFloat("##mnt_h", ref mhPct, 15f, 115f, "%.0f%%"))
                                {
                                    s.MountHeight = Math.Clamp(mhPct / 100f, 0.15f, 1.15f);
                                    dirty = true;
                                }
                                EndTwoCol();

                                var mStandoff = s.MountStandoff;
                                ImGui.SetNextItemWidth(controlW);
                                if (Chrome.SliderFloat("Wall Standoff##mnt_standoff", ref mStandoff, 0f, 0.30f, "%.3f m"))
                                {
                                    s.MountStandoff = Math.Clamp(mStandoff, 0f, 0.30f);
                                    dirty = true;
                                }
                                if (ImGui.IsItemHovered())
                                    ImGui.SetTooltip("Extra length for the 4 wall standoff posts behind the sign without thickening the tubes.");

                                if (s.Mount == ScreenPlacement.MountStyle.MetalRails)
                                {
                                    BeginTwoCol("##mnt_rails", halfW, gap);
                                    ImGui.TextColored(Neon.Dim, "Angle");
                                    var flipBtnW = ImGui.CalcTextSize("90 deg").X + 20f * scale;
                                    var mAng = s.MountAngle;
                                    ImGui.SetNextItemWidth(MathF.Max(40f * scale, halfW - flipBtnW - 4f * scale));
                                    if (Chrome.SliderFloat("##mnt_ang", ref mAng, -90f, 90f, "%.0f deg"))
                                    {
                                        s.MountAngle = Math.Clamp(mAng, -90f, 90f);
                                        dirty = true;
                                    }
                                    ImGui.SameLine(0f, 4f * scale);
                                    if (Chrome.NeonButton("90 deg##mnt_flip", Neon.Accent))
                                    {
                                        var next = s.MountAngle + 90f;
                                        if (next > 90f) next -= 180f;
                                        if (MathF.Abs(next + 90f) < 0.01f) next = 90f;
                                        s.MountAngle = next;
                                        dirty = true;
                                    }
                                    if (ImGui.IsItemHovered())
                                        ImGui.SetTooltip("Rotate rails 90 degrees");

                                    NextTwoCol(halfW, gap);
                                    ImGui.TextColored(Neon.Dim, "Rungs");
                                    var mRungs = s.MountRungs;
                                    ImGui.SetNextItemWidth(halfW);
                                    if (Chrome.SliderInt("##mnt_rungs", ref mRungs, 0, 6))
                                    {
                                        s.MountRungs = Math.Clamp(mRungs, 0, 6);
                                        dirty = true;
                                    }
                                    EndTwoCol();
                                }
                            }
                        }
                    }

                    if (s.Kind != ScreenPlacement.EmitterKind.Info || s.EdgeStyle == ScreenPlacement.ThicknessStyle.Box)
                    {
                        var edgeColour = s.EdgeColour;
                        ImGui.SetNextItemWidth(controlW);
                        if (ImGui.ColorEdit3("Edge Colour", ref edgeColour))
                        {
                            s.EdgeColour = edgeColour;
                            dirty = true;
                        }
                    }
                }

                if (s.Kind == ScreenPlacement.EmitterKind.Video
                    || (s.Kind == ScreenPlacement.EmitterKind.Info && (s.Thickness <= 0.0005f || s.EdgeStyle == ScreenPlacement.ThicknessStyle.Box)))
                {
                    var appCurve = s.CurveDegrees;
                    var appCurveFmt = MathF.Abs(appCurve) < 0.5f ? "Flat" : (appCurve > 0f ? "+%.0f deg" : "%.0f deg");
                    ImGui.SetNextItemWidth(controlW);
                    if (Chrome.SliderFloat("Curve##app_curve", ref appCurve, -180f, 180f, appCurveFmt))
                    {
                        s.CurveDegrees = MathF.Abs(appCurve) < 0.5f ? 0f : Math.Clamp(appCurve, -180f, 180f);
                        dirty = true;
                    }
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip("Bend horizontally into a cylinder (-180 to +180 deg). Positive curves edges toward the viewer (curved TV or wrap-around window backdrop); negative curves away.");
                }

                if (s.Kind is ScreenPlacement.EmitterKind.Video or ScreenPlacement.EmitterKind.Info)
                {
                    ImGui.Spacing();
                    DrawCollisionToggle(s, "##app_coll", scale, ref dirty);
                    if (s.Kind == ScreenPlacement.EmitterKind.Info)
                        DrawDoorSection(s, "app", halfW, controlW, gap, scale, ref dirty);
                }

                var tint = s.Tint;
                ImGui.SetNextItemWidth(controlW);
                if (ImGui.ColorEdit3("Tint", ref tint))
                {
                    s.Tint = tint;
                    dirty = true;
                }

                var edge = s.EdgeSoftness;
                ImGui.SetNextItemWidth(controlW);
                if (Chrome.SliderFloat("Edge Feather", ref edge, 0f, 0.5f, "%.2f"))
                {
                    s.EdgeSoftness = edge;
                    dirty = true;
                }

                if (Chrome.NeonButton("Reset##app_rst", Neon.Dim))
                {
                    s.Brightness = s.Contrast = s.Saturation = 1f;
                    s.Tint = Vector3.One;
                    s.EdgeSoftness = 0f;
                    dirty = true;
                }
            }

            Chrome.EndCard();
        }

        var ctrl = ImGui.GetIO().KeyCtrl;
        if (Chrome.NeonButton("Delete Device", Neon.Red, primary: ctrl, disabled: !ctrl))
        {
            if (isSharedDraft)
            {
                draftScreens.Remove(s);
                PublishDraftSnapshot();
                draftSelected = -1;
            }
            else
            {
                cfg.Screens.Remove(s);
                selected = -1;
            }
            gizmo.Reset();
            dirty = true;
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Hold Ctrl to delete");

        if (dirty)
        {
            if (isSharedDraft) draftDirty = true;
            else cfg.Save();
        }
    }

    private static void BeginTwoCol(string id, float colW, float gap)
    {
        ImGui.PushID(id);
        ImGui.BeginGroup();
        _ = colW;
        _ = gap;
    }

    private static void NextTwoCol(float colW, float gap)
    {
        ImGui.EndGroup();
        ImGui.SameLine(0f, gap);
        _ = colW;
        ImGui.BeginGroup();
    }

    private static void EndTwoCol()
    {
        ImGui.EndGroup();
        ImGui.PopID();
    }

    private static void DrawChannelPresetChips(ScreenPlacement s, float scale, ref bool dirty)
    {
        for (var chIdx = 0; chIdx < ChannelPresets.Length; chIdx++)
        {
            if (chIdx > 0) ImGui.SameLine(0f, 6f * scale);
            var (pLabel, pVal) = ChannelPresets[chIdx];
            var activePreset = string.Equals(s.Channel, pVal, StringComparison.Ordinal);
            if (Chrome.NeonButton($"{pLabel}##ch_{pLabel}", Neon.Accent, primary: activePreset) && !activePreset)
            {
                s.Channel = pVal;
                dirty = true;
            }
        }
    }

    private static string DisplayChannel(string channel)
        => string.IsNullOrEmpty(channel) ? "Main" : channel;

    private static string LightShapeShort(ScreenPlacement.HouseLightShape shape) => shape switch
    {
        ScreenPlacement.HouseLightShape.Spot => "Spot",
        ScreenPlacement.HouseLightShape.Flat => "Flat",
        _ => "Point",
    };

    private (string Text, Vector4 Color) DescribeDeviceStatus(ScreenPlacement s)
    {
        if (!s.Enabled) return ("Hidden", Neon.Dim);
        if (!s.Powered) return ("Off", Neon.Dim);
        return s.Kind switch
        {
            ScreenPlacement.EmitterKind.Whiteboard =>
                (s.BoardShared ? "Shared Board" : "Local Board", Neon.Green),
            ScreenPlacement.EmitterKind.GlassPane =>
                s.GlassRain > 0.05f ? ("Rainy Glass", Neon.Dim)
                : s.GlassFrost > 0.05f ? ("Frosted Glass", Neon.Dim)
                : s.GlassClarity > 0.18f ? ("Tinted Glass", Neon.Dim)
                : ("Clear Glass", Neon.Dim),
            ScreenPlacement.EmitterKind.PropSwap =>
                (plugin.PropSwaps.Error is not null || !plugin.PropSwaps.IsPresetAvailable(s.PropSwapId))
                    ? ("Unavailable", Neon.Amber)
                    : (PropSwapManager.FindPreset(s.PropSwapId)?.ShortLabel ?? "Prop Swap", Neon.Green),
            ScreenPlacement.EmitterKind.SkySwap =>
                (plugin.Skies.Error is not null || !plugin.Skies.IsPresetAvailable(s.SkyPresetId))
                    ? ("Unavailable", Neon.Amber)
                    : (SkyManager.FindPreset(s.SkyPresetId)?.ShortLabel ?? "Exterior Sky", Neon.Green),
            ScreenPlacement.EmitterKind.HouseLight =>
                s.LightIntensity <= 0.001f
                    ? (s.LightVolumetric && s.LightShape == ScreenPlacement.HouseLightShape.Spot
                        ? "Laser (beam only)"
                        : "Dark (intensity 0)", Neon.Amber)
                    : s.LightDimmed ? ("Dimmed (channel playing)", Neon.Amber)
                    : ("Lit", Neon.Green),
            ScreenPlacement.EmitterKind.Dampener =>
                s.DampenerContainsEar ? ("Inside zone", Neon.Green) : ("Outside zone", Neon.Dim),
            ScreenPlacement.EmitterKind.Music =>
                s.BoostActive
                    ? ($"Boosting {(string.Equals(s.BoostChannel, "main", StringComparison.Ordinal) ? "Main" : s.BoostChannel)}", Neon.Green)
                    : ($"Channel: {DisplayChannel(s.Channel)}", Neon.Dim),
            ScreenPlacement.EmitterKind.Video =>
                ($"Channel: {DisplayChannel(s.Channel)}", Neon.Dim),
            _ => (s.NeonGlow > 0.01f ? "Poster (glow on)" : "Poster / Sign", Neon.Dim),
        };
    }

    private static bool MatchesLightPreset(ScreenPlacement s, LightFixturePreset p)
        => s.LightShape == p.Shape
           && s.LightVolumetric == p.Volumetric
           && s.LightFixture == p.Fixture
           && s.LightEffect == p.Effect
           && MathF.Abs(s.LightAngle - p.Angle) < 0.5f
           && MathF.Abs(s.LightIntensity - p.Intensity) < 0.05f;

    private static void ApplyLightPreset(ScreenPlacement s, LightFixturePreset p)
    {
        s.LightShape = p.Shape;
        s.LightColor = p.Color;
        s.LightIntensity = p.Intensity;
        s.LightRange = p.Range;
        s.LightAngle = p.Angle;
        s.LightSoftness = p.Softness;
        s.LightFalloff = p.Falloff;
        s.LightVolumetric = p.Volumetric;
        s.LightBeamDensity = p.BeamDensity;
        s.LightFixture = p.Fixture;
        s.LightEffect = p.Effect;
        s.LightEffectSpeed = p.Bpm;
        s.LightSweepAngle = p.SweepAngle;
        if (p.Shape == ScreenPlacement.HouseLightShape.Flat)
        {
            s.LightWidth = p.FlatWidth;
            s.LightHeight = p.FlatHeight;
        }
        if (p.PitchOverride is { } pitch)
            s.RotationDegrees = s.RotationDegrees with { X = pitch, Z = 0f };
    }

    private static void ApplyLightEffectWithGuard(ScreenPlacement s, ScreenPlacement.HouseLightEffect next)
    {
        s.LightEffect = next;
        if (next is ScreenPlacement.HouseLightEffect.Sweep or ScreenPlacement.HouseLightEffect.Orbit)
        {

            if (s.LightShape == ScreenPlacement.HouseLightShape.Point)
            {
                s.LightShape = ScreenPlacement.HouseLightShape.Spot;
                if (s.LightAngle > 45f) s.LightAngle = 18f;
                s.LightVolumetric = true;
            }
            if (s.LightShape == ScreenPlacement.HouseLightShape.Spot && !s.LightVolumetric)
            {
                s.LightVolumetric = true;
                s.LightBeamDensity = MathF.Max(s.LightBeamDensity, 0.40f);
            }
        }
    }

    private static void ApplyKindDefaults(
        ScreenPlacement s, ScreenPlacement.EmitterKind nextKind, ScreenPlacement.EmitterKind? prevKind)
    {
        if (nextKind == ScreenPlacement.EmitterKind.Dampener && prevKind != ScreenPlacement.EmitterKind.Dampener)
        {
            if (s.Depth < 0.5f) s.Depth = 4.0f;
            if (MathF.Abs(s.Width - 3.0f) < 0.01f && MathF.Abs(s.Height - 1.6875f) < 0.01f)
            {
                s.Width = 6.0f;
                s.Height = 4.0f;
                s.Depth = 6.0f;
            }
            s.DampenerContainInside = true;
        }
        else if (nextKind == ScreenPlacement.EmitterKind.HouseLight && prevKind != ScreenPlacement.EmitterKind.HouseLight)
        {
            if (MathF.Abs(s.LightRange - 8.0f) < 0.01f) s.LightRange = 10.0f;
            if (MathF.Abs(s.LightIntensity - 1.6f) < 0.01f) s.LightIntensity = 1.8f;
            s.LightShape = ScreenPlacement.HouseLightShape.Spot;
            s.LightAngle = 75f;
            s.LightSoftness = 45f;
            s.LightFalloff = 1.5f;
            s.LightSpecular = false;
            s.LightShadows = false;
            s.RotationDegrees = new Vector3(90f, s.RotationDegrees.Y, 0f);
        }
        else if (nextKind == ScreenPlacement.EmitterKind.Video && prevKind != ScreenPlacement.EmitterKind.Video)
        {
            s.FitToImage = false;
            s.Fit = ScreenPlacement.Fitting.Letterbox;
            s.AmbientLight = true;
        }
        else if (nextKind == ScreenPlacement.EmitterKind.Whiteboard && prevKind != ScreenPlacement.EmitterKind.Whiteboard)
        {
            s.AmbientLight = false;
            s.FitToImage = false;
            s.BoardStyle = ScreenPlacement.BoardSurface.MatteWhite;
            s.BoardInk = ScreenPlacement.BoardInkStyle.Marker;
            s.BoardFrame = ScreenPlacement.BoardFrameStyle.Aluminum;
            s.BoardTray = true;
            s.BoardSheen = 0.55f;
            s.BoardShared = true;
            s.EngageRange = 5.0f;
            s.DrawMode = ScreenPlacement.DrawPermission.Everyone;
            s.Thickness = 0.028f;
            if (MathF.Abs(s.Width - 3.0f) < 0.01f && MathF.Abs(s.Height - 1.6875f) < 0.01f)
            {
                s.Width = 2.2f;
                s.Height = 1.3f;
            }
        }
        else if (nextKind == ScreenPlacement.EmitterKind.GlassPane && prevKind != ScreenPlacement.EmitterKind.GlassPane)
        {
            s.AmbientLight = false;
            s.FitToImage = false;
            s.Tint = new Vector3(0.82f, 0.91f, 0.96f);
            s.Thickness = 0.015f;
            s.GlassClarity = 0.08f;
            s.GlassFrost = 0f;
            s.GlassReflect = 0.65f;
            s.GlassRain = 0f;
            s.GlassRainSpeed = 1.0f;
            s.GlassRainSill = 0f;
            s.GlassRainStatic = 0.35f;
            s.GlassFrameSides = 0;
            s.GlassFrameWidth = 0.035f;
            s.GlassFrameStyle = ScreenPlacement.GlassFrameMaterial.Metal;
            s.GlassFrameColor = new Vector3(0.16f, 0.17f, 0.19f);
            if (MathF.Abs(s.Width - 3.0f) < 0.01f && MathF.Abs(s.Height - 1.6875f) < 0.01f)
            {
                s.Width = 2.0f;
                s.Height = 2.0f;
            }
        }
        else if (nextKind == ScreenPlacement.EmitterKind.PropSwap)
        {
            s.AmbientLight = false;
            if (PropSwapManager.PresetIndexOf(s.PropSwapId) < 0)
                s.PropSwapId = PropSwapManager.DefaultPresetId;
        }
        else if (nextKind == ScreenPlacement.EmitterKind.SkySwap)
        {
            s.AmbientLight = false;
            if (SkyManager.PresetIndexOf(s.SkyPresetId) < 0)
                s.SkyPresetId = SkyManager.DefaultPresetId;
        }
        else if (nextKind == ScreenPlacement.EmitterKind.Info && prevKind != ScreenPlacement.EmitterKind.Info)
        {
            s.FitToImage = false;
            s.Fit = ScreenPlacement.Fitting.Letterbox;
            s.AmbientLight = prevKind is null ? false : (MatchSurface(s) == 0 || s.Brightness >= 0.95f);
            if (prevKind == ScreenPlacement.EmitterKind.Video)
            {
                if (MathF.Abs(s.LightIntensity - 1.6f) < 0.05f) s.LightIntensity = 1.0f;
                if (MathF.Abs(s.LightRange - 8.0f) < 0.1f) s.LightRange = 5.0f;
                if (MathF.Abs(s.LightOffset - 0.5f) < 0.05f) s.LightOffset = 0.35f;
            }
        }
    }

    private static readonly string[] DoorModeLabels = { "Off", "Slide", "Swing" };
    private static readonly string[] DoorTriggerLabels = { "Manual Click", "Auto-Proximity" };
    private static readonly string[] DoorHandleLabels = { "None", "Pull Bar", "Knob" };
    private static readonly string[] DoorFinishLabels = { "Chrome / Steel", "Matte Black", "Antique Bronze" };

    private void DrawDoorSection(
        ScreenPlacement s,
        string idPrefix,
        float halfW,
        float controlW,
        float gap,
        float scale,
        ref bool dirty)
    {
        ImGui.Spacing();
        Chrome.SectionLabel("Door");

        var modeIdx = (int)s.DoorMode;
        ImGui.SetNextItemWidth(controlW);
        if (ImGui.Combo($"Mode##{idPrefix}_dmode", ref modeIdx, DoorModeLabels, DoorModeLabels.Length))
        {
            var prev = s.DoorMode;
            s.DoorMode = (ScreenPlacement.DoorMotion)Math.Clamp(modeIdx, 0, 2);
            if (prev == ScreenPlacement.DoorMotion.None && s.DoorMode != ScreenPlacement.DoorMotion.None)
            {
                s.Collision = true;
                if (s.Kind == ScreenPlacement.EmitterKind.GlassPane
                    && s.DoorHandle == ScreenPlacement.DoorHandleStyle.None)
                    s.DoorHandle = ScreenPlacement.DoorHandleStyle.PullBar;
            }
            dirty = true;
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Turns this panel into an animated sliding or swinging door (solid when closed, passable when open).");

        if (s.DoorMode == ScreenPlacement.DoorMotion.None)
            return;

        ImGui.Spacing();
        var isOpen = plugin.Doors.GetDoorOpen(s, plugin.Cast);
        if (Chrome.NeonButton(isOpen ? $"Close Door (Test)##{idPrefix}_dtest" : $"Open Door (Test)##{idPrefix}_dtest",
                              isOpen ? Neon.Amber : Neon.Green))
            plugin.ToggleDoor(s);
        ImGui.SameLine(0f, 10f * scale);
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(isOpen ? Neon.Green : Neon.Dim, isOpen ? "Open" : "Closed");

        ImGui.Spacing();
        var trigIdx = (int)s.DoorTrigger;
        ImGui.SetNextItemWidth(controlW);
        if (ImGui.Combo($"Trigger##{idPrefix}_dtrig", ref trigIdx, DoorTriggerLabels, DoorTriggerLabels.Length))
        {
            s.DoorTrigger = (ScreenPlacement.DoorTriggerMode)Math.Clamp(trigIdx, 0, 1);
            dirty = true;
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Manual Click toggles on left-click or the nearby Door HUD button (synced across visitors). Auto-Proximity opens whenever someone walks close.");

        if (s.DoorMode == ScreenPlacement.DoorMotion.Slide)
        {
            ImGui.Spacing();
            var slideLeft = !s.DoorSlideReverse;
            if (Chrome.NeonButton($"Slide Left##{idPrefix}_dsl", slideLeft ? Neon.Accent : Neon.Dim, primary: slideLeft))
            {
                if (s.DoorSlideReverse) { s.DoorSlideReverse = false; dirty = true; }
            }
            ImGui.SameLine(0f, gap);
            if (Chrome.NeonButton($"Slide Right##{idPrefix}_dsr", !slideLeft ? Neon.Accent : Neon.Dim, primary: !slideLeft))
            {
                if (!s.DoorSlideReverse) { s.DoorSlideReverse = true; dirty = true; }
            }

            BeginTwoCol($"##{idPrefix}_dslide", halfW, gap);
            ImGui.TextColored(Neon.Dim, "Slide Distance");
            var distPct = s.DoorSlideFraction * 100f;
            ImGui.SetNextItemWidth(halfW);
            if (Chrome.SliderFloat($"##{idPrefix}_ddist", ref distPct, 20f, 150f, "%.0f%%"))
            {
                s.DoorSlideFraction = Math.Clamp(distPct / 100f, 0.20f, 1.50f);
                dirty = true;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Percentage of the door's width to slide sideways.");

            NextTwoCol(halfW, gap);
            ImGui.TextColored(Neon.Dim, "Step Offset");
            var offCm = s.DoorSlideOffset * 100f;
            ImGui.SetNextItemWidth(halfW);
            if (Chrome.SliderFloat($"##{idPrefix}_doff", ref offCm, -30f, 30f, "%+.0f cm"))
            {
                s.DoorSlideOffset = Math.Clamp(offCm / 100f, -0.30f, 0.30f);
                dirty = true;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Steps forward or back before sliding to clear adjacent glass or walls without clipping. 0 = straight slide.");
            EndTwoCol();
        }
        else if (s.DoorMode == ScreenPlacement.DoorMotion.Swing)
        {
            ImGui.Spacing();
            var hingeRight = s.DoorHingeRight;
            if (Chrome.NeonButton($"Hinge Left##{idPrefix}_dhl", !hingeRight ? Neon.Accent : Neon.Dim, primary: !hingeRight))
            {
                if (s.DoorHingeRight) { s.DoorHingeRight = false; dirty = true; }
            }
            ImGui.SameLine(0f, gap);
            if (Chrome.NeonButton($"Hinge Right##{idPrefix}_dhr", hingeRight ? Neon.Accent : Neon.Dim, primary: hingeRight))
            {
                if (!s.DoorHingeRight) { s.DoorHingeRight = true; dirty = true; }
            }

            var ang = s.DoorSwingAngle;
            ImGui.SetNextItemWidth(controlW);
            if (Chrome.SliderFloat($"Swing Angle##{idPrefix}_dang", ref ang, -150f, 150f, "%+.0f deg"))
            {
                s.DoorSwingAngle = Math.Clamp(ang, -150f, 150f);
                dirty = true;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Positive swings toward the front face; negative swings toward the back.");
        }

        var speed = s.DoorSpeedSeconds;
        ImGui.SetNextItemWidth(controlW);
        if (Chrome.SliderFloat($"Open Time##{idPrefix}_dspd", ref speed, 0.15f, 3.00f, "%.2f s"))
        {
            s.DoorSpeedSeconds = Math.Clamp(speed, 0.15f, 3.00f);
            dirty = true;
        }

        if (s.DoorTrigger == ScreenPlacement.DoorTriggerMode.Proximity)
        {
            BeginTwoCol($"##{idPrefix}_dprox", halfW, gap);
            ImGui.TextColored(Neon.Dim, "Trigger Range");
            var rng = s.DoorProximityRange;
            ImGui.SetNextItemWidth(halfW);
            if (Chrome.SliderFloat($"##{idPrefix}_drng", ref rng, 0.8f, 5.0f, "%.1f m"))
            {
                s.DoorProximityRange = Math.Clamp(rng, 0.8f, 5.0f);
                dirty = true;
            }

            NextTwoCol(halfW, gap);
            ImGui.TextColored(Neon.Dim, "Close Delay");
            var delay = s.DoorAutoCloseSeconds;
            ImGui.SetNextItemWidth(halfW);
            if (Chrome.SliderFloat($"##{idPrefix}_ddly", ref delay, 0.5f, 15.0f, "%.1f s"))
            {
                s.DoorAutoCloseSeconds = Math.Clamp(delay, 0.5f, 15.0f);
                dirty = true;
            }
            EndTwoCol();
        }

        var grp = s.DoorGroup;
        ImGui.SetNextItemWidth(controlW);
        if (ImGui.InputTextWithHint($"Door Group##{idPrefix}_dgrp", "Optional (e.g. double_entry)", ref grp, 32))
        {
            s.DoorGroup = ScreenPlacement.NormaliseChannel(grp);
            dirty = true;
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Doors sharing a group name open and close together.");

        ImGui.Spacing();
        var handleIdx = (int)s.DoorHandle;
        ImGui.SetNextItemWidth(controlW);
        if (ImGui.Combo($"Handle##{idPrefix}_dhdl", ref handleIdx, DoorHandleLabels, DoorHandleLabels.Length))
        {
            s.DoorHandle = (ScreenPlacement.DoorHandleStyle)Math.Clamp(handleIdx, 0, 2);
            dirty = true;
        }
        if (s.DoorHandle != ScreenPlacement.DoorHandleStyle.None)
        {
            var finIdx = (int)s.DoorHandleMetal;
            ImGui.SetNextItemWidth(controlW);
            if (ImGui.Combo($"Finish##{idPrefix}_dfin", ref finIdx, DoorFinishLabels, DoorFinishLabels.Length))
            {
                s.DoorHandleMetal = (ScreenPlacement.DoorHandleFinish)Math.Clamp(finIdx, 0, 2);
                dirty = true;
            }

            var flipRowY = ImGui.GetCursorPosY();
            var lineH = MathF.Max(20f * Chrome.TextScale, ImGui.GetTextLineHeight());
            var textOffY = (lineH - ImGui.GetTextLineHeight()) * 0.5f;
            var flip = s.DoorHandleFlip;
            if (Chrome.Toggle($"##{idPrefix}_dflip", ref flip))
            {
                s.DoorHandleFlip = flip;
                dirty = true;
            }
            ImGui.SameLine(0f, 6f * scale);
            ImGui.SetCursorPosY(flipRowY + textOffY);
            ImGui.TextUnformatted("Flip Handle Side");

            var hPct = s.DoorHandleHeight * 100f;
            ImGui.SetNextItemWidth(controlW);
            if (Chrome.SliderFloat($"Handle Height##{idPrefix}_dhgt", ref hPct, -45f, 45f, "%+.0f%%"))
            {
                s.DoorHandleHeight = Math.Clamp(hPct / 100f, -0.45f, 0.45f);
                dirty = true;
            }
        }
    }

    private static void DrawCollisionToggle(ScreenPlacement s, string id, float scale, ref bool dirty)
    {
        var rowY = ImGui.GetCursorPosY();
        var lineH = MathF.Max(20f * Chrome.TextScale, ImGui.GetTextLineHeight());
        var textOffY = (lineH - ImGui.GetTextLineHeight()) * 0.5f;
        var coll = s.Collision;
        if (Chrome.Toggle(id, ref coll))
        {
            s.Collision = coll;
            dirty = true;
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Blocks horizontal movement and camera through this panel (upright panels only — never creates walkable floors). Paused for the selected device while Edit Devices is open.");
        ImGui.SameLine(0f, 6f * scale);
        ImGui.SetCursorPosY(rowY + textOffY);
        ImGui.TextUnformatted("Solid Wall (Collision)");
        if (s.Collision && MathF.Abs(s.Normal.Y) > 0.45f)
            ImGui.TextColored(Neon.Amber, "Panel is tilted too flat — tilt upright to enable horizontal collision.");
    }

    private static bool AxisRow(string id, string label, float value, float step, float dragSpeed, out float next)
    {
        next = value;
        var changed = false;
        var scale = Chrome.Scale;
        var labelW = 44f * Chrome.TextScale;
        var btnW = ImGui.GetFrameHeight();
        var gap = 4f * scale;
        var dragW = MathF.Max(80f, Chrome.CardInnerWidth - labelW - btnW * 2f - gap * 3f);

        ImGui.PushID(id);
        var rowStartX = ImGui.GetCursorPosX();
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Neon.Dim, label);
        ImGui.SameLine(rowStartX + labelW);

        ImGui.SetNextItemWidth(dragW);
        if (ImGui.DragFloat("##v", ref next, dragSpeed, 0f, 0f, "%.3f"))
            changed = true;

        ImGui.SameLine(0f, gap);
        if (ImGui.Button("-", new Vector2(btnW, btnW)))
        {
            next = value - step;
            changed = true;
        }

        ImGui.SameLine(0f, gap);
        if (ImGui.Button("+", new Vector2(btnW, btnW)))
        {
            next = value + step;
            changed = true;
        }

        ImGui.PopID();
        return changed;
    }

    private void PlaceInFrontOfPlayer(
        GameView.HouseLocation? location,
        bool addToShared,
        ScreenPlacement.EmitterKind kind = ScreenPlacement.EmitterKind.Video)
    {
        var player = Plugin.Objects.LocalPlayer;
        if (player is null || location is null) return;

        var yaw = player.Rotation;
        var forward = new Vector3(MathF.Sin(yaw), 0f, MathF.Cos(yaw));

        var prefix = "Device";
        for (var i = 0; i < AddDeviceOptions.Length; i++)
        {
            if (AddDeviceOptions[i].Kind == kind)
            {
                prefix = AddDeviceOptions[i].DefaultName;
                break;
            }
        }

        var existingList = addToShared ? draftScreens : plugin.Config.Screens;
        var yOffset = kind == ScreenPlacement.EmitterKind.HouseLight ? 1.8f : 1.3f;
        var screen = new ScreenPlacement
        {
            Name = NextDeviceName(prefix, existingList, location.Value.Id),
            Kind = kind,
            Position = player.Position + forward * 2.0f + new Vector3(0f, yOffset, 0f),
            HouseId = location.Value.Id,
            FitToImage = false,
            Fit = ScreenPlacement.Fitting.Letterbox,
            AmbientLight = kind == ScreenPlacement.EmitterKind.Video,
        };
        screen.FaceToward(player.Position);
        screen.SnapYawTo90();
        ApplyKindDefaults(screen, kind, prevKind: null);

        if (addToShared)
        {
            draftScreens.Add(screen);
            PublishDraftSnapshot();
            editingShared = true;
            draftSelected = draftScreens.Count - 1;
            selected = -1;
            draftDirty = true;
        }
        else
        {
            plugin.Config.Screens.Add(screen);
            editingShared = false;
            selected = plugin.Config.Screens.Count - 1;
            draftSelected = -1;
            plugin.Config.Save();
        }
        gizmo.Reset();
        if ((uint)(int)screen.Kind < (uint)kindExpanded.Length)
            kindExpanded[(int)screen.Kind] = true;
    }

    private static string NextDeviceName(string prefix, IReadOnlyList<ScreenPlacement> existing, ulong houseId)
    {
        var n = 1;
        while (true)
        {
            var candidate = $"{prefix} {n}";
            var taken = false;
            for (var i = 0; i < existing.Count; i++)
            {
                if (existing[i].HouseId == houseId
                    && string.Equals(existing[i].Name, candidate, StringComparison.OrdinalIgnoreCase))
                {
                    taken = true;
                    break;
                }
            }
            if (!taken) return candidate;
            n++;
        }
    }

    private static void PropagateLightGroup(ScreenPlacement source, List<ScreenPlacement> list)
    {
        var grp = ScreenPlacement.NormaliseChannel(source.LightGroup);
        if (grp.Length == 0) return;

        for (var i = 0; i < list.Count; i++)
        {
            var other = list[i];
            if (ReferenceEquals(other, source)) continue;
            if (other.HouseId != source.HouseId || other.Kind != ScreenPlacement.EmitterKind.HouseLight) continue;
            if (!string.Equals(ScreenPlacement.NormaliseChannel(other.LightGroup), grp, StringComparison.Ordinal))
                continue;

            other.LightShape = source.LightShape;
            other.LightFixture = source.LightFixture;
            other.LightFixtureSize = source.LightFixtureSize;
            other.LightColor = source.LightColor;
            other.LightIntensity = source.LightIntensity;
            other.LightRange = source.LightRange;
            other.LightFalloff = source.LightFalloff;
            other.LightAngle = source.LightAngle;
            other.LightSoftness = source.LightSoftness;
            other.LightWidth = source.LightWidth;
            other.LightHeight = source.LightHeight;
            other.LightFadeSeconds = source.LightFadeSeconds;
            other.LightSpecular = source.LightSpecular;
            other.LightShadows = source.LightShadows;
            other.LightVolumetric = source.LightVolumetric;
            other.LightBeamDensity = source.LightBeamDensity;
            other.LightEffect = source.LightEffect;
            other.LightEffectSpeed = source.LightEffectSpeed;
            other.LightSweepAngle = source.LightSweepAngle;
            other.Powered = source.Powered;
        }
    }

    private void SaveLightingPreset(string name, List<ScreenPlacement> list, ulong houseId)
    {
        var entries = new List<LightingPresetEntry>();
        var seenGroups = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < list.Count; i++)
        {
            var l = list[i];
            if (l.HouseId != houseId || l.Kind != ScreenPlacement.EmitterKind.HouseLight) continue;

            var grp = ScreenPlacement.NormaliseChannel(l.LightGroup);
            if (grp.Length > 0)
            {
                if (!seenGroups.Add(grp)) continue;
                entries.Add(CapturePresetEntry(l, grp, isGroup: true));
            }
            else
            {
                entries.Add(CapturePresetEntry(l, l.Name, isGroup: false));
            }
        }

        if (entries.Count == 0) return;

        var presets = plugin.Config.LightingPresets;
        for (var i = 0; i < presets.Count; i++)
        {
            if (string.Equals(presets[i].Name, name, StringComparison.OrdinalIgnoreCase))
            {
                presets[i].Name = name;
                presets[i].Entries = entries;
                plugin.Config.Save();
                return;
            }
        }

        presets.Add(new LightingPreset { Name = name, Entries = entries });
        plugin.Config.Save();
    }

    private static LightingPresetEntry CapturePresetEntry(ScreenPlacement l, string target, bool isGroup) => new()
    {
        Target = target,
        IsGroup = isGroup,
        Color = l.LightColor,
        Intensity = l.LightIntensity,
        Range = l.LightRange,
        Angle = l.LightAngle,
        Falloff = l.LightFalloff,
        Volumetric = l.LightVolumetric,
        BeamDensity = l.LightBeamDensity,
        Effect = l.LightEffect,
        EffectSpeed = l.LightEffectSpeed,
        SweepAngle = l.LightSweepAngle,
        Powered = l.Powered,
    };

    private static bool ApplyLightingPreset(LightingPreset preset, List<ScreenPlacement> list, ulong houseId)
    {
        var applied = false;
        for (var i = 0; i < list.Count; i++)
        {
            var l = list[i];
            if (l.HouseId != houseId || l.Kind != ScreenPlacement.EmitterKind.HouseLight) continue;

            var grp = ScreenPlacement.NormaliseChannel(l.LightGroup);
            for (var ei = 0; ei < preset.Entries.Count; ei++)
            {
                var e = preset.Entries[ei];
                var match = e.IsGroup
                    ? grp.Length > 0 && string.Equals(grp, ScreenPlacement.NormaliseChannel(e.Target), StringComparison.Ordinal)
                    : grp.Length == 0 && string.Equals(l.Name, e.Target, StringComparison.OrdinalIgnoreCase);
                if (!match) continue;

                l.LightColor = e.Color;
                l.LightIntensity = Math.Clamp(e.Intensity, 0f, 8.0f);
                l.LightRange = Math.Clamp(e.Range, 1.5f, 30.0f);
                l.LightAngle = Math.Clamp(e.Angle, 1f, 180f);
                l.LightFalloff = Math.Clamp(e.Falloff, 0.2f, 8.0f);
                l.LightVolumetric = e.Volumetric;
                l.LightBeamDensity = Math.Clamp(e.BeamDensity, 0.05f, 1.5f);
                l.LightEffect = e.Effect;
                l.LightEffectSpeed = Math.Clamp(e.EffectSpeed, 20f, 240f);
                l.LightSweepAngle = Math.Clamp(e.SweepAngle, 5f, 85f);
                l.Powered = e.Powered;
                applied = true;
                break;
            }
        }
        return applied;
    }

    private void DuplicateDevice(ScreenPlacement source, bool isSharedDraft)
    {
        var list = isSharedDraft ? draftScreens : plugin.Config.Screens;
        if (isSharedDraft && list.Count >= plugin.Rooms.ServerMaxScreensPerRoom) return;

        var clone = ManifestScreen.From(source, string.Empty).ToPlacement();
        if (clone is null) return;

        clone.Enabled = source.Enabled;
        clone.Powered = source.Powered;
        clone.HouseId = source.HouseId;
        clone.Name = NextCopyName(source.Name, list, source.HouseId);

        var offset = new Vector3(0.5f, 0f, 0f);
        if (Plugin.Objects.LocalPlayer is { } player)
        {
            var yaw = player.Rotation;
            offset = new Vector3(MathF.Cos(yaw), 0f, -MathF.Sin(yaw)) * 0.5f;
        }
        clone.Position = source.Position + offset;

        if (isSharedDraft)
        {
            draftScreens.Add(clone);
            PublishDraftSnapshot();
            editingShared = true;
            draftSelected = draftScreens.Count - 1;
            selected = -1;
            draftDirty = true;
        }
        else
        {
            plugin.Config.Screens.Add(clone);
            editingShared = false;
            selected = plugin.Config.Screens.Count - 1;
            draftSelected = -1;
            plugin.Config.Save();
        }
        gizmo.Reset();
        if ((uint)(int)clone.Kind < (uint)kindExpanded.Length)
            kindExpanded[(int)clone.Kind] = true;
    }

    private static string NextCopyName(string baseName, IReadOnlyList<ScreenPlacement> existing, ulong houseId)
    {
        var trimmed = string.IsNullOrWhiteSpace(baseName) ? "Device" : baseName.Trim();
        var end = trimmed.Length;
        while (end > 0 && char.IsDigit(trimmed[end - 1])) end--;

        string stem;
        var nextNum = 2;
        if (end < trimmed.Length && end > 0 && trimmed[end - 1] == ' '
            && int.TryParse(trimmed[end..], out var parsed) && parsed >= 1 && parsed < 9999)
        {
            stem = trimmed[..end].TrimEnd();
            nextNum = parsed + 1;
        }
        else
        {
            stem = trimmed;
        }

        while (true)
        {
            var suffix = $" {nextNum}";
            var maxStem = Math.Max(1, 64 - suffix.Length);
            var candidate = (stem.Length > maxStem ? stem[..maxStem].TrimEnd() : stem) + suffix;
            var taken = false;
            for (var i = 0; i < existing.Count; i++)
            {
                if (existing[i].HouseId == houseId
                    && string.Equals(existing[i].Name, candidate, StringComparison.OrdinalIgnoreCase))
                {
                    taken = true;
                    break;
                }
            }
            if (!taken) return candidate;
            nextNum++;
        }
    }

    private void LoadSharedDraft(ServerRoom room, ulong houseId)
    {
        var sameRoom = draftRoomId == room.Id && draftHouseId == houseId;
        var prevSelected = draftSelected;
        draftRoomId = room.Id;
        draftHouseId = houseId;
        draftBaseRevision = room.Revision;
        draftScreens.Clear();
        for (var i = 0; i < room.Screens.Count; i++)
        {
            if (room.Screens[i].ToPlacement() is { } clone)
                draftScreens.Add(clone);
        }
        draftSelected = sameRoom && prevSelected >= 0 && prevSelected < draftScreens.Count
            ? prevSelected
            : -1;
        if (editingShared && draftSelected < 0) gizmo.Reset();
        draftDirty = false;
        draftConflict = false;
        PublishDraftSnapshot();
    }

    private void ClearSharedDraft()
    {
        if (draftRoomId.Length == 0 && draftHouseId == 0) return;
        draftRoomId = string.Empty;
        draftHouseId = 0;
        draftBaseRevision = 0;
        draftScreens.Clear();
        PublishDraftSnapshot();
        if (editingShared)
        {
            editingShared = false;
            gizmo.Reset();
        }
        draftSelected = -1;
        draftDirty = false;
        draftConflict = false;
        pendingClosePrompt = false;
        closeAfterSave = false;
        plugin.Rooms.SuppressedRoomId = null;
    }

    private static int MatchSurface(ScreenPlacement s)
    {
        for (var i = 0; i < SurfacePresets.Length; i++)
        {
            var p = SurfacePresets[i];
            if (MathF.Abs(s.Brightness - p.Brightness) > 0.02f) continue;
            if (MathF.Abs(s.Contrast - p.Contrast) > 0.02f) continue;
            if (MathF.Abs(s.Saturation - p.Saturation) > 0.02f) continue;
            if ((s.Tint - p.Tint).Length() > 0.03f) continue;
            return i;
        }

        return -1;
    }
}
