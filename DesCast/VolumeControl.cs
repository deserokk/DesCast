using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Keys;
using DesCast.UI;

namespace DesCast;

public sealed class Keybind
{
    public VirtualKey Key { get; set; } = VirtualKey.NO_KEY;

    public bool Ctrl { get; set; }
    public bool Alt { get; set; }
    public bool Shift { get; set; }

    public int RepeatMs { get; set; } = 180;

    public bool IsBound => Key != VirtualKey.NO_KEY;

    public override string ToString()
    {
        if (!IsBound) return "unbound";
        var mods = (Ctrl ? "Ctrl+" : string.Empty)
                 + (Alt ? "Alt+" : string.Empty)
                 + (Shift ? "Shift+" : string.Empty);
        return mods + Key.GetFancyName();
    }
}

internal static class VolumeControl
{

    internal static volatile float Gain = 1f;
    internal static volatile float MasterGain = 1f;
    internal static volatile bool FocusMuted;

    internal static void SetFocusMuted(bool muted) => FocusMuted = muted;

    internal const int Step = 5;

    private const float MuteDb = -70f;

    private const float RampDbPerSecond = 60f;

    private const float HoldSeconds = 1.4f;

    private const float FadeSeconds = 0.45f;

    private const float LimitFlashSeconds = 0.16f;

    private const float ScreenHeightFraction = 0.70f;

    private const double SaveQuietSeconds = 1.0;

    private static Configuration? cfg;

    private sealed class Level
    {
        internal int Percent;
        internal float SlideDb;

        internal long TouchedAt;
    }

    private const int MaxRemembered = 128;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Level>
        Levels = new();

    private static float gainDb;
    private static volatile bool anyLevelSliding;
    private static int cachedDefaultPct = int.MinValue;
    private static float cachedDefaultTargetDb;

    private static string shownFor = string.Empty;

    private static int shownPercent = 25;

    private static string shownKey = string.Empty;
    private static bool shownIsRadio;
    private static float shownAlpha;
    private static float shownFlash;

    private static long shownAt;
    private static long limitAt;
    private static double saveDueIn;
    private static bool savePending;

    private static long lastUpFire;
    private static long lastDownFire;
    private static long lastOpenFire;

    private static bool textInputActive;

    private static Action? openRemote;

    internal static void Initialise(Configuration config, Action onRemoteKey)
    {
        cfg = config;
        openRemote = onRemoteKey;
        var changed = false;
        if (config.VolumeCurveVersion < 2)
        {
            config.VolumePercent = MigratePercent(config.VolumePercent);
            var keys = new List<string>(config.ScreenVolume.Keys);
            foreach (var k in keys)
                config.ScreenVolume[k] = MigratePercent(config.ScreenVolume[k]);
            config.VolumeCurveVersion = 2;
            changed = true;
        }
        if (config.VolumeCurveVersion < 3)
        {
            if (config.VolumePercent == 65) config.VolumePercent = 25;
            config.VolumeCurveVersion = 3;
            changed = true;
        }
        if (changed) config.Save();
        config.VolumePercent = Snap(config.VolumePercent);
        config.MasterVolumePercent = Math.Clamp(config.MasterVolumePercent, 0, 100);
        gainDb = TargetDb(config.VolumePercent);
        Gain = Amplitude(gainDb);
        MasterGain = MasterAmplitude(config.MasterVolumePercent);

        Levels.Clear();
        foreach (var (key, percent) in config.ScreenVolume)
        {
            var snapped = Snap(percent);
            Levels[key] = new Level { Percent = snapped, SlideDb = TargetDb(snapped) };
        }
    }

    internal static int Percent => cfg?.VolumePercent ?? 25;

    internal static int SegmentCount => 100 / Step;

