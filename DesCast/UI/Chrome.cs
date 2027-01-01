using System;
using System.Globalization;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;

namespace DesCast.UI;

internal static class Chrome
{
    public static float UserScale => Math.Clamp(Plugin.UiConfig?.UiScale ?? 1f, 0.7f, 2f);

    public static float Scale => ImGuiHelpers.GlobalScale * UserScale;

    public static float TextScale => Scale;

    public static float WindowRounding => 18f * Scale;

    public static float Pad => 14f * Scale;
    public static float HeaderHeight => 44f * TextScale;
    public static float RailWidth => 192f * Scale;
    public static float HeaderButtonBox => MathF.Round(30f * Scale);

    private static Fonts fonts = null!;

    public static void Attach(Fonts f) => fonts = f;

    public static IDisposable PushTitleFont() => fonts.Title.Push();
    public static IDisposable PushBodyFont() => fonts.Body.Push();
    public static IDisposable PushLabelFont() => fonts.Label.Push();

    public static SurfaceScope PushSurface() => new(fonts.Body.Push(), new Vector2(8f, 6f) * Scale);

    internal readonly struct SurfaceScope : IDisposable
    {
        private readonly IDisposable font;

        public SurfaceScope(IDisposable font, Vector2 windowPadding)
        {
            this.font = font;
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, windowPadding);
        }

