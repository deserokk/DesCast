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

    private const double SettleSeconds = 0.40;

    private const long SkipMs = 10_000;

    private bool dragging;

    private long scrubMs;

    private long? pendingSeekMs;

    private double settleLeft;

    private string? problem;

    private string linkBuffer = string.Empty;
    private string lastInputText = string.Empty;
    private string lastProbedUrl = string.Empty;
    private double linkDebounceLeft;

    private bool songsWanted;

    private bool showCollectionTab;
    private bool savingQueuePrompt;
    private string saveQueueName = string.Empty;

    public RemoteWindow(Plugin plugin)
        : base("DesCast remote##descast-remote")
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
        songsWanted = false;
        plugin.ClearLinkPreview();
    }

    private readonly record struct RemoteLayout(
        float Unit, float Gap, float Pad, float Inner,
        float Col0, float Col1, float Col2,
        float Line, float StripH, float BezelPad, float BezelH,
        float YPower, float YBezel, float YTransport, float YAdd,
        float YRule, float YVol, float YHand, float YStatus,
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
        var yStatus = yHand + unit + MathF.Round(gap * 0.75f);
        var totalW = pad * 2f + inner;
        var totalH = yStatus + line + pad;

        return new RemoteLayout(
            unit, gap, pad, inner, col0, col1, col2,
            line, stripH, bezelPad, bezelH,
            yPower, yBezel, yTransport, yAdd, yRule, yVol, yHand, yStatus,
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
        var cast = plugin.Cast.Current;
        plugin.TargetHere(out var location, out _);

        if (cast is null)
        {
            pendingSeekMs = null;
            dragging = false;
        }

        ResolveDevice(location);

        var isHost = plugin.Game.CanPlaceHere();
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

        DrawPowerRow(l, accent);
        DrawPosition(l, at, draw, cast, canDrive, accent);
        DrawTransport(l, cast, canDrive, location, accent);
        DrawAddRow(l, cast, canDrive, location, accent);
        Chrome.Rule(new Vector2(at.X + l.Pad, at.Y + l.YRule), l.Inner);
        DrawVolumeRow(l, at, draw, accent);
        DrawHandRow(l, passed, canDrive, isHost, accent);

        DrawStatus(l, at, draw, location, devicesHereCount);
        DrawBodyMenu();

        Flush(force: false);
        DrawSongs(location, canDrive);
    }

    private void ResolveDevice(GameView.HouseLocation? location)
    {
        if (VolumeControl.AimedScreen is { } aimed) { device = aimed; return; }

        if (location is not { } here) { device = null; return; }
        if (device is not null && here.Matches(device)) return;

        device = null;

        ScreenPlacement? only = null;
        var count = 0;
        foreach (var s in plugin.DevicesHere(here))
        {
            only = s;
            if (++count > 1) return;
        }

        if (count == 1) device = only;
    }

    private void DrawPowerRow(RemoteLayout l, Vector4 accent)
    {
        var on = device?.Powered ?? false;

        ImGui.SetCursorPos(new Vector2(l.Col0, l.YPower));
        if (Chrome.IconPill("pwr", FontAwesomeIcon.PowerOff, l.Unit, accent,
                            disabled: device is null, lit: on)
            && device is not null)
            plugin.TogglePower(device);

        if (Hovered())
            ImGui.SetTooltip(device is null
                ? "Look at a screen first"
                : on ? $"Switch “{Short(device.Name)}” off"
                     : $"Switch “{Short(device.Name)}” on");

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
        var room = cast is null ? 0 : pendingSeekMs ?? plugin.Cast.PositionMs;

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
        ImGui.SetCursorPos(new Vector2(stripX, stripY));

        var usable = cast is not null && total > 0 && canDrive;
        var frac = total > 0 ? Math.Clamp((float)(scrubMs / (double)total), 0f, 1f) : 0f;

        Chrome.ScrubStrip("##scrub", stripW, l.StripH, frac, accent, usable,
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
            Want((pendingSeekMs ?? plugin.Cast.PositionMs) - SkipMs, total);
        Tip(!live ? "Nothing is playing"
            : canDrive ? "Back 10 seconds" : "Ask the house owner to pass the remote");

        var hasQueue = plugin.Cast.Queue.Items.Count > 0;
        var cannotCast = CannotCast(location);
        var canStartQueue = !live && hasQueue && canDrive && cannotCast is null
                            && device is not null && location is not null;
        var ppEnabled = (live && canDrive) || canStartQueue;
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
                    Report(plugin.Cast.PlayQueue(device.Name, here.Id));
            }
            else
            {
                Report(paused ? plugin.Cast.ResumeCast() : plugin.Cast.PauseCast());
            }
        }

        Tip(!live
            ? (!hasQueue ? "Nothing is playing"
               : !canDrive ? "Ask the house owner to pass the remote"
               : cannotCast ?? "Play the queue")
            : (!canDrive ? "Ask the house owner to pass the remote"
               : paused ? "Play"
               : "Pause"));

        ImGui.SetCursorPos(new Vector2(l.Col2, l.YTransport));
        if (Chrome.IconPill("fwd", FontAwesomeIcon.Forward, l.Unit, accent,
                            disabled: !live || !canDrive))
            Want((pendingSeekMs ?? plugin.Cast.PositionMs) + SkipMs, total);
        Tip(!live ? "Nothing is playing"
            : canDrive ? "Forward 10 seconds" : "Ask the house owner to pass the remote");
    }

    private void DrawAddRow(
        RemoteLayout l, CastState? cast, bool canDrive, GameView.HouseLocation? location,
        Vector4 accent)
    {
        var repeat = plugin.Cast.Queue.Repeat;
        var canRepeat = canDrive && plugin.Relay.Live;
        ImGui.SetCursorPos(new Vector2(l.Col0, l.YAdd));
        if (Chrome.IconPill("repeat", FontAwesomeIcon.Sync, l.Unit, accent,
                            disabled: !canRepeat, lit: repeat))
            plugin.Cast.Queue.SetRepeat(!repeat);
        Tip(!canDrive ? "Ask the house owner to pass the remote"
            : !plugin.Relay.Live ? "Not connected"
            : repeat ? "Repeat: ON — click to stop at end of queue"
                     : "Repeat: OFF — click to loop the queue");

        ImGui.SetCursorPos(new Vector2(l.Col1, l.YAdd));
        var cannotAdd = CannotAdd(location);
        if (Chrome.IconPill("add", FontAwesomeIcon.Plus, l.Unit, accent,
                            disabled: cannotAdd is not null))
            songsWanted = true;
        Tip(cannotAdd ?? "Put something on — opens the songs window");

        ImGui.SetCursorPos(new Vector2(l.Col2, l.YAdd));
        if (Chrome.IconPill("next", FontAwesomeIcon.StepForward, l.Unit, accent,
                            disabled: cast is null || !canDrive))
            Report(plugin.Cast.NextInQueue());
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
                            l.Unit, accent, disabled: !(isHost || passed), lit: passed))
            Report(plugin.Cast.SetRemotePassed(!passed));

        Tip(isHost
            ? (passed ? "Take the remote back" : "Pass the remote to the room")
            : (passed ? "Remote passed to the room — click to hand it back"
                      : "Only the house owner can pass the remote"));

        var ctrl = ImGui.GetIO().KeyCtrl;
        var armed = ctrl && canDrive;

        ImGui.SetCursorPos(new Vector2(l.Col2, l.YHand));
        if (Chrome.IconPill("stop", FontAwesomeIcon.Stop, l.Unit, Neon.Red,
                            disabled: !armed,
                            glow: armed ? MathF.Round(9.5f * Chrome.Scale) : 0f))
        {
            pendingSeekMs = null;
            Report(plugin.Cast.StopCast());
            plugin.Cast.Queue.Clear();
        }

        Tip(!canDrive ? "Ask the house owner to pass the remote"
            : ctrl ? "Clear the queue and stop" : "Hold Ctrl to clear the queue");
    }

    private void DrawStatus(
        RemoteLayout l, Vector2 at, ImDrawListPtr draw,
        GameView.HouseLocation? location, int screensHere)
    {
        var said = problem
                   ?? plugin.Cast.LastSendProblem
                   ?? plugin.Cast.Queue.Problem
                   ?? (plugin.QueueReading ? "reading that link…" : null)
                   ?? (plugin.Deps.Busy ? "Installing media tools…" : null)
                   ?? (plugin.Cast.BarrierActive ? BarrierStatusText() : null)
                   ?? (plugin.Cast.State == CastSync.Phase.Loading ? "Buffering…" : null)
                   ?? (plugin.Cast.State == CastSync.Phase.Waiting ? "Ready — starting…" : null)
                   ?? (device is null ? WhyNoDevice(location, screensHere) : null)
                   ?? (plugin.Cast.State == CastSync.Phase.Failed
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

    private void DrawBodyMenu()
    {
        if (!ImGui.BeginPopupContextWindow("##remote-menu")) return;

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

    private void DrawSongs(GameView.HouseLocation? location, bool canDrive)
    {
        const string id = "##descast-songs";

        if (songsWanted)
        {
            ImGui.OpenPopup(id);
            songsWanted = false;
        }

        var centre = ImGui.GetMainViewport().GetCenter();
        ImGui.SetNextWindowPos(centre, ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
        ImGui.SetNextWindowSize(
            new Vector2(MathF.Min(MathF.Round(490f * Chrome.Scale), ImGui.GetMainViewport().Size.X * 0.90f), 0f),
            ImGuiCond.Always);

        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding,
                           new Vector2(Chrome.Pad, Chrome.Pad));

        if (!ImGui.BeginPopup(id))
        {
            ImGui.PopStyleVar();
            lastInputText = string.Empty;
            lastProbedUrl = string.Empty;
            linkDebounceLeft = 0.0;
            savingQueuePrompt = false;
            return;
        }

        if (Chrome.NeonButton("Queue##tab-q", Neon.Accent, primary: !showCollectionTab))
            showCollectionTab = false;

        ImGui.SameLine();

        var collCount = plugin.Config.FavoriteVideos.Count + plugin.Config.SavedQueues.Count;
        var collLabel = collCount > 0 ? $"Video Collection ({collCount})##tab-c" : "Video Collection##tab-c";
        if (Chrome.NeonButton(collLabel, Neon.Accent, primary: showCollectionTab))
            showCollectionTab = true;

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        if (showCollectionTab)
        {
            if (DrawCollection(canDrive, location)) Finish();
        }
        else
        {
            var pasteBox = ImGui.GetFrameHeight();
            var pasteReserve = pasteBox + 6f * Chrome.Scale;
            ImGui.SetNextItemWidth(MathF.Max(120f, ImGui.GetContentRegionAvail().X - pasteReserve));
            var edited = ImGui.InputTextWithHint("##link", "paste a link", ref linkBuffer, 2048);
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
                            plugin.BeginLinkPreview(trimmed, PrefixFor());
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
                        plugin.BeginLinkPreview(trimmed, PrefixFor());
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
                    plugin.BeginLinkPreview(trimmed, PrefixFor());
                }
            }

            var preview = plugin.Preview;
            ImGui.Spacing();

            if (preview is null)
                ImGui.TextDisabled("Paste a link — reads automatically. Nothing is added until you say so.");
            else if (preview.Reading)
                ImGui.TextDisabled("reading that link…");
            else if (preview.Failure is { } failure)
                Ui.ErrorText(failure);
            else
                DrawPreview(preview);

            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();

            var cannotAdd = CannotAdd(location);
            var ready = preview is { Reading: false, Failure: null, Count: > 0 };

            if (Chrome.NeonButton("Add to queue", Neon.Accent, primary: false,
                                  disabled: !ready || cannotAdd is not null)
                && preview is not null)
            {
                plugin.CommitLinkPreview(preview, start: false, target: string.Empty, house: 0);
                Finish();
            }

            ImGui.SameLine();

            var cannotCast = CannotCast(location);
            var playable = ready && canDrive && cannotCast is null;

            if (Chrome.NeonButton(preview is { Count: > 1 } ? "Play the whole list" : "Play it now",
                                  Neon.Green, primary: true, disabled: !playable)
                && preview is not null && device is not null && location is { } here)
            {
                plugin.CommitLinkPreview(preview, start: true, target: device.Name, house: here.Id);
                Finish();
            }

            if (ready && preview is not null)
            {
                ImGui.SameLine();
                if (preview.Items.Count == 1)
                {
                    var pItem = preview.Items[0];
                    var starred = IsFavorited(pItem.Source);
                    if (Chrome.IconPill("##fav-preview", FontAwesomeIcon.Star, ImGui.GetFrameHeight(),
                                        starred ? Neon.Accent : Neon.Dim, lit: starred))
                        ToggleFavorite(pItem.Source, pItem.Title.Length > 0 ? pItem.Title : preview.Heading);
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip(starred ? "Remove from Video Collection" : "Save to Video Collection");
                }
                else
                {
                    if (Chrome.IconPill("##save-preview-col", FontAwesomeIcon.Bookmark, ImGui.GetFrameHeight(), Neon.Accent))
                    {
                        var name = preview.Heading.Length > 0 ? preview.Heading : "Saved Playlist";
                        SaveItemsAsCollection(name, preview.Items);
                        problem = $"Saved \"{name}\" to Video Collection.";
                    }
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip("Save playlist to Video Collection");
                }
            }

            ImGui.SameLine();
            if (Chrome.NeonButton("Close", Neon.Dim, primary: false)) Finish();

            if ((cannotAdd ?? (canDrive ? cannotCast : null)) is { } why)
            {
                ImGui.SameLine();
                ImGui.TextDisabled(why);
            }

            ImGui.Spacing();
            if (DrawQueue(canDrive, location)) Finish();
        }

        if (showCollectionTab)
        {
            ImGui.Spacing();
            if (Chrome.NeonButton("Close##col-close", Neon.Dim, primary: false)) Finish();
        }

        ImGui.EndPopup();
        ImGui.PopStyleVar();

        void Finish()
        {
            linkBuffer = string.Empty;
            lastInputText = string.Empty;
            lastProbedUrl = string.Empty;
            linkDebounceLeft = 0.0;
            savingQueuePrompt = false;
            plugin.ClearLinkPreview();
            ImGui.CloseCurrentPopup();
        }
    }

    private bool PrefixFor() => device is not null && Plugin.IsSilentSpeaker(device);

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

    private bool DrawQueue(bool canDrive, GameView.HouseLocation? location)
    {
        var queue = plugin.Cast.Queue;
        var count = queue.Items.Count;

        var bucket = queue.Bucket;
        if (ImGui.Checkbox("Let everyone add", ref bucket)) queue.SetBucket(bucket);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(
                "Everybody in the room gets this window, and can take their own items back "
                + "out.\nPlay, skip and reordering stay with whoever is holding the remote.\n"
                + "Pause is everybody's either way.");

        var cast = plugin.Cast.Current;
        var playing = cast is null ? -1 : queue.IndexOf(cast.Source);

        if (count == 0)
        {
            if (cast is not null)
            {
                var playingFav = IsFavorited(cast.Source);
                if (ImGui.SmallButton(playingFav ? "Saved *" : "Save current *"))
                    ToggleFavorite(cast.Source, CollectionTitleFor(cast.Source));
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(playingFav ? "Remove current video from Video Collection" : "Save current video to Video Collection");
            }
            ImGui.TextDisabled("Nothing queued.");
            return false;
        }

        if (headingFor != playing || headingOf != count)
        {
            headingFor = playing;
            headingOf = count;
            heading = playing >= 0
                ? $"Up next — {playing + 1} of {count}"
                : $"{Ui.Count(count, "item")} queued";
        }

        ImGui.TextDisabled(heading);
        ImGui.SameLine();
        if (ImGui.SmallButton("Save Queue"))
        {
            savingQueuePrompt = true;
            var seed = queue.Items[0].Title.Length > 0 ? queue.Items[0].Title : "Watch Party";
            saveQueueName = seed.Length <= 32 ? seed : seed[..32];
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Save this queue locally in Video Collection to resume later");

        if (savingQueuePrompt)
        {
            ImGui.SetNextItemWidth(220f * Chrome.Scale);
            var saveEnter = ImGui.InputTextWithHint(
                "##saveq-name", "Collection name", ref saveQueueName, 48,
                ImGuiInputTextFlags.EnterReturnsTrue);
            ImGui.SameLine();
            if ((ImGui.SmallButton("Save##do-saveq") || saveEnter) && count > 0)
            {
                var name = saveQueueName.Trim();
                if (name.Length == 0) name = "Saved Queue";
                SaveQueueItemsAsCollection(name, queue.Items);
                savingQueuePrompt = false;
            }
            ImGui.SameLine();
            if (ImGui.SmallButton("Cancel##cancel-saveq"))
                savingQueuePrompt = false;
        }

        var canPlayRow = canDrive && CannotCast(location) is null
                         && device is not null && location is not null;

        var rows = Math.Min(count, 6);
        ImGui.BeginChild("##queue-rows",
                         new Vector2(0f, rows * ImGui.GetTextLineHeightWithSpacing() + 6f * Chrome.Scale),
                         false);

        var playIdx = -1;
        var remove = -1;
        var moveFrom = -1;
        var moveBy = 0;

        for (var i = 0; i < count; i++)
        {
            var item = queue.Items[i];

            ImGui.PushID(i);

            if (canPlayRow)
            {
                if (ImGui.SmallButton(">")) playIdx = i;
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Play this now");
                ImGui.SameLine();
            }

            if (canDrive)
            {
                if (ImGui.SmallButton("^")) { moveFrom = i; moveBy = -1; }
                ImGui.SameLine();
                if (ImGui.SmallButton("v")) { moveFrom = i; moveBy = +1; }
                ImGui.SameLine();
            }

            var mine = item.By.Length > 0 && item.By == plugin.Relay.Tag;
            if (canDrive || mine)
            {
                if (ImGui.SmallButton("x")) remove = i;
                ImGui.SameLine();
            }

            var fav = IsFavorited(item.Source);
            ImGui.PushStyleColor(ImGuiCol.Text, fav ? Neon.Accent : Neon.Dim);
            var starHit = ImGui.SmallButton("*");
            ImGui.PopStyleColor();
            if (starHit)
                ToggleFavorite(item.Source, item.Title.Length > 0 ? item.Title : item.Label);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(fav ? "Remove from Video Collection" : "Favorite to Video Collection");
            ImGui.SameLine();

            ImGui.TextUnformatted(item.Label);

            if (i == playing)
            {
                ImGui.SameLine();
                ImGui.TextDisabled("(on now)");
            }

            var who = mine ? "you" : plugin.NameForTag(item.By);
            if (who.Length > 0)
            {

                ImGui.SameLine();
                ImGui.TextDisabled("—");
                ImGui.SameLine();
                ImGui.TextDisabled(who);
            }

            ImGui.PopID();
        }

        ImGui.EndChild();

        if (moveFrom >= 0) queue.Move(moveFrom, moveBy);
        if (remove >= 0) queue.RemoveAt(remove);
        if (playIdx >= 0 && device is not null && location is { } here)
        {
            Report(plugin.Cast.Cast(queue.Items[playIdx].Source, device.Name, here.Id));
            return true;
        }
        return false;
    }

    private bool DrawCollection(bool canDrive, GameView.HouseLocation? location)
    {
        var favs = plugin.Config.FavoriteVideos;
        var savedQueues = plugin.Config.SavedQueues;
        var cannotAdd = CannotAdd(location);
        var canAdd = cannotAdd is null;
        var canPlay = canDrive && CannotCast(location) is null && device is not null && location is not null;

        Chrome.SectionLabel("Favorites");
        if (favs.Count == 0)
        {
            ImGui.TextDisabled("Star any video in the queue or preview to save it here.");
        }
        else
        {
            var rows = Math.Min(favs.Count, 6);
            ImGui.BeginChild("##fav-rows",
                             new Vector2(0f, rows * ImGui.GetTextLineHeightWithSpacing() + 6f * Chrome.Scale),
                             false);

            var removeFav = -1;
            var playFav = -1;
            var queueFav = -1;

            for (var i = 0; i < favs.Count; i++)
            {
                var fav = favs[i];
                ImGui.PushID(i);

                if (canPlay)
                {
                    if (ImGui.SmallButton(">")) playFav = i;
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip("Play this now");
                    ImGui.SameLine();
                }

                if (canAdd)
                {
                    if (ImGui.SmallButton("+")) queueFav = i;
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip("Add to room queue");
                    ImGui.SameLine();
                }

                if (ImGui.SmallButton("x")) removeFav = i;
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Remove favorite");
                ImGui.SameLine();

                var label = fav.Title.Length > 0 ? fav.Title : Short(CollectionKey(fav.Source));
                ImGui.TextUnformatted(label);
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(CollectionKey(fav.Source));

                ImGui.PopID();
            }

            ImGui.EndChild();

            if (removeFav >= 0 && removeFav < favs.Count)
            {
                favs.RemoveAt(removeFav);
                plugin.Config.Save();
            }
            if (queueFav >= 0 && queueFav < favs.Count)
            {
                var f = favs[queueFav];
                var retargeted = RetargetSource(f.Source);
                if (retargeted.Length > 0)
                {
                    plugin.Cast.Queue.Add(new[] { new QueueItem { Source = retargeted, Title = f.Title } });
                    return true;
                }
            }
            if (playFav >= 0 && playFav < favs.Count && device is not null && location is { } hereFav)
            {
                var retargeted = RetargetSource(favs[playFav].Source);
                if (retargeted.Length > 0)
                {
                    Report(plugin.Cast.Cast(retargeted, device.Name, hereFav.Id));
                    return true;
                }
            }
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        Chrome.SectionLabel("Saved Queues");
        if (savedQueues.Count == 0)
        {
            ImGui.TextDisabled("Use Save Queue on the Queue tab to save a playlist locally.");
            return false;
        }

        var sqRows = Math.Min(savedQueues.Count, 6);
        ImGui.BeginChild("##sq-rows",
                         new Vector2(0f, sqRows * ImGui.GetTextLineHeightWithSpacing() + 6f * Chrome.Scale),
                         false);

        var removeSq = -1;
        var playSq = -1;
        var appendSq = -1;

        for (var i = 0; i < savedQueues.Count; i++)
        {
            var sq = savedQueues[i];
            ImGui.PushID(i);

            if (canPlay && sq.Items.Count > 0)
            {
                if (ImGui.SmallButton(">")) playSq = i;
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Replace queue and start from the top");
                ImGui.SameLine();
            }

            if (canAdd && sq.Items.Count > 0)
            {
                if (ImGui.SmallButton("+")) appendSq = i;
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Append all to current room queue");
                ImGui.SameLine();
            }

            if (ImGui.SmallButton("x")) removeSq = i;
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Delete saved queue");
            ImGui.SameLine();

            var qName = sq.Name.Length > 0 ? sq.Name : "Saved Queue";
            ImGui.TextUnformatted(qName);
            if (ImGui.IsItemHovered() && sq.Items.Count > 0)
            {
                ImGui.BeginTooltip();
                var shown = Math.Min(sq.Items.Count, 8);
                for (var j = 0; j < shown; j++)
                {
                    var t = sq.Items[j].Title;
                    ImGui.TextUnformatted($"{j + 1}. {(t.Length > 0 ? t : CollectionKey(sq.Items[j].Source))}");
                }
                if (sq.Items.Count > shown)
                    ImGui.TextDisabled($"...and {sq.Items.Count - shown} more");
                ImGui.EndTooltip();
            }

            ImGui.SameLine();
            ImGui.TextDisabled($"({Ui.Count(sq.Items.Count, "item")})");

            ImGui.PopID();
        }

        ImGui.EndChild();

        if (removeSq >= 0 && removeSq < savedQueues.Count)
        {
            savedQueues.RemoveAt(removeSq);
            plugin.Config.Save();
        }
        if (appendSq >= 0 && appendSq < savedQueues.Count)
        {
            var list = BuildQueueItems(savedQueues[appendSq].Items);
            if (list.Count > 0)
            {
                plugin.Cast.Queue.Add(list);
                return true;
            }
        }
        if (playSq >= 0 && playSq < savedQueues.Count && device is not null && location is { } hereSq)
        {
            var list = BuildQueueItems(savedQueues[playSq].Items);
            if (list.Count > 0)
            {
                plugin.ApplyQueueListing(list, list[0].Source, device.Name, hereSq.Id, start: true);
                return true;
            }
        }

        return false;
    }

    private List<QueueItem> BuildQueueItems(List<SavedMedia> saved)
    {
        var list = new List<QueueItem>(saved.Count);
        foreach (var m in saved)
        {
            var src = RetargetSource(m.Source);
            if (src.Length == 0) continue;
            list.Add(new QueueItem { Source = src, Title = m.Title });
        }
        return list;
    }

    private string RetargetSource(string source)
    {
        var page = CollectionKey(source);
        if (page.Length == 0) return string.Empty;
        return (PrefixFor() ? Plugin.MusicPrefix : Plugin.VideoPrefix) + page;
    }

    private static string CollectionKey(string source)
    {
        var url = Plugin.MediaPageUrl(source);
        return url.Length > 0 ? url : source.Trim();
    }

    private string CollectionTitleFor(string source)
    {
        foreach (var q in plugin.Cast.Queue.Items)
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
        var favs = plugin.Config.FavoriteVideos;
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

        var favs = plugin.Config.FavoriteVideos;
        for (var i = 0; i < favs.Count; i++)
        {
            if (string.Equals(CollectionKey(favs[i].Source), key, StringComparison.OrdinalIgnoreCase))
            {
                favs.RemoveAt(i);
                plugin.Config.Save();
                return;
            }
        }

        while (favs.Count >= 200) favs.RemoveAt(0);
        favs.Add(new SavedMedia
        {
            Source = source,
            Title = string.IsNullOrWhiteSpace(title) ? Short(key) : title.Trim(),
        });
        plugin.Config.Save();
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
            });
        }
        SaveCollectionList(name, list);
    }

    private void SaveCollectionList(string name, List<SavedMedia> list)
    {
        if (list.Count == 0) return;
        var savedQueues = plugin.Config.SavedQueues;
        for (var i = savedQueues.Count - 1; i >= 0; i--)
        {
            if (string.Equals(savedQueues[i].Name, name, StringComparison.OrdinalIgnoreCase))
                savedQueues.RemoveAt(i);
        }
        while (savedQueues.Count >= 50) savedQueues.RemoveAt(0);
        savedQueues.Add(new SavedCollection { Name = name, Items = list });
        plugin.Config.Save();
    }

    private string barrierStatus = string.Empty;
    private int cachedBarrierReady = -1;
    private int cachedBarrierTotal = -1;

    private string BarrierStatusText()
    {
        var ready = plugin.Cast.BarrierReadyCount;
        var total = plugin.Cast.BarrierTotalCount;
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

    private string? CannotAdd(GameView.HouseLocation? location)
    {
        if (location is null) return "(only inside a house)";
        if (plugin.RelayRoomForHere.Length == 0) return "(share this room first)";
        if (!plugin.Relay.Live) return "(not connected)";
        return null;
    }

    private string? CannotCast(GameView.HouseLocation? location)
    {
        if (location is null) return "(only inside a house)";

        if (plugin.RelayRoomForHere.Length == 0) return "(share this room first)";

        if (!plugin.Relay.Live) return "(not connected)";
        if (device is null) return "(look at a screen first)";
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
        Report(plugin.Cast.SeekCast(want));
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