    internal static string KeyFor(ScreenPlacement s)
    {
        var pos = s.Position;
        var cached = System.Threading.Volatile.Read(ref s.CachedVolumeKey);
        if (cached is not null && cached.House == s.HouseId && cached.Pos == pos)
            return cached.Key;

        var key = string.Create(CultureInfo.InvariantCulture,
            $"{s.HouseId:x}:{(int)MathF.Round(pos.X * 20f)}:"
            + $"{(int)MathF.Round(pos.Y * 20f)}:{(int)MathF.Round(pos.Z * 20f)}");
        System.Threading.Volatile.Write(
            ref s.CachedVolumeKey,
            new ScreenPlacement.VolumeKeyCache { House = s.HouseId, Pos = pos, Key = key });
        return key;
    }

    internal readonly record struct Target(ScreenPlacement Screen, string Name, int Percent);

    internal static Target? Aimed { get; private set; }

    internal static ScreenPlacement? AimedScreen { get; private set; }

    internal static void Aim(ScreenPlacement? screen)
    {
        AimedScreen = screen;
        Aimed = screen is { Powered: true }
            ? new Target(screen, screen.Name, PercentFor(screen))
            : null;
    }

    internal static int PercentFor(ScreenPlacement s)
        => Levels.TryGetValue(KeyFor(s), out var level) ? level.Percent : Percent;

    internal static int SegmentsFor(ScreenPlacement s) => PercentFor(s) / Step;

    internal static float GainFor(ScreenPlacement s)
        => FocusMuted
            ? 0f
            : (Levels.TryGetValue(KeyFor(s), out var level) ? Amplitude(level.SlideDb) : Gain) * MasterGain;

    internal static void SetMasterPercent(int percent)
    {
        if (cfg is null) return;
        percent = Math.Clamp(percent, 0, 100);
        if (cfg.MasterVolumePercent == percent) return;
        cfg.MasterVolumePercent = percent;
        MasterGain = MasterAmplitude(percent);
        cfg.Save();
    }

    internal static void SetDefaultPercent(int percent)
    {
        if (cfg is null) return;
        percent = Snap(percent);
        if (cfg.VolumePercent == percent) return;
        cfg.VolumePercent = percent;
        gainDb = TargetDb(percent);
        Gain = Amplitude(gainDb);
        cfg.Save();
    }

    private static float MasterAmplitude(int percent)
        => percent <= 0 ? 0f : percent >= 100 ? 1f : MathF.Pow(percent / 100f, 1.5f);

    private static int Snap(int percent)
        => Math.Clamp((int)Math.Round(percent / (double)Step) * Step, 0, 100);

    private static int MigratePercent(int oldPercent)
    {
        if (oldPercent <= 0) return 0;
        if (oldPercent >= 95) return 25;
        return Math.Max(Step, Snap(oldPercent / 2));
    }

    private static void Prune()
    {
        if (Levels.Count <= MaxRemembered) return;

        var oldest = new List<KeyValuePair<string, Level>>(Levels);
        oldest.Sort((a, b) => a.Value.TouchedAt.CompareTo(b.Value.TouchedAt));

        for (var i = 0; i < oldest.Count - MaxRemembered; i++)
            Levels.TryRemove(oldest[i].Key, out _);
    }

    private static float TargetDb(int percent)
        => percent <= 0 ? MuteDb
         : percent <= 50 ? 10f * MathF.Log2(percent / 50f)
         : 14f * MathF.Log2(percent / 50f);

    private static float Amplitude(float db) => MathF.Pow(10f, db / 20f);

    internal static void Nudge(ScreenPlacement screen, int direction)
        => Set(screen, PercentFor(screen) + (direction > 0 ? Step : -Step));

    internal static void SetPercent(ScreenPlacement screen, int percent)
        => Set(screen, percent);

    internal static void Nudge(int direction)
    {
        if (Aimed is { } t) Nudge(t.Screen, direction);
    }

    internal static void SetPercent(int percent)
    {
        if (Aimed is { } t) SetPercent(t.Screen, percent);
    }

    internal static void Reveal()
    {
        if (Aimed is { } t) Reveal(t.Screen);
    }

    internal static int Segments => AimedOrDefaultPercent / Step;

    internal static int AimedOrDefaultPercent => Aimed?.Percent ?? Percent;