        public void Dispose()
        {
            ImGui.PopStyleVar();
            font.Dispose();
        }
    }

    internal sealed class WindowScaler
    {
        private readonly Vector2 min1x;
        private readonly Vector2 default1x;
        private readonly Vector2 max1x;
        private readonly float initialUserScale;
        private readonly string? persistKey;
        private Vector2 persisted1x;
        private bool sawSavedOnInit;
        private float lastScale;
        private Vector2 lastSize;
        private Vector2 expandedSize;
        private bool wasMinimized;

        public WindowScaler(Vector2 min1x, Vector2 default1x, Vector2 max1x, string? persistKey = null)
        {
            this.min1x = min1x;
            this.default1x = default1x;
            this.max1x = max1x;
            this.persistKey = persistKey;
            initialUserScale = UserScale;
        }

        public void PreDraw(bool minimized = false)
        {
            var scale = Scale;
            var vp = ImGui.GetMainViewport().Size;
            var cap = new Vector2(MathF.Max(320f, vp.X * 0.94f), MathF.Max(260f, vp.Y * 0.94f));
            var min = Vector2.Min(min1x * scale, cap);
            var max = Vector2.Max(Vector2.Min(max1x * scale, cap), min);

            var initLoadedSaved = false;
            if (lastScale <= 0f && !string.IsNullOrEmpty(persistKey)
                && Plugin.UiConfig?.WindowSizes is { } map
                && map.TryGetValue(persistKey, out var saved1x)
                && saved1x.X > 1f && saved1x.Y > 1f)
            {
                saved1x = Vector2.Clamp(saved1x, min1x, max1x);
                persisted1x = saved1x;
                sawSavedOnInit = true;
                expandedSize = Vector2.Clamp(saved1x * scale, min, max);
                initLoadedSaved = true;
            }

            if (minimized)
            {
                var collapsedH = HeaderHeight;
                var collapsedW = Math.Clamp(
                    expandedSize.X > 1f ? MathF.Min(expandedSize.X, 260f * scale) : 240f * scale,
                    MathF.Min(200f * scale, cap.X),
                    cap.X);
                ImGui.SetNextWindowSizeConstraints(
                    new Vector2(collapsedW, collapsedH),
                    new Vector2(cap.X, collapsedH));

                if (!wasMinimized || MathF.Abs(scale - lastScale) >= 0.01f)
                {
                    ImGui.SetNextWindowSize(new Vector2(collapsedW, collapsedH), ImGuiCond.Always);
                    lastScale = scale;
                }

                wasMinimized = true;
                return;
            }

            ImGui.SetNextWindowSizeConstraints(min, max);

            if (wasMinimized)
            {
                var restore = expandedSize.X > 1f && expandedSize.Y > 1f
                    ? Vector2.Clamp(expandedSize, min, max)
                    : Vector2.Clamp(default1x * scale, min, max);
                ImGui.SetNextWindowSize(restore, ImGuiCond.Always);
                wasMinimized = false;
                lastScale = scale;
            }
            else if (lastScale <= 0f)
            {
                if (initLoadedSaved)
                {
                    ImGui.SetNextWindowSize(expandedSize, ImGuiCond.Always);
                }
                else
                {
                    var initial = Vector2.Clamp(default1x * scale, min, max);
                    var cond = MathF.Abs(UserScale - initialUserScale) >= 0.01f
                        ? ImGuiCond.Always
                        : ImGuiCond.FirstUseEver;
                    ImGui.SetNextWindowSize(initial, cond);
                }
                lastScale = scale;
            }
            else if (MathF.Abs(scale - lastScale) >= 0.01f)
            {
                var ratio = scale / lastScale;
                var baseSz = lastSize.X > 1f && lastSize.Y > 1f ? lastSize : default1x * lastScale;
                var target = Vector2.Clamp(baseSz * ratio, min, max);
                ImGui.SetNextWindowSize(target, ImGuiCond.Always);
                lastScale = scale;
            }
        }

        public void Record(Vector2 size, bool minimized = false)
        {
            lastSize = size;
            if (!minimized) expandedSize = size;

            if (!minimized && !wasMinimized
                && !string.IsNullOrEmpty(persistKey)
                && Plugin.UiConfig is { } cfg
                && !ImGui.IsMouseDown(ImGuiMouseButton.Left)
                && size.X > 1f && size.Y > 1f)
            {
                var norm = Vector2.Clamp(size / MathF.Max(Scale, 0.1f), min1x, max1x);
                var matchesDefault = !sawSavedOnInit && persisted1x.X <= 1f
                    && MathF.Abs(norm.X - default1x.X) < 2f
                    && MathF.Abs(norm.Y - default1x.Y) < 2f;
                if (!matchesDefault
                    && (MathF.Abs(norm.X - persisted1x.X) >= 2f || MathF.Abs(norm.Y - persisted1x.Y) >= 2f))
                {
                    cfg.WindowSizes[persistKey] = norm;
                    persisted1x = norm;
                    sawSavedOnInit = true;
                    cfg.Save();
                }
            }
        }
    }

    public static string Fit(string text, float width)
    {
        if (ImGui.CalcTextSize(text).X <= width) return text;

        const string ellipsis = "...";
        var room = width - ImGui.CalcTextSize(ellipsis).X;
        var cut = text.Length;

        while (cut > 0 && ImGui.CalcTextSize(text[..cut]).X > room) cut--;

        var space = text.LastIndexOf(' ', Math.Max(0, cut - 1));
        if (space > text.Length / 2) cut = space;

        return text[..cut].TrimEnd() + ellipsis;
    }

    public static void Icon(Vector2 at, FontAwesomeIcon icon, Vector4 colour)
    {
        using (fonts.Icons.Push())
            ImGui.GetWindowDrawList().AddText(at, Neon.U(colour), icon.ToIconString());
    }

    public static Vector2 IconSize(FontAwesomeIcon icon)
    {
        using (fonts.Icons.Push())
            return ImGui.CalcTextSize(icon.ToIconString());
    }

    public static void IconCentred(
        Vector2 min, Vector2 size, FontAwesomeIcon icon, Vector4 colour)
        => Icon(min + ((size - IconSize(icon)) * 0.5f), icon, colour);

    public static bool IconPill(
        string id, FontAwesomeIcon icon, float box, Vector4 accent,
        bool disabled = false, float glow = 0f, float alpha = 1f,
        bool subtle = false, bool lit = false)
    {
        var size = new Vector2(box, box);
        var origin = ImGui.GetCursorScreenPos();

        ImGui.InvisibleButton(id, size);

        var hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
        var held = !disabled && ImGui.IsItemActive();
        var clicked = !disabled && ImGui.IsItemClicked();

        var draw = ImGui.GetWindowDrawList();
        var rounding = box * 0.28f;
        var stroke = MathF.Max(1f, Scale);

        if (glow > 0f && !disabled && !subtle)
            Neon.Glow(draw, origin, origin + size, rounding, accent, glow, alpha);

        Vector4 fill;
        Vector4 edge;
        Vector4 ink;

        if (disabled)
        {
            fill = Neon.WellDisabled;
            edge = new Vector4(1f, 1f, 1f, 0.08f);
            ink = Neon.Muted;
        }
        else if (subtle)
        {
            fill = held ? accent with { W = 0.24f }
                 : hovered ? Neon.WellHover
                 : Vector4.Zero;
            edge = hovered || held ? Neon.EdgeStrong : Vector4.Zero;
            ink = hovered || held ? Neon.Body : Neon.Dim;
        }
        else if (glow > 0f)
        {
            fill = accent with { W = held ? 0.30f : hovered ? 0.22f : 0.13f };
            edge = accent with { W = 0.95f };
            stroke = MathF.Max(1.25f, 1.4f * Scale);
            ink = accent;
        }
        else if (lit)
        {
            fill = held ? accent with { W = 0.28f }
                 : hovered ? accent with { W = 0.18f }
                 : Neon.Well;
            edge = accent with { W = (hovered || held) ? 1f : 0.72f };
            ink = (hovered || held) ? Neon.Body : accent;
        }
        else
        {
            fill = held ? accent with { W = 0.28f }
                 : hovered ? accent with { W = 0.18f }
                 : Neon.Well;
            edge = accent with { W = (hovered || held) ? 0.95f : 0.42f };
            ink = (hovered || held) ? accent : Neon.Body;
        }

        if (fill.W > 0.001f)
            draw.AddRectFilled(origin, origin + size, Neon.U(Neon.Fade(fill, alpha)), rounding);

        if (edge.W > 0.001f)
            draw.AddRect(origin, origin + size, Neon.U(Neon.Fade(edge, alpha)), rounding,
                         ImDrawFlags.None, stroke);

        IconCentred(origin, size, icon, Neon.Fade(ink, alpha));
        return clicked;
    }

    public static bool ScrubStrip(
        string id, float width, float height, float fraction,
        Vector4 accent, bool usable,
        out float nextFraction, out bool active, out bool deactivatedAfterEdit)
    {
        var size = new Vector2(MathF.Max(1f, width), MathF.Max(1f, height));
        var origin = ImGui.GetCursorScreenPos();
        var clicked = ImGui.InvisibleButton(id, size);

        var hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
        active = usable && ImGui.IsItemActive();
        deactivatedAfterEdit = usable && (ImGui.IsItemDeactivated() || clicked);

        nextFraction = (active || deactivatedAfterEdit)
            ? Math.Clamp((ImGui.GetIO().MousePos.X - origin.X) / size.X, 0f, 1f)
            : Math.Clamp(fraction, 0f, 1f);

        var draw = ImGui.GetWindowDrawList();
        var trackH = MathF.Max(4f, MathF.Round(4.5f * Scale));
        var midY = origin.Y + size.Y * 0.5f;
        var trackMin = new Vector2(origin.X, midY - trackH * 0.5f);
        var trackMax = new Vector2(origin.X + size.X, midY + trackH * 0.5f);

        draw.AddRectFilled(trackMin, trackMax, Neon.U(Neon.Well), 999f);
        draw.AddRect(trackMin, trackMax, Neon.U(Neon.Edge), 999f, ImDrawFlags.None,
                     MathF.Max(1f, Scale));

        var thumbX = origin.X + size.X * nextFraction;
        if (nextFraction > 0.001f)
        {
            var fillCol = usable ? accent : Neon.Muted;
            draw.AddRectFilled(
                trackMin, new Vector2(MathF.Max(trackMin.X + trackH, thumbX), trackMax.Y),
                Neon.U(fillCol), 999f);
        }

        if (usable || nextFraction > 0.001f)
        {
            var thumbR = (active || hovered ? 5.5f : 4.5f) * Scale;
            var center = new Vector2(thumbX, midY);

            if (usable && (active || hovered))
                draw.AddCircleFilled(center, thumbR + 3f * Scale, Neon.U(accent with { W = 0.28f }));

            draw.AddCircleFilled(center, thumbR, Neon.U(usable ? accent : Neon.Dim));
            draw.AddCircleFilled(center, MathF.Max(1.5f, thumbR - 1.5f * Scale),
                                 Neon.U(usable ? Neon.Body : Neon.Well));
        }

        return active;
    }

    public static void Rule(Vector2 from, float width)
        => ImGui.GetWindowDrawList().AddRectFilled(
            from, new Vector2(from.X + width, from.Y + MathF.Max(1f, Scale)),
            Neon.U(Neon.Edge));

    public static bool NeonButton(
        string label, Vector4 colour, bool primary = false, float width = 0f, bool disabled = false)
    {
        var hash = label.IndexOf("##", StringComparison.Ordinal);
        var text = hash >= 0 ? label[..hash] : label;
        var textSize = ImGui.CalcTextSize(text);

        var padX = 12f * Scale;
        var padY = 6f * Scale;
        var w = width > 0f ? width : textSize.X + padX * 2f;
        var h = MathF.Max(ImGui.GetFrameHeight(), textSize.Y + padY * 2f);
        var size = new Vector2(w, h);
        var origin = ImGui.GetCursorScreenPos();

        var pressed = ImGui.InvisibleButton(label, size);
        var hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
        var held = !disabled && ImGui.IsItemActive();

        var draw = ImGui.GetWindowDrawList();
        var rounding = 6f * Scale;

        if (primary && !disabled && hovered)
            Neon.Glow(draw, origin, origin + size, rounding, colour, MathF.Round(4f * Scale));

        Vector4 fill;
        Vector4 edge;
        Vector4 ink;

        if (disabled)
        {
            fill = Neon.WellDisabled;
            edge = new Vector4(1f, 1f, 1f, 0.08f);
            ink = Neon.Muted;
        }
        else if (primary)
        {
            fill = colour with { W = held ? 0.28f : hovered ? 0.20f : 0.12f };
            edge = colour with { W = hovered || held ? 1f : 0.85f };
            ink = colour;
        }
        else
        {
            fill = held ? colour with { W = 0.22f }
                 : hovered ? colour with { W = 0.14f }
                 : Neon.Well;
            edge = colour with { W = hovered || held ? 0.90f : 0.45f };
            ink = hovered || held ? colour : Neon.Body;
        }

        draw.AddRectFilled(origin, origin + size, Neon.U(fill), rounding);
        draw.AddRect(origin, origin + size, Neon.U(edge), rounding, ImDrawFlags.None,
                     MathF.Max(1f, Scale));
        draw.AddText(origin + (size - textSize) * 0.5f, Neon.U(ink), text);

        return !disabled && pressed;
    }

    public static bool Toggle(string id, ref bool value)
    {
        var draw = ImGui.GetWindowDrawList();
        var width = 36f * TextScale;
        var height = 20f * TextScale;
        var line = MathF.Max(height, ImGui.GetTextLineHeight());

        var origin = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton(id, new Vector2(width, line));

        var clicked = ImGui.IsItemClicked();
        var hovered = ImGui.IsItemHovered();
        if (clicked) value = !value;

        var top = origin.Y + (line - height) * 0.5f;
        var min = new Vector2(origin.X, top);
        var max = new Vector2(origin.X + width, top + height);

        var accent = Neon.Accent;
        var track = value
            ? (hovered ? accent with { W = 0.90f } : accent with { W = 0.78f })
            : (hovered ? Neon.WellHover : Neon.Well);

        draw.AddRectFilled(min, max, Neon.U(track), 999f);
        draw.AddRect(min, max, Neon.U(value ? accent : Neon.EdgeStrong), 999f, ImDrawFlags.None,
                     MathF.Max(1f, Scale));

        var radius = height * 0.5f - 2.5f * Scale;
        var knobX = value ? max.X - 2.5f * Scale - radius : min.X + 2.5f * Scale + radius;
        draw.AddCircleFilled(
            new Vector2(knobX, top + height * 0.5f), radius,
            Neon.U(value ? Neon.Chassis : Neon.Dim));

        return clicked;
    }

    public static float TagPill(Vector2 at, string text)
    {
        var draw = ImGui.GetWindowDrawList();
        using (fonts.Label.Push())
        {
            var size = ImGui.CalcTextSize(text);
            var padX = 8f * Scale;
            var padY = 2.5f * Scale;
            var w = size.X + padX * 2f;
            var h = size.Y + padY * 2f;
            var colour = Neon.TagColor(text);
            var max = new Vector2(at.X + w, at.Y + h);
            var rounding = 4f * Scale;

            draw.AddRectFilled(at, max, Neon.U(colour with { W = 0.12f }), rounding);
            draw.AddRect(at, max, Neon.U(colour with { W = 0.85f }), rounding, ImDrawFlags.None,
                         MathF.Max(1f, Scale));
            draw.AddText(new Vector2(at.X + padX, at.Y + padY), Neon.U(colour), text);
            return w;
        }
    }

    public static float MeasureTagPill(string text)
    {
        using (fonts.Label.Push())
            return ImGui.CalcTextSize(text).X + 16f * Scale;
    }

    public static void PaintShell(Vector2 pos, Vector2 size)
    {
        var draw = ImGui.GetWindowDrawList();
        var rounding = WindowRounding;
        draw.AddRectFilled(pos, pos + size, Neon.U(Neon.Chassis), rounding);
        draw.AddRect(pos, pos + size, Neon.U(Neon.EdgeStrong), rounding, ImDrawFlags.None,
                     MathF.Max(1f, Scale));

        var barW = 40f * Scale;
        var barH = MathF.Max(2f, 2f * Scale);
        var barX = pos.X + (size.X - barW) * 0.5f;
        var barY = pos.Y + 4f * Scale;
        draw.AddRectFilled(
            new Vector2(barX, barY), new Vector2(barX + barW, barY + barH),
            Neon.U(Neon.Accent with { W = 0.55f }), 999f);
    }

    public static void PaintCard(Vector2 min, Vector2 max, bool highlighted = false)
    {
        var draw = ImGui.GetWindowDrawList();
        var rounding = 10f * Scale;
        draw.AddRectFilled(min, max, Neon.U(Neon.Panel), rounding);
        draw.AddRect(min, max, Neon.U(highlighted ? Neon.Accent with { W = 0.55f } : Neon.Edge),
                     rounding, ImDrawFlags.None, MathF.Max(1f, Scale));
    }

    private static Vector2 cardMin;
    private static float cardPad;
    private static float cardWidth;

    public static float CardInnerWidth => MathF.Max(60f, cardWidth - cardPad * 2f);

    public static void BeginCard(float width = 0f)
    {
        var pad = 12f * Scale;
        cardPad = pad;
        var origin = ImGui.GetCursorScreenPos();
        var localOriginX = ImGui.GetCursorPosX();
        cardMin = origin;
        cardWidth = width > 0f ? width : ImGui.GetContentRegionAvail().X;

        var draw = ImGui.GetWindowDrawList();
        draw.ChannelsSplit(2);
        draw.ChannelsSetCurrent(1);

        ImGui.SetCursorScreenPos(new Vector2(origin.X + pad, origin.Y + pad));
        ImGui.BeginGroup();
        ImGui.PushTextWrapPos(localOriginX + cardWidth - pad);
    }

    public static void EndCard(bool highlighted = false)
    {
        ImGui.PopTextWrapPos();
        ImGui.EndGroup();

        var itemMaxY = ImGui.GetItemRectMax().Y;
        var max = new Vector2(cardMin.X + cardWidth, itemMaxY + cardPad);

        var draw = ImGui.GetWindowDrawList();
        draw.ChannelsSetCurrent(0);
        PaintCard(cardMin, max, highlighted);
        draw.ChannelsMerge();

        ImGui.SetCursorScreenPos(new Vector2(cardMin.X, max.Y));
        ImGui.Dummy(new Vector2(cardWidth, 0f));
        ImGui.Spacing();
    }

    public static bool WindowHeader(string title, string? subtitle, out float bodyTopY)
        => WindowHeader(title, subtitle, out _, out bodyTopY);

    public static bool WindowHeader(
        string title, string? subtitle, out float closeLocalX, out float bodyTopY)
    {
        var pos = ImGui.GetWindowPos();
        var size = ImGui.GetWindowSize();
        var draw = ImGui.GetWindowDrawList();
        var pad = Pad;
        var headerH = HeaderHeight;
        var accent = Neon.Accent;

        var titleX = pos.X + pad;
        using (fonts.Title.Push())
        {
            var titleSize = ImGui.CalcTextSize(title);
            var titleY = pos.Y + (headerH - titleSize.Y) * 0.5f;
            var endX = TrackedCaps(new Vector2(titleX, titleY), title, accent, tracking: 0.08f);
            titleX = endX;
        }

        if (!string.IsNullOrEmpty(subtitle))
        {
            using (fonts.Label.Push())
            {
                var subSize = ImGui.CalcTextSize(subtitle);
                var subY = pos.Y + (headerH - subSize.Y) * 0.5f;
                draw.AddText(new Vector2(titleX + 10f * Scale, subY), Neon.U(Neon.Dim), subtitle);
            }
        }

        var btnBox = HeaderButtonBox;
        closeLocalX = size.X - pad - btnBox;
        var btnLocalY = MathF.Round((headerH - btnBox) * 0.5f);
        ImGui.SetCursorPos(new Vector2(closeLocalX, btnLocalY));
        var closed = IconPill("##win_close", FontAwesomeIcon.Times, btnBox, accent, subtle: true);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Close");

        Rule(new Vector2(pos.X + pad, pos.Y + headerH), size.X - pad * 2f);
        bodyTopY = headerH + 8f * Scale;
        return closed;
    }

    public static bool WindowHeader(
        string title, string? subtitle, ref bool minimized, out float actionsRightX, out float bodyTopY)
    {
        var pos = ImGui.GetWindowPos();
        var size = ImGui.GetWindowSize();
        var draw = ImGui.GetWindowDrawList();
        var pad = Pad;
        var headerH = HeaderHeight;
        var accent = Neon.Accent;

        var titleX = pos.X + pad;
        using (fonts.Title.Push())
        {
            var titleSize = ImGui.CalcTextSize(title);
            var titleY = pos.Y + (headerH - titleSize.Y) * 0.5f;
            var endX = TrackedCaps(new Vector2(titleX, titleY), title, accent, tracking: 0.08f);
            titleX = endX;
        }

        if (!minimized && !string.IsNullOrEmpty(subtitle))
        {
            using (fonts.Label.Push())
            {
                var subSize = ImGui.CalcTextSize(subtitle);
                var subY = pos.Y + (headerH - subSize.Y) * 0.5f;
                draw.AddText(new Vector2(titleX + 10f * Scale, subY), Neon.U(Neon.Dim), subtitle);
            }
        }

        var btnBox = HeaderButtonBox;
        var closeLocalX = size.X - pad - btnBox;
        var minLocalX = closeLocalX - 4f * Scale - btnBox;
        var btnLocalY = MathF.Round((headerH - btnBox) * 0.5f);

        ImGui.SetCursorPos(new Vector2(minLocalX, btnLocalY));
        if (IconPill("##win_min",
                     minimized ? FontAwesomeIcon.ChevronDown : FontAwesomeIcon.ChevronUp,
                     btnBox, accent, subtle: true))
            minimized = !minimized;
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(minimized ? "Expand" : "Minimize");

        ImGui.SetCursorPos(new Vector2(closeLocalX, btnLocalY));
        var closed = IconPill("##win_close", FontAwesomeIcon.Times, btnBox, accent, subtle: true);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Close");

        if (!minimized)
            Rule(new Vector2(pos.X + pad, pos.Y + headerH), size.X - pad * 2f);

        actionsRightX = minLocalX;
        bodyTopY = headerH + 8f * Scale;
        return closed;
    }

    public static float TrackedCaps(
        Vector2 at, string text, Vector4 colour, float tracking = 0.10f)
    {
        var draw = ImGui.GetWindowDrawList();
        var packed = Neon.U(colour);
        var gap = ImGui.GetFontSize() * tracking;
        var x = at.X;

        foreach (var ch in text.ToUpperInvariant())
        {
            var glyph = ch.ToString();
            draw.AddText(new Vector2(x, at.Y), packed, glyph);
            x += ImGui.CalcTextSize(glyph).X + gap;
        }

        return x;
    }

    public static void SectionLabel(string text)
    {
        using (fonts.Label.Push())
        {
            var at = ImGui.GetCursorScreenPos();
            var endX = TrackedCaps(at, text, Neon.Dim, tracking: 0.10f);
            ImGui.Dummy(new Vector2(MathF.Max(1f, endX - at.X), ImGui.GetTextLineHeight()));
        }
    }

    public static bool NavRow(string id, FontAwesomeIcon icon, string label, bool active, float width)
    {
        var draw = ImGui.GetWindowDrawList();
        var origin = ImGui.GetCursorScreenPos();
        var rowH = 36f * TextScale;

        var clicked = ImGui.InvisibleButton(id, new Vector2(width, rowH));
        var hovered = ImGui.IsItemHovered();

        var accent = Neon.Accent;
        var rounding = 8f * Scale;

        if (active)
        {
            var flicker = 0.70f + 0.30f * Neon.Flicker();
            draw.AddRectFilled(origin, origin + new Vector2(width, rowH),
                               Neon.U(accent with { W = 0.14f }), rounding);
            var barW = MathF.Max(3f, 3f * Scale);
            var barPad = 6f * Scale;
            draw.AddRectFilled(
                new Vector2(origin.X, origin.Y + barPad),
                new Vector2(origin.X + barW, origin.Y + rowH - barPad),
                Neon.U(accent with { W = flicker }), 999f);
        }
        else if (hovered)
        {
            draw.AddRectFilled(origin, origin + new Vector2(width, rowH),
                               Neon.U(Neon.WellHover), rounding);
        }

        var tint = active ? accent : hovered ? Neon.Body : Neon.Dim;
        var glyph = IconSize(icon);
        Icon(new Vector2(origin.X + 12f * Scale, origin.Y + (rowH - glyph.Y) * 0.5f), icon, tint);

        using (fonts.Body.Push())
        {
            var textSize = ImGui.CalcTextSize(label);
            var textX = origin.X + 36f * Scale;
            var fitted = Fit(label, MathF.Max(20f, width - 44f * Scale));
            draw.AddText(new Vector2(textX, origin.Y + (rowH - textSize.Y) * 0.5f),
                         Neon.U(tint), fitted);
        }

        return clicked;
    }

    public static bool ColorSwatch(string id, uint rgb, bool selected, float size)
    {
        var origin = ImGui.GetCursorScreenPos();
        var clicked = ImGui.InvisibleButton(id, new Vector2(size, size));
        var hovered = ImGui.IsItemHovered();

        var col = new Vector4(
            ((rgb >> 16) & 0xFF) / 255f,
            ((rgb >> 8) & 0xFF) / 255f,
            (rgb & 0xFF) / 255f,
            1f);

        var draw = ImGui.GetWindowDrawList();
        var rounding = size * 0.28f;
        var max = origin + new Vector2(size, size);

        if (selected)
            Neon.Glow(draw, origin, max, rounding, col, MathF.Round(4f * Scale));

        draw.AddRectFilled(origin, max, Neon.U(col), rounding);
        draw.AddRect(origin, max,
                     Neon.U(selected ? Neon.Body : hovered ? Neon.EdgeStrong : Neon.Edge),
                     rounding, ImDrawFlags.None, MathF.Max(1f, selected ? 2f * Scale : Scale));

        if (selected)
        {
            var luma = 0.2126f * col.X + 0.7152f * col.Y + 0.0722f * col.Z;
            var checkCol = luma > 0.55f ? Neon.Ground : new Vector4(1f, 1f, 1f, 0.95f);
            IconCentred(origin, new Vector2(size, size), FontAwesomeIcon.Check, checkCol);
        }

        return clicked;
    }

    private static uint editingSliderId;
    private static string editingSliderBuf = string.Empty;
    private static bool editingSliderFocus;
    private static uint pressedSliderId;
    private static float pressedSliderStartVal;
    private static Vector2 pressedSliderMouse;
    private static bool pressedSliderDragged;

    public static bool LastSliderStepped { get; private set; }

    private static int PrecisionFromFormat(string? format)
    {
        if (string.IsNullOrEmpty(format)) return 3;
        var pct = format.IndexOf('%');
        while (pct >= 0 && pct + 1 < format.Length)
        {
            if (format[pct + 1] == '%') { pct = format.IndexOf('%', pct + 2); continue; }
            var dot = format.IndexOf('.', pct + 1);
            var fIdx = format.IndexOfAny(new[] { 'f', 'F', 'g', 'G' }, pct + 1);
            if (dot > pct && (fIdx < 0 || dot < fIdx) && dot + 1 < format.Length && char.IsDigit(format[dot + 1]))
                return Math.Clamp(format[dot + 1] - '0', 0, 4);
            break;
        }
        return 3;
    }

    private static float StepFromDecimals(int decimals) => decimals switch
    {
        0 => 1f,
        1 => 0.1f,
        2 => 0.01f,
        3 => 0.001f,
        _ => 0.0001f,
    };

    public static bool SliderFloat(
        string label, ref float v, float vMin, float vMax,
        string format = "%.3f", ImGuiSliderFlags flags = ImGuiSliderFlags.None)
    {
        LastSliderStepped = false;
        var id = ImGui.GetID(label);
        var decimals = PrecisionFromFormat(format);

        if (editingSliderId == id)
        {
            if (editingSliderFocus)
            {
                ImGui.SetKeyboardFocusHere();
                editingSliderFocus = false;
            }

            var enter = ImGui.InputText(
                label, ref editingSliderBuf, 32,
                ImGuiInputTextFlags.CharsDecimal | ImGuiInputTextFlags.AutoSelectAll | ImGuiInputTextFlags.EnterReturnsTrue);
            var deactEdit = ImGui.IsItemDeactivatedAfterEdit();
            var deact = ImGui.IsItemDeactivated();

            if (enter || deactEdit)
            {
                editingSliderId = 0;
                var text = editingSliderBuf.Trim();
                if (float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                    || float.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out parsed))
                {
                    var clamped = Math.Clamp(parsed, vMin, vMax);
                    if (MathF.Abs(clamped - v) > 1e-6f)
                    {
                        v = clamped;
                        LastSliderStepped = true;
                        return true;
                    }
                }
                return false;
            }

            if (deact)
                editingSliderId = 0;

            return false;
        }

        var preVal = v;
        var changed = ImGui.SliderFloat(label, ref v, vMin, vMax, format, flags);
        var hovered = ImGui.IsItemHovered();
        var active = ImGui.IsItemActive();
        var io = ImGui.GetIO();

        if (ImGui.IsItemActivated() && !io.KeyCtrl && ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            pressedSliderId = id;
            pressedSliderStartVal = preVal;
            pressedSliderMouse = io.MousePos;
            pressedSliderDragged = false;
        }

        if (pressedSliderId == id)
        {
            if (active)
            {
                if (!pressedSliderDragged && Vector2.DistanceSquared(io.MousePos, pressedSliderMouse) >= 9f)
                    pressedSliderDragged = true;

                if (!pressedSliderDragged)
                {
                    v = pressedSliderStartVal;
                    changed = false;
                }
            }
            else
            {
                var wasClick = !pressedSliderDragged;
                var startVal = pressedSliderStartVal;
                pressedSliderId = 0;
                if (wasClick)
                {
                    v = startVal;
                    changed = false;
                    editingSliderId = id;
                    editingSliderBuf = startVal.ToString("F" + decimals, CultureInfo.InvariantCulture);
                    editingSliderFocus = true;
                }
            }
        }

        if (hovered && !active && editingSliderId == 0 && !io.WantTextInput)
        {
            ImGui.SetNextFrameWantCaptureKeyboard(true);
            var delta = (ImGui.IsKeyPressed(ImGuiKey.RightArrow) ? 1 : 0)
                      - (ImGui.IsKeyPressed(ImGuiKey.LeftArrow) ? 1 : 0);
            if (delta != 0)
            {
                var step = StepFromDecimals(decimals) * (io.KeyShift ? 10f : 1f);
                var next = Math.Clamp(MathF.Round((v + delta * step) / step) * step, vMin, vMax);
                if (MathF.Abs(next - v) > 1e-6f)
                {
                    v = next;
                    LastSliderStepped = true;
                    changed = true;
                }
            }
        }

        return changed;
    }

    public static bool SliderInt(
        string label, ref int v, int vMin, int vMax,
        string format = "%d", ImGuiSliderFlags flags = ImGuiSliderFlags.None)
    {
        LastSliderStepped = false;
        var id = ImGui.GetID(label);

        if (editingSliderId == id)
        {
            if (editingSliderFocus)
            {
                ImGui.SetKeyboardFocusHere();
                editingSliderFocus = false;
            }

            var enter = ImGui.InputText(
                label, ref editingSliderBuf, 24,
                ImGuiInputTextFlags.CharsDecimal | ImGuiInputTextFlags.AutoSelectAll | ImGuiInputTextFlags.EnterReturnsTrue);
            var deactEdit = ImGui.IsItemDeactivatedAfterEdit();
            var deact = ImGui.IsItemDeactivated();

            if (enter || deactEdit)
            {
                editingSliderId = 0;
                var text = editingSliderBuf.Trim();
                if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                    || int.TryParse(text, NumberStyles.Integer, CultureInfo.CurrentCulture, out parsed))
                {
                    var clamped = Math.Clamp(parsed, vMin, vMax);
                    if (clamped != v)
                    {
                        v = clamped;
                        LastSliderStepped = true;
                        return true;
                    }
                }
                return false;
            }

            if (deact)
                editingSliderId = 0;

            return false;
        }

        var preVal = v;
        var changed = ImGui.SliderInt(label, ref v, vMin, vMax, format, flags);
        var hovered = ImGui.IsItemHovered();
        var active = ImGui.IsItemActive();
        var io = ImGui.GetIO();

        if (ImGui.IsItemActivated() && !io.KeyCtrl && ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            pressedSliderId = id;
            pressedSliderStartVal = preVal;
            pressedSliderMouse = io.MousePos;
            pressedSliderDragged = false;
        }

        if (pressedSliderId == id)
        {
            if (active)
            {
                if (!pressedSliderDragged && Vector2.DistanceSquared(io.MousePos, pressedSliderMouse) >= 9f)
                    pressedSliderDragged = true;

                if (!pressedSliderDragged)
                {
                    v = (int)MathF.Round(pressedSliderStartVal);
                    changed = false;
                }
            }
            else
            {
                var wasClick = !pressedSliderDragged;
                var startVal = (int)MathF.Round(pressedSliderStartVal);
                pressedSliderId = 0;
                if (wasClick)
                {
                    v = startVal;
                    changed = false;
                    editingSliderId = id;
                    editingSliderBuf = startVal.ToString(CultureInfo.InvariantCulture);
                    editingSliderFocus = true;
                }
            }
        }

        if (hovered && !active && editingSliderId == 0 && !io.WantTextInput)
        {
            ImGui.SetNextFrameWantCaptureKeyboard(true);
            var delta = (ImGui.IsKeyPressed(ImGuiKey.RightArrow) ? 1 : 0)
                      - (ImGui.IsKeyPressed(ImGuiKey.LeftArrow) ? 1 : 0);
            if (delta != 0)
            {
                var step = io.KeyShift ? 5 : 1;
                var next = Math.Clamp(v + delta * step, vMin, vMax);
                if (next != v)
                {
                    v = next;
                    LastSliderStepped = true;
                    changed = true;
                }
            }
        }

        return changed;
    }

}
