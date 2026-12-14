using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Windowing;
using DesCast.UI;

namespace DesCast;

public sealed class PlacementWindow : Window
{
    private readonly Plugin plugin;
    private readonly Chrome.WindowScaler scaler = new(new Vector2(390, 320), new Vector2(430, 520), new Vector2(720, 1100));

    internal bool Minimized { get; set; }

    private DateTimeOffset copiedAt = DateTimeOffset.MinValue;
    private string copiedMessage = string.Empty;

    private string urlBuffer = string.Empty;
    private string lastConfigUrl = string.Empty;

    private string renaming = string.Empty;
    private string renameBuffer = string.Empty;

    private bool focusRename;

    private string expanded = string.Empty;
    private string grantBuffer = string.Empty;
    private string confirmDelete = string.Empty;
    private string evictConfirmId = string.Empty;

    private bool sharing;
    private string shareName = string.Empty;
    private int shareVisibility;

    private static readonly string[] VisibilityLabels =
    {
        "Private",
        "Public",
        "Whitelist",
    };

    private static readonly RoomVisibility[] VisibilityValues =
    {
        RoomVisibility.Private,
        RoomVisibility.Public,
        RoomVisibility.Whitelist,
    };

    private static readonly string[] NameSuggestions =
    {
        "My Home",
        "Private Chambers",
        "Apartment",
        "Venue",
    };

    public PlacementWindow(Plugin plugin)
        : base("DesCast##descast-main")
    {
        this.plugin = plugin;
        RespectCloseHotkey = true;
        Flags = ImGuiWindowFlags.NoTitleBar
              | ImGuiWindowFlags.NoCollapse
              | ImGuiWindowFlags.NoBackground
              | ImGuiWindowFlags.NoScrollbar
              | ImGuiWindowFlags.NoScrollWithMouse;

        lastConfigUrl = plugin.Config.RelayUrl;
        urlBuffer = lastConfigUrl;
    }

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

        var here = plugin.Game.GetLocation();
        var sub = here is { } w
            ? (w.RoomNumber > 0
                ? $"W{w.WardNumber} · P{w.PlotNumber} · R{w.RoomNumber}"
                : $"W{w.WardNumber} · P{w.PlotNumber}")
            : null;

        var min = Minimized;
        if (Chrome.WindowHeader("DesCast", min ? null : sub, ref min, out var actionsRightX, out var bodyTopY))
            IsOpen = false;
        Minimized = min;

        if (Minimized) return;

        var rooms = plugin.Rooms;
        var btnBox = Chrome.HeaderButtonBox;
        var btnLocalY = MathF.Round((Chrome.HeaderHeight - btnBox) * 0.5f);
        ImGui.SetCursorPos(new Vector2(actionsRightX - btnBox - 6f * Chrome.Scale, btnLocalY));
        if (Chrome.IconPill("##refresh", FontAwesomeIcon.Sync, btnBox, Neon.Accent,
                disabled: rooms.Busy, subtle: true))
            rooms.RefreshNow();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Refresh rooms");

        var pad = Chrome.Pad;
        var footerH = 44f * Chrome.TextScale;
        var bodyH = MathF.Max(80f, size.Y - bodyTopY - footerH - pad);

        ImGui.SetCursorPos(new Vector2(pad, bodyTopY));
        if (ImGui.BeginChild("##rooms-body", new Vector2(size.X - pad * 2f, bodyH), false))
        {
            var deps = plugin.Deps;
            if (!deps.AllReady || deps.Busy)
                DrawDepsOnboarding();

            var cfg = plugin.Config;
            if (cfg.RelayUrl.Trim().Length == 0 || !plugin.Identity.Have)
            {
                DrawSetupPrompt();
            }
            else
            {
                DrawRoomList(here);
                DrawShare(here);
            }
        }
        ImGui.EndChild();