    private static void Set(ScreenPlacement screen, int percent)
    {
        if (cfg is null) return;

        var key = KeyFor(screen);
        var next = Snap(Math.Clamp(percent, 0, 100));
        var level = Levels.GetOrAdd(key, _ => new Level
        {
            Percent = Percent,
            SlideDb = TargetDb(Percent),
        });

        Show(screen, changed: next != level.Percent);
        shownPercent = next;
        if (next == level.Percent) return;

        level.Percent = next;
        level.TouchedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        anyLevelSliding = true;
        savePending = true;
        saveDueIn = SaveQuietSeconds;
    }

    internal static void Reveal(ScreenPlacement screen)
    {
        shownKey = KeyFor(screen);
        shownIsRadio = Plugin.IsSilentSpeaker(screen);
        shownFor = screen.Name;
        shownPercent = PercentFor(screen);
        shownAt = System.Diagnostics.Stopwatch.GetTimestamp();
    }

    private static void Show(ScreenPlacement screen, bool changed)
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        shownKey = KeyFor(screen);
        shownIsRadio = Plugin.IsSilentSpeaker(screen);
        shownFor = screen.Name;
        shownAt = now;
        if (!changed) limitAt = now;
    }

    internal static Vector4 OsdFor(ScreenPlacement screen, float panelAspect)
    {
        if (shownAlpha <= 0.001f || shownIsRadio || shownKey.Length == 0) return Vector4.Zero;
        if (!string.Equals(KeyFor(screen), shownKey, StringComparison.Ordinal)) return Vector4.Zero;
        return new Vector4(shownPercent / 100f, shownAlpha, shownFlash, panelAspect);
    }

    internal static void Tick(bool uiHidden)
    {
        if (cfg is null) return;

        if (Dormancy.Awake && (Bound(cfg.VolumeUpKey) || Bound(cfg.VolumeDownKey) || Bound(cfg.RemoteKey)))
            textInputActive = ImGui.GetIO().WantTextInput;
        else
            textInputActive = false;

        if (cfg.VolumePercent != cachedDefaultPct)
        {
            cachedDefaultPct = cfg.VolumePercent;
            cachedDefaultTargetDb = TargetDb(cachedDefaultPct);
        }

        var target = cachedDefaultTargetDb;
        if (!anyLevelSliding && gainDb == target && !savePending && shownAt == 0)
            return;

        var dt = Math.Clamp(ImGui.GetIO().DeltaTime, 0f, 0.25f);

        if (gainDb != target)
        {
            var step = RampDbPerSecond * dt;
            var delta = target - gainDb;
            gainDb = MathF.Abs(delta) <= step ? target : gainDb + MathF.Sign(delta) * step;
            Gain = Amplitude(gainDb);
        }

        if (anyLevelSliding && !Levels.IsEmpty)
        {
            var step = RampDbPerSecond * dt;
            var stillSliding = false;
            foreach (var kv in Levels)
            {
                var level = kv.Value;
                var want = TargetDb(level.Percent);
                if (level.SlideDb == want) continue;
                var delta = want - level.SlideDb;
                if (MathF.Abs(delta) <= step)
                {
                    level.SlideDb = want;
                }
                else
                {
                    level.SlideDb += MathF.Sign(delta) * step;
                    stillSliding = true;
                }
            }

            if (!stillSliding) anyLevelSliding = false;
        }

        if (savePending)
        {
            saveDueIn -= dt;
            if (saveDueIn <= 0)
            {
                savePending = false;

                Prune();
                cfg.ScreenVolume.Clear();
                foreach (var (key, level) in Levels) cfg.ScreenVolume[key] = level.Percent;

                cfg.Save();
            }
        }

        if (shownAt == 0)
        {
            shownAlpha = 0f;
            shownFlash = 0f;
            shownKey = string.Empty;
            return;
        }

        var age = (System.Diagnostics.Stopwatch.GetTimestamp() - shownAt)
                  / (float)System.Diagnostics.Stopwatch.Frequency;
        if (age >= HoldSeconds + FadeSeconds)
        {
            shownAt = 0;
            shownAlpha = 0f;
            shownFlash = 0f;
            shownKey = string.Empty;
            return;
        }

        shownAlpha = Math.Clamp(
            age <= HoldSeconds ? 1f : 1f - (age - HoldSeconds) / FadeSeconds,
            0f, 1f);
        shownFlash = limitAt == 0
            ? 0f
            : Math.Clamp(1f - (System.Diagnostics.Stopwatch.GetTimestamp() - limitAt)
                / (float)System.Diagnostics.Stopwatch.Frequency / LimitFlashSeconds, 0f, 1f);

        if (shownIsRadio && !uiHidden) Draw(shownAlpha);
    }

    private static void Draw(float alpha)
    {
        var scale = Chrome.Scale;
        var viewport = ImGui.GetMainViewport();

        var panelW = MathF.Min(400f * scale, viewport.Size.X * 0.90f);
        var panel = new Vector2(panelW, 84f * scale);
        var pad = 18f * scale;
        var at = viewport.Pos + new Vector2(
            (viewport.Size.X - panel.X) * 0.5f,
            viewport.Size.Y * ScreenHeightFraction - panel.Y * 0.5f);

        var draw = ImGui.GetForegroundDrawList();
        var rounding = 6f * scale;

        draw.AddRectFilled(at, at + panel, Col(0f, 0f, 0f, 0.78f * alpha), rounding);

        var flash = limitAt == 0
            ? 0f
            : Math.Clamp(1f - (System.Diagnostics.Stopwatch.GetTimestamp() - limitAt)
                / (float)System.Diagnostics.Stopwatch.Frequency / LimitFlashSeconds, 0f, 1f);
        draw.AddRect(
            at, at + panel,
            Col(1f, 1f, 1f, (0.14f + 0.55f * flash) * alpha),
            rounding, ImDrawFlags.None, (1f + flash) * scale);

        using (Chrome.PushBodyFont())
        {
            var font = ImGui.GetFont();
            var baseSize = ImGui.GetFontSize();

            var labelSize = baseSize * 1.15f;
            Text(draw, font, labelSize, at + new Vector2(pad, 10f * scale), alpha, 1f, "VOLUME");

            if (shownFor.Length > 0)
                Text(draw, font, baseSize * 0.95f,
                    at + new Vector2(pad, 30f * scale), alpha, 0.62f, Shorten(shownFor));

            var value = shownPercent.ToString(CultureInfo.InvariantCulture);
            var valueSize = baseSize * 1.65f;

            var valueWidth = ImGui.CalcTextSize(value).X * (valueSize / baseSize);
            Text(
                draw, font, valueSize,
                at + new Vector2(panel.X - pad - valueWidth, 8f * scale),
                alpha, 1f, value);
        }

        var filled = shownPercent / Step;
        var total = SegmentCount;
        var barTop = at.Y + 50f * scale;
        var barHeight = 20f * scale;
        var gap = 3f * scale;
        var cell = (panel.X - pad * 2f - gap * (total - 1)) / total;

        for (var i = 0; i < total; i++)
        {
            var x = at.X + pad + i * (cell + gap);
            var lit = i < filled;
            draw.AddRectFilled(
                new Vector2(x, barTop),
                new Vector2(x + cell, barTop + barHeight),
                lit ? Col(1f, 1f, 1f, 0.92f * alpha) : Col(1f, 1f, 1f, 0.13f * alpha),
                1f * scale);
        }
    }

    private static void Text(
        ImDrawListPtr draw, ImFontPtr font, float size, Vector2 at, float alpha, float bright,
        string text)
    {
        draw.AddText(font, size, at + new Vector2(1f, 1f) * Chrome.Scale,
            Col(0f, 0f, 0f, 0.65f * alpha), text);
        draw.AddText(font, size, at, Col(bright, bright, bright, alpha), text);
    }

    private static string Shorten(string name)
        => name.Length <= 28 ? name : name[..27] + "…";

    private static uint Col(float r, float g, float b, float a)
        => ImGui.GetColorU32(new Vector4(r, g, b, a));

    internal static void TickKeys()
    {
        if (cfg is null) return;

        var up = cfg.VolumeUpKey;
        var down = cfg.VolumeDownKey;
        var openKey = cfg.RemoteKey;
        if (!Bound(up) && !Bound(down) && !Bound(openKey)) return;

        if (textInputActive || KeybindPicker.Capturing is not null || GameTypingActive()) return;

        var pressedAt = System.Diagnostics.Stopwatch.GetTimestamp();

        if (AimedScreen is not null && Fired(openKey, pressedAt, ref lastOpenFire))
            openRemote?.Invoke();

        if (Aimed is not { } aimed) return;

        if (Fired(up, pressedAt, ref lastUpFire)) Nudge(aimed.Screen, +1);
        if (Fired(down, pressedAt, ref lastDownFire)) Nudge(aimed.Screen, -1);
    }

    private static bool Bound(Keybind? bind) => bind is { IsBound: true };

    private static bool Fired(Keybind? bind, long now, ref long last)
    {
        if (bind is null || !bind.IsBound) return false;

        try
        {
            if (!Held(bind)) return false;
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning($"DesCast: volume binding {bind} is not a key Dalamud reports "
                               + $"({ex.Message}); clearing it.");
            bind.Key = VirtualKey.NO_KEY;
            return false;
        }

        var gapMs = Math.Max(50, bind.RepeatMs);
        if (last != 0
            && (now - last) * 1000.0 / System.Diagnostics.Stopwatch.Frequency < gapMs)
            return false;

        last = now;
        return true;
    }

    private static bool Held(Keybind bind)
        => Plugin.Keys[bind.Key]
        && Plugin.Keys[VirtualKey.CONTROL] == bind.Ctrl
        && Plugin.Keys[VirtualKey.MENU] == bind.Alt
        && Plugin.Keys[VirtualKey.SHIFT] == bind.Shift;

    private static unsafe bool GameTypingActive()
    {
        try
        {
            var ui = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework.Instance()
                ->GetUIModule();
            if (ui == null) return false;

            var atk = ui->GetRaptureAtkModule();
            return atk != null && atk->AtkModule.IsTextInputActive();
        }
        catch
        {

            return false;
        }
    }
}

