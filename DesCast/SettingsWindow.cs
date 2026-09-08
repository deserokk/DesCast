using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace DesCast;

public sealed class SettingsWindow : Window
{
    private readonly Plugin plugin;
    private Section section = Section.General;

    private enum Section
    {
        General,
        Interface,
        Company,
        Storage,
        Trouble,
    }

    private static readonly (Section Id, string Label)[] Sections =
    {
        (Section.General,   "General"),
        (Section.Interface, "Interface"),
        (Section.Company,   "Company"),
        (Section.Storage,   "Storage"),
        (Section.Trouble,   "Something looks wrong"),
    };

    public SettingsWindow(Plugin plugin)
        : base("DesCast settings##descast-settings")
    {
        this.plugin = plugin;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(560, 360),
            MaximumSize = new Vector2(1100, 1200),
        };
    }

    public override void Draw()
    {

        ImGui.BeginChild("nav", new Vector2(170f, 0f), true);

        foreach (var (id, label) in Sections)
        {
            if (ImGui.Selectable(label, section == id)) section = id;
        }

        ImGui.EndChild();

        ImGui.SameLine();
        ImGui.BeginChild("content", new Vector2(0f, 0f), false);

        switch (section)
        {
            case Section.General: DrawGeneral(); break;
            case Section.Interface: DrawInterface(); break;
            case Section.Company: DrawCompany(); break;
            case Section.Storage: DrawStorage(); break;
            case Section.Trouble: DrawTrouble(); break;
        }

        ImGui.EndChild();
    }

    private void DrawGeneral()
    {
        var cfg = plugin.Config;

        Heading("General");

        var enabled = cfg.Enabled;
        if (ImGui.Checkbox("Screens are on", ref enabled)) { cfg.Enabled = enabled; cfg.Save(); }

        ImGui.Spacing();

        var edges = new[] { 0, 4096, 2048, 1536, 1024 };
        var edgeLabels = new[]
        {
            "Original size (whatever the file is)",
            "Very high — about 35 MB a picture",
            "High — about 9 MB a picture",
            "Medium — about 5 MB a picture",
            "Low — about 2 MB a picture",
        };

        var edgeIndex = Array.IndexOf(edges, cfg.MaxImageEdge);
        if (edgeIndex < 0) edgeIndex = 3;

        ImGui.SetNextItemWidth(300f);
        if (ImGui.Combo("Picture detail", ref edgeIndex, edgeLabels, edgeLabels.Length))
        {
            cfg.MaxImageEdge = edges[edgeIndex];
            cfg.Save();
            plugin.ForgetAllContent();
        }

        ImGui.TextWrapped(
            "The file format makes no difference to what a picture costs. A JPEG and a PNG " +
            "of the same photograph are identical once decoded — compression is undone before " +
            "the graphics card sees them. Size is the only lever.");
    }

    private void DrawInterface()
    {
        var cfg = plugin.Config;

        Heading("Interface");

        var avoidUi = cfg.AvoidGameUi;
        if (ImGui.Checkbox("Never cover my hotbars and chat", ref avoidUi))
        {
            cfg.AvoidGameUi = avoidUi;
            cfg.Save();
        }

        ImGui.TextWrapped(
            "Stops screens drawing over the game's own interface. It works from each panel's " +
            "rectangle, so it takes a slightly larger bite out of a picture than the buttons " +
            "strictly occupy.");
    }

    private void DrawCompany()
    {
        var cfg = plugin.Config;

        Heading("Company");

        var admin = cfg.AdminMode;
        if (ImGui.Checkbox("I look after my company's rooms", ref admin))
        {
            cfg.AdminMode = admin;
            cfg.Save();
        }

        ImGui.TextWrapped(
            "Turn this on if you are the officer who publishes the company's room list. " +
            "It is off for everybody else because they never need it.");

        if (!admin) return;

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        ImGui.TextWrapped(
            "List each member's own room code here. They keep editing theirs; you only own " +
            "who is on the list. Removing someone is deleting a line and republishing.");

        ImGui.Spacing();

        var removeAt = -1;
        for (var i = 0; i < cfg.BuilderEntries.Count; i++)
        {
            ImGui.PushID(2000 + i);
            var entry = cfg.BuilderEntries[i];
            ImGui.SetNextItemWidth(220f);
            if (ImGui.InputTextWithHint("##be", "room code", ref entry, 512))
            {
                cfg.BuilderEntries[i] = Plugin.CollapseToCode(entry);
                cfg.Save();
            }
            ImGui.SameLine();
            if (ImGui.SmallButton("Remove")) removeAt = i;
            ImGui.PopID();
        }

        if (removeAt >= 0) { cfg.BuilderEntries.RemoveAt(removeAt); cfg.Save(); }

        if (ImGui.Button("Add a room")) { cfg.BuilderEntries.Add(string.Empty); cfg.Save(); }

        if (cfg.BuilderEntries.Count > 0)
        {
            ImGui.SameLine();
            if (ImGui.Button("Copy the list"))
                ImGui.SetClipboardText(plugin.BuildCompanyManifest(cfg.BuilderEntries));

            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(
                    "Paste this into the file your company board points at.\n\n" +
                    "It contains codes, not copies — so a member changing their own room\n" +
                    "shows up for everyone without you touching this again.");
        }
    }

    private void DrawStorage()
    {
        Heading("Storage");

        var mem = plugin.ContentMemory;
        if (mem.Bytes > 0)
        {
            var mb = mem.Bytes / (1024.0 * 1024.0);
            var what = mem.Animations > 0
                ? $"{Ui.Count(mem.Images, "image")} and {Ui.Count(mem.Animations, "GIF")}"
                : Ui.Count(mem.Images, "image");

            if (mem.Bytes >= Plugin.MemoryWarnBytes)
            {
                ImGui.TextColored(new Vector4(1f, 0.75f, 0.35f, 1f),
                    $"In video memory: {mb:N0} MB — {what}");
                ImGui.TextWrapped("That is a lot to ask of a guest on weaker hardware.");
            }
            else
            {
                ImGui.Text($"In video memory: {mb:N0} MB — {what}");
            }

            ImGui.TextDisabled("Released a couple of minutes after you leave a room.");
        }
        else
        {
            ImGui.TextDisabled("Nothing loaded right now.");
        }

        ImGui.Spacing();

        var cache = Plugin.Cache.Size();
        ImGui.Text(cache.Files > 0
            ? $"Saved downloads: {cache.Bytes / (1024.0 * 1024.0):N0} MB — {Ui.Count(cache.Files, "file")}"
            : "Saved downloads: nothing yet");

        ImGui.TextDisabled("Kept so a picture is never downloaded twice.");

        if (cache.Files > 0)
        {
            if (ImGui.Button("Clear saved downloads")) Plugin.Cache.Clear();
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Costs nothing but downloading them again.");
        }
    }

    private void DrawTrouble()
    {
        var cfg = plugin.Config;

        Heading("Something looks wrong");

        ImGui.TextWrapped("A screen you placed is nowhere to be seen:");
        ImGui.Spacing();

        var noOcclude = cfg.DisableOcclusion;
        if (ImGui.Checkbox("Show screens through walls and people", ref noOcclude))
        {
            cfg.DisableOcclusion = noOcclude;
            cfg.Save();
        }

        ImGui.TextWrapped(
            "If it appears with this on and vanishes with it off, the panel is exactly where " +
            "you put it and something is standing in front of it.");

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        ImGui.TextWrapped("Pictures are not appearing or look out of date:");
        ImGui.Spacing();

        if (ImGui.Button("Check for new pictures now"))
        {
            plugin.Albums.RefreshNow();
            plugin.Manifest.RefreshNow();
            plugin.ForgetAllContent();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Same as /descast refresh.");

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
    }

    private static void Heading(string text)
    {
        ImGui.TextColored(new Vector4(0.6f, 0.8f, 1f, 1f), text);
        ImGui.Separator();
        ImGui.Spacing();
    }
}