        DrawFooter(pos, size, pad, footerH, btnBox, here);
    }

    private void DrawSetupPrompt()
    {
        var cfg = plugin.Config;
        if (!string.Equals(cfg.RelayUrl, lastConfigUrl, StringComparison.Ordinal))
        {
            lastConfigUrl = cfg.RelayUrl;
            urlBuffer = cfg.RelayUrl;
        }

        Chrome.BeginCard();

        if (cfg.RelayUrl.Trim().Length == 0)
        {
            ImGui.TextWrapped("Enter your DesCast server URL to see shared rooms automatically:");
            ImGui.Spacing();

            ImGui.SetNextItemWidth(Chrome.CardInnerWidth);
            var submitted = ImGui.InputTextWithHint("##relay-url", "https://...", ref urlBuffer,
                256, ImGuiInputTextFlags.EnterReturnsTrue);

            ImGui.Spacing();
            var trimmed = urlBuffer.Trim();
            if (Chrome.NeonButton("Connect", Neon.Green, primary: true, disabled: trimmed.Length == 0))
                submitted = true;

            if (submitted && trimmed.Length > 0)
            {
                cfg.RelayUrl = trimmed;
                cfg.RelayEnabled = true;
                cfg.Save();
                lastConfigUrl = trimmed;
                if (!plugin.Deps.AllReady && !plugin.Deps.Busy)
                    plugin.Deps.Begin();
            }
        }
        else
        {
            ImGui.TextWrapped(plugin.Identity.Message ?? "Connecting to server…");
            ImGui.Spacing();

            if (Chrome.NeonButton("Open Settings", Neon.Accent))
                plugin.SettingsWindowOpen = true;
        }

        Chrome.EndCard();
    }

    private void DrawDepsOnboarding()
    {
        var deps = plugin.Deps;
        var snap = deps.Snapshot;
        var anyFailed = false;
        var barW = Chrome.CardInnerWidth;
        var barH = MathF.Max(4f, 5f * Chrome.Scale);

        Chrome.BeginCard();
        Chrome.SectionLabel("Media Setup");
        ImGui.Spacing();

        if (!deps.Busy && !deps.AllReady)
        {
            ImGui.TextWrapped("One-time download (~270 MB) needed for video and audio.");
            ImGui.Spacing();
        }

        for (var i = 0; i < snap.Count; i++)
        {
            var item = snap[i];
            if (item.State == DependencyState.Failed)
                anyFailed = true;

            if (item.State == DependencyState.Failed)
                Ui.ErrorText(item.Describe());
            else if (item.State == DependencyState.Ready)
                ImGui.TextColored(Neon.Green, $"{item.Label}: ready");
            else
                ImGui.TextUnformatted(item.Describe());

            if (item.State is DependencyState.Downloading or DependencyState.Extracting or DependencyState.Updating)
            {
                var at = ImGui.GetCursorScreenPos();
                var max = new Vector2(at.X + barW, at.Y + barH);
                var draw = ImGui.GetWindowDrawList();
                draw.AddRectFilled(at, max, Neon.U(Neon.Well), 999f);

                var frac = item.State == DependencyState.Downloading && item.BytesTotal > 0
                    ? Math.Clamp((float)(item.BytesDone / (double)item.BytesTotal), 0.04f, 1f)
                    : 1f;
                draw.AddRectFilled(
                    at, new Vector2(at.X + MathF.Max(barH, barW * frac), max.Y),
                    Neon.U(Neon.Accent), 999f);
                ImGui.Dummy(new Vector2(barW, barH));
                ImGui.Spacing();
            }
        }

        if (!deps.Busy && !deps.AllReady)
        {
            ImGui.Spacing();
            if (Chrome.NeonButton(anyFailed ? "Retry Install" : "Install Media Tools",
                                  Neon.Green, primary: true))
                deps.Begin();
        }

        Chrome.EndCard();
    }

    private void DrawRoomList(GameView.HouseLocation? here)
    {
        var rooms = plugin.Rooms;
        var hereId = here is { } loc ? loc.Id.ToString() : string.Empty;

        var hadStatus = false;
        if (rooms.Progress is { } progress)
        {
            ImGui.TextDisabled(progress);
            hadStatus = true;
        }

        if (rooms.LastError is { } error)
        {
            Ui.ErrorText(error);
            hadStatus = true;
        }
        else if (rooms.FromCache)
        {
            ImGui.TextDisabled("Offline cache — showing last saved rooms");
            hadStatus = true;
        }

        if (hadStatus) ImGui.Spacing();

        var held = rooms.Rooms;
        if (held.Count == 0)
        {
            ImGui.TextDisabled(rooms.LoadedAt is null ? "Asking server…" : "No shared rooms yet.");
            return;
        }

        var inThisHouse = hereId.Length == 0 ? 0 : CountIn(held, hereId);
        var mineElsewhere = 0;
        for (var i = 0; i < held.Count; i++)
        {
            var r = held[i];
            if (r.HouseId != hereId && (r.Mine || r.CanEdit))
                mineElsewhere++;
        }

        if (inThisHouse == 0 && mineElsewhere == 0)
        {
            ImGui.TextDisabled("No rooms here — share this house below, or visit a shared room.");
            return;
        }

        if (inThisHouse > 0)
        {
            Chrome.SectionLabel("THIS HOUSE");
            ImGui.Spacing();
            for (var i = 0; i < held.Count; i++)
                if (held[i].HouseId == hereId) DrawRoom(i, held[i], hereId);
        }

        if (mineElsewhere > 0)
        {
            if (inThisHouse > 0) ImGui.Spacing();
            Chrome.SectionLabel("YOUR ROOMS");
            ImGui.Spacing();
            for (var i = 0; i < held.Count; i++)
            {
                var r = held[i];
                if (r.HouseId != hereId && (r.Mine || r.CanEdit))
                    DrawRoom(i, r, hereId);
            }
        }
    }

    private static int CountIn(IReadOnlyList<ServerRoom> rooms, string houseId)
    {
        var n = 0;
        foreach (var room in rooms)
            if (room.HouseId == houseId) n++;
        return n;
    }

    private void DrawRoom(int index, ServerRoom room, string hereId)
    {
        var cfg = plugin.Config;
        var paused = cfg.IsPaused(room.Id);
        var highlighted = !paused && hereId.Length > 0 && room.HouseId == hereId;

        ImGui.PushID(1000 + index);
        Chrome.BeginCard();

        if (renaming == room.Id)
        {
            DrawRenameBox(room.Id);
        }
        else
        {
            var label = cfg.NameFor(room.Id);
            if (label.Length == 0) label = room.Name;
            if (label.Length == 0) label = "Unnamed Room";

            var innerW = Chrome.CardInnerWidth;
            var btnBox = MathF.Round(26f * Chrome.Scale);
            var gap = 6f * Chrome.Scale;
            var btnsW = btnBox * 2f + gap;
            var labelW = MathF.Max(60f, innerW - btnsW - gap);

            var rowOrigin = ImGui.GetCursorScreenPos();
            ImGui.Selectable("##row", false, ImGuiSelectableFlags.None, new Vector2(labelW, btnBox));
            if (ImGui.IsItemClicked(ImGuiMouseButton.Right)) StartRename(room.Id);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Right-click to rename locally");

            var rowMin = ImGui.GetItemRectMin();
            var fitted = Chrome.Fit(label, MathF.Max(40f, labelW - 8f * Chrome.Scale));
            var textH = ImGui.GetTextLineHeight();
            ImGui.GetWindowDrawList().AddText(
                new Vector2(rowMin.X + 4f * Chrome.Scale, rowMin.Y + (btnBox - textH) * 0.5f),
                Neon.U(paused ? Neon.Dim : Neon.Body), fitted);

            ImGui.SetCursorScreenPos(new Vector2(rowOrigin.X + innerW - btnsW, rowOrigin.Y));
            if (Chrome.IconPill("##pause", paused ? FontAwesomeIcon.Play : FontAwesomeIcon.Pause,
                    btnBox, Neon.Accent, lit: paused))
            {
                cfg.RoomPaused[room.Id] = !paused;
                cfg.Save();
                plugin.Rooms.RefreshFlattened();
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(paused ? "Resume showing devices" : "Pause devices locally");

            ImGui.SetCursorScreenPos(new Vector2(rowOrigin.X + innerW - btnBox, rowOrigin.Y));
            if (Chrome.IconPill("##menu", FontAwesomeIcon.Bars, btnBox, Neon.Accent))
                ImGui.OpenPopup("row-menu");
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Room options");

            var metaPos = ImGui.GetCursorScreenPos();
            var metaText = paused ? "Paused" : Ui.Count(room.Placements.Count, "device");
            var metaSize = ImGui.CalcTextSize(metaText);

            float pillH;
            using (Chrome.PushLabelFont())
                pillH = ImGui.GetTextLineHeight() + 5f * Chrome.Scale;

            var lineH = MathF.Max(metaSize.Y, pillH);
            var textOffsetX = 4f * Chrome.Scale;
            ImGui.GetWindowDrawList().AddText(
                new Vector2(metaPos.X + textOffsetX, metaPos.Y + (lineH - metaSize.Y) * 0.5f),
                Neon.U(Neon.Dim), metaText);

            var pillX = metaPos.X + textOffsetX + metaSize.X + 8f * Chrome.Scale;
            var pillY = metaPos.Y + (lineH - pillH) * 0.5f;
            var pillGap = 6f * Chrome.Scale;
            var maxPillX = metaPos.X + innerW;

            if (room.Mine)
            {
                pillX = DrawTagIfFits(pillX, pillY, maxPillX, pillGap, "Owner");
                var visTag = room.Visibility switch
                {
                    RoomVisibility.Public => "Public",
                    RoomVisibility.Whitelist => "Whitelist",
                    _ => "Private",
                };
                pillX = DrawTagIfFits(pillX, pillY, maxPillX, pillGap, visTag);
            }
            else if (room.CanEdit)
            {
                pillX = DrawTagIfFits(pillX, pillY, maxPillX, pillGap, "Editor");
            }

            if (paused)
                DrawTagIfFits(pillX, pillY, maxPillX, pillGap, "Paused");

            ImGui.Dummy(new Vector2(innerW, lineH));

            if (room.Unplaceable > 0)
            {
                ImGui.Spacing();
                Ui.ErrorText($"{Ui.Count(room.Unplaceable, "device")} could not be placed in any known house.");
            }

            if (expanded == room.Id)
                DrawAccessPanel(room);
        }

        Chrome.EndCard(highlighted: highlighted);
        DrawRoomMenu(room);
        ImGui.PopID();
    }

    private static float DrawTagIfFits(float x, float y, float maxRight, float gap, string text)
    {
        var w = Chrome.MeasureTagPill(text);
        if (x + w > maxRight) return x;
        Chrome.TagPill(new Vector2(x, y), text);
        return x + w + gap;
    }

    private void DrawRoomMenu(ServerRoom room)
    {
        if (!ImGui.BeginPopup("row-menu")) return;

        if (ImGui.MenuItem("Rename locally")) StartRename(room.Id);

        if (plugin.Config.NameFor(room.Id).Length > 0 && ImGui.MenuItem("Reset to owner's name"))
        {
            plugin.Config.RoomNames.Remove(room.Id);
            plugin.Config.Save();
            plugin.ForgetTagNames();
        }

        if (ImGui.MenuItem("Copy room ID"))
        {
            ImGui.SetClipboardText(room.Id);
            Copied("Room ID");
        }

        if (room.Mine)
        {
            ImGui.Separator();
            if (ImGui.MenuItem("Access & sharing"))
            {
                expanded = expanded == room.Id ? string.Empty : room.Id;
                grantBuffer = string.Empty;
            }

            if (ImGui.MenuItem("Delete room"))
            {
                expanded = room.Id;
                confirmDelete = room.Id;
            }
        }

        ImGui.EndPopup();
    }

    private void DrawAccessPanel(ServerRoom room)
    {
        var cfg = plugin.Config;
        var rooms = plugin.Rooms;
        var innerW = Chrome.CardInnerWidth;

        ImGui.Spacing();
        Chrome.Rule(ImGui.GetCursorScreenPos(), innerW);
        ImGui.Dummy(new Vector2(0f, 6f * Chrome.Scale));

        var current = Array.IndexOf(VisibilityValues, room.Visibility);
        if (current < 0) current = 0;

        ImGui.SetNextItemWidth(MathF.Min(220f * Chrome.Scale, innerW));
        if (ImGui.Combo("##who", ref current, VisibilityLabels, VisibilityLabels.Length))
            rooms.Replace(room, visibility: VisibilityValues[current]);

        if (room.Visibility is RoomVisibility.Whitelist or RoomVisibility.Public)
        {
            var isPublic = room.Visibility == RoomVisibility.Public;
            ImGui.Spacing();
            Chrome.SectionLabel(isPublic ? "Editors (can modify devices)" : "Whitelist & Editors");

            if (room.Grants.Count == 0)
                ImGui.TextDisabled(isPublic ? "No editors added yet." : "No one added yet.");

            var smallBox = MathF.Round(24f * Chrome.Scale);
            var roleW = MathF.Round(56f * Chrome.Scale);
            var uidGap = 6f * Chrome.Scale;
            var uidLabelW = MathF.Max(60f, innerW - roleW - smallBox - uidGap * 2f);

            foreach (var uid in room.Grants)
            {
                var isEditor = room.IsEditor(uid);
                ImGui.PushID(uid);

                if (renaming == uid)
                {
                    DrawRenameBox(uid);
                }
                else
                {
                    var rowOrigin = ImGui.GetCursorScreenPos();
                    ImGui.Selectable("##uid", false, ImGuiSelectableFlags.None,
                        new Vector2(uidLabelW, smallBox));
                    if (ImGui.IsItemClicked(ImGuiMouseButton.Right)) StartRename(uid);
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip("Right-click to rename locally");

                    var nick = cfg.NameFor(uid);
                    var display = nick.Length > 0 ? $"{nick} ({uid})" : uid;
                    var fitted = Chrome.Fit(display, MathF.Max(40f, uidLabelW - 8f * Chrome.Scale));
                    var itemMin = ImGui.GetItemRectMin();
                    ImGui.GetWindowDrawList().AddText(
                        new Vector2(itemMin.X + 4f * Chrome.Scale,
                            itemMin.Y + (smallBox - ImGui.GetTextLineHeight()) * 0.5f),
                        Neon.U(Neon.Body), fitted);

                    ImGui.SetCursorScreenPos(new Vector2(rowOrigin.X + innerW - smallBox - uidGap - roleW, rowOrigin.Y));
                    if (Chrome.NeonButton(isEditor ? "Editor##role" : "Viewer##role",
                            isEditor ? Neon.Green : Neon.Dim, width: roleW, disabled: rooms.Busy))
                        rooms.Grant(room.Id, uid, editor: !isEditor);
                    if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                        ImGui.SetTooltip(isEditor ? "Click to demote to Viewer" : "Click to promote to Editor");

                    ImGui.SetCursorScreenPos(new Vector2(rowOrigin.X + innerW - smallBox, rowOrigin.Y));
                    if (Chrome.IconPill("##revoke", FontAwesomeIcon.Times, smallBox, Neon.Red))
                        rooms.Revoke(room.Id, uid);
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip("Remove access");
                }

                ImGui.PopID();
            }

            ImGui.Spacing();
            var addBox = MathF.Round(ImGui.GetFrameHeight());
            ImGui.SetNextItemWidth(MathF.Max(80f, innerW - addBox - uidGap));
            var add = ImGui.InputTextWithHint("##grant", isPublic ? "Add Editor ID" : "User ID",
                ref grantBuffer, 32, ImGuiInputTextFlags.EnterReturnsTrue);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("8-character DesCast ID (must have connected at least once).");

            ImGui.SameLine(0f, uidGap);
            if (Chrome.IconPill("##addgrant", FontAwesomeIcon.Plus, addBox, Neon.Green))
                add = true;
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(isPublic ? "Grant editor access" : "Grant access");

            if (add)
            {
                if (grantBuffer.Trim().Length > 0)
                    rooms.Grant(room.Id, grantBuffer, editor: isPublic);
                grantBuffer = string.Empty;
            }
        }

        if (room.IsLandlord)
        {
            ImGui.Spacing();
            Chrome.Rule(ImGui.GetCursorScreenPos(), innerW);
            ImGui.Dummy(new Vector2(0f, 6f * Chrome.Scale));
            Chrome.SectionLabel("FC Chambers");

            if (Chrome.NeonButton("Check Chambers", Neon.Accent, disabled: rooms.Busy))
            {
                evictConfirmId = string.Empty;
                rooms.FetchChambers(room.Id);
            }
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip("List DesCast rooms registered inside child FC chambers of this estate");

            if (rooms.ChambersFor(room.Id) is { } chambers)
            {
                ImGui.Spacing();
                if (chambers.Count == 0)
                {
                    ImGui.TextDisabled("No registered FC chambers found on this plot.");
                }
                else
                {
                    foreach (var c in chambers)
                    {
                        ImGui.PushID($"chm_{c.Id}");
                        var chmLabel = c.Name.Length > 0 ? c.Name : "Unnamed";
                        ImGui.TextUnformatted($"Room {c.RoomNumber} — {chmLabel} ({Ui.Count(c.ScreenCount, "device")})");
                        if (evictConfirmId == c.Id)
                        {
                            Ui.ErrorText($"Permanently delete Room {c.RoomNumber}'s DesCast room?");
                            if (Chrome.NeonButton("Confirm Evict", Neon.Red, primary: true, disabled: rooms.Busy))
                            {
                                rooms.EvictChamber(room.Id, c.Id);
                                evictConfirmId = string.Empty;
                            }
                            ImGui.SameLine();
                            if (Chrome.NeonButton("Cancel##evict_cancel", Neon.Dim))
                                evictConfirmId = string.Empty;
                        }
                        else
                        {
                            ImGui.SameLine();
                            if (Chrome.NeonButton("Evict", Neon.Red, disabled: rooms.Busy))
                                evictConfirmId = c.Id;
                        }
                        ImGui.PopID();
                    }
                }
            }
        }

        if (confirmDelete == room.Id)
        {
            ImGui.Spacing();
            Ui.ErrorText("Delete this room and its whitelist? This cannot be undone.");
            if (Chrome.NeonButton("Delete Room", Neon.Red, primary: true))
            {
                rooms.DeleteDeliberately(room.Id);
                confirmDelete = string.Empty;
                expanded = string.Empty;
            }
            ImGui.SameLine();
            if (Chrome.NeonButton("Keep Room", Neon.Dim))
                confirmDelete = string.Empty;
        }
    }

    private void DrawShare(GameView.HouseLocation? here)
    {
        if (here is not { } location || !plugin.Game.CanPlaceHere()) return;

        var rooms = plugin.Rooms;
        var houseId = location.Id.ToString();
        var existing = rooms.MyRoomIdFor(houseId);
        var sharedEditable = existing is null ? rooms.EditableSharedRoomFor(houseId) : null;
        var count = CountScreensIn(location);

        ImGui.Spacing();
        Chrome.BeginCard();

        if (existing is { } held && rooms.LoadedAt is not null && !Holds(rooms.Rooms, held))
        {
            Ui.ErrorText("This house's published room is no longer on the server.");
            if (Chrome.NeonButton("Reset Room Link", Neon.Accent))
                rooms.ForgetMyRoomId(houseId);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Unlinks the missing room so you can publish a new one.");
        }
        else if (sharedEditable is not null && count == 0)
        {
            ImGui.TextWrapped($"You are an Editor on \"{sharedEditable.Name}\" — use Edit Devices to update it.");
        }
        else if (count == 0)
        {
            ImGui.TextDisabled("Add a device to publish this room.");
        }
        else if (!sharing)
        {
            var btnLabel = existing is null
                ? "Publish Room"
                : $"Update Room ({Ui.Count(count, "device")})";

            if (Chrome.NeonButton(btnLabel, Neon.Green, primary: true))
            {
                sharing = true;
                shareName = NameOf(existing);
                shareVisibility = VisibilityOf(existing, rooms);
            }

            if (rooms.Message is { } said)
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
            var go = ImGui.InputTextWithHint("##sharename", "Room name", ref shareName,
                RoomService.MaxNameChars, ImGuiInputTextFlags.EnterReturnsTrue);

            ImGui.SameLine(0f, gap);
            ImGui.SetNextItemWidth(comboW);
            ImGui.Combo("##sharewho", ref shareVisibility, VisibilityLabels, VisibilityLabels.Length);

            if (shareName.Trim().Length == 0)
            {
                ImGui.Spacing();
                var curX = 0f;
                for (var i = 0; i < NameSuggestions.Length; i++)
                {
                    var suggestion = NameSuggestions[i];
                    var btnW = ImGui.CalcTextSize(suggestion).X + 24f * Chrome.Scale;
                    if (i > 0 && curX + btnW <= innerW)
                        ImGui.SameLine(0f, gap);
                    else
                        curX = 0f;

                    if (Chrome.NeonButton(suggestion, Neon.Accent))
                        shareName = suggestion;
                    curX += btnW + gap;
                }
            }

            ImGui.Spacing();
            if (Chrome.NeonButton(existing is null ? "Publish" : "Update", Neon.Green,
                    primary: true, disabled: rooms.Busy))
                go = true;

            ImGui.SameLine();
            if (Chrome.NeonButton("Cancel", Neon.Dim))
            {
                sharing = false;
                shareName = string.Empty;
            }

            var payload = ScreensIn(location);
            if (RoomService.WhyUnpublishable(payload) is { } problem)
                Ui.ErrorText(problem);

            if (go && !rooms.Busy)
            {
                plugin.Rooms.Publish(houseId, shareName, VisibilityValues[shareVisibility], payload);
                sharing = false;
            }
        }

        Chrome.EndCard();
    }

    private int CountScreensIn(GameView.HouseLocation location)
    {
        var n = 0;
        foreach (var s in plugin.Config.Screens)
            if (location.Matches(s)) n++;
        return n;
    }

    private List<ManifestScreen> ScreensIn(GameView.HouseLocation location)
    {
        var screens = new List<ManifestScreen>();
        foreach (var s in plugin.Config.Screens)
            if (location.Matches(s)) screens.Add(ManifestScreen.From(s, string.Empty));
        return screens;
    }

    private static bool Holds(IReadOnlyList<ServerRoom> rooms, string id)
    {
        foreach (var room in rooms)
            if (room.Id == id) return true;
        return false;
    }

    private string NameOf(string? roomId)
    {
        if (roomId is null) return string.Empty;
        foreach (var room in plugin.Rooms.Rooms)
            if (room.Id == roomId) return room.Name;
        return string.Empty;
    }

    private static int VisibilityOf(string? roomId, RoomService rooms)
    {
        if (roomId is null) return 0;
        foreach (var room in rooms.Rooms)
        {
            if (room.Id != roomId) continue;
            var at = Array.IndexOf(VisibilityValues, room.Visibility);
            return at < 0 ? 0 : at;
        }
        return 0;
    }

    private void DrawFooter(
        Vector2 pos, Vector2 size, float pad, float footerH, float btnBox,
        GameView.HouseLocation? here)
    {
        var footerY = size.Y - footerH - pad * 0.5f;
        Chrome.Rule(new Vector2(pos.X + pad, pos.Y + footerY - 6f * Chrome.Scale), size.X - pad * 2f);

        var btnH = MathF.Max(ImGui.GetFrameHeight(), ImGui.GetTextLineHeight() + 12f * Chrome.Scale);
        var rowY = footerY + MathF.Max(0f, (footerH - btnH) * 0.5f);

        ImGui.SetCursorPos(new Vector2(pad, rowY));
        if (Chrome.NeonButton("Remote", Neon.Accent))
            plugin.RemoteWindowOpen = true;
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Playback and volume controls");

        ImGui.SameLine(0f, 8f * Chrome.Scale);
        var canPlace = plugin.Game.CanPlaceHere();
        if (Chrome.NeonButton("Edit Devices", Neon.Accent, disabled: !canPlace))
            plugin.BuildWindowOpen = true;
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            ImGui.SetTooltip(canPlace
                ? "Place or adjust devices in this room"
                : (here is null ? "Step inside a house to edit devices" : "No build permission here"));
        }

        if (DateTimeOffset.UtcNow - copiedAt < TimeSpan.FromSeconds(2))
        {
            ImGui.SameLine(0f, 10f * Chrome.Scale);
            var textPos = ImGui.GetCursorScreenPos();
            var textH = ImGui.GetTextLineHeight();
            ImGui.GetWindowDrawList().AddText(
                new Vector2(textPos.X, pos.Y + rowY + (btnH - textH) * 0.5f),
                Neon.U(Neon.Green), copiedMessage);
        }

        ImGui.SetCursorPos(new Vector2(
            size.X - pad - btnBox,
            footerY + MathF.Max(0f, (footerH - btnBox) * 0.5f)));
        if (Chrome.IconPill("##settings", FontAwesomeIcon.Cog, btnBox, Neon.Accent, subtle: true))
            plugin.SettingsWindowOpen = true;
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Settings");
    }

    private void StartRename(string id)
    {
        renaming = id;
        renameBuffer = plugin.Config.NameFor(id);
        focusRename = true;
    }

    private void DrawRenameBox(string id)
    {
        var cfg = plugin.Config;
        var gap = 6f * Chrome.Scale;
        var cancelW = ImGui.CalcTextSize("Cancel").X + 24f * Chrome.Scale;
        ImGui.SetNextItemWidth(MathF.Max(80f, Chrome.CardInnerWidth - cancelW - gap));

        if (focusRename)
        {
            ImGui.SetKeyboardFocusHere();
            focusRename = false;
        }

        if (ImGui.IsKeyPressed(ImGuiKey.Escape))
        {
            renaming = string.Empty;
            return;
        }

        if (ImGui.InputText("##rename", ref renameBuffer, 64, ImGuiInputTextFlags.EnterReturnsTrue))
        {
            var name = renameBuffer.Trim();
            if (name.Length == 0) cfg.RoomNames.Remove(id);
            else cfg.RoomNames[id] = name;
            cfg.Save();
            plugin.ForgetTagNames();
            renaming = string.Empty;
        }

        ImGui.SameLine(0f, gap);
        if (Chrome.NeonButton("Cancel", Neon.Dim))
            renaming = string.Empty;
    }

    private void Copied(string what)
    {
        copiedAt = DateTimeOffset.UtcNow;
        copiedMessage = $"{what} copied";
    }
}
