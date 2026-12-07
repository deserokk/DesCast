using System;
using System.Diagnostics;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;

namespace DesCast;

internal sealed class SpatialAim
{

    internal float Gain;

    internal float Muffle;

    internal float Distance;

    internal float Occlusion;

    internal bool Sampled;

    internal int Cursor;

    internal int BlockedMask;

    internal int Primed;

    internal long NextProbeAt;
}

internal sealed class SpatialAudio
{

    internal const float FullVolumeYalms = 5f;

    internal const float RoomYalms = 25f;

    internal const float RoomAmplitude = 0.60f;

    internal const float SilenceYalms = 55f;

    internal const float OccludedAmplitude = 0.30f;

    private const float OutdoorFadeYalms = 40f;

    internal static float DistanceGain(float yalms, bool outdoors = false)
    {
        if (yalms <= FullVolumeYalms) return 1f;
        if (yalms >= SilenceYalms) return 0f;

        if (outdoors)
        {

            var amp = FullVolumeYalms / yalms;
            if (yalms > OutdoorFadeYalms)
                amp *= 1f - (yalms - OutdoorFadeYalms) / (SilenceYalms - OutdoorFadeYalms);
            return amp;
        }

        if (yalms <= RoomYalms)
        {
            var t = (yalms - FullVolumeYalms) / (RoomYalms - FullVolumeYalms);
            return 1f - t * (1f - RoomAmplitude);
        }

        var u = (yalms - RoomYalms) / (SilenceYalms - RoomYalms);
        var fall = 1f - u;
        return RoomAmplitude * fall * fall;
    }

    internal static float DistanceDull(float yalms)
    {
        const float from = FullVolumeYalms;
        const float full = 40f;
        if (yalms <= from) return 0f;
        if (yalms >= full) return 1f;
        return (yalms - from) / (full - from);
    }

    internal const int ProbePoints = 5;

    private const float ProbeInset = 0.6f;

    private const float PanelStandoff = 0.4f;

    private const float EarHeightYalms = 1.4f;

    private const double ProbeIntervalMs = 20.0;

    private const int MaxProbesPerTick = 4;

    private readonly Stopwatch clock = Stopwatch.StartNew();

    internal long Probes;

    internal long Ticks;

    internal long Elapsed;

    internal long WorstTick;

    internal string? OcclusionError { get; private set; }

    private const int FailuresBeforeGivingUp = 10;

    private int consecutiveFailures;

    internal void ResetStats()
    {
        Probes = 0;
        Ticks = 0;
        Elapsed = 0;
        WorstTick = 0;
    }

    internal double AverageMicroseconds =>
        Ticks == 0 ? 0 : Elapsed * 1_000_000.0 / Stopwatch.Frequency / Ticks;

    internal double WorstMicroseconds => WorstTick * 1_000_000.0 / Stopwatch.Frequency;

    internal void Tick(
        Vector3 ear,
        System.Collections.Generic.IReadOnlyList<ScreenPlacement> screens,
        bool outdoors)
    {
        var started = clock.ElapsedTicks;
        var budget = MaxProbesPerTick;
        var any = false;

        for (var i = 0; i < screens.Count; i++)
        {
            var s = screens[i];
            any = true;
            var aim = s.Audio ??= new SpatialAim();

            var toCentre = s.Position - ear;
            var distance = toCentre.Length();
            aim.Distance = distance;

            if (budget > 0 && OcclusionError is null && clock.ElapsedTicks >= aim.NextProbeAt)
            {
                budget--;
                aim.NextProbeAt = clock.ElapsedTicks +
                                  (long)(ProbeIntervalMs * Stopwatch.Frequency / 1000.0);

                var blocked = ProbeOnePoint(s, aim.Cursor, ear);
                var bit = 1 << aim.Cursor;
                if (blocked) aim.BlockedMask |= bit; else aim.BlockedMask &= ~bit;

                if (aim.Primed < ProbePoints) aim.Primed++;
                aim.Cursor = (aim.Cursor + 1) % ProbePoints;
                Probes++;
            }

            var known = Math.Max(aim.Primed, 1);
            var hits = System.Numerics.BitOperations.PopCount((uint)(aim.BlockedMask & ((1 << ProbePoints) - 1)));
            var occlusion = aim.Primed == 0 || OcclusionError is not null
                ? 0f
                : Math.Min(hits, known) / (float)known;
            aim.Occlusion = occlusion;

            aim.Gain = DistanceGain(distance, outdoors) * (1f - occlusion * (1f - OccludedAmplitude));
            aim.Muffle = occlusion;
            aim.Sampled = true;
        }

        if (!any) return;

        Ticks++;
        var spent = clock.ElapsedTicks - started;
        Elapsed += spent;
        if (spent > WorstTick) WorstTick = spent;
    }

    private bool ProbeOnePoint(ScreenPlacement s, int index, Vector3 ear)
    {

        var x = s.AxisX * ProbeInset;
        var y = s.AxisY * ProbeInset;
        var target = index switch
        {
            1 => s.Position - x - y,
            2 => s.Position + x - y,
            3 => s.Position - x + y,
            4 => s.Position + x + y,
            _ => s.Position,
        };

        var delta = target - ear;
        var length = delta.Length();

        var reach = length - PanelStandoff;
        if (reach <= 0.05f) return false;

        var direction = delta / length;

        try
        {

            var blocked = BGCollisionModule.RaycastMaterialFilter(ear, direction, out var hit, reach)
                          && hit.Distance < reach;
            consecutiveFailures = 0;
            return blocked;
        }
        catch (Exception ex)
        {

            if (++consecutiveFailures < FailuresBeforeGivingUp) return false;

            OcclusionError = ex.GetType().Name + ": " + ex.Message;
            try { Plugin.Log.Warning($"[spatial] occlusion is off for this session — {OcclusionError}"); }
            catch { }
            return false;
        }
    }

    internal static Vector3? Ear()
    {

        var me = Plugin.Objects.LocalPlayer;
        if (me is null) return null;
        var p = me.Position;
        return new Vector3(p.X, p.Y + EarHeightYalms, p.Z);
    }
}
