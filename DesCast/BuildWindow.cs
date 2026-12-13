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

    private static readonly string[] PriorityLabels = { "Low", "Normal", "High", "Top" };
    private static readonly string[] IdleModeLabels = { "No Source", "Bouncing DVD" };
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
        if (!IsOpen || SelectedScreen is not { } s) { gizmo.Reset(); return; }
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

        if (Interlocked.Exchange(ref saveSucceededFlag, 0) != 0)
        {
            draftDirty = false;
            draftConflict = false;
            if (plugin.Rooms.FindRoom(draftRoomId) is { } updatedRoom)
                draftBaseRevision = Math.Max(draftBaseRevision, updatedRoom.Revision);
        }
        if (Interlocked.Exchange(ref saveConflictFlag, 0) != 0)
            draftConflict = true;

        var sharedRoom = location is { } syncLoc && canPlace
            ? plugin.Rooms.EditableSharedRoomFor(syncLoc.Id.ToString())
            : null;

        if (location is { } activeLoc && sharedRoom is not null)
        {
            if (draftRoomId != sharedRoom.Id || draftHouseId != activeLoc.Id)
                LoadSharedDraft(sharedRoom, activeLoc.Id);
            else if (sharedRoom.Revision != draftBaseRevision)
            {
                if (!draftDirty)
                    LoadSharedDraft(sharedRoom, activeLoc.Id);
                else
                    draftConflict = true;
            }
            plugin.Rooms.SuppressedRoomId = draftRoomId;
        }
        else if (!draftDirty || sharedRoom is null)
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

        DrawHeaderActions(actionsRightX, location, canPlace, mineCount, sharedRoom);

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
            else
            {
                DrawBody(cfg, loc, canPlace, mineCount, sharedRoom);
            }
        }
        ImGui.EndChild();
    }

    private void DrawHeaderActions(
        float closeLocalX, GameView.HouseLocation? location, bool canPlace, int mineCount,
        ServerRoom? sharedRoom)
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

        var hasExportable = mineCount > 0 || (sharedRoom is not null && draftScreens.Count > 0);
        ImGui.SetCursorPos(new Vector2(exportX, exportY));
        if (Chrome.IconPill("##export", FontAwesomeIcon.Copy, btnBox, Neon.Accent,
                            disabled: !hasExportable, subtle: true)
            && location is { } exportLoc)
        {
            var sourceList = mineCount > 0
                ? plugin.Config.Screens.FindAll(s => exportLoc.Matches(s))
                : new List<ScreenPlacement>(draftScreens);
            ImGui.SetClipboardText(plugin.ExportManifest(sourceList, plugin.DescribeLocation(exportLoc)));
            copiedAt = DateTimeOffset.UtcNow;
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Export room JSON");

        ImGui.SetCursorPos(new Vector2(addX, addY));
        if (Chrome.NeonButton(addLabel, Neon.Green, primary: true, disabled: !canPlace))
            PlaceInFrontOfPlayer(location, addToShared: sharedRoom is not null && (editingShared || mineCount == 0));
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(canPlace ? "Place a new device in front of you" : "No build permission here");
    }

    private void DrawBody(
        Configuration cfg, GameView.HouseLocation loc, bool canPlace, int mineCount, ServerRoom? sharedRoom)
    {
        ImGui.TextColored(Neon.Dim, plugin.DescribeLocation(loc));
        if (DateTimeOffset.UtcNow - copiedAt < TimeSpan.FromSeconds(2))
        {
            ImGui.SameLine();
            ImGui.TextColored(Neon.Green, "Copied");
        }
        ImGui.Spacing();

        if (sharedRoom is not null && draftRoomId == sharedRoom.Id)
        {
            Chrome.BeginCard();
            Chrome.SectionLabel($"Shared Room: {sharedRoom.Name} (Editor)");

            if (draftConflict)
            {
                Ui.ErrorText("Updated by another editor — reload latest or save to overwrite.");
                if (Chrome.NeonButton("Reload Latest", Neon.Amber))
                    LoadSharedDraft(sharedRoom, loc.Id);
                ImGui.Spacing();
            }

            if (draftScreens.Count == 0)
            {
                ImGui.TextColored(Neon.Dim, "No devices in this shared room.");
            }
            else
            {
                for (var i = 0; i < draftScreens.Count; i++)
                {
                    var item = draftScreens[i];
                    ImGui.PushID(10000 + i);
                    if (ImGui.Selectable($"{item.Name}##shared_sel", editingShared && draftSelected == i)
                        && (!editingShared || draftSelected != i))
                    {
                        editingShared = true;
                        draftSelected = i;
                        selected = -1;
                        gizmo.Reset();
                    }
                    ImGui.PopID();
                }
            }

            ImGui.Spacing();
            var busy = plugin.Rooms.Busy;
            if (Chrome.NeonButton("Save to Room", Neon.Green, primary: true, disabled: !draftDirty || busy))
            {
                var payload = new List<ManifestScreen>(draftScreens.Count);
                for (var i = 0; i < draftScreens.Count; i++)
                    payload.Add(ManifestScreen.From(draftScreens[i], string.Empty));
                plugin.Rooms.SaveScreens(sharedRoom, payload, (ok, conflict) =>
                {
                    if (ok) Interlocked.Exchange(ref saveSucceededFlag, 1);
                    else if (conflict) Interlocked.Exchange(ref saveConflictFlag, 1);
                });
            }
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(draftDirty ? "Save changes directly to this shared room" : "No unsaved changes");

            ImGui.SameLine();
            if (Chrome.NeonButton("Discard", Neon.Dim, disabled: !draftDirty || busy))
                LoadSharedDraft(sharedRoom, loc.Id);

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

        if (mineCount > 0 || sharedRoom is null)
        {
            Chrome.BeginCard();
            Chrome.SectionLabel("Devices");

            var anyLocal = false;
            for (var i = 0; i < cfg.Screens.Count; i++)
            {
                var item = cfg.Screens[i];
                if (!loc.Matches(item)) continue;
                anyLocal = true;

                ImGui.PushID(i);
                if (ImGui.Selectable($"{item.Name}##sel", !editingShared && selected == i)
                    && (editingShared || selected != i))
                {
                    editingShared = false;
                    selected = i;
                    draftSelected = -1;
                    gizmo.Reset();
                }
                ImGui.PopID();
            }

            if (!anyLocal)
                ImGui.TextColored(Neon.Dim, "No local devices in this room.");

            var shared = 0;
            foreach (var sh in plugin.Rooms.Screens)
            {
                if (!loc.Matches(sh)) continue;
                if (shared++ == 0)
                {
                    ImGui.Spacing();
                    ImGui.TextColored(Neon.Dim, "Shared (read-only):");
                }
                ImGui.TextColored(Neon.Dim, $"  {sh.Name}  ({Ui.Count(sh.Sources.Count, "image")})");
            }
            if (shared > 0 && ImGui.IsItemHovered())
                ImGui.SetTooltip("Published by the room owner.");

            Chrome.EndCard();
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

    private void DrawEditor(ScreenPlacement s, Configuration cfg, bool isSharedDraft)
    {
        var dirty = false;
        var scale = Chrome.Scale;
        var innerW = Chrome.CardInnerWidth;
        var controlW = MathF.Min(180f * scale, innerW * 0.55f);

        Chrome.BeginCard();
        Chrome.SectionLabel("Transform");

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
            }
            s.Kind = nextKind;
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

            var fit = s.FitToImage;
            var fitRowY = ImGui.GetCursorPosY();
            if (Chrome.Toggle("##fit", ref fit)) { s.FitToImage = fit; dirty = true; }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Fit panel proportions to the image within its width and height bounds");
            ImGui.SameLine(0f, 6f * scale);
            ImGui.SetCursorPosY(fitRowY + textOffsetY);
            ImGui.TextUnformatted("Auto Aspect");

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
                if (ImGui.BeginCombo("Aspect Preset", s.DescribeAspect(plugin.AspectOf(s))))
                {
                    foreach (var (shapeName, pw, ph) in ScreenPlacement.AspectPresets)
                    {
                        if (!ImGui.Selectable(shapeName)) continue;
                        s.Height = s.Width * ph / pw;
                        dirty = true;
                    }
                    ImGui.EndCombo();
                }

                var fitting = (int)s.Fit;
                ImGui.SetNextItemWidth(controlW);
                if (ImGui.Combo("Fit Mode", ref fitting, FitLabels, FitLabels.Length))
                {
                    s.Fit = (ScreenPlacement.Fitting)fitting;
                    dirty = true;
                }
            }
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
            Chrome.BeginCard();
            Chrome.SectionLabel("House Light");

            var lCol = s.LightColor;
            ImGui.SetNextItemWidth(controlW);
            if (ImGui.ColorEdit3("Color##hlcol", ref lCol))
            {
                s.LightColor = lCol;
                dirty = true;
            }

            var lInt = s.LightIntensity;
            ImGui.SetNextItemWidth(controlW);
            if (ImGui.SliderFloat("Intensity##hl_int", ref lInt, 0.1f, 8.0f, "%.2f"))
            {
                s.LightIntensity = lInt;
                dirty = true;
            }

            var lRng = s.LightRange;
            ImGui.SetNextItemWidth(controlW);
            if (ImGui.SliderFloat("Radius (m)##hl_rng", ref lRng, 1.5f, 30.0f, "%.1f"))
            {
                s.LightRange = lRng;
                dirty = true;
            }

            var lFade = s.LightFadeSeconds;
            ImGui.SetNextItemWidth(controlW);
            if (ImGui.SliderFloat("Fade Up (s)##hl_fade", ref lFade, 0.5f, 5.0f, "%.1f"))
            {
                s.LightFadeSeconds = lFade;
                dirty = true;
            }

            var statusText = !s.Powered ? "Off"
                : s.LightDimmed ? "Dimmed (channel playing)"
                : "Lit (standby)";
            var statusCol = !s.Powered ? Neon.Dim : s.LightDimmed ? Neon.Amber : Neon.Green;
            ImGui.TextColored(statusCol, statusText);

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

        if (s.Kind == ScreenPlacement.EmitterKind.Video)
        {
            Chrome.BeginCard();
            var amb = s.AmbientLight;
            var ambY = ImGui.GetCursorPosY();
            if (Chrome.Toggle("##amb_tog", ref amb)) { s.AmbientLight = amb; dirty = true; }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Cast a real-time point light in front of this screen matched to the video's colors");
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
                if (ImGui.SliderFloat("Front Offset (m)##amb_off", ref ambOff, 0.5f, 4.0f, "%.2f"))
                {
                    s.LightOffset = ambOff;
                    dirty = true;
                }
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
