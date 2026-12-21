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
    private readonly Chrome.WindowScaler scaler = new(new Vector2(410, 420), new Vector2(460, 720), new Vector2(760, 1200));
    private int selected = -1;
    private bool showAppearance;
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
    private int savedRevisionValue;
    private long publishedHouseFlag;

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
        "Info Display",
        "Music Player",
        "Sound Dampener",
        "House Light",
    };

    private static readonly string[] KindGroupLabels =
    {
        "Video Screens",
        "Information Screens",
        "Music Players",
        "Sound Dampeners",
        "House Lights",
    };

    private readonly bool[] kindExpanded = new bool[5];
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
        gizmo.Reset();
        if (!draftDirty) ClearSharedDraft();
    }

    internal void DrawGizmo()
    {
        if (!IsOpen || Minimized || SelectedScreen is not { } s) { gizmo.Reset(); return; }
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
        }
        if (Interlocked.Exchange(ref saveConflictFlag, 0) != 0)
            draftConflict = true;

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
            IsOpen = false;
        Minimized = min;

        if (Minimized) return;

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
            PlaceInFrontOfPlayer(location, addToShared: editableRoom is not null);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(viewerOnly
                ? "Viewer mode — room creation is invite-only on this server"
                : (canPlace ? "Place a new device in front of you" : "No build permission here"));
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
                ImGui.TextColored(Neon.Dim, "Room is paused in DesCast — devices hidden locally.");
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
            {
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
                });
            }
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
        var controlW = MathF.Min(180f * scale, innerW * 0.55f);

        Chrome.BeginCard();
        var hdrStartX = ImGui.GetCursorPosX();
        var hdrStartY = ImGui.GetCursorPosY();
        Chrome.SectionLabel("Transform");
        const string copyLabel = "Copy Device";
        var copyW = ImGui.CalcTextSize(copyLabel).X + 24f * scale;
        var copyX = hdrStartX + MathF.Max(110f * scale, innerW - copyW);
        var roomAtCap = isSharedDraft && draftScreens.Count >= RoomService.MaxScreensPerRoom;
        ImGui.SetCursorPos(new Vector2(copyX, hdrStartY - 3f * scale));
        if (Chrome.NeonButton(copyLabel + "##copy_dev", Neon.Accent, disabled: roomAtCap))
            DuplicateDevice(s, isSharedDraft);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(roomAtCap
                ? $"Room limit reached ({RoomService.MaxScreensPerRoom} devices)"
                : "Create a new device copying all settings from this one");
        ImGui.SetCursorPosY(MathF.Max(ImGui.GetCursorPosY(), hdrStartY + ImGui.GetFrameHeight() + 2f * scale));

        var name = s.Name;
        ImGui.SetNextItemWidth(controlW);
        if (ImGui.InputText("Name", ref name, 64))
        {
            s.Name = name;
            dirty = true;
        }

        var kindIdx = (int)s.Kind;
        ImGui.SetNextItemWidth(controlW);
        if (ImGui.Combo("Mode", ref kindIdx, KindLabels, KindLabels.Length))
        {
            var nextKind = (ScreenPlacement.EmitterKind)kindIdx;
            if (nextKind == ScreenPlacement.EmitterKind.Dampener && s.Kind != ScreenPlacement.EmitterKind.Dampener)
            {
                if (s.Depth < 0.5f) s.Depth = 4.0f;
                if (MathF.Abs(s.Width - 3.0f) < 0.01f && MathF.Abs(s.Height - 1.6875f) < 0.01f)
                {
                    s.Width = 6.0f;
                    s.Height = 4.0f;
                    s.Depth = 6.0f;
                }
            }
            else if (nextKind == ScreenPlacement.EmitterKind.HouseLight && s.Kind != ScreenPlacement.EmitterKind.HouseLight)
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
            else if (nextKind == ScreenPlacement.EmitterKind.Video && s.Kind != ScreenPlacement.EmitterKind.Video)
            {
                s.FitToImage = false;
                s.Fit = ScreenPlacement.Fitting.Letterbox;
                s.AmbientLight = true;
            }
            else if (nextKind == ScreenPlacement.EmitterKind.Info && s.Kind != ScreenPlacement.EmitterKind.Info)
            {
                s.FitToImage = false;
                s.Fit = ScreenPlacement.Fitting.Letterbox;
                s.AmbientLight = MatchSurface(s) == 0 || s.Brightness >= 0.95f;
                if (s.Kind == ScreenPlacement.EmitterKind.Video)
                {
                    if (MathF.Abs(s.LightIntensity - 1.6f) < 0.05f) s.LightIntensity = 1.0f;
                    if (MathF.Abs(s.LightRange - 8.0f) < 0.1f) s.LightRange = 5.0f;
                    if (MathF.Abs(s.LightOffset - 0.5f) < 0.05f) s.LightOffset = 0.35f;
                }
            }
            s.Kind = nextKind;
            kindExpanded[kindIdx] = true;
            dirty = true;
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Video Screen: synced video + audio · Info Display: static signage · Music Player: audio-only · Sound Dampener: 3D isolation zone · House Light: dimmable room light");

        if (s.Kind is ScreenPlacement.EmitterKind.Video
                or ScreenPlacement.EmitterKind.Music
                or ScreenPlacement.EmitterKind.HouseLight)
        {
            var chanLabel = s.Kind == ScreenPlacement.EmitterKind.HouseLight ? "Link Channel" : "Channel";
            var chan = s.Channel;
            ImGui.SetNextItemWidth(controlW);
            if (ImGui.InputTextWithHint(chanLabel, "Main", ref chan, 32))
            {
                var norm = ScreenPlacement.NormaliseChannel(chan);
                if (!string.Equals(norm, s.Channel, StringComparison.Ordinal))
                {
                    s.Channel = norm;
                    dirty = true;
                }
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(s.Kind == ScreenPlacement.EmitterKind.HouseLight
                    ? "Dim this light automatically whenever video plays on this channel"
                    : "Devices sharing a channel play together (leave blank for Main)");

            for (var chIdx = 0; chIdx < ChannelPresets.Length; chIdx++)
            {
                if (chIdx > 0) ImGui.SameLine(0f, 6f * scale);
                var (pLabel, pVal) = ChannelPresets[chIdx];
                var activePreset = string.Equals(s.Channel, pVal, StringComparison.Ordinal);
                if (Chrome.NeonButton($"{pLabel}##ch_{pLabel}", Neon.Accent, primary: activePreset))
                {
                    if (!activePreset)
                    {
                        s.Channel = pVal;
                        dirty = true;
                    }
                }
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
                    ImGui.SameLine(0f, 6f * scale);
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
            }

            if (s.Kind != ScreenPlacement.EmitterKind.HouseLight)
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
            ImGui.Spacing();
        }

        var toggleLine = MathF.Max(20f * Chrome.TextScale, ImGui.GetTextLineHeight());
        var textOffsetY = MathF.Max(0f, (toggleLine - ImGui.GetTextLineHeight()) * 0.5f);
        var rowY = ImGui.GetCursorPosY();

        var powered = s.Powered;
        if (Chrome.Toggle("##pwr", ref powered)) plugin.SetPower(s, powered);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Power on/off (off shows black and mutes audio)");
        ImGui.SameLine(0f, 6f * scale);
        ImGui.SetCursorPosY(rowY + textOffsetY);
        ImGui.TextUnformatted("Power");

        ImGui.SameLine(0f, 18f * scale);
        ImGui.SetCursorPosY(rowY);
        var present = s.Enabled;
        if (Chrome.Toggle("##vis", ref present)) { s.Enabled = present; dirty = true; }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Show or hide this device in the room");
        ImGui.SameLine(0f, 6f * scale);
        ImGui.SetCursorPosY(rowY + textOffsetY);
        ImGui.TextUnformatted("Visible");

        ImGui.Spacing();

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

        var btnH = MathF.Max(ImGui.GetFrameHeight(), ImGui.GetTextLineHeight() + 12f * scale);
        var btnPadY = MathF.Max(0f, (btnH - toggleLine) * 0.5f);
        ImGui.SameLine(0f, 10f * scale);
        ImGui.SetCursorPosY(gizmoRowY - btnPadY);
        if (Chrome.NeonButton("Move##gmove", Neon.Accent, primary: !gizmo.RotateMode))
            gizmo.RotateMode = false;

        ImGui.SameLine(0f, 6f * scale);
        if (Chrome.NeonButton("Rotate##grot", Neon.Accent, primary: gizmo.RotateMode))
            gizmo.RotateMode = true;

        if (Chrome.NeonButton(gizmo.LocalSpace ? "Local##gspace" : "World##gspace", Neon.Accent))
            gizmo.LocalSpace = !gizmo.LocalSpace;
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Toggle World / Local gizmo orientation");

        ImGui.SameLine(0f, 6f * scale);
        if (Chrome.NeonButton("Snap##gsnap", Neon.Accent, primary: gizmo.Snap))
            gizmo.Snap = !gizmo.Snap;
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Snap gizmo movement (0.1 m) and rotation (5 deg)");

        ImGui.SameLine(0f, 6f * scale);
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

        ImGui.Spacing();

        var shift = ImGui.GetIO().KeyShift;
        var posStep = shift ? 0.01f : 0.05f;
        var rotStep = shift ? 0.25f : 1f;

        ImGui.TextColored(Neon.Dim, "Position");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Hold Shift for fine step (0.01 m)");

        var p = s.Position;
        if (AxisRow("px", "X", p.X, posStep, out var nx)) { s.Position = p with { X = nx }; dirty = true; }
        p = s.Position;
        if (AxisRow("py", "Y", p.Y, posStep, out var ny)) { s.Position = p with { Y = ny }; dirty = true; }
        p = s.Position;
        if (AxisRow("pz", "Z", p.Z, posStep, out var nz)) { s.Position = p with { Z = nz }; dirty = true; }

        ImGui.Spacing();
        ImGui.TextColored(Neon.Dim, "Rotation");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Hold Shift for fine step (0.25 deg)");

        var r = s.RotationDegrees;
        if (AxisRow("ry", "Yaw", r.Y, rotStep, out var nyaw))
        {
            s.RotationDegrees = r with { Y = nyaw };
            dirty = true;
        }
        r = s.RotationDegrees;
        if (AxisRow("rx", "Pitch", r.X, rotStep, out var npitch))
        {
            s.RotationDegrees = r with { X = Math.Clamp(npitch, -90f, 90f) };
            dirty = true;
        }
        r = s.RotationDegrees;
        if (AxisRow("rz", "Roll", r.Z, rotStep, out var nroll))
        {
            s.RotationDegrees = r with { Z = nroll };
            dirty = true;
        }

        if (s.Kind == ScreenPlacement.EmitterKind.Dampener)
        {
            ImGui.Spacing();
            ImGui.TextColored(Neon.Dim, "Zone Size");

            var dw = s.Width;
            ImGui.SetNextItemWidth(controlW);
            if (ImGui.DragFloat("Width (m)##dzw", ref dw, 0.05f, 0.5f, 40f, "%.2f"))
            {
                s.Width = Math.Clamp(dw, 0.5f, 40f);
                dirty = true;
            }

            var dh = s.Height;
            ImGui.SetNextItemWidth(controlW);
            if (ImGui.DragFloat("Height (m)##dzh", ref dh, 0.05f, 0.5f, 40f, "%.2f"))
            {
                s.Height = Math.Clamp(dh, 0.5f, 40f);
                dirty = true;
            }

            var dd = s.Depth;
            ImGui.SetNextItemWidth(controlW);
            if (ImGui.DragFloat("Depth (m)##dzd", ref dd, 0.05f, 0.5f, 40f, "%.2f"))
            {
                s.Depth = Math.Clamp(dd, 0.5f, 40f);
                dirty = true;
            }

            ImGui.TextColored(s.DampenerContainsEar ? Neon.Green : Neon.Dim,
                              s.DampenerContainsEar ? "Listener is INSIDE this zone" : "Listener is outside this zone");
        }
        else if (s.Kind is not (ScreenPlacement.EmitterKind.Music or ScreenPlacement.EmitterKind.HouseLight))
        {
            ImGui.Spacing();
            ImGui.TextColored(Neon.Dim, "Size");

            var w = s.Width;
            ImGui.SetNextItemWidth(controlW);
            if (ImGui.DragFloat("Width (m)", ref w, 0.02f, 0.2f, 30f, "%.2f"))
            {
                w = Math.Clamp(w, 0.2f, 30f);
                var ratio = s.Height / MathF.Max(s.Width, 0.0001f);
                s.Height = Math.Clamp(w * ratio, 0.2f, 30f);
                s.Width = w;
                dirty = true;
            }

            if (s.FitToImage)
            {
                ImGui.TextColored(Neon.Dim, $"{plugin.HeightOf(s):0.00} m  ({s.DescribeAspect(plugin.AspectOf(s))})");
            }
            else
            {
                var h = s.Height;
                ImGui.SetNextItemWidth(controlW);
                if (ImGui.DragFloat("Height (m)", ref h, 0.02f, 0.2f, 30f, "%.2f"))
                {
                    s.Height = Math.Clamp(h, 0.2f, 30f);
                    dirty = true;
                }

                ImGui.SetNextItemWidth(controlW);
                if (ImGui.BeginCombo("Auto Aspect", s.DescribeAspect(0f)))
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

            var smartSize = s.FitToImage;
            var smartRowY = ImGui.GetCursorPosY();
            if (Chrome.Toggle("##smartsize", ref smartSize)) { s.FitToImage = smartSize; dirty = true; }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("This will change sizes based on what is being displayed.");
            ImGui.SameLine(0f, 6f * scale);
            ImGui.SetCursorPosY(smartRowY + textOffsetY);
            ImGui.TextUnformatted("Smart Size");
            if (s.FitToImage)
                ImGui.TextColored(Neon.Amber, "This will change sizes based on what is being displayed.");
        }

        Chrome.EndCard();

        if (s.Kind == ScreenPlacement.EmitterKind.Dampener)
        {
            Chrome.BeginCard();
            Chrome.SectionLabel("Dampening & Allowed Devices");
            ImGui.TextWrapped("When your ears are inside this box, non-whitelisted audio is faded down smoothly.");
            ImGui.Spacing();

            var strength = s.DampenerStrength;
            ImGui.SetNextItemWidth(controlW);
            if (ImGui.SliderFloat("Strength##damp_str", ref strength, 0f, 100f, "%.0f%%"))
            {
                s.DampenerStrength = Math.Clamp(strength, 0f, 100f);
                dirty = true;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("How much non-whitelisted audio is dampened (0% = none, 100% = full mute)");

            var aggro = s.DampenerAggression;
            ImGui.SetNextItemWidth(controlW);
            if (ImGui.SliderFloat("Aggression##damp_agg", ref aggro, 0f, 100f, "%.0f%%"))
            {
                s.DampenerAggression = Math.Clamp(aggro, 0f, 100f);
                dirty = true;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("How fast audio fades when crossing this zone (0% = 10.0s gentle fade, 100% = instant)");

            var ramp = ScreenPlacement.DampenerRampSeconds(s.DampenerAggression);
            ImGui.TextColored(Neon.Dim, ramp <= 0.001f ? "Fade time: Instant" : $"Fade time: {ramp:0.00} s");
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

            var previewText = s.AllowedDevices.Count == 0
                ? "None (mutes all)"
                : Ui.Count(s.AllowedDevices.Count, "device") + " allowed";

            ImGui.SetNextItemWidth(Chrome.CardInnerWidth);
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
                    if (Chrome.IconPill("rm", FontAwesomeIcon.Times, ImGui.GetFrameHeight(), Neon.Red))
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
            var activeList = isSharedDraft ? draftScreens : cfg.Screens;
            var lightChanged = false;

            Chrome.BeginCard();
            Chrome.SectionLabel("House Light");

            var shapeIdx = (int)s.LightShape;
            ImGui.SetNextItemWidth(controlW);
            if (ImGui.Combo("Type##hl_shape", ref shapeIdx, LightShapeLabels, LightShapeLabels.Length))
            {
                s.LightShape = (ScreenPlacement.HouseLightShape)shapeIdx;
                dirty = true;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Spot casts a focused cone, Flat projects a rectangular beam, Point emits in all directions");

            if (s.LightShape != ScreenPlacement.HouseLightShape.Point)
            {
                if (Chrome.NeonButton("Point Down##hl_down", Neon.Accent))
                {
                    s.RotationDegrees = new Vector3(90f, s.RotationDegrees.Y, 0f);
                    dirty = true;
                }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("Aim straight down (ceiling light)");

                ImGui.SameLine(0f, 6f * scale);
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
                ImGui.Spacing();
            }

            var grpBuf = s.LightGroup;
            ImGui.SetNextItemWidth(controlW);
            if (ImGui.InputTextWithHint("Light Group##hl_grp", "e.g. stage, ceiling, bar", ref grpBuf, 32))
            {
                s.LightGroup = ScreenPlacement.NormaliseChannel(grpBuf);
                dirty = true;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Lights sharing a group tag can be edited and themed together");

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
                for (var ci = 0; ci < chipCount; ci++)
                {
                    if (ci > 0) ImGui.SameLine(0f, 4f * scale);
                    var gName = lightGroupScratch[ci];
                    var isCur = string.Equals(ScreenPlacement.NormaliseChannel(s.LightGroup), gName, StringComparison.Ordinal);
                    if (Chrome.NeonButton($"{gName}##hl_gchip_{ci}", Neon.Accent, primary: isCur))
                    {
                        s.LightGroup = isCur ? string.Empty : gName;
                        dirty = true;
                    }
                }
            }

            var myGroup = ScreenPlacement.NormaliseChannel(s.LightGroup);
            if (myGroup.Length > 0)
            {
                var linkedCount = 0;
                for (var gi = 0; gi < activeList.Count; gi++)
                {
                    var other = activeList[gi];
                    if (other.HouseId == s.HouseId
                        && other.Kind == ScreenPlacement.EmitterKind.HouseLight
                        && string.Equals(ScreenPlacement.NormaliseChannel(other.LightGroup), myGroup, StringComparison.Ordinal))
                    {
                        linkedCount++;
                    }
                }

                ImGui.TextColored(Neon.Dim, $"Linked: {linkedCount} {(linkedCount == 1 ? "light" : "lights")} in \"{myGroup}\"");
                var syncY = ImGui.GetCursorPosY();
                if (Chrome.Toggle("##hl_gsync", ref syncLightGroup)) { }
                ImGui.SameLine(0f, 6f * scale);
                ImGui.SetCursorPosY(syncY + textOffsetY);
                ImGui.TextUnformatted("Sync edits");
                ImGui.SameLine(0f, 12f * scale);
                ImGui.SetCursorPosY(syncY);
                if (Chrome.NeonButton("Apply to Group##hl_gapply", Neon.Accent))
                {
                    PropagateLightGroup(s, activeList);
                    if (isSharedDraft) PublishDraftSnapshot();
                    dirty = true;
                }
                ImGui.Spacing();
            }

            if (s.LightShape == ScreenPlacement.HouseLightShape.Spot)
            {
                var lAng = s.LightAngle;
                ImGui.SetNextItemWidth(controlW);
                if (ImGui.SliderFloat("Cone Angle##hl_ang", ref lAng, 1f, 180f, "%.0f deg"))
                {
                    s.LightAngle = Math.Clamp(lAng, 1f, 180f);
                    dirty = true;
                    lightChanged = true;
                }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("1-5 deg + Volumetric Beam + Intensity 0.00 = laser beam");

                var lSoft = s.LightSoftness;
                ImGui.SetNextItemWidth(controlW);
                if (ImGui.SliderFloat("Edge Softness##hl_soft", ref lSoft, 0f, 180f, "%.0f deg"))
                {
                    s.LightSoftness = Math.Clamp(lSoft, 0f, 180f);
                    dirty = true;
                    lightChanged = true;
                }
            }
            else if (s.LightShape == ScreenPlacement.HouseLightShape.Flat)
            {
                var lWid = s.LightWidth;
                ImGui.SetNextItemWidth(controlW);
                if (ImGui.SliderFloat("Beam Width (m)##hl_bw", ref lWid, 0.2f, 20f, "%.2f"))
                {
                    s.LightWidth = Math.Clamp(lWid, 0.2f, 20f);
                    dirty = true;
                    lightChanged = true;
                }

                var lHgt = s.LightHeight;
                ImGui.SetNextItemWidth(controlW);
                if (ImGui.SliderFloat("Beam Length (m)##hl_bh", ref lHgt, 0.2f, 20f, "%.2f"))
                {
                    s.LightHeight = Math.Clamp(lHgt, 0.2f, 20f);
                    dirty = true;
                    lightChanged = true;
                }

                var lSoft = s.LightSoftness;
                ImGui.SetNextItemWidth(controlW);
                if (ImGui.SliderFloat("Edge Softness##hl_soft", ref lSoft, 0f, 180f, "%.0f deg"))
                {
                    s.LightSoftness = Math.Clamp(lSoft, 0f, 180f);
                    dirty = true;
                    lightChanged = true;
                }
            }

            var lCol = s.LightColor;
            ImGui.SetNextItemWidth(controlW);
            if (ImGui.ColorEdit3("Color##hlcol", ref lCol))
            {
                s.LightColor = lCol;
                dirty = true;
                lightChanged = true;
            }

            var lInt = s.LightIntensity;
            ImGui.SetNextItemWidth(controlW);
            if (ImGui.SliderFloat("Intensity##hl_int", ref lInt, 0.0f, 8.0f, "%.2f"))
            {
                s.LightIntensity = Math.Clamp(lInt, 0f, 8.0f);
                dirty = true;
                lightChanged = true;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("0.00 = beam-only laser with no floor light (uses zero world light slots)");

            var lRng = s.LightRange;
            ImGui.SetNextItemWidth(controlW);
            if (ImGui.SliderFloat("Range (m)##hl_rng", ref lRng, 1.5f, 30.0f, "%.1f"))
            {
                s.LightRange = lRng;
                dirty = true;
                lightChanged = true;
            }

            var lFall = s.LightFalloff;
            ImGui.SetNextItemWidth(controlW);
            if (ImGui.SliderFloat("Falloff##hl_fall", ref lFall, 0.2f, 8.0f, "%.2f"))
            {
                s.LightFalloff = Math.Clamp(lFall, 0.2f, 8.0f);
                dirty = true;
                lightChanged = true;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Higher falloff cuts light off closer to the fixture so it does not bleed through distant walls");

            var lFade = s.LightFadeSeconds;
            ImGui.SetNextItemWidth(controlW);
            if (ImGui.SliderFloat("Fade Up (s)##hl_fade", ref lFade, 0.5f, 5.0f, "%.1f"))
            {
                s.LightFadeSeconds = lFade;
                dirty = true;
                lightChanged = true;
            }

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
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Optional ephemeral lamp housing that dims cleanly with the light");

            if (s.LightFixture != ScreenPlacement.HouseLightFixture.None)
            {
                var fSize = s.LightFixtureSize;
                ImGui.SetNextItemWidth(controlW);
                if (ImGui.SliderFloat("Fixture Size (m)##hl_fsize", ref fSize, 0.15f, 2.50f, "%.2f"))
                {
                    s.LightFixtureSize = Math.Clamp(fSize, 0.15f, 2.50f);
                    dirty = true;
                }
            }

            if (s.LightShape == ScreenPlacement.HouseLightShape.Spot)
            {
                var volY = ImGui.GetCursorPosY();
                var lVol = s.LightVolumetric;
                if (Chrome.Toggle("##hl_vol", ref lVol)) { s.LightVolumetric = lVol; dirty = true; lightChanged = true; }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("Render a soft volumetric light beam and subtle drifting dust motes");
                ImGui.SameLine(0f, 6f * scale);
                ImGui.SetCursorPosY(volY + textOffsetY);
                ImGui.TextUnformatted("Volumetric Beam");

                if (s.LightVolumetric)
                {
                    var bDens = s.LightBeamDensity;
                    ImGui.SetNextItemWidth(controlW);
                    if (ImGui.SliderFloat("Beam Density##hl_vdens", ref bDens, 0.05f, 1.50f, "%.2f"))
                    {
                        s.LightBeamDensity = Math.Clamp(bDens, 0.05f, 1.50f);
                        dirty = true;
                        lightChanged = true;
                    }
                }
            }

            ImGui.Spacing();
            var fxIdx = Math.Clamp((int)s.LightEffect, 0, LightEffectLabels.Length - 1);
            ImGui.SetNextItemWidth(controlW);
            if (ImGui.Combo("Effect##hl_fx", ref fxIdx, LightEffectLabels, LightEffectLabels.Length))
            {
                s.LightEffect = (ScreenPlacement.HouseLightEffect)fxIdx;
                dirty = true;
                lightChanged = true;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Synced BPM animation driven by the shared room clock (zero extra network traffic)");

            if (s.LightEffect != ScreenPlacement.HouseLightEffect.None)
            {
                var bpm = s.LightEffectSpeed;
                ImGui.SetNextItemWidth(controlW);
                if (ImGui.SliderFloat("BPM##hl_bpm", ref bpm, 20f, 240f, "%.0f BPM"))
                {
                    s.LightEffectSpeed = Math.Clamp(bpm, 20f, 240f);
                    dirty = true;
                    lightChanged = true;
                }

                var phase = s.LightPhaseOffset;
                ImGui.SetNextItemWidth(controlW);
                if (ImGui.SliderFloat("Phase Offset##hl_phase", ref phase, 0.0f, 1.0f, "%.2f"))
                {
                    s.LightPhaseOffset = Math.Clamp(phase, 0f, 1f);
                    dirty = true;
                }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("Stagger beat phase across lights in a group (e.g. 0.50 = alternating). Kept per light.");

                if (s.LightEffect is ScreenPlacement.HouseLightEffect.Sweep or ScreenPlacement.HouseLightEffect.Orbit)
                {
                    var swp = s.LightSweepAngle;
                    ImGui.SetNextItemWidth(controlW);
                    if (ImGui.SliderFloat("Sweep Angle##hl_sweep", ref swp, 5f, 85f, "%.0f deg"))
                    {
                        s.LightSweepAngle = Math.Clamp(swp, 5f, 85f);
                        dirty = true;
                        lightChanged = true;
                    }
                }
            }

            if (lightChanged && syncLightGroup && myGroup.Length > 0)
            {
                PropagateLightGroup(s, activeList);
                if (isSharedDraft) PublishDraftSnapshot();
            }

            ImGui.Spacing();
            var statusText = !s.Powered ? "Off"
                : s.LightIntensity <= 0.001f ? (s.LightVolumetric && s.LightShape == ScreenPlacement.HouseLightShape.Spot ? "Beam only (laser)" : "Dark (intensity 0)")
                : s.LightDimmed ? "Dimmed (channel playing)"
                : "Lit (standby)";
            var statusCol = !s.Powered ? Neon.Dim : s.LightDimmed ? Neon.Amber : Neon.Green;
            ImGui.TextColored(statusCol, statusText);

            Chrome.EndCard();

            Chrome.BeginCard();
            Chrome.SectionLabel("Lighting Presets (Moods)");
            ImGui.Spacing();

            var saveBtnW = ImGui.CalcTextSize("Save Mood").X + 24f * scale;
            var presetInputW = MathF.Max(80f, Chrome.CardInnerWidth - saveBtnW - 6f * scale);
            ImGui.SetNextItemWidth(presetInputW);
            var enterSave = ImGui.InputTextWithHint(
                "##hl_preset_name", "Mood name (e.g. Chill, Rave, Movie)",
                ref presetNameBuffer, 48, ImGuiInputTextFlags.EnterReturnsTrue);
            ImGui.SameLine(0f, 6f * scale);
            var trimmedPreset = presetNameBuffer.Trim();
            if (Chrome.NeonButton("Save Mood##hl_preset_save", Neon.Green, disabled: trimmedPreset.Length == 0) || (enterSave && trimmedPreset.Length > 0))
            {
                SaveLightingPreset(trimmedPreset, activeList, s.HouseId);
                presetNameBuffer = string.Empty;
            }

            var presets = cfg.LightingPresets;
            if (presets.Count > 0)
            {
                ImGui.Spacing();
                var delPresetAt = -1;
                var delW = ImGui.GetFrameHeight();
                for (var pi = 0; pi < presets.Count; pi++)
                {
                    ImGui.PushID(pi);
                    var preset = presets[pi];
                    var label = string.IsNullOrWhiteSpace(preset.Name) ? $"Mood {pi + 1}" : preset.Name;
                    var rowW = MathF.Max(80f, Chrome.CardInnerWidth - delW - 6f * scale);
                    if (Chrome.NeonButton(label + "##hl_papply", Neon.Accent, width: rowW))
                    {
                        if (ApplyLightingPreset(preset, activeList, s.HouseId))
                        {
                            if (isSharedDraft) PublishDraftSnapshot();
                            dirty = true;
                        }
                    }
                    ImGui.SameLine(0f, 6f * scale);
                    if (Chrome.NeonButton("X##hl_pdel", Neon.Red, width: delW))
                        delPresetAt = pi;
                    ImGui.PopID();
                }

                if (delPresetAt >= 0)
                {
                    presets.RemoveAt(delPresetAt);
                    cfg.Save();
                }
            }

            Chrome.EndCard();
        }
        else
        {

        Chrome.BeginCard();
        Chrome.SectionLabel("Media");

        innerW = Chrome.CardInnerWidth;
        var removeAt = -1;
        var now = plugin.RelayNow();
        var showing = s.SlideIndexAt(now);
        var btnSize = ImGui.GetFrameHeight();
        var itemGap = 4f * scale;

        for (var i = 0; i < s.Sources.Count; i++)
        {
            ImGui.PushID(i);

            var entry = s.Sources[i];
            var isWeb = Plugin.IsWebUrl(entry);
            var markerW = s.Sources.Count > 1 ? ImGui.CalcTextSize(">").X + itemGap : 0f;
            var btnsW = btnSize + itemGap + (isWeb ? btnSize + itemGap : 0f);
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
                if (Chrome.IconPill("rl", FontAwesomeIcon.Sync, btnSize, Neon.Accent))
                    plugin.ForgetContent(s.Sources[i]);
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("Reload cached media");
            }

            ImGui.SameLine(0f, itemGap);
            if (Chrome.IconPill("rm", FontAwesomeIcon.Times, btnSize, Neon.Red))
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

        ImGui.SameLine(0f, 8f * scale);
        if (Chrome.NeonButton("+ Notice", Neon.Accent)) { s.Sources.Add(Plugin.TextPrefix); dirty = true; }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(NoticeTooltip);

        var rotates = s.Sources.Count > 1
                      || (s.Sources.Count == 1 && Albums.IsAlbum(s.Sources[0])
                          && plugin.Albums.CountFor(s.Sources[0]) > 1);
        if (rotates)
        {
            ImGui.Spacing();
            var dwell = s.DwellSeconds;
            ImGui.SetNextItemWidth(controlW);
            if (ImGui.DragFloat("Interval (s)", ref dwell, 0.5f, 1f, 600f, "%.1f"))
            {
                s.DwellSeconds = Math.Clamp(dwell, 1f, 600f);
                dirty = true;
            }

            var change = (int)s.Change;
            ImGui.SetNextItemWidth(controlW);
            if (ImGui.Combo("Transition", ref change, ChangeLabels, ChangeLabels.Length))
            {
                s.Change = (ScreenPlacement.Transition)change;
                dirty = true;
            }

            if (s.Change != ScreenPlacement.Transition.Cut)
            {
                var fade = s.ChangeSeconds;
                ImGui.SetNextItemWidth(controlW);
                if (ImGui.SliderFloat("Duration (s)", ref fade, 0.1f, 5f, "%.1f"))
                {
                    s.ChangeSeconds = fade;
                    dirty = true;
                }
            }
        }

        Chrome.EndCard();
        }

        if (s.Kind is ScreenPlacement.EmitterKind.Video or ScreenPlacement.EmitterKind.Info)
        {
            Chrome.BeginCard();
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
                var ambInt = s.LightIntensity;
                ImGui.SetNextItemWidth(controlW);
                if (ImGui.SliderFloat("Intensity##amb_int", ref ambInt, 0.1f, 6.0f, "%.2f"))
                {
                    s.LightIntensity = ambInt;
                    dirty = true;
                }

                var ambRng = s.LightRange;
                ImGui.SetNextItemWidth(controlW);
                if (ImGui.SliderFloat("Radius (m)##amb_rng", ref ambRng, 2.0f, 25.0f, "%.1f"))
                {
                    s.LightRange = ambRng;
                    dirty = true;
                }

                var ambOff = s.LightOffset;
                ImGui.SetNextItemWidth(controlW);
                if (ImGui.SliderFloat("Front Offset (m)##amb_off", ref ambOff, 0.1f, 4.0f, "%.2f"))
                {
                    s.LightOffset = ambOff;
                    dirty = true;
                }
            }

            if (s.Kind == ScreenPlacement.EmitterKind.Info)
            {
                ImGui.Spacing();
                var glowPct = Math.Clamp(s.NeonGlow * 100f, 0f, 100f);
                ImGui.SetNextItemWidth(controlW);
                if (ImGui.SliderFloat("Neon Glow##info_glow", ref glowPct, 0f, 100f, "%.0f%%"))
                {
                    s.NeonGlow = Math.Clamp(glowPct / 100f, 0f, 1f);
                    dirty = true;
                }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("Soft colored bloom halo around bright strokes (great for transparent neon PNGs). Works with or without Ambient Bounce.");
            }
            Chrome.EndCard();
        }

        if (s.Kind is ScreenPlacement.EmitterKind.Video or ScreenPlacement.EmitterKind.Info)
        {

        Chrome.BeginCard();

        if (Chrome.NeonButton(showAppearance ? "Appearance  v##app_hdr" : "Appearance  >##app_hdr",
                              Neon.Accent, width: Chrome.CardInnerWidth))
            showAppearance = !showAppearance;

        if (showAppearance)
        {
            ImGui.Spacing();

            var surface = MatchSurface(s);
            var surfaceLabel = surface >= 0 ? SurfacePresets[surface].Name : "Custom";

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

            var brightness = s.Brightness;
            ImGui.SetNextItemWidth(controlW);
            if (ImGui.SliderFloat("Brightness", ref brightness, 0.05f, 2f, "%.2f"))
            {
                s.Brightness = brightness;
                dirty = true;
            }

            var opacity = s.Opacity;
            ImGui.SetNextItemWidth(controlW);
            if (ImGui.SliderFloat("Opacity", ref opacity, 0f, 1f, "%.2f"))
            {
                s.Opacity = opacity;
                dirty = true;
            }

            var thickness = s.Thickness;
            ImGui.SetNextItemWidth(controlW);
            if (ImGui.SliderFloat("Thickness", ref thickness, 0f, 0.30f, "%.3f m"))
            {
                s.Thickness = thickness;
                dirty = true;
            }

            if (s.Thickness > 0.0005f)
            {
                var edgeColour = s.EdgeColour;
                ImGui.SetNextItemWidth(controlW);
                if (ImGui.ColorEdit3("Edge Colour", ref edgeColour))
                {
                    s.EdgeColour = edgeColour;
                    dirty = true;
                }
            }

            var contrast = s.Contrast;
            ImGui.SetNextItemWidth(controlW);
            if (ImGui.SliderFloat("Contrast", ref contrast, 0f, 2f, "%.2f"))
            {
                s.Contrast = contrast;
                dirty = true;
            }

            var saturation = s.Saturation;
            ImGui.SetNextItemWidth(controlW);
            if (ImGui.SliderFloat("Saturation", ref saturation, 0f, 2f, "%.2f"))
            {
                s.Saturation = saturation;
                dirty = true;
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
            if (ImGui.SliderFloat("Edge Feather", ref edge, 0f, 0.5f, "%.2f"))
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

    private static bool AxisRow(string id, string label, float value, float step, out float next)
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
        if (ImGui.DragFloat("##v", ref next, 0.01f, 0f, 0f, "%.3f"))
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

    private void PlaceInFrontOfPlayer(GameView.HouseLocation? location, bool addToShared)
    {
        var player = Plugin.Objects.LocalPlayer;
        if (player is null || location is null) return;

        var yaw = player.Rotation;
        var forward = new Vector3(MathF.Sin(yaw), 0f, MathF.Cos(yaw));

        var count = addToShared ? draftScreens.Count : plugin.Config.Screens.Count;
        var screen = new ScreenPlacement
        {
            Name = $"Device {count + 1}",
            Position = player.Position + forward * 2.0f + new Vector3(0f, 1.3f, 0f),
            HouseId = location.Value.Id,
            FitToImage = false,
            Fit = ScreenPlacement.Fitting.Letterbox,
            AmbientLight = true,
        };
        screen.FaceToward(player.Position);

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
        kindExpanded[(int)screen.Kind] = true;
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
        if (isSharedDraft && list.Count >= RoomService.MaxScreensPerRoom) return;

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
