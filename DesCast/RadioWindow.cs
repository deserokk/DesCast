using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Windowing;
using DesCast.UI;

namespace DesCast;

public sealed class RadioWindow : Window
{
    private const int BarCount = 14;
    private const int SegmentCount = 6;
    private const double SettleSeconds = 0.40;
    private const long SkipMs = 10_000;

    private readonly Plugin plugin;
    private readonly List<ScreenPlacement> radiosScratch = new();
    private readonly float[] barLevels = new float[BarCount];
    private readonly float[] peakLevels = new float[BarCount];

    private ScreenPlacement? device;
    private string activeChannel = string.Empty;

    private bool dragging;
    private long scrubMs;
    private long? pendingSeekMs;
    private double settleLeft;
    private string? problem;

    private string clock = "IDLE";
    private bool clockIdle = true;
    private long clockOf = -1;
    private long clockTotal = -1;

    private string volText = "--";
    private int cachedVolPercent = int.MinValue;

    private int cachedBarrierReady = -1;
    private int cachedBarrierTotal = -1;
    private string barrierStatus = string.Empty;

    private CastSync ActiveCast => plugin.CastFor(activeChannel);

    public RadioWindow(Plugin plugin)
        : base("DesHome radio##descast-radio")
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

    internal void OpenFor(ScreenPlacement? radio)
    {
        if (radio is not null && IsMusicDevice(radio))
            SelectRadio(radio);
        IsOpen = true;
    }

    private void SelectRadio(ScreenPlacement picked)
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

    public override void PreDraw()
    {
        Neon.Push();
        var s = Chrome.Scale;
        var unit = MathF.Round(32f * s);
        var gap = MathF.Round(6f * s);
        var pad = Chrome.Pad;

        var deckW = unit * 11f + gap * 11f + MathF.Round(42f * s) + 12f * s;
        var bezelH = MathF.Round(74f * s);
        var totalW = pad * 2f + deckW;
        var totalH = pad + MathF.Round(24f * s) + MathF.Round(6f * s) + bezelH + MathF.Round(8f * s) + unit + MathF.Round(6f * s) + MathF.Round(15f * s) + pad;
        ImGui.SetNextWindowSize(new Vector2(totalW, totalH), ImGuiCond.Always);
    }

    public override void PostDraw() => Neon.Pop();

    public override void OnClose() => Flush(force: true);

