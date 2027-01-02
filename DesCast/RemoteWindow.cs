using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Windowing;
using DesCast.UI;

namespace DesCast;

public sealed class RemoteWindow : Window
{
    private readonly Plugin plugin;

    private ScreenPlacement? device;
    private string activeChannel = string.Empty;

    private ScreenPlacement? queueDevice;
    private string queueChannel = string.Empty;

    private CastSync ActiveCast => plugin.CastFor(activeChannel);
    private CastSync QueueCast => plugin.CastFor(queueChannel);

    internal void OpenFor(ScreenPlacement? target)
    {
        if (target is not null && !IsMusicDevice(target))
            SelectDevice(target);
        IsOpen = true;
    }

    internal void OpenQueueFor(ScreenPlacement? target)
    {
        var chosen = target ?? device;
        if (chosen is not null)
            SelectQueueDevice(chosen);
        songsOpen = true;
        focusSongsNext = true;
    }

    internal void DrawQueueManager()
    {
        if (!songsOpen)
        {
            lastInputText = string.Empty;
            lastProbedUrl = string.Empty;
            linkDebounceLeft = 0.0;
            savingQueuePrompt = false;
            ClearRename();
            return;
        }

        plugin.TargetHere(out var location, out _);
        var isHost = plugin.IsHostOrEditorHere(location);
        var canDrive = isHost || plugin.Cast.RemotePassed;

        Neon.Push();
        using (Chrome.PushSurface())
        {
            DrawSongs(location, isHost, canDrive);
        }
        Neon.Pop();
    }

    private static bool IsMusicDevice(ScreenPlacement s)
        => s.Kind == ScreenPlacement.EmitterKind.Music || Plugin.IsSilentSpeaker(s);

    private void SelectDevice(ScreenPlacement picked)
    {
        var nextCh = ScreenPlacement.NormaliseChannel(picked.Channel);
        if (!string.Equals(nextCh, activeChannel, StringComparison.Ordinal))
        {
            pendingSeekMs = null;
            dragging = false;
            cachedBarrierReady = -1;
            cachedBarrierTotal = -1;
        }
        device = picked;
        activeChannel = nextCh;
    }

    private void SelectQueueDevice(ScreenPlacement picked)
    {
        var nextCh = ScreenPlacement.NormaliseChannel(picked.Channel);
        if (!string.Equals(nextCh, queueChannel, StringComparison.Ordinal)
            || PrefixFor(queueDevice) != PrefixFor(picked))
        {
            headingFor = int.MinValue;
            savingQueuePrompt = false;
            ClearRename();
        }
        queueDevice = picked;
        queueChannel = nextCh;
    }

    private const double SettleSeconds = 0.40;

    private const long SkipMs = 10_000;

    private bool dragging;

    private long scrubMs;

    private bool advancedSeekOpen;
    private bool advDragging;
    private float advDragAnchorMouseX;
    private long advDragAnchorMs;

    internal bool IsAdvancedSeekOpen => advancedSeekOpen;

    private long? pendingSeekMs;

    private double settleLeft;

    private string? problem;

    private string linkBuffer = string.Empty;
    private string lastInputText = string.Empty;
    private string lastProbedUrl = string.Empty;
    private double linkDebounceLeft;

    private bool songsOpen;
    private bool focusSongsNext;
    private readonly Chrome.WindowScaler queueScaler = new(
        new Vector2(460, 360), new Vector2(540, 520), new Vector2(820, 960));
    private readonly List<ScreenPlacement> controllableScratch = new();

    private enum QueueTab { Queue, Collection, Playlists }
    private QueueTab activeTab = QueueTab.Queue;
    private const int MaxCollectionItems = 1000;
    private bool savingQueuePrompt;
    private string saveQueueName = string.Empty;
    private int renamingFavIndex = -1;
    private int renamingSqIndex = -1;
    private string renameBuffer = string.Empty;
    private bool focusRenameNext;

    private void ClearRename()
    {
        renamingFavIndex = -1;
        renamingSqIndex = -1;
        focusRenameNext = false;
    }

    public RemoteWindow(Plugin plugin)
        : base("DesHome remote##descast-remote")
    {
        this.plugin = plugin;

        Flags = ImGuiWindowFlags.NoTitleBar
              | ImGuiWindowFlags.NoResize
              | ImGuiWindowFlags.NoScrollbar
              | ImGuiWindowFlags.NoScrollWithMouse
              | ImGuiWindowFlags.NoCollapse
              | ImGuiWindowFlags.NoBackground;

        RespectCloseHotkey = true;
    }

    public override void PreDraw()
    {
        Neon.Push();

        ImGui.SetNextWindowSize(Shape(), ImGuiCond.Always);
    }

    public override void PostDraw() => Neon.Pop();

    public override void OnClose()
    {
        Flush(force: true);
        songsOpen = false;
        focusSongsNext = false;
        ClearRename();
        plugin.ClearLinkPreview();
    }

    private readonly record struct RemoteLayout(
        float Unit, float Gap, float Pad, float Inner,
        float Col0, float Col1, float Col2,
        float Line, float StripH, float BezelPad, float BezelH,
        float YPower, float YBezel, float YTransport, float YAdd,
        float YRule, float YVol, float YHand, float YDraw, float YStatus,
        float TotalW, float TotalH);

    private static RemoteLayout ComputeLayout()
    {
        var s = Chrome.Scale;
        var unit = MathF.Round(38f * s);
        var gap = MathF.Round(8.5f * s);
        var pad = Chrome.Pad;
        var inner = unit * 3f + gap * 2f;

        var col0 = pad;
        var col1 = pad + unit + gap;
        var col2 = pad + (unit + gap) * 2f;

        var line = MathF.Round(16f * s);
        var stripH = MathF.Round(17f * s);
        var bezelPad = MathF.Round(7f * s);
        var bezelH = bezelPad * 2f + line + MathF.Round(4f * s) + stripH;

        var yPower = pad;
        var yBezel = yPower + unit + MathF.Round(gap * 1.15f);
        var yTransport = yBezel + bezelH + MathF.Round(gap * 1.25f);
        var yAdd = yTransport + unit + gap;
        var yRule = yAdd + unit + MathF.Round(gap * 0.75f);
        var yVol = yRule + MathF.Round(gap * 0.75f);
        var yHand = yVol + unit + gap;
        var yDraw = yHand + unit + gap;
        var yStatus = yDraw + unit + MathF.Round(gap * 0.75f);
        var totalW = pad * 2f + inner;
        var totalH = yStatus + line + pad;

        return new RemoteLayout(
            unit, gap, pad, inner, col0, col1, col2,
            line, stripH, bezelPad, bezelH,
            yPower, yBezel, yTransport, yAdd, yRule, yVol, yHand, yDraw, yStatus,
            totalW, totalH);
    }

    private static Vector2 Shape()
    {
        var l = ComputeLayout();
        return new Vector2(l.TotalW, l.TotalH);
    }

    public override void Draw()
    {
        using var surface = Chrome.PushSurface();
        plugin.TargetHere(out var location, out _);
        ResolveDevice(location);

        var cast = ActiveCast.Current;

        if (cast is null)
        {
            pendingSeekMs = null;
            dragging = false;
        }

        var isHost = plugin.IsHostOrEditorHere(location);
        var passed = plugin.Cast.RemotePassed;
        var canDrive = isHost || passed;
        var devicesHereCount = location is { } loc ? plugin.DeviceCountHere(loc) : 0;

        var l = ComputeLayout();
        var size = new Vector2(l.TotalW, l.TotalH);

        var at = ImGui.GetWindowPos();
        var draw = ImGui.GetWindowDrawList();
        var accent = Neon.Accent;

        var rounding = Chrome.WindowRounding;
        draw.AddRectFilled(at, at + size, Neon.U(Neon.Chassis), rounding);
        draw.AddRect(at, at + size, Neon.U(Neon.EdgeStrong), rounding, ImDrawFlags.None,
                     MathF.Max(1f, Chrome.Scale));

        var barW = 28f * Chrome.Scale;
        var barH = MathF.Max(2f, 2f * Chrome.Scale);
        var barX = at.X + (size.X - barW) * 0.5f;
        var barY = at.Y + 5f * Chrome.Scale;
        draw.AddRectFilled(new Vector2(barX, barY), new Vector2(barX + barW, barY + barH),
                           Neon.U(accent with { W = 0.55f }), 999f);

        DrawPowerRow(l, at, draw, canDrive, accent);
        DrawPosition(l, at, draw, cast, canDrive, accent);
        DrawTransport(l, cast, canDrive, location, accent);
        DrawAddRow(l, cast, canDrive, location, accent);
        Chrome.Rule(new Vector2(at.X + l.Pad, at.Y + l.YRule), l.Inner);
        DrawVolumeRow(l, at, draw, accent);
        DrawHandRow(l, passed, canDrive, isHost, accent);
        DrawTelestratorRow(l, location, isHost, accent);

        DrawStatus(l, at, draw, location, devicesHereCount);
        DrawBodyMenu(location);

        Flush(force: false);
    }

    private void ResolveDevice(GameView.HouseLocation? location)
    {
        if (VolumeControl.AimedScreen is { } aimed
            && aimed.Kind is not (ScreenPlacement.EmitterKind.Info
                or ScreenPlacement.EmitterKind.Dampener
                or ScreenPlacement.EmitterKind.HouseLight
                or ScreenPlacement.EmitterKind.PropSwap
                or ScreenPlacement.EmitterKind.GlassPane
                or ScreenPlacement.EmitterKind.SkySwap
                or ScreenPlacement.EmitterKind.Whiteboard)
            && !IsMusicDevice(aimed))
        {
            SelectDevice(aimed);
            return;
        }

        if (location is not { } here) { device = null; return; }
        if (device is not null
            && device.Kind is not (ScreenPlacement.EmitterKind.Info
                or ScreenPlacement.EmitterKind.Dampener
                or ScreenPlacement.EmitterKind.HouseLight
                or ScreenPlacement.EmitterKind.PropSwap
                or ScreenPlacement.EmitterKind.GlassPane
                or ScreenPlacement.EmitterKind.SkySwap
                or ScreenPlacement.EmitterKind.Whiteboard)
            && !IsMusicDevice(device)
            && here.Matches(device))
        {
            SelectDevice(device);
            return;
        }

        device = null;

        CollectControllableDevices(here, controllableScratch, includeMusic: false);
        if (controllableScratch.Count == 1)
            SelectDevice(controllableScratch[0]);
    }

    private static bool SameControllable(ScreenPlacement a, ScreenPlacement b)
    {
        return IsMusicDevice(a) == IsMusicDevice(b)
            && string.Equals(a.Name.Trim(), b.Name.Trim(), StringComparison.OrdinalIgnoreCase)
            && string.Equals(
                ScreenPlacement.NormaliseChannel(a.Channel),
                ScreenPlacement.NormaliseChannel(b.Channel),
                StringComparison.OrdinalIgnoreCase);
    }

    private void CollectControllableDevices(GameView.HouseLocation location, List<ScreenPlacement> into, bool includeMusic = true)
    {
        into.Clear();
        foreach (var s in plugin.DevicesHere(location))
        {
            if (s.Kind is ScreenPlacement.EmitterKind.Info
                    or ScreenPlacement.EmitterKind.Dampener
                    or ScreenPlacement.EmitterKind.HouseLight
                    or ScreenPlacement.EmitterKind.PropSwap
                    or ScreenPlacement.EmitterKind.GlassPane
                    or ScreenPlacement.EmitterKind.SkySwap
                    or ScreenPlacement.EmitterKind.Whiteboard) continue;
            if (!includeMusic && IsMusicDevice(s)) continue;

            var dup = false;
            for (var i = 0; i < into.Count; i++)
            {
                if (SameControllable(into[i], s)) { dup = true; break; }
            }
            if (!dup) into.Add(s);
        }
    }