internal static class KeybindPicker
{

    internal static string? Capturing { get; private set; }

    private static readonly VirtualKey[] Ignored =
    {
        VirtualKey.NO_KEY, VirtualKey.CONTROL, VirtualKey.MENU, VirtualKey.SHIFT,
        VirtualKey.LCONTROL, VirtualKey.RCONTROL, VirtualKey.LMENU, VirtualKey.RMENU,
        VirtualKey.LSHIFT, VirtualKey.RSHIFT, VirtualKey.LBUTTON, VirtualKey.RBUTTON,
    };

    internal static bool Draw(string id, Keybind bind)
    {
        if (Capturing == id)
        {
            ImGui.TextColored(new Vector4(0.4f, 1f, 0.4f, 1f), "press a key...");
            ImGui.SameLine();
            if (ImGui.Button($"Cancel##{id}_cancel")) Capturing = null;

            foreach (var key in Plugin.Keys.GetValidVirtualKeys())
            {
                if (Array.IndexOf(Ignored, key) >= 0 || !Plugin.Keys[key]) continue;

                if (key == VirtualKey.ESCAPE)
                {
                    bind.Key = VirtualKey.NO_KEY;
                    bind.Ctrl = bind.Alt = bind.Shift = false;
                }
                else
                {
                    bind.Key = key;
                    bind.Ctrl = Plugin.Keys[VirtualKey.CONTROL];
                    bind.Alt = Plugin.Keys[VirtualKey.MENU];
                    bind.Shift = Plugin.Keys[VirtualKey.SHIFT];
                }

                Capturing = null;
                return true;
            }

            return false;
        }

        if (ImGui.Button($"{bind}##{id}_set")) Capturing = id;
        ImGui.SameLine();
        ImGui.TextDisabled("click, then press a key (Esc clears)");
        return false;
    }
}
