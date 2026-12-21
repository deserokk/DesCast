using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using DesCast.UI;

namespace DesCast;

internal static class OnboardingPill
{
    internal static void Draw(Dependencies deps, bool visible, ref bool dismissed, Action onClick)
    {
        if (!visible || dismissed) return;

        Vector4 accent;
        string label;
        string tooltip;

        if (deps.Busy)
        {
            accent = Neon.Accent;
            label = "DesCast  ·  Installing Tools…";
            tooltip = "Media tools are installing or updating.\nClick to view progress.";
        }
        else if (deps.HasFailed)
        {
            accent = Neon.Red;
            label = "DesCast  ·  Setup Failed";
            tooltip = "One or more media tools failed to install.\nClick to open Media Setup and retry.";
        }
        else if (!deps.CachedAllReady)
        {
            accent = Neon.Amber;
            label = "DesCast  ·  Setup Required";
            tooltip = "Media tools (yt-dlp, Deno, ffmpeg, LibVLC) are not installed yet.\nClick to open Media Setup and install.";
        }
        else if (deps.UpdateAvailable)
        {
            accent = Neon.Amber;
            label = "DesCast  ·  Update Available";
            tooltip = deps.InstalledYtDlpVersion is { Length: > 0 } cur
                   && deps.LatestYtDlpVersion is { Length: > 0 } lat
                ? $"yt-dlp update available ({cur} -> {lat}).\nClick to update media tools."
                : "A media tool update is available.\nClick to update.";
        }
        else
        {
            return;
        }

        var vp = ImGui.GetMainViewport();
        var s = Chrome.Scale;
        ImGui.SetNextWindowPos(
            vp.Pos + new Vector2(vp.Size.X * 0.5f, 16f * s),
            ImGuiCond.Always,
            new Vector2(0.5f, 0f));

        const ImGuiWindowFlags flags = ImGuiWindowFlags.NoTitleBar
                                     | ImGuiWindowFlags.NoResize
                                     | ImGuiWindowFlags.NoMove
                                     | ImGuiWindowFlags.NoScrollbar
                                     | ImGuiWindowFlags.NoScrollWithMouse
                                     | ImGuiWindowFlags.NoCollapse
                                     | ImGuiWindowFlags.NoBackground
                                     | ImGuiWindowFlags.NoSavedSettings
                                     | ImGuiWindowFlags.NoFocusOnAppearing
                                     | ImGuiWindowFlags.NoNavFocus
                                     | ImGuiWindowFlags.AlwaysAutoResize;

        Neon.Push();
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);

        if (!ImGui.Begin("##descast-onboarding-pill", flags))
        {
            ImGui.End();
            ImGui.PopStyleVar(2);
            Neon.Pop();
            return;
        }

        var actClicked = false;
        var closeClicked = false;

        using (Chrome.PushSurface())
        {
            var textSize = ImGui.CalcTextSize(label);
            var pillH = MathF.Round(MathF.Max(28f * s, textSize.Y + 12f * s));
            var dotR = MathF.Max(3f, 3.5f * s);
            var padL = 12f * s;
            var dotGap = 8f * s;
            var padMid = 10f * s;
            var actW = MathF.Ceiling(padL + dotR * 2f + dotGap + textSize.X + padMid);
            var closeW = MathF.Round(28f * s);
            var totalW = actW + closeW;
            var radius = pillH * 0.5f;

            var origin = ImGui.GetCursorScreenPos();
            var max = new Vector2(origin.X + totalW, origin.Y + pillH);
            var splitX = origin.X + actW;
            var draw = ImGui.GetWindowDrawList();

            var bg = Neon.Chassis;
            bg.W = 0.94f;
            draw.AddRectFilled(origin, max, Neon.U(bg), radius);

            actClicked = ImGui.InvisibleButton("##descast-onboard-act", new Vector2(actW, pillH));
            var actHovered = ImGui.IsItemHovered();

            ImGui.SetCursorScreenPos(new Vector2(splitX, origin.Y));
            closeClicked = ImGui.InvisibleButton("##descast-onboard-dismiss", new Vector2(closeW, pillH));
            var closeHovered = ImGui.IsItemHovered();

            if (actHovered)
                draw.AddRectFilled(origin, new Vector2(splitX, max.Y), Neon.U(Neon.WellHover), radius, ImDrawFlags.RoundCornersLeft);
            if (closeHovered)
                draw.AddRectFilled(new Vector2(splitX, origin.Y), max, Neon.U(Neon.WellHover), radius, ImDrawFlags.RoundCornersRight);

            var borderCol = accent;
            borderCol.W = actHovered || closeHovered ? 0.95f : 0.72f;
            draw.AddRect(origin, max, Neon.U(borderCol), radius, ImDrawFlags.None, MathF.Max(1f, s));
            draw.AddLine(new Vector2(splitX, origin.Y + 4f * s), new Vector2(splitX, max.Y - 4f * s), Neon.U(Neon.Edge), MathF.Max(1f, s));

            draw.AddCircleFilled(new Vector2(origin.X + padL + dotR, origin.Y + pillH * 0.5f), dotR, Neon.U(accent));

            var textPos = new Vector2(origin.X + padL + dotR * 2f + dotGap, origin.Y + (pillH - textSize.Y) * 0.5f);
            draw.AddText(textPos, Neon.U(Neon.Body), label);

            var iconSize = Chrome.IconSize(FontAwesomeIcon.Times);
            var iconPos = new Vector2(splitX + (closeW - iconSize.X) * 0.5f, origin.Y + (pillH - iconSize.Y) * 0.5f);
            Chrome.Icon(iconPos, FontAwesomeIcon.Times, closeHovered ? Neon.Body : Neon.Dim);

            if (actHovered)
                ImGui.SetTooltip(tooltip);
            else if (closeHovered)
                ImGui.SetTooltip("Dismiss for this session");
        }

        ImGui.End();
        ImGui.PopStyleVar(2);
        Neon.Pop();

        if (closeClicked)
            dismissed = true;
        else if (actClicked)
            onClick();
    }
}