    private void DrawPowerRow(RemoteLayout l, Vector2 at, ImDrawListPtr draw, bool canDrive, Vector4 accent)
    {
        var on = device?.Powered ?? false;

        ImGui.SetCursorPos(new Vector2(l.Col0, l.YPower));
        if (Chrome.IconPill("pwr", FontAwesomeIcon.PowerOff, l.Unit, accent,
                            disabled: device is null || !canDrive, lit: on)
            && device is not null && canDrive)
            plugin.TogglePower(device);

        if (Hovered())
            ImGui.SetTooltip(device is null
                ? "Look at a screen first"
                : !canDrive ? "Ask the room owner to pass the remote"
                : on ? $"Switch “{Short(device.Name)}” off"
                     : $"Switch “{Short(device.Name)}” on");

        var isMusic = device is not null
                      && (device.Kind == ScreenPlacement.EmitterKind.Music || Plugin.IsSilentSpeaker(device));
        if (activeChannel.Length > 0 || isMusic)
        {
            var badge = isMusic
                ? (activeChannel.Length > 0 ? $"MUSIC · {activeChannel}" : "MUSIC")
                : activeChannel.ToUpperInvariant();
            using (Chrome.PushLabelFont())
            {
                var bs = ImGui.CalcTextSize(Chrome.Fit(badge, l.Unit * 1.15f));
                var bx = at.X + l.Col1 + (l.Unit - bs.X) * 0.5f;
                var by = at.Y + l.YPower + (l.Unit - bs.Y) * 0.5f;
                draw.AddText(new Vector2(bx, by), Neon.U(isMusic ? accent : Neon.Dim), Chrome.Fit(badge, l.Unit * 1.15f));
            }
        }

        ImGui.SetCursorPos(new Vector2(l.Col2, l.YPower));
        if (Chrome.IconPill("close", FontAwesomeIcon.Times, l.Unit, accent, subtle: true))
            IsOpen = false;
        Tip("Close remote");
    }

    private void DrawPosition(
        RemoteLayout l, Vector2 at, ImDrawListPtr draw,
        CastState? cast, bool canDrive, Vector4 accent)
    {
        var total = cast is null ? 0 : TotalMs(cast);
        var room = cast is null ? 0 : pendingSeekMs ?? ActiveCast.PositionMs;

        if (!dragging) scrubMs = room;

        var bezelMin = new Vector2(at.X + l.Pad, at.Y + l.YBezel);
        var bezelMax = new Vector2(at.X + l.Pad + l.Inner, at.Y + l.YBezel + l.BezelH);
        var bezelRound = 8f * Chrome.Scale;
        draw.AddRectFilled(bezelMin, bezelMax, Neon.U(Neon.Bezel), bezelRound);
        draw.AddRect(bezelMin, bezelMax, Neon.U(Neon.Edge), bezelRound, ImDrawFlags.None,
                     MathF.Max(1f, Chrome.Scale));

        var shown = total > 0 ? scrubMs : room;
        var idle = cast is null;
        if (clockIdle != idle || clockOf != shown / 1000L || clockTotal != total / 1000L)
        {
            clockIdle = idle;
            clockOf = shown / 1000L;
            clockTotal = total / 1000L;
            clock = idle ? "IDLE"
                  : total > 0 ? Clock(shown) + "  /  " + Clock(total)
                  : Clock(shown);
        }

        using (Chrome.PushLabelFont())
        {
            var ts = ImGui.CalcTextSize(clock);
            draw.AddText(
                new Vector2(at.X + l.Pad + MathF.Max(0f, (l.Inner - ts.X) * 0.5f),
                            at.Y + l.YBezel + l.BezelPad + (l.Line - ts.Y) * 0.5f),
                Neon.U(idle ? Neon.Muted : Neon.Body), clock);
        }

        var stripX = l.Pad + l.BezelPad;
        var stripY = l.YBezel + l.BezelPad + l.Line + MathF.Round(4f * Chrome.Scale);
        var stripW = l.Inner - l.BezelPad * 2f;
        var expandSize = l.StripH;
        var expandGap = MathF.Round(5f * Chrome.Scale);
        var barW = MathF.Max(20f, stripW - expandSize - expandGap);
        ImGui.SetCursorPos(new Vector2(stripX, stripY));

        var usable = cast is not null && total > 0 && canDrive;
        var frac = total > 0 ? Math.Clamp((float)(scrubMs / (double)total), 0f, 1f) : 0f;

        Chrome.ScrubStrip("##scrub", barW, l.StripH, frac, accent, usable,
                          out var nextFrac, out var stripActive, out var stripReleased);

        if (usable && stripActive)
        {
            dragging = true;
            scrubMs = (long)Math.Round(nextFrac * total);
        }
        else if (dragging || stripReleased)
        {
            dragging = false;
            if (stripReleased) Want((long)Math.Round(nextFrac * total), total);
        }

        Tip(cast is null ? "Nothing is playing"
            : total <= 0 ? "No length is known for this one"
            : canDrive ? "Drag to move the room's position"
            : "Take the remote to move the position");

        var canExpand = cast is not null && total > 0;
        ImGui.SetCursorPos(new Vector2(stripX + barW + expandGap, stripY));
        if (Chrome.IconPill("adv-seek", FontAwesomeIcon.ArrowsLeftRight, expandSize, accent,
                            disabled: !canExpand, lit: advancedSeekOpen, subtle: !advancedSeekOpen)
            && canExpand)
            advancedSeekOpen = !advancedSeekOpen;

        Tip(!canExpand ? "Play a video to use advanced seek"
            : advancedSeekOpen ? "Collapse advanced seek bar"
            : "Expand wide seek bar with frame preview");
    }

