using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace DesCast.UI;

internal static class Neon
{
    private static Vector4 Hex(uint value, float alpha = 1f)
        => new(((value >> 16) & 0xFF) / 255f, ((value >> 8) & 0xFF) / 255f,
               (value & 0xFF) / 255f, alpha);

    public static readonly Vector4 Ground = Hex(0x0E0E0E);

    public static readonly Vector4 Chassis = new(6f / 255f, 6f / 255f, 8f / 255f, 0.95f);

    public static readonly Vector4 Glass = Chassis;

    public static readonly Vector4 Panel = new(13f / 255f, 13f / 255f, 16f / 255f, 0.96f);

    public static readonly Vector4 Bezel = new(3f / 255f, 3f / 255f, 5f / 255f, 0.97f);

    public static readonly Vector4 Well = new(18f / 255f, 18f / 255f, 22f / 255f, 0.94f);

    public static readonly Vector4 WellHover = new(29f / 255f, 29f / 255f, 35f / 255f, 0.96f);

    public static readonly Vector4 WellDisabled = new(10f / 255f, 10f / 255f, 13f / 255f, 0.86f);

    public static readonly Vector4 Edge = new(1f, 1f, 1f, 0.14f);

    public static readonly Vector4 EdgeStrong = new(1f, 1f, 1f, 0.20f);

    public static readonly Vector4 Body = new(1f, 1f, 1f, 0.88f);

    public static readonly Vector4 Dim = new(1f, 1f, 1f, 0.55f);

    public static readonly Vector4 Muted = new(1f, 1f, 1f, 0.28f);

    public static readonly Vector4 Blue = Hex(0x00B4FF);

    public static readonly Vector4 Green = Hex(0x00FF9F);

    public static readonly Vector4 Red = Hex(0xFF2A2A);

    public static readonly Vector4 Amber = Hex(0xFFC200);

    public static Vector4 Accent
        => Plugin.UiConfig is null ? Blue : Hex(Plugin.UiConfig.UiAccentRgb);

    public static readonly (string Name, uint Rgb)[] Presets =
    {
        ("Cyberpunk Blue", 0x00B4FF),
        ("Red", 0xFF2A2A),
        ("Green", 0x00FF9F),
        ("Purple", 0xBF00FF),
        ("Gold", 0xFFC200),
        ("Pink", 0xFF0080),
        ("Orange", 0xFF6600),
        ("Teal", 0x00E5FF),
    };

    public static uint U(Vector4 c) => ImGui.ColorConvertFloat4ToU32(c);

    public static Vector4 Fade(Vector4 c, float a) => c with { W = c.W * a };

    private static readonly Vector4[] TagPalette =
    {
        Hex(0x00FF9F),
        Hex(0x00B4FF),
        Hex(0xBF00FF),
        Hex(0xFF0080),
        Hex(0xFFC200),
        Hex(0xFF6600),
        Hex(0xFF2A2A),
        Hex(0x00E5FF),
    };

    public static Vector4 TagColor(string text)
    {
        var h = 0;
        unchecked
        {
            foreach (var ch in text)
                h = ch + ((h << 5) - h);
        }
        return TagPalette[(int)(Math.Abs((long)h) % TagPalette.Length)];
    }

    public static void Glow(
        ImDrawListPtr draw, Vector2 min, Vector2 max, float rounding, Vector4 colour,
        float spread, float alpha = 1f)
    {
        const int passes = 4;

        for (var i = passes; i >= 1; i--)
        {
            var t = i / (float)passes;
            var out_ = spread * t;

            var a = 0.26f * (1f - t) * (1f - t) * alpha;
            if (a <= 0.004f) continue;

            draw.AddRect(
                min - new Vector2(out_, out_), max + new Vector2(out_, out_),
                U(colour with { W = a }), rounding + out_, ImDrawFlags.None,
                MathF.Max(1f, out_ * 0.8f));
        }
    }

    public static void GlowText(
        ImDrawListPtr draw, Vector2 at, string text, Vector4 colour, float alpha = 1f)
    {
        var halo = U(colour with { W = 0.18f * alpha });
        draw.AddText(at + new Vector2(1f, 0f), halo, text);
        draw.AddText(at + new Vector2(-1f, 0f), halo, text);
        draw.AddText(at + new Vector2(0f, 1f), halo, text);
        draw.AddText(at + new Vector2(0f, -1f), halo, text);
        draw.AddText(at, U(colour with { W = colour.W * alpha }), text);
    }