    public override void Draw()
    {
        using var surface = Chrome.PushSurface();
        plugin.TargetHere(out var location, out _);
        ResolveRadio(location);

        var isBoosting = device is { BoostActive: true }
                         && ScreenPlacement.TryResolveBoostChannel(device.BoostChannel, out var bCh);
        var displayChannel = isBoosting && device is not null
            ? (ScreenPlacement.TryResolveBoostChannel(device.BoostChannel, out var resCh) ? resCh : activeChannel)
            : activeChannel;
        var displayCastSync = plugin.CastFor(displayChannel);
        var cast = displayCastSync.Current;

        if (ActiveCast.Current is null)
        {
            pendingSeekMs = null;
            dragging = false;
        }

        var isHost = plugin.IsHostOrEditorHere(location);
        var passed = plugin.Cast.RemotePassed;
        var canDrive = isHost || passed;
        var s = Chrome.Scale;
        var pad = Chrome.Pad;
        var unit = MathF.Round(32f * s);
        var gap = MathF.Round(6f * s);
        var lineH = MathF.Round(15f * s);
        var headerH = MathF.Round(24f * s);
        var bezelH = MathF.Round(74f * s);

        var at = ImGui.GetWindowPos();
        var size = ImGui.GetWindowSize();
        var innerW = size.X - pad * 2f;
        var draw = ImGui.GetWindowDrawList();
        var accent = Neon.Accent;

        Chrome.PaintShell(at, size);

        var headerY = pad;
        var titleStr = device is null ? "RADIO DECK" : Short(device.Name).ToUpperInvariant();
        var chLabel = activeChannel.Length > 0 ? activeChannel.ToUpperInvariant() : "MAIN";
        using (Chrome.PushLabelFont())
        {
            draw.AddText(new Vector2(at.X + pad, at.Y + headerY + MathF.Round(3f * s)),
                         Neon.U(accent), titleStr);
            var titleW = ImGui.CalcTextSize(titleStr).X;
            draw.AddText(new Vector2(at.X + pad + titleW + 8f * s, at.Y + headerY + MathF.Round(3f * s)),
                         Neon.U(Neon.Dim), chLabel);
            if (isBoosting)
            {
                var chW = ImGui.CalcTextSize(chLabel).X;
                var boostTag = "BOOSTING " + (displayChannel.Length > 0 ? displayChannel.ToUpperInvariant() : "MAIN");
                draw.AddText(new Vector2(at.X + pad + titleW + chW + 18f * s, at.Y + headerY + MathF.Round(3f * s)),
                             Neon.U(Neon.Green), boostTag);
            }
        }

        var closeBox = MathF.Round(22f * s);
        ImGui.SetCursorPos(new Vector2(size.X - pad - closeBox, headerY));
        if (Chrome.IconPill("##radio-close", FontAwesomeIcon.Times, closeBox, accent, subtle: true))
            IsOpen = false;
        Tip("Close radio deck");

        var bezelY = headerY + headerH + MathF.Round(6f * s);
        var bezelMin = new Vector2(at.X + pad, at.Y + bezelY);
        var bezelMax = new Vector2(at.X + pad + innerW, at.Y + bezelY + bezelH);
        var bPad = MathF.Round(8f * s);
        var round = 8f * s;
        draw.AddRectFilled(bezelMin, bezelMax, Neon.U(Neon.Bezel), round);
        draw.AddRect(bezelMin, bezelMax, Neon.U(Neon.Edge), round, ImDrawFlags.None, MathF.Max(1f, s));

        var eqWidth = MathF.Round(132f * s);
        var leftTextW = MathF.Max(80f * s, innerW - bPad * 3f - eqWidth);

        var trackTitle = ResolveTrackTitle(cast, displayCastSync);
        var fittedTitle = Chrome.Fit(trackTitle, leftTextW);
        draw.AddText(
            new Vector2(bezelMin.X + bPad, bezelMin.Y + bPad),
            Neon.U(cast is null ? Neon.Muted : Neon.Body),
            fittedTitle);

        var total = cast is null ? 0 : TotalMs(cast);
        var room = cast is null ? 0 : (isBoosting ? displayCastSync.PositionMs : pendingSeekMs ?? ActiveCast.PositionMs);
        if (!dragging) scrubMs = room;
        var shown = total > 0 ? scrubMs : room;
        var idle = cast is null;
        if (clockIdle != idle || clockOf != shown / 1000L || clockTotal != total / 1000L)
        {
            clockIdle = idle;
            clockOf = shown / 1000L;
            clockTotal = total / 1000L;
            clock = idle ? "STOPPED"
                  : total > 0 ? Clock(shown) + " / " + Clock(total)
                  : Clock(shown);
        }

        using (Chrome.PushLabelFont())
        {
            draw.AddText(
                new Vector2(bezelMin.X + bPad, bezelMin.Y + bPad + ImGui.GetTextLineHeight() + 3f * s),
                Neon.U(idle ? Neon.Muted : Neon.Dim), clock);
        }

        var dt = Math.Clamp(ImGui.GetIO().DeltaTime, 0f, 0.25f);
        var eqPlaying = cast is { HeldAtMs: null }
                        && displayCastSync.State == CastSync.Phase.Running
                        && (device?.Powered ?? false);
        var eqOrigin = new Vector2(bezelMax.X - bPad - eqWidth, bezelMin.Y + bPad);
        var eqH = MathF.Round(36f * s);
        DrawVisualizer(draw, eqOrigin, eqWidth, eqH, eqPlaying, isBoosting ? Neon.Green : accent, dt);

        var stripH = MathF.Round(14f * s);
        var stripY = bezelY + bezelH - bPad - stripH + 2f * s;
        ImGui.SetCursorPos(new Vector2(pad + bPad, stripY));
        var usable = !isBoosting && cast is not null && total > 0 && canDrive;
        var frac = total > 0 ? Math.Clamp((float)(scrubMs / (double)total), 0f, 1f) : 0f;

        Chrome.ScrubStrip("##radio-scrub", innerW - bPad * 2f, stripH, frac, accent, usable,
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
        Tip(isBoosting ? "Timeline locked while boosting TV audio"
            : cast is null ? "Nothing is playing"
            : total <= 0 ? "No length known for this track"
            : canDrive ? "Drag to seek"
            : "Take the remote to seek");

        var deckY = bezelY + bezelH + MathF.Round(8f * s);
        var x = pad;

        var pwrOn = device?.Powered ?? false;
        ImGui.SetCursorPos(new Vector2(x, deckY));
        if (Chrome.IconPill("rpwr", FontAwesomeIcon.PowerOff, unit, accent, disabled: device is null || !canDrive, lit: pwrOn)
            && device is not null && canDrive)
            plugin.TogglePower(device);
        if (Hovered())
            ImGui.SetTooltip(device is null ? "No radio nearby"
                : !canDrive ? "Ask the room owner to pass the remote"
                : pwrOn ? $"Switch “{Short(device.Name)}” off" : $"Switch “{Short(device.Name)}” on");
        x += unit + gap;

        var live = !isBoosting && ActiveCast.Current is not null;
        var paused = live && ActiveCast.Current!.HeldAtMs is not null;
        var liveTotal = live ? TotalMs(ActiveCast.Current!) : 0L;

        ImGui.SetCursorPos(new Vector2(x, deckY));
        if (Chrome.IconPill("rback", FontAwesomeIcon.Backward, unit, accent, disabled: !live || !canDrive))
            Want((pendingSeekMs ?? ActiveCast.PositionMs) - SkipMs, liveTotal);
        Tip(!live ? "Nothing playing on this radio" : canDrive ? "Back 10 seconds" : "Ask the house owner to pass the remote");
        x += unit + gap;

        var hasQueue = ActiveCast.Queue.Items.Count > 0;
        var cannotCast = CannotCast(location);
        var deviceOff = device is { Powered: false };
        var canStartQueue = !isBoosting && !live && hasQueue && canDrive && cannotCast is null
                            && device is not null && location is not null;
        var ppEnabled = !isBoosting && !deviceOff && ((live && canDrive) || canStartQueue);
        var showPlay = !live || paused;
        var glow = MathF.Round(9f * s) * Neon.Flicker();

        ImGui.SetCursorPos(new Vector2(x, deckY));
        if (Chrome.IconPill("rpp", showPlay ? FontAwesomeIcon.Play : FontAwesomeIcon.Pause,
                            unit, ppEnabled ? Neon.Green : accent,
                            disabled: !ppEnabled, glow: ppEnabled ? glow : 0f))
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
        Tip(isBoosting ? "Boosting TV audio — use TV remote to pause/seek"
            : deviceOff ? "Device is off"
            : !live ? (!hasQueue ? "Nothing queued" : !canDrive ? "Ask the house owner to pass the remote" : cannotCast ?? "Play radio queue")
            : (!canDrive ? "Ask the house owner to pass the remote" : paused ? "Play" : "Pause"));
        x += unit + gap;

        ImGui.SetCursorPos(new Vector2(x, deckY));
        if (Chrome.IconPill("rfwd", FontAwesomeIcon.Forward, unit, accent, disabled: !live || !canDrive))
            Want((pendingSeekMs ?? ActiveCast.PositionMs) + SkipMs, liveTotal);
        Tip(!live ? "Nothing playing" : canDrive ? "Forward 10 seconds" : "Ask the house owner to pass the remote");
        x += unit + gap;

        var repeat = ActiveCast.Queue.Repeat;
        var canRepeat = !isBoosting && canDrive && plugin.Relay.Live;
        ImGui.SetCursorPos(new Vector2(x, deckY));
        if (Chrome.IconPill("rrep", FontAwesomeIcon.Sync, unit, accent, disabled: !canRepeat, lit: repeat))
            ActiveCast.Queue.SetRepeat(!repeat);
        Tip(repeat ? "Repeat: ON" : "Repeat: OFF");
        x += unit + gap;

        var qCount = ActiveCast.Queue.Items.Count;
        var playingIdx = ActiveCast.Current is { } curCast ? ActiveCast.Queue.IndexOf(curCast.Source) : -1;
        var hasMixable = playingIdx >= 0 ? (qCount >= 3 || playingIdx > 0) : qCount >= 2;
        var canShuffle = !isBoosting && canDrive && plugin.Relay.Live && hasMixable;
        ImGui.SetCursorPos(new Vector2(x, deckY));
        if (Chrome.IconPill("rshuf", FontAwesomeIcon.Random, unit, accent, disabled: !canShuffle))
            ActiveCast.Queue.Shuffle(ActiveCast.Current?.Source);
        Tip(isBoosting ? "Boosting TV audio"
            : !canDrive ? "Ask the house owner to pass the remote"
            : !plugin.Relay.Live ? "Not connected"
            : !hasMixable ? "Add more tracks to shuffle"
            : "Shuffle queue");
        x += unit + gap;

        var cannotAdd = CannotAdd(location);
        ImGui.SetCursorPos(new Vector2(x, deckY));
        if (Chrome.IconPill("radd", FontAwesomeIcon.Plus, unit, accent, disabled: cannotAdd is not null))
            plugin.OpenQueueFor(device);
        Tip(cannotAdd ?? "Open Queue Manager for this radio");
        x += unit + gap;

        ImGui.SetCursorPos(new Vector2(x, deckY));
        if (Chrome.IconPill("rnext", FontAwesomeIcon.StepForward, unit, accent, disabled: !live || !canDrive))
            Report(ActiveCast.NextInQueue());
        Tip(!live ? "Nothing to skip" : canDrive ? "Next track" : "Take the remote to skip");
        x += unit + gap;

        var ctrl = ImGui.GetIO().KeyCtrl;
        var armed = !isBoosting && ctrl && canDrive;
        ImGui.SetCursorPos(new Vector2(x, deckY));
        if (Chrome.IconPill("rstop", FontAwesomeIcon.Stop, unit, Neon.Red,
                            disabled: !armed, glow: armed ? MathF.Round(8f * s) : 0f))
        {
            pendingSeekMs = null;
            Report(ActiveCast.StopCast());
            ActiveCast.Queue.Clear();
        }
        Tip(isBoosting ? "Boosting TV audio" : !canDrive ? "Ask the house owner to pass the remote" : ctrl ? "Clear radio queue and stop" : "Hold Ctrl to clear queue and stop");
        x += unit + gap;

        var divX = at.X + x + 2f * s;
        draw.AddLine(new Vector2(divX, at.Y + deckY + 4f * s),
                     new Vector2(divX, at.Y + deckY + unit - 4f * s),
                     Neon.U(Neon.Edge), MathF.Max(1f, s));
        x += MathF.Round(10f * s);

        var volTarget = device;
        var deadVol = volTarget is null;
        ImGui.SetCursorPos(new Vector2(x, deckY));
        if (Chrome.IconPill("rvdn", FontAwesomeIcon.VolumeDown, unit, accent, disabled: deadVol) && volTarget is not null)
            VolumeControl.Nudge(volTarget, -1);
        Tip("Quieter — only for you");
        x += unit + gap;

        var volPct = volTarget is null ? -1 : VolumeControl.PercentFor(volTarget);
        if (volPct != cachedVolPercent)
        {
            cachedVolPercent = volPct;
            volText = volPct < 0 ? "--" : volPct.ToString(CultureInfo.InvariantCulture) + "%";
        }

        var volBoxW = MathF.Round(36f * s);
        using (Chrome.PushLabelFont())
        {
            var ts = ImGui.CalcTextSize(volText);
            draw.AddText(new Vector2(at.X + x + (volBoxW - ts.X) * 0.5f, at.Y + deckY + (unit - ts.Y) * 0.5f),
                         Neon.U(deadVol ? Neon.Muted : Neon.Dim), volText);
        }
        x += volBoxW;

        ImGui.SetCursorPos(new Vector2(x, deckY));
        if (Chrome.IconPill("rvup", FontAwesomeIcon.VolumeUp, unit, accent, disabled: deadVol) && volTarget is not null)
            VolumeControl.Nudge(volTarget, +1);
        Tip("Louder — only for you");

        var statusY = deckY + unit + MathF.Round(6f * s);
        var said = problem
                   ?? displayCastSync.LastSendProblem
                   ?? displayCastSync.Queue.Problem
                   ?? (plugin.QueueReading ? "reading link…" : null)
                   ?? (plugin.Deps.Busy ? "Installing media tools…" : null)
                   ?? (displayCastSync.BarrierActive ? BarrierStatusText(displayCastSync) : null)
                   ?? (displayCastSync.State == CastSync.Phase.Loading ? "Buffering…" : null)
                   ?? (displayCastSync.State == CastSync.Phase.Waiting ? "Starting…" : null)
                   ?? (device is null ? "Stand near a radio or right-click to pick one" : null);
        if (said is { Length: > 0 })
        {
            var fitted = Chrome.Fit(said, innerW);
            using (Chrome.PushLabelFont())
            {
                draw.AddText(new Vector2(at.X + pad, at.Y + statusY), Neon.U(Neon.Dim), fitted);
            }
        }

        DrawBodyMenu(location);
        Flush(force: false);
    }

    private void DrawVisualizer(
        ImDrawListPtr draw, Vector2 origin, float width, float height,
        bool playing, Vector4 accent, float dt)
    {
        var t = ImGui.GetTime();
        var colGap = MathF.Max(2f, MathF.Round(2f * Chrome.Scale));
        var segGap = MathF.Max(1.5f, MathF.Round(2f * Chrome.Scale));
        var barW = (width - colGap * (BarCount - 1)) / BarCount;
        var segH = (height - segGap * (SegmentCount - 1)) / SegmentCount;
        var peakCol = new Vector4(0.95f, 0.98f, 1.0f, 0.95f);

        for (var b = 0; b < BarCount; b++)
        {
            var target = 0.04f;
            if (playing)
            {

                var w1 = 0.50 + 0.50 * Math.Sin(t * (4.1 + b * 0.43) + b * 1.37);
                var w2 = 0.50 + 0.50 * Math.Cos(t * (7.3 - b * 0.29) + b * 2.11);
                var shape = 0.65f + 0.35f * MathF.Sin((b + 0.5f) / BarCount * MathF.PI);
                target = Math.Clamp((float)((w1 * 0.58 + w2 * 0.42) * shape), 0.08f, 1f);
            }

            var rate = target > barLevels[b] ? 16f : 7f;
            barLevels[b] += (target - barLevels[b]) * Math.Clamp(dt * rate, 0f, 1f);

            if (barLevels[b] >= peakLevels[b])
                peakLevels[b] = barLevels[b];
            else
                peakLevels[b] = MathF.Max(barLevels[b], peakLevels[b] - dt * 0.55f);

            var litSegs = (int)MathF.Round(barLevels[b] * SegmentCount);
            var peakSeg = playing ? Math.Clamp((int)MathF.Floor(peakLevels[b] * (SegmentCount - 0.01f)), 0, SegmentCount - 1) : -1;
            var bx0 = origin.X + b * (barW + colGap);
            var bx1 = bx0 + barW;

            for (var seg = 0; seg < SegmentCount; seg++)
            {
                var sy1 = origin.Y + height - seg * (segH + segGap);
                var sy0 = sy1 - segH;
                var segCol = seg == peakSeg && peakLevels[b] > 0.12f
                    ? peakCol
                    : seg < litSegs
                        ? (seg >= SegmentCount - 1 ? Neon.Amber : accent with { W = 0.85f })
                        : Neon.WellDisabled;
                draw.AddRectFilled(new Vector2(bx0, sy0), new Vector2(bx1, sy1), Neon.U(segCol), 1.5f);
            }
        }
    }

    private void ResolveRadio(GameView.HouseLocation? location)
    {
        if (location is not { } here)
        {
            device = null;
            return;
        }

        if (device is not null && IsMusicDevice(device) && here.Matches(device))
            return;

        if (ScreenHint.NearRadio is { } near && IsMusicDevice(near) && here.Matches(near))
        {
            SelectRadio(near);
            return;
        }

        device = null;
        CollectRadios(here, radiosScratch);
        if (radiosScratch.Count >= 1)
            SelectRadio(radiosScratch[0]);
    }

    private void CollectRadios(GameView.HouseLocation location, List<ScreenPlacement> into)
    {
        into.Clear();
        foreach (var s in plugin.DevicesHere(location))
        {
            if (!IsMusicDevice(s)) continue;
            var dup = false;
            var ch = ScreenPlacement.NormaliseChannel(s.Channel);
            for (var i = 0; i < into.Count; i++)
            {
                if (string.Equals(into[i].Name.Trim(), s.Name.Trim(), StringComparison.OrdinalIgnoreCase)
                    && string.Equals(ScreenPlacement.NormaliseChannel(into[i].Channel), ch, StringComparison.OrdinalIgnoreCase))
                {
                    dup = true;
                    break;
                }
            }
            if (!dup) into.Add(s);
        }
    }

    private static bool IsMusicDevice(ScreenPlacement s)
        => s.Kind == ScreenPlacement.EmitterKind.Music || Plugin.IsSilentSpeaker(s);

    private string ResolveTrackTitle(CastState? cast, CastSync cs)
    {
        if (cast is null || cast.Source.Length == 0) return "Idle";
        foreach (var q in cs.Queue.Items)
        {
            if (string.Equals(MediaUrlKey(q.Source), MediaUrlKey(cast.Source), StringComparison.OrdinalIgnoreCase)
                && q.Label.Length > 0)
                return q.Label;
        }
        var url = MediaUrlKey(cast.Source);
        return url.Length > 0 ? Short(url) : "Playing";
    }

    private static string MediaUrlKey(string source)
    {
        var url = Plugin.MediaPageUrl(source);
        return url.Length > 0 ? url : source.Trim();
    }

    private void DrawBodyMenu(GameView.HouseLocation? location)
    {
        if (!ImGui.BeginPopupContextWindow("##radio-menu")) return;

        if (location is { } loc)
        {
            CollectRadios(loc, radiosScratch);
            if (radiosScratch.Count > 0)
            {
                ImGui.TextDisabled("Radio / Channel");
                for (var i = 0; i < radiosScratch.Count; i++)
                {
                    var s = radiosScratch[i];
                    var ch = ScreenPlacement.NormaliseChannel(s.Channel);
                    var chTag = ch.Length > 0 ? ch : "Main";
                    var selected = device is not null
                                   && string.Equals(s.Name.Trim(), device.Name.Trim(), StringComparison.OrdinalIgnoreCase)
                                   && string.Equals(ch, activeChannel, StringComparison.OrdinalIgnoreCase);
                    if (ImGui.MenuItem($"{Short(s.Name)} ({chTag})##rdev_{i}", string.Empty, selected))
                        SelectRadio(s);
                }
                ImGui.Separator();
            }
        }

        if (ImGui.MenuItem("Open Queue Manager")) plugin.OpenQueueFor(device);
        if (ImGui.MenuItem("Close")) IsOpen = false;
        ImGui.EndPopup();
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

    private string BarrierStatusText(CastSync cs)
    {
        var ready = cs.BarrierReadyCount;
        var total = cs.BarrierTotalCount;
        if (ready != cachedBarrierReady || total != cachedBarrierTotal)
        {
            cachedBarrierReady = ready;
            cachedBarrierTotal = total;
            barrierStatus = total > 0 ? $"Waiting on room ({ready}/{total})…" : "Preparing…";
        }
        return barrierStatus;
    }

    private long TotalMs(CastState cast)
    {
        if (cast.TotalMs > 0) return cast.TotalMs;
        var length = plugin.PlayerFor(cast.Source)?.LengthSeconds ?? 0.0;
        return length > 0.0 ? (long)(length * 1000.0) : 0;
    }

    private string? CannotAdd(GameView.HouseLocation? location)
    {
        if (location is null) return "Step inside a house first";
        if (plugin.RelayRoomForHere.Length == 0) return "Share this room first";
        if (!plugin.Relay.Live) return "Not connected";
        return null;
    }

    private string? CannotCast(GameView.HouseLocation? location)
    {
        if (location is null) return "Step inside a house first";
        if (plugin.RelayRoomForHere.Length == 0) return "Share this room first";
        if (!plugin.Relay.Live) return "Not connected";
        if (device is null) return "No radio selected";
        if (!device.Powered) return "Device is off";
        return null;
    }

    private static bool Hovered() => ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);

    private static void Tip(string text)
    {
        if (text.Length > 0 && Hovered()) ImGui.SetTooltip(text);
    }

    private static string Short(string name)
        => name.Length <= 24 ? name : name[..23] + "…";

    private void Report(string refused) => problem = refused.Length > 0 ? refused : null;

    private static string Clock(long ms)
    {
        var t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return t.TotalHours >= 1.0
            ? string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}:{2:00}", (int)t.TotalHours, t.Minutes, t.Seconds)
            : string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}", t.Minutes, t.Seconds);
    }
}