    public void DrawAdvancedSeekBar()
    {
        if (!advancedSeekOpen) return;

        plugin.TargetHere(out var location, out _);
        ResolveDevice(location);

        var cast = ActiveCast.Current;
        var total = cast is null ? 0 : TotalMs(cast);
        if (cast is null || total <= 0)
        {
            Flush(force: false);
            advDragging = false;
            advancedSeekOpen = false;
            return;
        }

        var isHost = plugin.IsHostOrEditorHere(location);
        var passed = plugin.Cast.RemotePassed;
        var canDrive = isHost || passed;
        var usable = canDrive && total > 0;
        var paused = cast.HeldAtMs is not null;
        var room = pendingSeekMs ?? ActiveCast.PositionMs;
        if (!dragging && !advDragging) scrubMs = room;

        Flush(force: false);

        var scale = Chrome.Scale;
        var vp = ImGui.GetMainViewport();
        var pad = MathF.Round(10f * scale);
        var btn = MathF.Round(24f * scale);
        var scrubH = MathF.Round(22f * scale);
        var barWinW = Math.Clamp(vp.Size.X * 0.62f, 520f * scale, 940f * scale);
        var barWinH = pad * 2f + btn + MathF.Round(8f * scale) + scrubH;
        var winX = vp.Pos.X + (vp.Size.X - barWinW) * 0.5f;
        var winY = vp.Pos.Y + vp.Size.Y - barWinH - MathF.Round(18f * scale);
        var accent = Neon.Accent;

        ImGui.SetNextWindowPos(new Vector2(winX, winY), ImGuiCond.Always);
        ImGui.SetNextWindowSize(new Vector2(barWinW, barWinH), ImGuiCond.Always);

        const ImGuiWindowFlags flags =
            ImGuiWindowFlags.NoDecoration
            | ImGuiWindowFlags.NoMove
            | ImGuiWindowFlags.NoResize
            | ImGuiWindowFlags.NoSavedSettings
            | ImGuiWindowFlags.NoFocusOnAppearing
            | ImGuiWindowFlags.NoNav;

        Neon.Push();
        try
        {
            using var surface = Chrome.PushSurface();
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
            ImGui.PushStyleColor(ImGuiCol.WindowBg, Vector4.Zero);
            ImGui.PushStyleColor(ImGuiCol.Border, Vector4.Zero);
            var opened = ImGui.Begin("##descast-adv-seek", flags);
            ImGui.PopStyleColor(2);
            ImGui.PopStyleVar();

            if (opened)
            {
                if (ImGui.IsWindowHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem))
                    plugin.Focus.SetHudHovered(true);

                var at = ImGui.GetWindowPos();
                var size = new Vector2(barWinW, barWinH);
                var draw = ImGui.GetWindowDrawList();
                var rounding = Chrome.WindowRounding;

                draw.AddRectFilled(at, at + size, Neon.U(Neon.Chassis), rounding);
                draw.AddRect(at, at + size, Neon.U(Neon.EdgeStrong), rounding, ImDrawFlags.None, MathF.Max(1f, scale));

                var accentBarW = 36f * scale;
                var accentBarH = MathF.Max(2f, 2f * scale);
                draw.AddRectFilled(
                    new Vector2(at.X + (size.X - accentBarW) * 0.5f, at.Y + 4f * scale),
                    new Vector2(at.X + (size.X + accentBarW) * 0.5f, at.Y + 4f * scale + accentBarH),
                    Neon.U(accent with { W = 0.55f }),
                    999f);

                var x = pad;
                var y = pad;
                var g = MathF.Round(5f * scale);

                ImGui.SetCursorPos(new Vector2(x, y));
                if (Chrome.NeonButton("-30s##adv-b30", accent, disabled: !canDrive) && canDrive)
                    Want((pendingSeekMs ?? ActiveCast.PositionMs) - 30_000, total);
                Tip(canDrive ? "Back 30 seconds" : "Ask the house owner to pass the remote");
                x += ImGui.GetItemRectSize().X + g;

                ImGui.SetCursorPos(new Vector2(x, y));
                if (Chrome.IconPill("adv-b10", FontAwesomeIcon.Backward, btn, accent, disabled: !canDrive) && canDrive)
                    Want((pendingSeekMs ?? ActiveCast.PositionMs) - SkipMs, total);
                Tip(canDrive ? "Back 10 seconds" : "Ask the house owner to pass the remote");
                x += btn + g;

                ImGui.SetCursorPos(new Vector2(x, y));
                if (Chrome.IconPill("adv-pp", paused ? FontAwesomeIcon.Play : FontAwesomeIcon.Pause,
                                    btn, Neon.Green, disabled: !canDrive, lit: paused)
                    && canDrive)
                    Report(paused ? ActiveCast.ResumeCast() : ActiveCast.PauseCast());
                Tip(canDrive ? (paused ? "Play" : "Pause") : "Ask the room owner to pass the remote");
                x += btn + g;

                ImGui.SetCursorPos(new Vector2(x, y));
                if (Chrome.IconPill("adv-f10", FontAwesomeIcon.Forward, btn, accent, disabled: !canDrive) && canDrive)
                    Want((pendingSeekMs ?? ActiveCast.PositionMs) + SkipMs, total);
                Tip(canDrive ? "Forward 10 seconds" : "Ask the house owner to pass the remote");
                x += btn + g;

                ImGui.SetCursorPos(new Vector2(x, y));
                if (Chrome.NeonButton("+30s##adv-f30", accent, disabled: !canDrive) && canDrive)
                    Want((pendingSeekMs ?? ActiveCast.PositionMs) + 30_000, total);
                Tip(canDrive ? "Forward 30 seconds" : "Ask the house owner to pass the remote");
                x += ImGui.GetItemRectSize().X + MathF.Round(12f * scale);

                var shownMs = Math.Clamp(scrubMs, 0, total);
                var readout = Clock(shownMs) + "  /  " + Clock(total);
                using (Chrome.PushLabelFont())
                {
                    var rs = ImGui.CalcTextSize(readout);
                    var ry = at.Y + y + (btn - rs.Y) * 0.5f;
                    draw.AddText(new Vector2(at.X + x, ry), Neon.U(Neon.Body), readout);
                    x += rs.X + MathF.Round(12f * scale);

                    if (canDrive)
                    {
                        var hint = "Hold Shift for fine scrub";
                        var hs = ImGui.CalcTextSize(hint);
                        if (x + hs.X < barWinW - pad - btn - g)
                            draw.AddText(new Vector2(at.X + x, ry), Neon.U(Neon.Muted), hint);
                    }
                }

                ImGui.SetCursorPos(new Vector2(barWinW - pad - btn, y));
                if (Chrome.IconPill("adv-close", FontAwesomeIcon.Times, btn, accent, subtle: true))
                {
                    advancedSeekOpen = false;
                    Flush(force: true);
                }
                Tip("Collapse advanced seek bar");

                var scrubY = pad + btn + MathF.Round(8f * scale);
                var scrubW = barWinW - pad * 2f;
                ImGui.SetCursorPos(new Vector2(pad, scrubY));
                var scrubOrigin = ImGui.GetCursorScreenPos();
                var frac = Math.Clamp((float)(scrubMs / (double)total), 0f, 1f);

                Chrome.ScrubStrip("##adv-scrub", scrubW, scrubH, frac, accent, usable,
                                  out var nextFrac, out var stripActive, out var stripReleased);
                var stripHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);

                var io = ImGui.GetIO();
                if (usable && stripActive)
                {
                    if (!advDragging)
                    {
                        advDragging = true;
                        advDragAnchorMouseX = io.MousePos.X;
                        advDragAnchorMs = (long)Math.Round(nextFrac * total);
                        scrubMs = advDragAnchorMs;
                    }
                    else if (io.KeyShift)
                    {
                        var dx = io.MousePos.X - advDragAnchorMouseX;
                        var deltaMs = (long)Math.Round((dx / MathF.Max(1f, scrubW)) * total * 0.15);
                        scrubMs = Math.Clamp(advDragAnchorMs + deltaMs, 0, total);
                    }
                    else
                    {
                        scrubMs = (long)Math.Round(nextFrac * total);
                        advDragAnchorMouseX = io.MousePos.X;
                        advDragAnchorMs = scrubMs;
                    }
                }
                else if (advDragging || stripReleased)
                {
                    var commitMs = advDragging ? scrubMs : (long)Math.Round(nextFrac * total);
                    advDragging = false;
                    if (stripReleased) Want(commitMs, total);
                }

                if (stripHovered || advDragging)
                {
                    var hoverFrac = Math.Clamp((io.MousePos.X - scrubOrigin.X) / MathF.Max(1f, scrubW), 0f, 1f);
                    var previewMs = advDragging ? scrubMs : (long)Math.Round(hoverFrac * total);
                    var previewX = advDragging
                        ? scrubOrigin.X + scrubW * (float)(Math.Clamp(scrubMs, 0, total) / (double)total)
                        : Math.Clamp(io.MousePos.X, scrubOrigin.X, scrubOrigin.X + scrubW);

                    var fg = ImGui.GetForegroundDrawList(vp);
                    draw.AddLine(
                        new Vector2(previewX, scrubOrigin.Y + 2f * scale),
                        new Vector2(previewX, scrubOrigin.Y + scrubH - 2f * scale),
                        Neon.U(Neon.Body with { W = 0.85f }),
                        MathF.Max(1.5f, 1.5f * scale));

                    var label = Clock(previewMs);
                    if (plugin.Storyboards.TryGetPreview(
                            cast.Source, previewMs / 1000.0,
                            out var texWrap, out var uv0, out var uv1, out var aspect, out var sbLoading)
                        && texWrap is not null)
                    {
                        var thumbW = MathF.Round(224f * scale);
                        var thumbH = MathF.Round(thumbW / Math.Clamp(aspect, 0.5f, 2.5f));
                        var cardPad = MathF.Round(4f * scale);
                        var cardW = thumbW + cardPad * 2f;
                        var cardH = thumbH + cardPad * 2f;
                        var cardX = Math.Clamp(previewX - cardW * 0.5f, vp.Pos.X + 10f * scale, vp.Pos.X + vp.Size.X - cardW - 10f * scale);
                        var cardY = winY - cardH - MathF.Round(10f * scale);
                        var cardMin = new Vector2(cardX, cardY);
                        var cardMax = cardMin + new Vector2(cardW, cardH);
                        var imgMin = cardMin + new Vector2(cardPad, cardPad);
                        var imgMax = imgMin + new Vector2(thumbW, thumbH);

                        fg.AddRectFilled(cardMin, cardMax, Neon.U(Neon.Chassis), 8f * scale);
                        fg.AddImage(texWrap.Handle, imgMin, imgMax, uv0, uv1);
                        fg.AddRect(cardMin, cardMax, Neon.U(Neon.EdgeStrong), 8f * scale, ImDrawFlags.None, MathF.Max(1f, scale));

                        using (Chrome.PushLabelFont())
                        {
                            var ls = ImGui.CalcTextSize(label);
                            var bxPadX = MathF.Round(7f * scale);
                            var bxPadY = MathF.Round(2f * scale);
                            var pillMin = new Vector2(imgMin.X + (thumbW - ls.X) * 0.5f - bxPadX, imgMax.Y - ls.Y - bxPadY * 2f - 4f * scale);
                            var pillMax = new Vector2(imgMin.X + (thumbW + ls.X) * 0.5f + bxPadX, imgMax.Y - 4f * scale);
                            fg.AddRectFilled(pillMin, pillMax, ImGui.ColorConvertFloat4ToU32(new Vector4(0.03f, 0.03f, 0.04f, 0.86f)), 4f * scale);
                            fg.AddText(new Vector2(pillMin.X + bxPadX, pillMin.Y + bxPadY), Neon.U(Neon.Body), label);
                        }
                    }
                    else
                    {
                        var text = sbLoading ? $"{label} ..." : label;
                        using (Chrome.PushLabelFont())
                        {
                            var ls = ImGui.CalcTextSize(text);
                            var px = MathF.Round(8f * scale);
                            var py = MathF.Round(4f * scale);
                            var pw = ls.X + px * 2f;
                            var ph = ls.Y + py * 2f;
                            var cx = Math.Clamp(previewX - pw * 0.5f, vp.Pos.X + 10f * scale, vp.Pos.X + vp.Size.X - pw - 10f * scale);
                            var cy = winY - ph - MathF.Round(10f * scale);
                            var pMin = new Vector2(cx, cy);
                            var pMax = pMin + new Vector2(pw, ph);
                            fg.AddRectFilled(pMin, pMax, Neon.U(Neon.Chassis), 6f * scale);
                            fg.AddRect(pMin, pMax, Neon.U(Neon.EdgeStrong), 6f * scale, ImDrawFlags.None, MathF.Max(1f, scale));
                            fg.AddText(new Vector2(pMin.X + px, pMin.Y + py), Neon.U(Neon.Body), text);
                        }
                    }
                }
            }
            ImGui.End();
        }
        finally
        {
            Neon.Pop();
        }
    }

    private void DrawTransport(
        RemoteLayout l, CastState? cast, bool canDrive, GameView.HouseLocation? location,
        Vector4 accent)
    {
        var paused = cast?.HeldAtMs is not null;
        var total = cast is null ? 0 : TotalMs(cast);
        var live = cast is not null;

        ImGui.SetCursorPos(new Vector2(l.Col0, l.YTransport));
        if (Chrome.IconPill("back", FontAwesomeIcon.Backward, l.Unit, accent,
                            disabled: !live || !canDrive))
            Want((pendingSeekMs ?? ActiveCast.PositionMs) - SkipMs, total);
        Tip(!live ? "Nothing is playing"
            : canDrive ? "Back 10 seconds" : "Ask the house owner to pass the remote");

        var hasQueue = ActiveCast.Queue.Items.Count > 0;
        var cannotCast = CannotCast(location, device);
        var deviceOff = device is { Powered: false };
        var canStartQueue = !live && hasQueue && canDrive && cannotCast is null
                            && device is not null && location is not null;
        var ppEnabled = !deviceOff && ((live && canDrive) || canStartQueue);
        var showPlay = !live || paused;
        var glow = MathF.Round(11f * Chrome.Scale) * Neon.Flicker();

        ImGui.SetCursorPos(new Vector2(l.Col1, l.YTransport));
        if (Chrome.IconPill("pp", showPlay ? FontAwesomeIcon.Play : FontAwesomeIcon.Pause,
                            l.Unit, ppEnabled ? Neon.Green : accent,
                            disabled: !ppEnabled,
                            glow: ppEnabled ? glow : 0f))
        {
            if (!live)
            {
                if (device is not null && location is { } here)
                    Report(ActiveCast.PlayQueue(device.Name, here.Id));
            }
            else
            {
                Report(paused ? ActiveCast.ResumeCast() : ActiveCast.PauseCast());
            }
        }

        Tip(deviceOff ? "Device is off"
            : !live
            ? (!hasQueue ? "Nothing is playing"
               : !canDrive ? "Ask the house owner to pass the remote"
               : cannotCast ?? "Play the queue")
            : (!canDrive ? "Ask the house owner to pass the remote"
               : paused ? "Play"
               : "Pause"));

        ImGui.SetCursorPos(new Vector2(l.Col2, l.YTransport));
        if (Chrome.IconPill("fwd", FontAwesomeIcon.Forward, l.Unit, accent,
                            disabled: !live || !canDrive))
            Want((pendingSeekMs ?? ActiveCast.PositionMs) + SkipMs, total);
        Tip(!live ? "Nothing is playing"
            : canDrive ? "Forward 10 seconds" : "Ask the house owner to pass the remote");
    }

    private void DrawAddRow(
        RemoteLayout l, CastState? cast, bool canDrive, GameView.HouseLocation? location,
        Vector4 accent)
    {
        var repeat = ActiveCast.Queue.Repeat;
        var canRepeat = canDrive && plugin.Relay.Live;
        ImGui.SetCursorPos(new Vector2(l.Col0, l.YAdd));
        if (Chrome.IconPill("repeat", FontAwesomeIcon.Sync, l.Unit, accent,
                            disabled: !canRepeat, lit: repeat))
            ActiveCast.Queue.SetRepeat(!repeat);
        Tip(!canDrive ? "Ask the house owner to pass the remote"
            : !plugin.Relay.Live ? "Not connected"
            : repeat ? "Repeat: ON — click to stop at end of queue"
                     : "Repeat: OFF — click to loop the queue");

        ImGui.SetCursorPos(new Vector2(l.Col1, l.YAdd));
        var cannotOpen = CannotOpenQueue(location);
        if (Chrome.IconPill("add", FontAwesomeIcon.Plus, l.Unit, accent,
                            disabled: cannotOpen is not null))
        {
            OpenQueueFor(device);
        }
        Tip(cannotOpen ?? "Open Queue Manager");

        ImGui.SetCursorPos(new Vector2(l.Col2, l.YAdd));
        if (Chrome.IconPill("next", FontAwesomeIcon.StepForward, l.Unit, accent,
                            disabled: cast is null || !canDrive))
            Report(ActiveCast.NextInQueue());
        Tip(cast is null ? "Nothing to skip"
            : canDrive ? "Next in the queue" : "Take the remote to skip");
    }

    private void DrawVolumeRow(
        RemoteLayout l, Vector2 at, ImDrawListPtr draw, Vector4 accent)
    {
        var dead = device is null;

        ImGui.SetCursorPos(new Vector2(l.Col0, l.YVol));
        if (Chrome.IconPill("vdn", FontAwesomeIcon.VolumeDown, l.Unit, accent, disabled: dead)
            && device is not null)
            VolumeControl.Nudge(device, -1);
        Tip(dead ? "Look at a screen first" : "Quieter — only for you");

        var volPct = device is null ? -1 : VolumeControl.PercentFor(device);
        if (volPct != cachedVolPercent)
        {
            cachedVolPercent = volPct;
            volText = volPct < 0 ? "--" : volPct.ToString(CultureInfo.InvariantCulture) + "%";
        }

        using (Chrome.PushLabelFont())
        {
            var ts = ImGui.CalcTextSize(volText);
            draw.AddText(
                new Vector2(at.X + l.Col1 + (l.Unit - ts.X) * 0.5f,
                            at.Y + l.YVol + (l.Unit - ts.Y) * 0.5f),
                Neon.U(dead ? Neon.Muted : Neon.Dim), volText);
        }

        ImGui.SetCursorPos(new Vector2(l.Col2, l.YVol));
        if (Chrome.IconPill("vup", FontAwesomeIcon.VolumeUp, l.Unit, accent, disabled: dead)
            && device is not null)
            VolumeControl.Nudge(device, +1);
        Tip(dead ? "Look at a screen first" : "Louder — only for you");
    }

    private void DrawHandRow(
        RemoteLayout l, bool passed, bool canDrive, bool isHost, Vector4 accent)
    {
        ImGui.SetCursorPos(new Vector2(l.Col0, l.YHand));
        if (Chrome.IconPill("take", passed ? FontAwesomeIcon.Undo : FontAwesomeIcon.HandPaper,
                            l.Unit, accent, disabled: !isHost, lit: passed)
            && isHost)
            Report(plugin.Cast.SetRemotePassed(!passed));

        Tip(isHost
            ? (passed ? "Take the remote back" : "Pass the remote to the room")
            : (passed ? "Remote is passed to the room"
                      : "Only the room owner or an editor can pass the remote"));

        var qCount = ActiveCast.Queue.Items.Count;
        var playingIdx = ActiveCast.Current is { } curCast ? ActiveCast.Queue.IndexOf(curCast.Source) : -1;
        var hasMixable = playingIdx >= 0 ? (qCount >= 3 || playingIdx > 0) : qCount >= 2;
        var canShuffle = canDrive && plugin.Relay.Live && hasMixable;
        ImGui.SetCursorPos(new Vector2(l.Col1, l.YHand));
        if (Chrome.IconPill("shuf", FontAwesomeIcon.Random, l.Unit, accent, disabled: !canShuffle))
            ActiveCast.Queue.Shuffle(ActiveCast.Current?.Source);
        Tip(!canDrive ? "Ask the house owner to pass the remote"
            : !plugin.Relay.Live ? "Not connected"
            : !hasMixable ? "Add more items to shuffle"
            : "Shuffle queue");

        var ctrl = ImGui.GetIO().KeyCtrl;
        var armed = ctrl && canDrive;

        ImGui.SetCursorPos(new Vector2(l.Col2, l.YHand));
        if (Chrome.IconPill("stop", FontAwesomeIcon.Stop, l.Unit, Neon.Red,
                            disabled: !armed,
                            glow: armed ? MathF.Round(9.5f * Chrome.Scale) : 0f))
        {
            pendingSeekMs = null;
            Report(ActiveCast.StopCast());
            ActiveCast.Queue.Clear();
        }

        Tip(!canDrive ? "Ask the house owner to pass the remote"
            : ctrl ? "Clear the queue and stop" : "Hold Ctrl to clear the queue");
    }

    private void DrawTelestratorRow(RemoteLayout l, GameView.HouseLocation? location, bool isHost, Vector4 accent)
    {
        var tv = device;
        var hasTv = tv is not null && tv.Kind == ScreenPlacement.EmitterKind.Video;
        var boardCast = plugin.Cast;
        var key = hasTv ? tv!.BoardStateKey() : string.Empty;
        var canDraw = hasTv && plugin.Boards.CanDraw(tv!, isHost, boardCast);
        var mode = hasTv ? boardCast.EffectiveDrawMode(tv!) : ScreenPlacement.DrawPermission.Off;
        var hasInk = hasTv && plugin.Boards.HasStrokes(tv!);
        var reqs = hasTv && isHost ? boardCast.PendingDrawRequests(key) : Array.Empty<string>();

        ImGui.SetCursorPos(new Vector2(l.Col0, l.YDraw));
        if (canDraw || isHost)
        {
            var penColor = canDraw ? accent : Neon.Dim;
            var penLit = hasInk || (canDraw && mode != ScreenPlacement.DrawPermission.Off);
            if (Chrome.IconPill("draw", FontAwesomeIcon.Pen, l.Unit, penColor, disabled: !hasTv, lit: penLit))
            {
                if (hasTv)
                {
                    if (!canDraw && isHost)
                        boardCast.SetDrawMode(key, ScreenPlacement.DrawPermission.Editors);
                    plugin.Focus.TryFocus(tv!, location, Plugin.ClientState.TerritoryType, plugin.Game.GetCamera(), out _);
                }
            }
            Tip(!hasTv ? "Point at a TV first"
                : !canDraw ? "Draw on this TV (enables Editors Only)"
                : "Draw on this TV (Telestrator)");
        }
        else
        {
            if (Chrome.IconPill("draw-req", FontAwesomeIcon.HandPaper, l.Unit, Neon.Amber, disabled: !hasTv || !plugin.Relay.Live))
            {
                if (hasTv && !boardCast.RequestDrawAccess(key))
                    problem = "Draw request already sent — wait a moment.";
                else
                    problem = "Asked the host for drawing access.";
            }
            Tip(!hasTv ? "Point at a TV first"
                : !plugin.Relay.Live ? "Not connected"
                : "Request drawing access from the host");
        }

        ImGui.SetCursorPos(new Vector2(l.Col1, l.YDraw));
        var modeIcon = mode switch
        {
            ScreenPlacement.DrawPermission.Everyone => FontAwesomeIcon.Users,
            ScreenPlacement.DrawPermission.Editors => FontAwesomeIcon.UserEdit,
            _ => FontAwesomeIcon.Lock,
        };
        var modeColor = reqs.Count > 0 ? Neon.Amber
            : mode == ScreenPlacement.DrawPermission.Everyone ? Neon.Green
            : mode == ScreenPlacement.DrawPermission.Editors ? accent
            : Neon.Dim;
        if (Chrome.IconPill("draw-perm", modeIcon, l.Unit, modeColor, disabled: !hasTv || !isHost, lit: mode != ScreenPlacement.DrawPermission.Off || reqs.Count > 0))
        {
            if (reqs.Count > 0)
            {
                var rTag = reqs[0];
                boardCast.GrantDrawAccess(key, rTag);
                var rName = plugin.NameForTag(rTag);
                problem = $"Allowed {(string.IsNullOrWhiteSpace(rName) ? "guest" : rName)} to draw.";
            }
            else
            {
                var next = mode switch
                {
                    ScreenPlacement.DrawPermission.Off => ScreenPlacement.DrawPermission.Editors,
                    ScreenPlacement.DrawPermission.Editors => ScreenPlacement.DrawPermission.Everyone,
                    _ => ScreenPlacement.DrawPermission.Off,
                };
                boardCast.SetDrawMode(key, next);
            }
        }
        if (reqs.Count > 0)
        {
            var rName = plugin.NameForTag(reqs[0]);
            Tip($"Click to ALLOW {(string.IsNullOrWhiteSpace(rName) ? "guest" : rName)} to draw ({reqs.Count} pending)");
        }
        else
        {
            var modeLabel = mode switch
            {
                ScreenPlacement.DrawPermission.Everyone => "Everyone",
                ScreenPlacement.DrawPermission.Editors => "Editors Only",
                _ => "Off",
            };
            Tip(isHost
                ? $"Drawing access: {modeLabel} (click to cycle)"
                : $"Drawing access: {modeLabel}");
        }

        var canClearInk = hasTv && hasInk && (canDraw || isHost);
        var clearCtrl = ImGui.GetIO().KeyCtrl;
        var clearArmed = clearCtrl && canClearInk;
        ImGui.SetCursorPos(new Vector2(l.Col2, l.YDraw));
        if (Chrome.IconPill("draw-clr", FontAwesomeIcon.Eraser, l.Unit, Neon.Red,
                            disabled: !clearArmed,
                            glow: clearArmed ? MathF.Round(9.5f * Chrome.Scale) : 0f))
        {
            if (hasTv) plugin.Boards.ClearBoard(tv!, boardCast);
        }
        Tip(!hasTv ? "Point at a TV first"
            : !canDraw && !isHost ? "Drawing is locked"
            : !hasInk ? "No drawings on this TV"
            : clearCtrl ? "Clear TV drawings"
            : "Hold Ctrl to clear TV drawings");
    }

    private void DrawStatus(
        RemoteLayout l, Vector2 at, ImDrawListPtr draw,
        GameView.HouseLocation? location, int screensHere)
    {
        var said = problem
                   ?? ActiveCast.LastSendProblem
                   ?? ActiveCast.Queue.Problem
                   ?? (plugin.QueueReading ? "reading that link…" : null)
                   ?? (plugin.Deps.Busy ? "Installing media tools…" : null)
                   ?? (ActiveCast.BarrierActive ? BarrierStatusText() : null)
                   ?? (ActiveCast.State == CastSync.Phase.Loading ? "Buffering…" : null)
                   ?? (ActiveCast.State == CastSync.Phase.Waiting ? "Ready — starting…" : null)
                   ?? (device is null ? WhyNoDevice(location, screensHere) : null)
                   ?? (ActiveCast.State == CastSync.Phase.Failed
                           ? "this one would not play here" : null);

        ImGui.SetCursorPos(new Vector2(l.Pad, l.YStatus));
        if (said is not { Length: > 0 }) return;

        var fitted = Chrome.Fit(said, l.Inner);
        var ts = ImGui.CalcTextSize(fitted);
        draw.AddText(
            new Vector2(at.X + l.Pad + MathF.Max(0f, (l.Inner - ts.X) * 0.5f),
                        at.Y + l.YStatus + (l.Line - ts.Y) * 0.5f),
            Neon.U(Neon.Dim), fitted);
    }

    private static string? WhyNoDevice(GameView.HouseLocation? location, int screensHere)
        => location is null ? "not in a house"
         : screensHere == 0 ? null
         : "look at a screen";

    private void DrawBodyMenu(GameView.HouseLocation? location)
    {
        if (!ImGui.BeginPopupContextWindow("##remote-menu")) return;

        if (location is { } loc)
        {
            CollectControllableDevices(loc, controllableScratch, includeMusic: false);
            if (controllableScratch.Count > 0)
            {
                ImGui.TextDisabled("Screen / Channel");
                for (var i = 0; i < controllableScratch.Count; i++)
                {
                    var s = controllableScratch[i];
                    var ch = ScreenPlacement.NormaliseChannel(s.Channel);
                    var chTag = ch.Length > 0 ? $" · {ch}" : " · Main";
                    var isSelected = device is not null && SameControllable(s, device);
                    if (ImGui.MenuItem($"{Short(s.Name)} (Video{chTag})##dev_{i}", string.Empty, isSelected))
                        SelectDevice(s);
                }
                ImGui.Separator();
            }
        }

        if (ImGui.MenuItem("Close")) IsOpen = false;

        var locked = plugin.Config.HintLocked;
        if (ImGui.MenuItem(locked ? "Move the screen and radio buttons"
                                  : "Lock the screen and radio buttons"))
        {
            plugin.Config.HintLocked = !locked;
            plugin.Config.Save();
        }

        ImGui.EndPopup();
    }

    private void DrawSongs(GameView.HouseLocation? location, bool isHost, bool canDrive)
    {
        if (!songsOpen)
        {
            lastInputText = string.Empty;
            lastProbedUrl = string.Empty;
            linkDebounceLeft = 0.0;
            savingQueuePrompt = false;
            ClearRename();
            return;
        }

        queueScaler.PreDraw();
        var centre = ImGui.GetMainViewport().GetCenter();
        ImGui.SetNextWindowPos(centre, ImGuiCond.FirstUseEver, new Vector2(0.5f, 0.5f));
        if (focusSongsNext)
        {
            ImGui.SetNextWindowFocus();
            focusSongsNext = false;
        }

        const ImGuiWindowFlags queueFlags = ImGuiWindowFlags.NoTitleBar
            | ImGuiWindowFlags.NoCollapse
            | ImGuiWindowFlags.NoBackground
            | ImGuiWindowFlags.NoScrollbar
            | ImGuiWindowFlags.NoScrollWithMouse;

        var visible = ImGui.Begin("Queue Manager##descast-songs", ref songsOpen, queueFlags);
        if (visible)
        {
            var pos = ImGui.GetWindowPos();
            var size = ImGui.GetWindowSize();
            queueScaler.Record(size);
            Chrome.PaintShell(pos, size);

            if (Chrome.WindowHeader("Queue Manager", null, out var bodyTopY))
                CloseSongs();

            if (songsOpen)
            {
                var pad = Chrome.Pad;
                ImGui.SetCursorPos(new Vector2(pad, bodyTopY));
                var bodySize = new Vector2(
                    MathF.Max(1f, size.X - pad * 2f),
                    MathF.Max(1f, size.Y - bodyTopY - pad));

                if (ImGui.BeginChild("##queue-body", bodySize, false))
                {
                    if (location is { } locTarget)
                    {
                        CollectControllableDevices(locTarget, controllableScratch);
                        if (queueDevice is null || !locTarget.Matches(queueDevice))
                        {
                            queueDevice = null;
                            if (device is not null && locTarget.Matches(device))
                                SelectQueueDevice(device);
                            else if (controllableScratch.Count == 1)
                                SelectQueueDevice(controllableScratch[0]);
                        }

                        var currentLabel = queueDevice is null
                            ? "Select device / channel..."
                            : $"{Short(queueDevice.Name)} ({(QueuePrefix() ? "Music" : "Video")}{(queueChannel.Length > 0 ? $" · {queueChannel}" : " · Main")})";
                        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
                        if (ImGui.BeginCombo("##target-dev", currentLabel))
                        {
                            for (var i = 0; i < controllableScratch.Count; i++)
                            {
                                var s = controllableScratch[i];
                                var isMusic = IsMusicDevice(s);
                                var ch = ScreenPlacement.NormaliseChannel(s.Channel);
                                var label = $"{Short(s.Name)} ({(isMusic ? "Music" : "Video")}{(ch.Length > 0 ? $" · {ch}" : " · Main")})##pick_{i}";
                                if (ImGui.Selectable(label, queueDevice is not null && SameControllable(s, queueDevice)))
                                    SelectQueueDevice(s);
                            }
                            ImGui.EndCombo();
                        }
                        ImGui.Spacing();
                    }
                    else
                    {
                        queueDevice = null;
                    }

                    if (Chrome.NeonButton("Queue##tab-q", Neon.Accent, primary: activeTab == QueueTab.Queue))
                    {
                        activeTab = QueueTab.Queue;
                        ClearRename();
                    }

                    ImGui.SameLine();

                    var collCount = ActiveFavorites.Count;
                    var collLabel = collCount > 0 ? $"{ActiveCollectionName} ({collCount})##tab-c" : $"{ActiveCollectionName}##tab-c";
                    if (Chrome.NeonButton(collLabel, Neon.Accent, primary: activeTab == QueueTab.Collection))
                    {
                        activeTab = QueueTab.Collection;
                        ClearRename();
                    }

                    ImGui.SameLine();

                    var plCount = ActiveSavedCollections.Count;
                    var plLabel = plCount > 0 ? $"{ActivePlaylistsName} ({plCount})##tab-p" : $"{ActivePlaylistsName}##tab-p";
                    if (Chrome.NeonButton(plLabel, Neon.Accent, primary: activeTab == QueueTab.Playlists))
                    {
                        activeTab = QueueTab.Playlists;
                        ClearRename();
                    }

                    ImGui.Spacing();
                    ImGui.Separator();
                    ImGui.Spacing();

                    if (activeTab == QueueTab.Collection)
                    {
                        DrawCollection(canDrive, location);
                    }
                    else if (activeTab == QueueTab.Playlists)
                    {
                        DrawPlaylists(canDrive, location);
                    }
                    else
                    {
                        var pasteBox = ImGui.GetFrameHeight();
                        var pasteReserve = pasteBox * 2f + 12f * Chrome.Scale;
                        ImGui.SetNextItemWidth(MathF.Max(120f, ImGui.GetContentRegionAvail().X - pasteReserve));
                        var edited = ImGui.InputTextWithHint("##link", "Paste a link...", ref linkBuffer, 2048);
                        var deactivatedAfterEdit = ImGui.IsItemDeactivatedAfterEdit();
                        var enterWhileFocused = ImGui.IsItemFocused() && ImGui.IsKeyPressed(ImGuiKey.Enter);

                        ImGui.SameLine(0f, 6f * Chrome.Scale);
                        var pastedClipboard = false;
                        if (Chrome.IconPill("##paste-link", FontAwesomeIcon.Paste, pasteBox, Neon.Accent))
                        {
                            var clip = ImGui.GetClipboardText();
                            if (!string.IsNullOrWhiteSpace(clip))
                            {
                                linkBuffer = clip.Trim();
                                pastedClipboard = true;
                            }
                        }
                        if (ImGui.IsItemHovered())
                            ImGui.SetTooltip("Paste link from clipboard");

                        ImGui.SameLine(0f, 6f * Chrome.Scale);
                        if (Chrome.IconPill("##sources-help", FontAwesomeIcon.InfoCircle, pasteBox, Neon.Accent))
                            plugin.OpenSourcesHelp(SourcesHelpWindow.Tab.Casting);
                        if (ImGui.IsItemHovered())
                            ImGui.SetTooltip("What sites & links work?");

                        var trimmed = linkBuffer.Trim();
                        if (edited || pastedClipboard || !string.Equals(linkBuffer, lastInputText, StringComparison.Ordinal))
                        {
                            var jumped = pastedClipboard || Math.Abs(linkBuffer.Length - lastInputText.Length) >= 8;
                            lastInputText = linkBuffer;

                            if (trimmed.Length == 0)
                            {
                                lastProbedUrl = string.Empty;
                                linkDebounceLeft = 0.0;
                                problem = null;
                                plugin.ClearLinkPreview();
                            }
                            else if (Plugin.IsWebUrl(trimmed))
                            {
                                problem = null;
                                if (!string.Equals(trimmed, lastProbedUrl, StringComparison.Ordinal))
                                {
                                    if (jumped)
                                    {
                                        lastProbedUrl = trimmed;
                                        linkDebounceLeft = 0.0;
                                        plugin.BeginLinkPreview(trimmed, QueuePrefix());
                                    }
                                    else
                                    {
                                        linkDebounceLeft = 0.45;
                                    }
                                }
                            }
                            else
                            {
                                linkDebounceLeft = 0.0;
                            }
                        }

                        if (deactivatedAfterEdit || enterWhileFocused)
                        {
                            if (trimmed.Length > 0 && Plugin.IsWebUrl(trimmed))
                            {
                                problem = null;
                                linkDebounceLeft = 0.0;
                                if (!string.Equals(trimmed, lastProbedUrl, StringComparison.Ordinal))
                                {
                                    lastProbedUrl = trimmed;
                                    plugin.BeginLinkPreview(trimmed, QueuePrefix());
                                }
                            }
                            else if (trimmed.Length > 0)
                            {
                                problem = "That does not look like a link. Paste a YouTube or video address.";
                                plugin.ClearLinkPreview();
                            }
                        }
                        else if (linkDebounceLeft > 0.0)
                        {
                            linkDebounceLeft -= Math.Clamp(ImGui.GetIO().DeltaTime, 0f, 0.25f);
                            if (linkDebounceLeft <= 0.0 && Plugin.IsWebUrl(trimmed)
                                && !string.Equals(trimmed, lastProbedUrl, StringComparison.Ordinal))
                            {
                                lastProbedUrl = trimmed;
                                plugin.BeginLinkPreview(trimmed, QueuePrefix());
                            }
                        }

                        var preview = plugin.Preview;
                        if (preview is { Reading: true })
                        {
                            ImGui.Spacing();
                            ImGui.TextDisabled("Reading link...");
                        }
                        else if (preview is { Failure: { } failure })
                        {
                            ImGui.Spacing();
                            Ui.ErrorText(failure);
                        }
                        else if (preview is not null)
                        {
                            ImGui.Spacing();
                            DrawPreview(preview);
                        }
                        else if (problem is { Length: > 0 })
                        {
                            ImGui.Spacing();
                            Ui.ErrorText(problem);
                        }

                        ImGui.Spacing();
                        ImGui.Separator();
                        ImGui.Spacing();

                        var cannotAdd = CannotAdd(location, canDrive);
                        var ready = preview is { Reading: false, Failure: null, Count: > 0 };

                        if (Chrome.NeonButton("Add to queue", Neon.Accent, primary: false,
                                              disabled: !ready || cannotAdd is not null)
                            && preview is not null)
                        {
                            plugin.CommitLinkPreview(preview, start: false, target: string.Empty, house: 0, channel: queueChannel);
                            ClearLinkInput();
                        }

                        ImGui.SameLine();

                        var cannotCast = CannotCast(location, queueDevice);
                        var playable = ready && canDrive && cannotCast is null;

                        if (Chrome.NeonButton(preview is { Count: > 1 } ? "Play the whole list" : "Play it now",
                                              Neon.Green, primary: true, disabled: !playable)
                            && preview is not null && queueDevice is not null && location is { } here)
                        {
                            plugin.CommitLinkPreview(preview, start: true, target: queueDevice.Name, house: here.Id, channel: queueChannel);
                            ClearLinkInput();
                        }
                        if (!playable && Hovered())
                        {
                            var whyPlay = queueDevice is { Powered: false }
                                ? "Device is off"
                                : (!canDrive ? "Ask the house owner to pass the remote" : cannotCast);
                            if (whyPlay is { Length: > 0 }) ImGui.SetTooltip(whyPlay);
                        }

                        if (ready && preview is not null)
                        {
                            ImGui.SameLine();
                            if (preview.Items.Count == 1)
                            {
                                var pItem = preview.Items[0];
                                var starred = IsFavorited(pItem.Source);
                                if (Chrome.IconPill("##fav-preview", FontAwesomeIcon.Star, ImGui.GetFrameHeight(),
                                                    starred ? Neon.Amber : Neon.Dim, lit: starred))
                                    ToggleFavorite(pItem.Source, pItem.Title.Length > 0 ? pItem.Title : preview.Heading);
                                if (ImGui.IsItemHovered())
                                    ImGui.SetTooltip(starred ? $"Remove from {ActiveCollectionName}" : $"Save to {ActiveCollectionName}");
                            }
                            else
                            {
                                if (Chrome.IconPill("##save-preview-col", FontAwesomeIcon.Bookmark, ImGui.GetFrameHeight(), Neon.Accent))
                                {
                                    var name = preview.Heading.Length > 0 ? preview.Heading : ActiveSavedDefaultName;
                                    SaveItemsAsCollection(name, preview.Items);
                                    problem = $"Saved \"{name}\" to {ActivePlaylistsName}.";
                                }
                                if (ImGui.IsItemHovered())
                                    ImGui.SetTooltip($"Save playlist to {ActivePlaylistsName}");
                            }
                        }

                        if ((cannotAdd ?? (canDrive ? cannotCast : null)) is { } why)
                        {
                            ImGui.SameLine();
                            ImGui.TextDisabled(why);
                        }

                        ImGui.Spacing();
                        DrawQueue(isHost, canDrive, location);
                    }
                }
                ImGui.EndChild();
            }
        }
        ImGui.End();

        void ClearLinkInput()
        {
            linkBuffer = string.Empty;
            lastInputText = string.Empty;
            lastProbedUrl = string.Empty;
            linkDebounceLeft = 0.0;
            problem = null;
            plugin.ClearLinkPreview();
        }

        void CloseSongs()
        {
            ClearLinkInput();
            savingQueuePrompt = false;
            ClearRename();
            songsOpen = false;
        }
    }

    private bool QueuePrefix() => PrefixFor(queueDevice);

    private List<SavedMedia> ActiveFavorites => QueuePrefix() ? plugin.Config.FavoriteMusic : plugin.Config.FavoriteVideos;
    private List<SavedCollection> ActiveSavedCollections => QueuePrefix() ? plugin.Config.SavedPlaylists : plugin.Config.SavedQueues;
    private string ActiveCollectionName => QueuePrefix() ? "Music Collection" : "Video Collection";
    private string ActivePlaylistsName => QueuePrefix() ? "Music Playlists" : "Video Playlists";
    private string ActiveSaveButtonLabel => "Save Playlist";
    private string ActiveSavedDefaultName => "Saved Playlist";

    private static bool PrefixFor(ScreenPlacement? target) => target is not null && IsMusicDevice(target);

    private static void DrawPreview(Plugin.LinkPreview preview)
    {
        if (preview.Heading.Length > 0) ImGui.TextWrapped(preview.Heading);
        ImGui.TextDisabled(preview.Summary);

        if (preview.Count > CastQueue.MaxItems)
            Ui.ErrorText($"Only the first {CastQueue.MaxItems} will fit in the room's list.");

        if (preview.Rows.Count <= 1) return;

        var rows = Math.Min(preview.Rows.Count, 8);
        ImGui.BeginChild("##preview-rows",
                         new Vector2(0f, rows * ImGui.GetTextLineHeightWithSpacing() + 4f * Chrome.Scale),
                         false);

        foreach (var row in preview.Rows) ImGui.TextUnformatted(row);

        ImGui.EndChild();
    }

    private void DrawQueue(bool isHost, bool canDrive, GameView.HouseLocation? location)
    {
        var queue = QueueCast.Queue;
        var count = queue.Items.Count;

        var toggleLine = MathF.Max(20f * Chrome.TextScale, ImGui.GetTextLineHeight());
        var labelOffY = (toggleLine - ImGui.GetTextLineHeight()) * 0.5f;
        var toggleY = ImGui.GetCursorPosY();

        var bucket = queue.Bucket;
        if (!isHost) ImGui.BeginDisabled();
        if (Chrome.Toggle("##bucket", ref bucket)) queue.SetBucket(bucket);
        if (!isHost) ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(isHost
                ? "Everybody in the room gets this window, and can take their own items back "
                  + "out.\nPlay, skip and reordering stay with whoever is holding the remote."
                : "Only the room owner or an editor can change who may add.");
        ImGui.SameLine(0f, 8f * Chrome.Scale);
        ImGui.SetCursorPosY(toggleY + labelOffY);
        if (isHost) ImGui.TextUnformatted("Let everyone add");
        else ImGui.TextDisabled("Let everyone add");

        var autoplay = queue.Autoplay;
        ImGui.SameLine(0f, 18f * Chrome.Scale);
        ImGui.SetCursorPosY(toggleY);
        if (!isHost) ImGui.BeginDisabled();
        if (Chrome.Toggle("##autoplay", ref autoplay)) queue.SetAutoplay(autoplay);
        if (!isHost) ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(isHost
                ? "Continuously run this queue against UTC time, even when entering an empty room."
                : "Only the room owner or an editor can change Autoplay.");
        ImGui.SameLine(0f, 8f * Chrome.Scale);
        ImGui.SetCursorPosY(toggleY + labelOffY);
        if (isHost) ImGui.TextUnformatted("Autoplay (UTC)");
        else ImGui.TextDisabled("Autoplay (UTC)");

        ImGui.SetCursorPosY(toggleY + toggleLine + 6f * Chrome.Scale);

        var cast = QueueCast.Current;
        var playing = cast is null ? -1 : queue.IndexOf(cast.Source);

        if (count == 0)
        {
            if (cast is not null)
            {
                var playingFav = IsFavorited(cast.Source);
                if (Chrome.NeonButton(playingFav ? "Saved to Collection" : "Save Current",
                                      playingFav ? Neon.Amber : Neon.Accent, primary: playingFav))
                    ToggleFavorite(cast.Source, CollectionTitleFor(cast.Source));
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(playingFav ? $"Remove current {(QueuePrefix() ? "track" : "video")} from {ActiveCollectionName}" : $"Save current {(QueuePrefix() ? "track" : "video")} to {ActiveCollectionName}");
                ImGui.Spacing();
            }
            ImGui.TextDisabled("Nothing queued.");
            return;
        }

        if (headingFor != playing || headingOf != count)
        {
            headingFor = playing;
            headingOf = count;
            heading = playing >= 0
                ? $"Up next — {playing + 1} of {count}"
                : $"{Ui.Count(count, "item")} queued";
        }

        var headY = ImGui.GetCursorPosY();
        var btnH = ImGui.GetFrameHeight();
        ImGui.SetCursorPosY(headY + MathF.Max(0f, (btnH - ImGui.GetTextLineHeight()) * 0.5f));
        ImGui.TextDisabled(heading);
        ImGui.SameLine(0f, 12f * Chrome.Scale);
        ImGui.SetCursorPosY(headY);
        if (Chrome.NeonButton(ActiveSaveButtonLabel, Neon.Accent, primary: false))
        {
            savingQueuePrompt = true;
            var seed = queue.Items[0].Title.Length > 0
                ? queue.Items[0].Title
                : (QueuePrefix() ? "FC Playlist" : "Watch Party");
            saveQueueName = seed.Length <= 32 ? seed : seed[..32];
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip($"Save this {(QueuePrefix() ? "playlist" : "queue")} locally in {ActivePlaylistsName} (also adds items to {ActiveCollectionName})");

        var hasMixable = playing >= 0 ? (count >= 3 || playing > 0) : count >= 2;
        var canShuffle = canDrive && plugin.Relay.Live && hasMixable;
        ImGui.SameLine(0f, 6f * Chrome.Scale);
        ImGui.SetCursorPosY(headY);
        if (Chrome.NeonButton("Shuffle##q-shuf", Neon.Accent, primary: false, disabled: !canShuffle))
            queue.Shuffle(cast?.Source);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(!canDrive ? "Ask the house owner to pass the remote to shuffle"
                : !plugin.Relay.Live ? "Not connected"
                : !hasMixable ? "Add more items to shuffle"
                : "Shuffle upcoming items in the queue (keeps the playing item first)");

        if (savingQueuePrompt)
        {
            ImGui.Spacing();
            ImGui.SetNextItemWidth(220f * Chrome.Scale);
            var saveEnter = ImGui.InputTextWithHint(
                "##saveq-name", QueuePrefix() ? "Playlist name" : "Collection name", ref saveQueueName, 48,
                ImGuiInputTextFlags.EnterReturnsTrue);
            ImGui.SameLine();
            if ((Chrome.NeonButton("Save##do-saveq", Neon.Green, primary: true) || saveEnter) && count > 0)
            {
                var name = saveQueueName.Trim();
                if (name.Length == 0) name = ActiveSavedDefaultName;
                SaveQueueItemsAsCollection(name, queue.Items);
                savingQueuePrompt = false;
            }
            ImGui.SameLine();
            if (Chrome.NeonButton("Cancel##cancel-saveq", Neon.Dim, primary: false))
                savingQueuePrompt = false;
        }

        ImGui.Spacing();

        var cannotCastRow = CannotCast(location, queueDevice);
        var showPlayRow = canDrive && queueDevice is not null && location is not null;
        var canPlayRow = showPlayRow && cannotCastRow is null;

        var listH = MathF.Max(110f * Chrome.Scale, ImGui.GetContentRegionAvail().Y);
        ImGui.BeginChild("##queue-rows", new Vector2(0f, listH), false);

        var rowBtn = MathF.Round(24f * Chrome.Scale);
        var btnGap = MathF.Round(4f * Chrome.Scale);
        var rowPadX = MathF.Round(6f * Chrome.Scale);
        var rowGap = MathF.Round(4f * Chrome.Scale);

        var playIdx = -1;
        var remove = -1;
        var moveFrom = -1;
        var moveBy = 0;

        for (var i = 0; i < count; i++)
        {
            var item = queue.Items[i];
            var isPlayingRow = i == playing;

            ImGui.PushID(i);

            BeginStyledRow(rowBtn, isPlayingRow, out var rowMin, out var rowMax, out var rowW, out var cx, out var cy, out var textY);

            if (showPlayRow)
            {
                ImGui.SetCursorScreenPos(new Vector2(cx, cy));
                if (Chrome.IconPill("play", FontAwesomeIcon.Play, rowBtn, Neon.Green,
                                    disabled: !canPlayRow, lit: isPlayingRow && canPlayRow, subtle: !isPlayingRow)
                    && canPlayRow)
                    playIdx = i;
                Tip(cannotCastRow ?? "Play now");
                cx += rowBtn + btnGap;
            }

            if (canDrive)
            {
                ImGui.SetCursorScreenPos(new Vector2(cx, cy));
                if (Chrome.IconPill("up", FontAwesomeIcon.ChevronUp, rowBtn, Neon.Dim, disabled: i == 0, subtle: true))
                {
                    moveFrom = i;
                    moveBy = -1;
                }
                Tip("Move up");
                cx += rowBtn + btnGap;

                ImGui.SetCursorScreenPos(new Vector2(cx, cy));
                if (Chrome.IconPill("dn", FontAwesomeIcon.ChevronDown, rowBtn, Neon.Dim, disabled: i == count - 1, subtle: true))
                {
                    moveFrom = i;
                    moveBy = +1;
                }
                Tip("Move down");
                cx += rowBtn + btnGap;
            }

            var fav = IsFavorited(item.Source);
            ImGui.SetCursorScreenPos(new Vector2(cx, cy));
            if (Chrome.IconPill("fav", FontAwesomeIcon.Star, rowBtn, fav ? Neon.Amber : Neon.Dim, lit: fav, subtle: !fav))
                ToggleFavorite(item.Source, item.Title.Length > 0 ? item.Title : item.Label);
            Tip(fav ? $"Remove from {ActiveCollectionName}" : $"Save to {ActiveCollectionName}");
            cx += rowBtn + btnGap;

            var mine = item.By.Length > 0 && item.By == plugin.Relay.Tag;
            if (canDrive || mine)
            {
                ImGui.SetCursorScreenPos(new Vector2(cx, cy));
                if (Chrome.IconPill("rm", FontAwesomeIcon.Times, rowBtn, Neon.Red, subtle: true))
                    remove = i;
                Tip("Remove from queue");
                cx += rowBtn + btnGap;
            }

            cx += MathF.Round(4f * Chrome.Scale);

            var who = mine ? "you" : plugin.NameForTag(item.By);
            var rightReserve = 0f;
            if (isPlayingRow)
                rightReserve += ImGui.CalcTextSize(" (on now)").X;
            if (who.Length > 0)
                rightReserve += ImGui.CalcTextSize(" —").X + 4f * Chrome.Scale + ImGui.CalcTextSize(who).X;

            var availTextW = MathF.Max(40f * Chrome.Scale, rowMax.X - rowPadX - cx - rightReserve);
            var shownTitle = Chrome.Fit(item.Label, availTextW);
            ImGui.SetCursorScreenPos(new Vector2(cx, textY));
            ImGui.TextUnformatted(shownTitle);
            if (ImGui.IsItemHovered() && !string.Equals(shownTitle, item.Label, StringComparison.Ordinal))
                ImGui.SetTooltip(item.Label);

            cx += ImGui.CalcTextSize(shownTitle).X;
            if (isPlayingRow)
            {
                ImGui.SetCursorScreenPos(new Vector2(cx, textY));
                ImGui.TextColored(Neon.Green, " (on now)");
                cx += ImGui.CalcTextSize(" (on now)").X;
            }

            if (who.Length > 0)
            {
                ImGui.SetCursorScreenPos(new Vector2(cx, textY));
                ImGui.TextDisabled(" —");
                cx += ImGui.CalcTextSize(" —").X + 4f * Chrome.Scale;
                ImGui.SetCursorScreenPos(new Vector2(cx, textY));
                ImGui.TextDisabled(who);
            }

            EndStyledRow(rowMin, rowMax, rowW, rowGap);
            ImGui.PopID();
        }

        ImGui.EndChild();

        if (moveFrom >= 0) queue.Move(moveFrom, moveBy);
        if (remove >= 0) queue.RemoveAt(remove);
        if (playIdx >= 0 && queueDevice is not null && location is { } here)
            Report(QueueCast.Cast(queue.Items[playIdx].Source, queueDevice.Name, here.Id));
    }

    private void DrawCollection(bool canDrive, GameView.HouseLocation? location)
    {
        var favs = ActiveFavorites;
        var isMusic = QueuePrefix();
        var cannotAdd = CannotAdd(location, canDrive);
        var canAdd = cannotAdd is null;
        var cannotCastFav = CannotCast(location, queueDevice);
        var showPlay = canDrive && queueDevice is not null && location is not null;
        var canPlay = showPlay && cannotCastFav is null;

        var rowBtn = MathF.Round(24f * Chrome.Scale);
        var btnGap = MathF.Round(4f * Chrome.Scale);
        var rowPadX = MathF.Round(6f * Chrome.Scale);
        var rowPadY = MathF.Round(4f * Chrome.Scale);
        var rowGap = MathF.Round(4f * Chrome.Scale);

        Chrome.SectionLabel(ActiveCollectionName);
        if (favs.Count == 0)
        {
            ImGui.TextDisabled($"Star any {(isMusic ? "track" : "video")} or save a playlist to collect items here.");
            return;
        }

        var listH = MathF.Max(110f * Chrome.Scale, ImGui.GetContentRegionAvail().Y);
        ImGui.BeginChild("##fav-rows", new Vector2(0f, listH), false);

        var removeFav = -1;
        var playFav = -1;
        var queueFav = -1;

        for (var i = 0; i < favs.Count; i++)
        {
            var fav = favs[i];
            ImGui.PushID(i);

            BeginStyledRow(rowBtn, active: false, out var rowMin, out var rowMax, out var rowW, out var cx, out var cy, out var textY);

            if (showPlay)
            {
                ImGui.SetCursorScreenPos(new Vector2(cx, cy));
                if (Chrome.IconPill("play", FontAwesomeIcon.Play, rowBtn, Neon.Green, disabled: !canPlay, subtle: true)
                    && canPlay)
                    playFav = i;
                Tip(cannotCastFav ?? "Play now (adds to #1 in queue)");
                cx += rowBtn + btnGap;
            }

            if (canAdd)
            {
                ImGui.SetCursorScreenPos(new Vector2(cx, cy));
                if (Chrome.IconPill("add", FontAwesomeIcon.Plus, rowBtn, Neon.Accent, subtle: true))
                    queueFav = i;
                Tip("Add to queue");
                cx += rowBtn + btnGap;
            }

            if (i == renamingFavIndex)
            {
                DrawInlineRenameRow("##rename-fav", rowBtn, btnGap, rowPadX, rowMax, cx, cy,
                                    out var committed, out var cancelled);
                if (committed)
                {
                    var nextName = renameBuffer.Trim();
                    if (nextName.Length > 0)
                    {
                        fav.Title = nextName;
                        plugin.Config.Save();
                    }
                    ClearRename();
                }
                else if (cancelled)
                {
                    ClearRename();
                }
            }
            else
            {
                ImGui.SetCursorScreenPos(new Vector2(cx, cy));
                if (Chrome.IconPill("ren", FontAwesomeIcon.Pen, rowBtn, Neon.Dim, subtle: true))
                {
                    renamingFavIndex = i;
                    renamingSqIndex = -1;
                    renameBuffer = fav.Title.Length > 0 ? fav.Title : Short(CollectionKey(fav.Source));
                    focusRenameNext = true;
                }
                Tip("Rename");
                cx += rowBtn + btnGap;

                ImGui.SetCursorScreenPos(new Vector2(cx, cy));
                if (Chrome.IconPill("rm", FontAwesomeIcon.Times, rowBtn, Neon.Red, subtle: true))
                    removeFav = i;
                Tip("Remove from collection");
                cx += rowBtn + btnGap + MathF.Round(4f * Chrome.Scale);

                var label = fav.Title.Length > 0 ? fav.Title : Short(CollectionKey(fav.Source));
                var availW = MathF.Max(40f * Chrome.Scale, rowMax.X - rowPadX - cx);
                var shown = Chrome.Fit(label, availW);
                ImGui.SetCursorScreenPos(new Vector2(cx, textY));
                ImGui.TextUnformatted(shown);
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(CollectionKey(fav.Source));
            }

            EndStyledRow(rowMin, rowMax, rowW, rowGap);
            ImGui.PopID();
        }

        ImGui.EndChild();

        if (removeFav >= 0 && removeFav < favs.Count)
        {
            ClearRename();
            favs.RemoveAt(removeFav);
            plugin.Config.Save();
        }
        if (queueFav >= 0 && queueFav < favs.Count)
        {
            var f = favs[queueFav];
            var retargeted = RetargetSource(f.Source);
            if (retargeted.Length > 0)
                QueueCast.Queue.Add(new[] { new QueueItem { Source = retargeted, Title = f.Title, DurationSeconds = f.DurationSeconds } });
        }
        if (playFav >= 0 && playFav < favs.Count && queueDevice is not null && location is { } hereFav)
        {
            var f = favs[playFav];
            var retargeted = RetargetSource(f.Source);
            if (retargeted.Length > 0)
            {
                QueueCast.Queue.InsertFirst(new QueueItem { Source = retargeted, Title = f.Title, DurationSeconds = f.DurationSeconds });
                Report(QueueCast.Cast(retargeted, queueDevice.Name, hereFav.Id));
            }
        }
    }

    private void DrawPlaylists(bool canDrive, GameView.HouseLocation? location)
    {
        var savedQueues = ActiveSavedCollections;
        var isMusic = QueuePrefix();
        var cannotAdd = CannotAdd(location, canDrive);
        var canAdd = cannotAdd is null;
        var cannotCastSq = CannotCast(location, queueDevice);
        var showPlay = canDrive && queueDevice is not null && location is not null;
        var canPlay = showPlay && cannotCastSq is null;

        var rowBtn = MathF.Round(24f * Chrome.Scale);
        var btnGap = MathF.Round(4f * Chrome.Scale);
        var rowPadX = MathF.Round(6f * Chrome.Scale);
        var rowPadY = MathF.Round(4f * Chrome.Scale);
        var rowGap = MathF.Round(4f * Chrome.Scale);

        Chrome.SectionLabel(ActivePlaylistsName);
        if (savedQueues.Count == 0)
        {
            ImGui.TextDisabled("Use Save Playlist on the Queue tab or bookmark a pasted playlist to save one here.");
            return;
        }

        var sqH = MathF.Max(110f * Chrome.Scale, ImGui.GetContentRegionAvail().Y);
        ImGui.BeginChild("##sq-rows", new Vector2(0f, sqH), false);

        var removeSq = -1;
        var playSq = -1;
        var appendSq = -1;

        for (var i = 0; i < savedQueues.Count; i++)
        {
            var sq = savedQueues[i];
            ImGui.PushID(i);

            BeginStyledRow(rowBtn, active: false, out var rowMin, out var rowMax, out var rowW, out var cx, out var cy, out var textY);

            if (showPlay && sq.Items.Count > 0)
            {
                ImGui.SetCursorScreenPos(new Vector2(cx, cy));
                if (Chrome.IconPill("play", FontAwesomeIcon.Play, rowBtn, Neon.Green, disabled: !canPlay, subtle: true)
                    && canPlay)
                    playSq = i;
                Tip(cannotCastSq ?? "Replace queue and start from the top");
                cx += rowBtn + btnGap;
            }

            if (canAdd && sq.Items.Count > 0)
            {
                ImGui.SetCursorScreenPos(new Vector2(cx, cy));
                if (Chrome.IconPill("add", FontAwesomeIcon.Plus, rowBtn, Neon.Accent, subtle: true))
                    appendSq = i;
                Tip("Append all to current room queue");
                cx += rowBtn + btnGap;
            }

            if (i == renamingSqIndex)
            {
                DrawInlineRenameRow("##rename-sq", rowBtn, btnGap, rowPadX, rowMax, cx, cy,
                                    out var committed, out var cancelled);
                if (committed)
                {
                    var nextName = renameBuffer.Trim();
                    if (nextName.Length > 0)
                    {
                        sq.Name = nextName;
                        plugin.Config.Save();
                    }
                    ClearRename();
                }
                else if (cancelled)
                {
                    ClearRename();
                }
            }
            else
            {
                ImGui.SetCursorScreenPos(new Vector2(cx, cy));
                if (Chrome.IconPill("ren", FontAwesomeIcon.Pen, rowBtn, Neon.Dim, subtle: true))
                {
                    renamingSqIndex = i;
                    renamingFavIndex = -1;
                    renameBuffer = sq.Name.Length > 0 ? sq.Name : ActiveSavedDefaultName;
                    focusRenameNext = true;
                }
                Tip("Rename");
                cx += rowBtn + btnGap;

                ImGui.SetCursorScreenPos(new Vector2(cx, cy));
                if (Chrome.IconPill("rm", FontAwesomeIcon.Times, rowBtn, Neon.Red, subtle: true))
                    removeSq = i;
                Tip(isMusic ? "Delete saved music playlist" : "Delete saved video playlist");
                cx += rowBtn + btnGap + MathF.Round(4f * Chrome.Scale);

                var qName = sq.Name.Length > 0 ? sq.Name : ActiveSavedDefaultName;
                var countTag = $"({Ui.Count(sq.Items.Count, "item")})";
                var countW = ImGui.CalcTextSize(countTag).X + 6f * Chrome.Scale;
                var availW = MathF.Max(40f * Chrome.Scale, rowMax.X - rowPadX - cx - countW);
                var shown = Chrome.Fit(qName, availW);

                ImGui.SetCursorScreenPos(new Vector2(cx, textY));
                ImGui.TextUnformatted(shown);
                if (ImGui.IsItemHovered() && sq.Items.Count > 0)
                {
                    ImGui.BeginTooltip();
                    var tooltipShown = Math.Min(sq.Items.Count, 8);
                    for (var j = 0; j < tooltipShown; j++)
                    {
                        var t = sq.Items[j].Title;
                        ImGui.TextUnformatted($"{j + 1}. {(t.Length > 0 ? t : CollectionKey(sq.Items[j].Source))}");
                    }
                    if (sq.Items.Count > tooltipShown)
                        ImGui.TextDisabled($"...and {sq.Items.Count - tooltipShown} more");
                    ImGui.EndTooltip();
                }

                cx += ImGui.CalcTextSize(shown).X + 6f * Chrome.Scale;
                ImGui.SetCursorScreenPos(new Vector2(cx, textY));
                ImGui.TextDisabled(countTag);
            }

            EndStyledRow(rowMin, rowMax, rowW, rowGap);
            ImGui.PopID();
        }

        ImGui.EndChild();

        if (removeSq >= 0 && removeSq < savedQueues.Count)
        {
            ClearRename();
            savedQueues.RemoveAt(removeSq);
            plugin.Config.Save();
        }
        if (appendSq >= 0 && appendSq < savedQueues.Count)
        {
            var list = BuildQueueItems(savedQueues[appendSq].Items);
            if (list.Count > 0)
                QueueCast.Queue.Add(list);
        }
        if (playSq >= 0 && playSq < savedQueues.Count && queueDevice is not null && location is { } hereSq)
        {
            var list = BuildQueueItems(savedQueues[playSq].Items);
            if (list.Count > 0)
                plugin.ApplyQueueListing(list, list[0].Source, queueDevice.Name, hereSq.Id, start: true, channel: queueChannel);
        }
    }

    private static void BeginStyledRow(
        float rowBtn, bool active,
        out Vector2 rowMin, out Vector2 rowMax, out float rowW,
        out float cx, out float cy, out float textY)
    {
        var padX = MathF.Round(6f * Chrome.Scale);
        var padY = MathF.Round(4f * Chrome.Scale);
        var rowH = rowBtn + padY * 2f;

        rowMin = ImGui.GetCursorScreenPos();
        rowW = MathF.Max(1f, ImGui.GetContentRegionAvail().X);
        rowMax = new Vector2(rowMin.X + rowW, rowMin.Y + rowH);

        var draw = ImGui.GetWindowDrawList();
        var rounding = 6f * Chrome.Scale;
        draw.AddRectFilled(rowMin, rowMax, Neon.U(active ? Neon.Well : Neon.Panel), rounding);
        draw.AddRect(rowMin, rowMax, Neon.U(active ? Neon.Green with { W = 0.65f } : Neon.Edge),
                     rounding, ImDrawFlags.None, MathF.Max(1f, Chrome.Scale));

        cx = rowMin.X + padX;
        cy = rowMin.Y + padY;
        textY = rowMin.Y + (rowH - ImGui.GetTextLineHeight()) * 0.5f;
    }

    private void DrawInlineRenameRow(
        string inputId, float rowBtn, float btnGap, float rowPadX,
        Vector2 rowMax, float cx, float cy, out bool committed, out bool cancelled)
    {
        var rightBtns = rowBtn * 2f + btnGap;
        var inputW = MathF.Max(60f * Chrome.Scale, rowMax.X - rowPadX - cx - rightBtns - btnGap);
        var framePadY = MathF.Max(1f, (rowBtn - ImGui.GetTextLineHeight()) * 0.5f);

        ImGui.SetCursorScreenPos(new Vector2(cx, cy));
        ImGui.SetNextItemWidth(inputW);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(6f * Chrome.Scale, framePadY));
        if (focusRenameNext)
        {
            ImGui.SetKeyboardFocusHere();
            focusRenameNext = false;
        }
        var enter = ImGui.InputText(inputId, ref renameBuffer, 80,
            ImGuiInputTextFlags.EnterReturnsTrue | ImGuiInputTextFlags.AutoSelectAll);
        var esc = ImGui.IsItemFocused() && ImGui.IsKeyPressed(ImGuiKey.Escape);
        ImGui.PopStyleVar();

        var saveX = cx + inputW + btnGap;
        ImGui.SetCursorScreenPos(new Vector2(saveX, cy));
        var checkHit = Chrome.IconPill("ok", FontAwesomeIcon.Check, rowBtn, Neon.Green);
        Tip("Save name");

        ImGui.SetCursorScreenPos(new Vector2(saveX + rowBtn + btnGap, cy));
        var cancelHit = Chrome.IconPill("no", FontAwesomeIcon.Times, rowBtn, Neon.Dim, subtle: true);
        Tip("Cancel rename");

        committed = enter || checkHit;
        cancelled = esc || cancelHit;
    }

    private static void EndStyledRow(Vector2 rowMin, Vector2 rowMax, float rowW, float rowGap)
    {
        ImGui.SetCursorScreenPos(new Vector2(rowMin.X, rowMax.Y));
        ImGui.Dummy(new Vector2(rowW, rowGap));
    }

    private List<QueueItem> BuildQueueItems(List<SavedMedia> saved)
    {
        var list = new List<QueueItem>(saved.Count);
        foreach (var m in saved)
        {
            var src = RetargetSource(m.Source);
            if (src.Length == 0) continue;
            list.Add(new QueueItem { Source = src, Title = m.Title, DurationSeconds = m.DurationSeconds });
        }
        return list;
    }

    private string RetargetSource(string source)
    {
        var page = CollectionKey(source);
        if (page.Length == 0) return string.Empty;
        return (QueuePrefix() ? Plugin.MusicPrefix : Plugin.VideoPrefix) + page;
    }

    private static string CollectionKey(string source)
    {
        var url = Plugin.MediaPageUrl(source);
        return url.Length > 0 ? url : source.Trim();
    }

    private string CollectionTitleFor(string source)
    {
        foreach (var q in QueueCast.Queue.Items)
        {
            if (string.Equals(CollectionKey(q.Source), CollectionKey(source), StringComparison.OrdinalIgnoreCase)
                && q.Title.Length > 0)
                return q.Title;
        }
        return Short(CollectionKey(source));
    }

    private bool IsFavorited(string source)
    {
        var key = CollectionKey(source);
        if (key.Length == 0) return false;
        var favs = ActiveFavorites;
        for (var i = 0; i < favs.Count; i++)
        {
            if (string.Equals(CollectionKey(favs[i].Source), key, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private void ToggleFavorite(string source, string title)
    {
        var key = CollectionKey(source);
        if (key.Length == 0) return;

        var favs = ActiveFavorites;
        for (var i = 0; i < favs.Count; i++)
        {
            if (string.Equals(CollectionKey(favs[i].Source), key, StringComparison.OrdinalIgnoreCase))
            {
                favs.RemoveAt(i);
                plugin.Config.Save();
                return;
            }
        }

        while (favs.Count >= MaxCollectionItems) favs.RemoveAt(0);
        var durSecs = 0;
        foreach (var q in QueueCast.Queue.Items)
        {
            if (string.Equals(CollectionKey(q.Source), key, StringComparison.OrdinalIgnoreCase))
            {
                durSecs = q.DurationSeconds;
                break;
            }
        }
        favs.Add(new SavedMedia
        {
            Source = source,
            Title = string.IsNullOrWhiteSpace(title) ? Short(key) : title.Trim(),
            DurationSeconds = durSecs,
        });
        plugin.Config.Save();
    }

    private static void EnsureInCollection(SavedMedia item, List<SavedMedia> favs)
    {
        var key = CollectionKey(item.Source);
        if (key.Length == 0) return;

        for (var i = 0; i < favs.Count; i++)
        {
            if (string.Equals(CollectionKey(favs[i].Source), key, StringComparison.OrdinalIgnoreCase))
                return;
        }

        while (favs.Count >= MaxCollectionItems) favs.RemoveAt(0);
        favs.Add(new SavedMedia
        {
            Source = item.Source,
            Title = string.IsNullOrWhiteSpace(item.Title) ? Short(key) : item.Title.Trim(),
            DurationSeconds = item.DurationSeconds,
        });
    }

    private void SaveItemsAsCollection(string name, List<QueueItem> items)
    {
        var list = new List<SavedMedia>(items.Count);
        foreach (var item in items)
        {
            if (item.Source.Length == 0) continue;
            list.Add(new SavedMedia
            {
                Source = item.Source,
                Title = item.Title.Length > 0 ? item.Title : item.Label,
                DurationSeconds = item.DurationSeconds,
            });
        }
        SaveCollectionList(name, list);
    }

    private void SaveQueueItemsAsCollection(string name, IReadOnlyList<QueueItem> items)
    {
        var list = new List<SavedMedia>(items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item.Source.Length == 0) continue;
            list.Add(new SavedMedia
            {
                Source = item.Source,
                Title = item.Title.Length > 0 ? item.Title : item.Label,
                DurationSeconds = item.DurationSeconds,
            });
        }
        SaveCollectionList(name, list);
    }

    private void SaveCollectionList(string name, List<SavedMedia> list)
    {
        if (list.Count == 0) return;
        var savedQueues = ActiveSavedCollections;
        for (var i = savedQueues.Count - 1; i >= 0; i--)
        {
            if (string.Equals(savedQueues[i].Name, name, StringComparison.OrdinalIgnoreCase))
                savedQueues.RemoveAt(i);
        }
        while (savedQueues.Count >= 50) savedQueues.RemoveAt(0);
        savedQueues.Add(new SavedCollection { Name = name, Items = list });

        var favs = ActiveFavorites;
        for (var i = 0; i < list.Count; i++)
            EnsureInCollection(list[i], favs);

        plugin.Config.Save();
    }

    private string barrierStatus = string.Empty;
    private int cachedBarrierReady = -1;
    private int cachedBarrierTotal = -1;

    private string BarrierStatusText()
    {
        var ready = ActiveCast.BarrierReadyCount;
        var total = ActiveCast.BarrierTotalCount;
        if (ready != cachedBarrierReady || total != cachedBarrierTotal)
        {
            cachedBarrierReady = ready;
            cachedBarrierTotal = total;
            barrierStatus = total > 0
                ? $"Waiting on room ({ready}/{total})…"
                : "Preparing room…";
        }

        return barrierStatus;
    }

    private string heading = string.Empty;

    private string clock = "IDLE";

    private bool clockIdle = true;
    private long clockOf = -1;
    private long clockTotal = -1;

    private string volText = "--";
    private int cachedVolPercent = int.MinValue;

    private int headingFor = int.MinValue;
    private int headingOf = -1;

    private static void Tip(string text)
    {
        if (text.Length == 0) return;
        if (Hovered()) ImGui.SetTooltip(text);
    }

    private static string Short(string name)
        => name.Length <= 28 ? name : name[..27] + "…";

    private string? CannotOpenQueue(GameView.HouseLocation? location)
    {
        if (location is null) return "(only inside a house)";
        if (plugin.RelayRoomForHere.Length == 0) return "(share this room first)";
        if (!plugin.Relay.Live) return "(not connected)";
        return null;
    }

    private string? CannotAdd(GameView.HouseLocation? location, bool canDrive)
    {
        if (CannotOpenQueue(location) is { } openErr) return openErr;
        if (!canDrive && !QueueCast.Queue.Bucket) return "Only editors can add right now";
        return null;
    }

    private string? CannotCast(GameView.HouseLocation? location, ScreenPlacement? target)
    {
        if (location is null) return "(only inside a house)";

        if (plugin.RelayRoomForHere.Length == 0) return "(share this room first)";

        if (!plugin.Relay.Live) return "(not connected)";
        if (target is null) return "(select a device first)";
        if (!target.Powered) return "Device is off";
        return null;
    }

    private void Want(long posMs, long totalMs)
    {
        var top = totalMs > 0 ? totalMs : long.MaxValue;
        pendingSeekMs = Math.Clamp(posMs, 0, top);
        scrubMs = pendingSeekMs.Value;
        settleLeft = SettleSeconds;
    }

    private void Flush(bool force)
    {
        if (pendingSeekMs is not { } want) return;

        if (!force)
        {

            if (dragging) { settleLeft = SettleSeconds; return; }

            settleLeft -= Math.Clamp(ImGui.GetIO().DeltaTime, 0f, 0.25f);
            if (settleLeft > 0.0) return;
        }

        pendingSeekMs = null;
        Report(ActiveCast.SeekCast(want));
    }

    private long TotalMs(CastState cast)
    {
        if (cast.TotalMs > 0) return cast.TotalMs;

        var length = plugin.PlayerFor(cast.Source)?.LengthSeconds ?? 0.0;
        return length > 0.0 ? (long)(length * 1000.0) : 0;
    }

    private static bool Hovered() => ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);

    private void Report(string refused) => problem = refused.Length > 0 ? refused : null;

    private static string Clock(long ms)
    {
        var t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return t.TotalHours >= 1.0
            ? string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}:{2:00}",
                            (int)t.TotalHours, t.Minutes, t.Seconds)
            : string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}", t.Minutes, t.Seconds);
    }
}
