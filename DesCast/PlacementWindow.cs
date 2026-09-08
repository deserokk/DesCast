using System;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Windowing;

namespace DesCast;

public sealed class PlacementWindow : Window
{
    private readonly Plugin plugin;
    private DateTimeOffset copiedAt = DateTimeOffset.MinValue;
    private string copiedWhat = string.Empty;

    private bool addingRoom;
    private int newRoomKind;
    private string newRoomCode = string.Empty;

    private string addBuffer = string.Empty;

    private string renaming = string.Empty;
    private string renameBuffer = string.Empty;

    public PlacementWindow(Plugin plugin)
        : base("DesCast##descast-main")
    {
        this.plugin = plugin;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(360, 300),
            MaximumSize = new Vector2(800, 1200),
        };
    }

    public override void Draw()
    {
        var cfg = plugin.Config;

        DrawFeaturedCode();
        DrawMyRooms();
        ImGui.Spacing();
        DrawRoomList();

        ImGui.Spacing();
        ImGui.Separator();
        DrawFooter();
    }

    private void DrawFeaturedCode()
    {
        var cfg = plugin.Config;

        if (cfg.CompanyBoardUrls.Count == 0)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.65f, 0.8f, 1f, 1f));
            ImGui.TextWrapped(cfg.CompanyBoardSeenAt is null
                ? "Your company's rooms arrive next time you log in."
                : "Your company has not put a room code on its board yet.");
            ImGui.PopStyleColor();

            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(cfg.CompanyBoardSeenAt is null
                    ? "The game announces the company board in chat when you log in, and it\n" +
                      "is read from there. Opening your Free Company window once also does it."
                    : "An officer can add a line to the company board like:\n\n    Screens: 0GzA4vpc");
            return;
        }

        foreach (var code in cfg.CompanyBoardUrls)
        {
            var label = cfg.NameFor(code);
            if (label.Length == 0) label = "Your company";

            Centred(label, 1.55f, TitleColour);
            if (Centred(code, 1.25f, CodeColour, asButton: true))
            {
                ImGui.SetClipboardText(code);
                Copied("code");
            }

            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(
                    "Click to copy.\n\nGive this to anyone you want to see your company's\n" +
                    "screens — they paste it into their own DesCast and that is all.");
        }
    }

    private void DrawMyRooms()
    {
        var cfg = plugin.Config;

        var removeAt = -1;
        for (var i = 0; i < cfg.MyRooms.Count; i++)
        {
            var room = cfg.MyRooms[i];
            ImGui.PushID(3000 + i);

            var name = cfg.NameFor(room.Code);
            if (name.Length == 0) name = room.Label;

            Centred(name, 1.25f, TitleColour);
            if (Centred(room.Code, 1.1f, CodeColour, asButton: true))
            {
                ImGui.SetClipboardText(room.Code);
                Copied("code");
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Click to copy.\n\nRight-click for more.");

            if (ImGui.IsItemClicked(ImGuiMouseButton.Right)) ImGui.OpenPopup("my-room-menu");

            if (ImGui.BeginPopup("my-room-menu"))
            {
                if (ImGui.MenuItem("Copy code")) { ImGui.SetClipboardText(room.Code); Copied("code"); }
                if (ImGui.MenuItem("Give it a name"))
                {
                    renaming = room.Code;
                    renameBuffer = cfg.NameFor(room.Code);
                }
                ImGui.Separator();
                if (ImGui.MenuItem("Forget this room")) removeAt = i;
                ImGui.EndPopup();
            }

            if (renaming == room.Code)
            {
                ImGui.SetNextItemWidth(180f);
                ImGui.SetKeyboardFocusHere();
                if (ImGui.InputText("##myrename", ref renameBuffer, 64,
                                    ImGuiInputTextFlags.EnterReturnsTrue))
                {
                    var typed = renameBuffer.Trim();
                    if (typed.Length == 0) cfg.RoomNames.Remove(room.Code);
                    else cfg.RoomNames[room.Code] = typed;
                    cfg.Save();
                    renaming = string.Empty;
                }
                ImGui.SameLine();
                if (ImGui.SmallButton("Cancel")) renaming = string.Empty;
            }

            ImGui.PopID();
        }

        if (removeAt >= 0)
        {
            cfg.MyRooms.RemoveAt(removeAt);
            cfg.Save();
        }

        if (!addingRoom)
        {
            if (ImGui.SmallButton("+ one of my rooms")) addingRoom = true;
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(
                    "After you publish a room, paste its code here so you have\n" +
                    "something to hand people. Nothing is checked — it only decides\n" +
                    "whether the code sits up here or down in the list.");
            return;
        }

        ImGui.SetNextItemWidth(150f);
        ImGui.Combo("##kind", ref newRoomKind, OwnRoom.Kinds, OwnRoom.Kinds.Length);

        ImGui.SameLine();
        ImGui.SetNextItemWidth(130f);
        var submitted = ImGui.InputTextWithHint(
            "##mycode", "room code", ref newRoomCode, 512, ImGuiInputTextFlags.EnterReturnsTrue);

        ImGui.SameLine();
        if (ImGuiComponents.IconButton(FontAwesomeIcon.Check)) submitted = true;

        ImGui.SameLine();
        if (ImGuiComponents.IconButton(FontAwesomeIcon.Times))
        {
            addingRoom = false;
            newRoomCode = string.Empty;
        }

        if (!submitted) return;

        var code = Plugin.CollapseToCode(newRoomCode);
        if (code.Length > 0)
        {
            cfg.MyRooms.Add(new OwnRoom { Kind = newRoomKind, Code = code });
            cfg.Save();
        }

        addingRoom = false;
        newRoomCode = string.Empty;
    }

    private void DrawRoomList()
    {
        var cfg = plugin.Config;
        var here = plugin.Game.GetLocation();

        var addWidth = ImGui.GetContentRegionAvail().X - ImGui.GetFrameHeight()
                       - ImGui.GetStyle().ItemSpacing.X;

        ImGui.SetNextItemWidth(MathF.Max(120f, addWidth));
        var submitted = ImGui.InputTextWithHint(
            "##add", "paste a room code", ref addBuffer, 512,
            ImGuiInputTextFlags.EnterReturnsTrue);

        ImGui.SameLine();
        if (ImGuiComponents.IconButton(FontAwesomeIcon.Plus)) submitted = true;
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(
                "An eight-character code for a room — like a Mare code.\n\n" +
                "Everyone using the same one sees the same room, and it stays there\n" +
                "whether or not whoever placed it is online.\n\n" +
                "Paste the whole link if that is what you were given; it will be\n" +
                "shortened to the code for you.");

        if (submitted)
        {
            var code = Plugin.CollapseToCode(addBuffer);

            if (code.Length > 0 && !cfg.ManifestUrls.Contains(code, StringComparer.OrdinalIgnoreCase))
            {
                cfg.ManifestUrls.Add(code);
                cfg.Save();
            }

            addBuffer = string.Empty;
        }

        ImGui.Spacing();

        var status = plugin.Manifest.Status();
        if (status.Count == 0 && cfg.CompanyBoardUrls.Count == 0)
        {
            ImGui.TextDisabled("No rooms yet.");
            return;
        }

        var anyHere = here is not null && plugin.AnyScreensFrom(here.Value);

        if (anyHere)
        {
            ImGui.TextDisabled("Here");
            ImGui.Indent(8f);
            ImGui.TextUnformatted(plugin.DescribeLocation(here!.Value));
            ImGui.Unindent(8f);
            ImGui.Spacing();
        }

        ImGui.TextDisabled(anyHere ? "Rooms you follow" : "Rooms");

        var removeAt = -1;
        for (var i = 0; i < status.Count; i++)
        {
            var row = status[i];
            ImGui.PushID(1000 + i);

            if (DrawRoomRow(i, row.Url, row.Count, row.Error, row.LoadedAt, row.Fetching))
                removeAt = i;

            ImGui.PopID();
        }

        if (removeAt >= 0 && removeAt < cfg.ManifestUrls.Count)
        {
            cfg.ManifestUrls.RemoveAt(removeAt);
            cfg.Save();
        }

        var inc = 0;
        foreach (var (iurl, icount, ierr) in plugin.Manifest.IncludedStatus())
        {
            if (inc++ == 0)
            {
                ImGui.Spacing();
                ImGui.TextDisabled("Listed by those rooms");
            }

            var nick = plugin.Config.NameFor(iurl);
            ImGui.TextDisabled($"   {(nick.Length > 0 ? nick : iurl)}  —  {Ui.Count(icount, "screen")}");
            if (ierr is not null) Ui.ErrorText(ierr, 20f);
        }
    }

    private bool DrawRoomRow(
        int index, string code, int count, string? error, DateTimeOffset? loadedAt, bool fetching)
    {
        var cfg = plugin.Config;
        var remove = false;
        var paused = cfg.IsPaused(code);

        if (renaming == code)
        {
            ImGui.SetNextItemWidth(200f);
            ImGui.SetKeyboardFocusHere();
            if (ImGui.InputText("##rename", ref renameBuffer, 64, ImGuiInputTextFlags.EnterReturnsTrue))
            {
                var name = renameBuffer.Trim();
                if (name.Length == 0) cfg.RoomNames.Remove(code);
                else cfg.RoomNames[code] = name;
                cfg.Save();
                renaming = string.Empty;
            }
            ImGui.SameLine();
            if (ImGui.SmallButton("Cancel")) renaming = string.Empty;
            return false;
        }

        var label = cfg.NameFor(code);
        if (label.Length == 0) label = code;

        var style = ImGui.GetStyle();
        var iconWidth = ImGui.GetFrameHeight();
        var buttonsWidth = iconWidth * 2f + style.ItemSpacing.X;

        var labelWidth = MathF.Max(80f,
            ImGui.GetContentRegionAvail().X - buttonsWidth - style.ItemSpacing.X);

        if (paused) ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.55f, 0.55f, 0.6f, 1f));
        ImGui.Selectable($"{(paused ? "|| " : "")}{label}##row", false, ImGuiSelectableFlags.None,
            new Vector2(labelWidth, 0f));
        if (paused) ImGui.PopStyleColor();

        if (ImGui.IsItemClicked(ImGuiMouseButton.Left))
        {
            ImGui.SetClipboardText(code);
            Copied("code");
        }
        if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
        {
            renaming = code;
            renameBuffer = cfg.NameFor(code);
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(
                $"{code}\n\nClick to copy the code.\nRight-click to give it a name.");

        ImGui.SameLine();
        if (ImGuiComponents.IconButton(paused ? FontAwesomeIcon.Play : FontAwesomeIcon.Pause))
        {
            cfg.RoomPaused[code] = !paused;
            cfg.Save();
            plugin.Manifest.RefreshFlattened();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(paused
                ? "Start showing this room's screens again."
                : "Stop showing this room's screens without forgetting the code.");

        ImGui.SameLine();
        if (ImGuiComponents.IconButton(FontAwesomeIcon.Bars)) ImGui.OpenPopup("row-menu");
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Rename, copy, refresh, remove.");

        if (ImGui.BeginPopup("row-menu"))
        {
            if (ImGui.MenuItem("Copy code")) { ImGui.SetClipboardText(code); Copied("code"); }
            if (ImGui.MenuItem("Give it a name")) { renaming = code; renameBuffer = cfg.NameFor(code); }
            if (ImGui.MenuItem("Check for new pictures")) plugin.Manifest.RefreshNow();
            ImGui.Separator();
            if (ImGui.MenuItem("Remove this room")) remove = true;
            ImGui.EndPopup();
        }

        ImGui.Indent(12f);
        if (error is not null)
            Ui.ErrorText(error);
        else if (fetching)
            ImGui.TextDisabled("checking...");
        else if (paused)
            ImGui.TextDisabled("paused");
        else if (loadedAt is { } at)
            ImGui.TextDisabled(Ui.Count(count, "screen"));
        ImGui.Unindent(12f);

        return remove;
    }

    private void DrawFooter()
    {
        ImGui.Spacing();
        ImGui.Separator();

        var canPlace = plugin.Game.CanPlaceHere();
        if (!canPlace) ImGui.BeginDisabled();
        if (ImGui.Button("Arrange screens in this room")) plugin.BuildWindowOpen = true;
        if (!canPlace) ImGui.EndDisabled();

        if (!canPlace)
        {
            ImGui.SameLine();
            ImGui.TextDisabled(plugin.Game.GetLocation() is null
                ? "(only inside a house)"
                : "(you cannot build here)");
        }

        ImGui.SameLine();
        if (ImGuiComponents.IconButton(FontAwesomeIcon.Cog)) plugin.SettingsWindowOpen = true;
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Settings");

        if (DateTimeOffset.UtcNow - copiedAt < TimeSpan.FromSeconds(2))
        {
            ImGui.SameLine();
            ImGui.TextColored(new Vector4(0.5f, 0.9f, 0.6f, 1f), $"{copiedWhat} copied");
        }
    }

    private void Copied(string what)
    {
        copiedAt = DateTimeOffset.UtcNow;
        copiedWhat = char.ToUpperInvariant(what[0]) + what[1..];
    }

    private static bool Centred(string text, float scale, Vector4 colour, bool asButton = false)
    {
        ImGui.SetWindowFontScale(scale);

        var width = ImGui.CalcTextSize(text).X;
        var offset = (ImGui.GetContentRegionAvail().X - width) * 0.5f;
        if (offset > 0f) ImGui.SetCursorPosX(ImGui.GetCursorPosX() + offset);

        var clicked = false;

        if (asButton)
        {
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0f, 0f, 0f, 0f));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(1f, 1f, 1f, 0.08f));
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(1f, 1f, 1f, 0.14f));
            ImGui.PushStyleColor(ImGuiCol.Text, colour);
            clicked = ImGui.Button(text);
            ImGui.PopStyleColor(4);
        }
        else
        {
            ImGui.TextColored(colour, text);
        }

        ImGui.SetWindowFontScale(1f);
        return clicked;
    }

    private static readonly Vector4 TitleColour = new(0.62f, 0.82f, 1f, 1f);
    private static readonly Vector4 CodeColour = new(0.45f, 0.68f, 0.95f, 1f);
}