    public static float Flicker()
    {
        var p = (float)(ImGui.GetTime() % 4.0) * 25f;
        if (p < 95f) return 1f;

        return p switch
        {
            < 96f => Lerp(1f, 0.6f, p - 95f),
            < 97f => Lerp(0.6f, 1f, p - 96f),
            < 98f => Lerp(1f, 0.3f, p - 97f),
            < 99f => Lerp(0.3f, 0.9f, p - 98f),
            _ => Lerp(0.9f, 1f, p - 99f),
        };
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * Math.Clamp(t, 0f, 1f);

    private static int colours;
    private static int vars;

    public static void Push()
    {
        colours = 0;
        vars = 0;

        var accent = Accent;

        Colour(ImGuiCol.WindowBg, Ground);
        Colour(ImGuiCol.ChildBg, new Vector4(0f, 0f, 0f, 0f));
        Colour(ImGuiCol.PopupBg, Panel);
        Colour(ImGuiCol.Border, Edge);
        Colour(ImGuiCol.BorderShadow, new Vector4(0f, 0f, 0f, 0f));

        Colour(ImGuiCol.Text, Body);
        Colour(ImGuiCol.TextDisabled, Dim);

        Colour(ImGuiCol.FrameBg, Well);
        Colour(ImGuiCol.FrameBgHovered, WellHover);
        Colour(ImGuiCol.FrameBgActive, WellHover);

        Colour(ImGuiCol.Button, Well);
        Colour(ImGuiCol.ButtonHovered, accent with { W = 0.20f });
        Colour(ImGuiCol.ButtonActive, accent with { W = 0.32f });

        Colour(ImGuiCol.Header, accent with { W = 0.14f });
        Colour(ImGuiCol.HeaderHovered, accent with { W = 0.22f });
        Colour(ImGuiCol.HeaderActive, accent with { W = 0.3f });

        Colour(ImGuiCol.CheckMark, accent);
        Colour(ImGuiCol.SliderGrab, accent);
        Colour(ImGuiCol.SliderGrabActive, accent);

        Colour(ImGuiCol.ScrollbarBg, new Vector4(0f, 0f, 0f, 0f));
        Colour(ImGuiCol.ScrollbarGrab, Edge);
        Colour(ImGuiCol.ScrollbarGrabHovered, EdgeStrong);
        Colour(ImGuiCol.ScrollbarGrabActive, accent);

        Colour(ImGuiCol.Separator, Edge);
        Colour(ImGuiCol.SeparatorHovered, Edge);
        Colour(ImGuiCol.SeparatorActive, accent);

        Colour(ImGuiCol.TextSelectedBg, accent with { W = 0.3f });
        Colour(ImGuiCol.NavHighlight, accent with { W = 0.6f });

        Colour(ImGuiCol.ResizeGrip, new Vector4(0f, 0f, 0f, 0f));
        Colour(ImGuiCol.ResizeGripHovered, new Vector4(0f, 0f, 0f, 0f));
        Colour(ImGuiCol.ResizeGripActive, new Vector4(0f, 0f, 0f, 0f));

        Var(ImGuiStyleVar.WindowRounding, Chrome.WindowRounding);
        Var(ImGuiStyleVar.WindowBorderSize, 0f);
        Var(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        Var(ImGuiStyleVar.ChildRounding, 10f * Chrome.Scale);
        Var(ImGuiStyleVar.ChildBorderSize, 0f);
        Var(ImGuiStyleVar.PopupRounding, 10f * Chrome.Scale);
        Var(ImGuiStyleVar.FrameRounding, 6f * Chrome.Scale);
        Var(ImGuiStyleVar.FrameBorderSize, 0f);
        Var(ImGuiStyleVar.GrabRounding, 999f);
        Var(ImGuiStyleVar.ScrollbarRounding, 999f);
        Var(ImGuiStyleVar.ScrollbarSize, 10f * Chrome.Scale);
        Var(ImGuiStyleVar.FramePadding, new Vector2(8f, 4f) * Chrome.Scale);
        Var(ImGuiStyleVar.ItemSpacing, new Vector2(8f, 6f) * Chrome.Scale);
        Var(ImGuiStyleVar.ItemInnerSpacing, new Vector2(4f, 4f) * Chrome.Scale);
        Var(ImGuiStyleVar.GrabMinSize, 12f * Chrome.Scale);
        Var(ImGuiStyleVar.IndentSpacing, 20f * Chrome.Scale);
        Var(ImGuiStyleVar.ButtonTextAlign, new Vector2(0.5f, 0.5f));
    }

    public static void Pop()
    {
        if (vars > 0) ImGui.PopStyleVar(vars);
        if (colours > 0) ImGui.PopStyleColor(colours);
        vars = 0;
        colours = 0;
    }

    private static void Colour(ImGuiCol which, Vector4 value)
    {
        ImGui.PushStyleColor(which, value);
        colours++;
    }

    private static void Var(ImGuiStyleVar which, float value)
    {
        ImGui.PushStyleVar(which, value);
        vars++;
    }

    private static void Var(ImGuiStyleVar which, Vector2 value)
    {
        ImGui.PushStyleVar(which, value);
        vars++;
    }
}
