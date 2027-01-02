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

    internal bool Dampened;

    internal int Cursor;

    internal int BlockedMask;

    internal int Primed;

    internal long NextProbeAt;

    internal float DampenerMult = 1f;
    internal float DampenerMuffle;
    internal float LastDampenerAggression = 50f;
    internal float SmoothOcclusion;
    internal bool OcclusionPrimed;
    internal long LastRadioLosAt;
    internal bool LastRadioLosBlocked;
}

internal sealed class SpatialAudio
{

    internal const float FullVolumeYalms = 5f;

    internal const float RoomYalms = 25f;

    internal const float RoomAmplitude = 0.60f;

    internal const float SilenceYalms = 55f;

    internal const float OccludedAmplitude = 0.22f;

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

    private const double ProbeIntervalMs = 8.0;

    private const int MaxProbesPerTick = 8;

    private const float OcclusionRampSeconds = 0.35f;

    private const double RadioLosIntervalMs = 80.0;

    private readonly System.Collections.Generic.List<ScreenPlacement> allDampenersScratch = new(8);
    private long lastTickAt;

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
        var dt = lastTickAt == 0
            ? 1f / 60f
            : Math.Clamp((float)((started - lastTickAt) / (double)Stopwatch.Frequency), 0.001f, 0.25f);
        lastTickAt = started;

        var budget = MaxProbesPerTick;
        var any = false;

        allDampenersScratch.Clear();
        for (var i = 0; i < screens.Count; i++)
        {
            var s = screens[i];
            if (s.Kind != ScreenPlacement.EmitterKind.Dampener) continue;
            if (!s.Enabled || !s.Powered)
            {
                s.DampenerContainsEar = false;
                continue;
            }
            s.DampenerContainsEar = s.ContainsPoint(ear);
            allDampenersScratch.Add(s);
        }

        for (var i = 0; i < screens.Count; i++)
        {
            var s = screens[i];
            if (s.Kind is ScreenPlacement.EmitterKind.Dampener
                    or ScreenPlacement.EmitterKind.Info
                    or ScreenPlacement.EmitterKind.HouseLight
                    or ScreenPlacement.EmitterKind.PropSwap
                    or ScreenPlacement.EmitterKind.GlassPane
                    or ScreenPlacement.EmitterKind.SkySwap
                    or ScreenPlacement.EmitterKind.Whiteboard)
                continue;

            any = true;
            var aim = s.Audio ??= new SpatialAim();

            var toCentre = s.Position - ear;
            var distance = toCentre.Length();
            aim.Distance = distance;

            var targetMult = 1f;
            var targetExtraMuffle = 0f;
            if (allDampenersScratch.Count > 0)
            {
                var devName = s.Name.Trim();
                var earWhitelisted = false;
                for (var d = 0; d < allDampenersScratch.Count; d++)
                {
                    var zone = allDampenersScratch[d];
                    if (!zone.DampenerContainsEar) continue;
                    if (IsAllowedInZone(zone, devName))
                    {
                        earWhitelisted = true;
                        aim.LastDampenerAggression = zone.DampenerAggression;
                        break;
                    }
                }

                ScreenPlacement? strongest = null;
                for (var d = 0; d < allDampenersScratch.Count; d++)
                {
                    var zone = allDampenersScratch[d];
                    if (zone.DampenerContainsEar)
                    {
                        if (earWhitelisted) continue;
                        if (zone.DampenerContainInside && zone.ContainsPoint(s.Position))
                        {
                            aim.LastDampenerAggression = zone.DampenerAggression;
                            continue;
                        }
                        if (strongest is null || zone.DampenerStrength > strongest.DampenerStrength)
                            strongest = zone;
                    }
                    else if (zone.DampenerContainInside && zone.ContainsPoint(s.Position))
                    {
                        if (IsAllowedInZone(zone, devName))
                        {
                            aim.LastDampenerAggression = zone.DampenerAggression;
                            continue;
                        }
                        if (strongest is null || zone.DampenerStrength > strongest.DampenerStrength)
                            strongest = zone;
                    }
                }

                if (strongest is not null)
                {
                    var strength = Math.Clamp(strongest.DampenerStrength / 100f, 0f, 1f);
                    targetMult = strength >= 0.999f ? 0f : MathF.Pow(1f - strength, 2.0f);
                    targetExtraMuffle = strength * 0.85f;
                    aim.LastDampenerAggression = strongest.DampenerAggression;
                }
            }

            var rampSec = ScreenPlacement.DampenerRampSeconds(aim.LastDampenerAggression);
            if (rampSec <= 0.001f)
            {
                aim.DampenerMult = targetMult;
                aim.DampenerMuffle = targetExtraMuffle;
            }
            else
            {
                var dampStep = dt / rampSec;
                aim.DampenerMult = Approach(aim.DampenerMult, targetMult, dampStep);
                aim.DampenerMuffle = Approach(aim.DampenerMuffle, targetExtraMuffle, dampStep);
            }
            aim.Dampened = targetMult < 0.999f;

            if (targetMult <= 0.001f && aim.DampenerMult <= 0.001f)
            {
                aim.Gain = 0f;
                aim.Muffle = 1f;
                aim.Sampled = true;
                continue;
            }

            var isMusicPoint = s.Kind == ScreenPlacement.EmitterKind.Music || Plugin.IsSilentSpeaker(s);

            if (budget > 0 && OcclusionError is null && clock.ElapsedTicks >= aim.NextProbeAt)
            {
                budget--;
                aim.NextProbeAt = clock.ElapsedTicks +
                                  (long)(ProbeIntervalMs * Stopwatch.Frequency / 1000.0);

                if (isMusicPoint)
                {
                    var blocked = ProbeOnePoint(s, 0, ear);
                    aim.BlockedMask = blocked ? 1 : 0;
                    aim.Primed = 1;
                    aim.Cursor = 0;
                    aim.LastRadioLosBlocked = blocked;
                    aim.LastRadioLosAt = clock.ElapsedTicks;
                }
                else
                {
                    var blocked = ProbeOnePoint(s, aim.Cursor, ear);
                    var bit = 1 << aim.Cursor;
                    if (blocked) aim.BlockedMask |= bit; else aim.BlockedMask &= ~bit;

                    if (aim.Primed < ProbePoints) aim.Primed++;
                    aim.Cursor = (aim.Cursor + 1) % ProbePoints;
                }
                Probes++;
            }

            var known = Math.Max(aim.Primed, 1);
            var hits = System.Numerics.BitOperations.PopCount((uint)(aim.BlockedMask & ((1 << ProbePoints) - 1)));
            var occlusion = aim.Primed == 0 || OcclusionError is not null
                ? 0f
                : Math.Min(hits, known) / (float)known;
            aim.Occlusion = occlusion;

            if (!aim.OcclusionPrimed && (aim.Primed > 0 || OcclusionError is not null))
            {
                aim.SmoothOcclusion = occlusion;
                aim.OcclusionPrimed = true;
            }
            else if (aim.OcclusionPrimed)
            {
                aim.SmoothOcclusion = Approach(aim.SmoothOcclusion, occlusion, dt / OcclusionRampSeconds);
            }
            else
            {
                aim.SmoothOcclusion = 0f;
            }

            var smoothOcc = aim.SmoothOcclusion;
            var occGain = smoothOcc <= 0f ? 1f : MathF.Pow(OccludedAmplitude, smoothOcc);

            var baseGain = DistanceGain(distance, outdoors) * occGain;
            aim.Gain = baseGain * aim.DampenerMult;
            aim.Muffle = MathF.Max(smoothOcc, aim.DampenerMuffle);
            aim.Sampled = true;
        }

        if (!any) return;

        Ticks++;
        var spent = clock.ElapsedTicks - started;
        Elapsed += spent;
        if (spent > WorstTick) WorstTick = spent;
    }

    private static bool IsAllowedInZone(ScreenPlacement zone, string devName)
    {
        for (var a = 0; a < zone.AllowedDevices.Count; a++)
        {
            if (string.Equals(zone.AllowedDevices[a].Trim(), devName, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static float Approach(float current, float target, float step)
    {
        if (current < target) return MathF.Min(target, current + step);
        if (current > target) return MathF.Max(target, current - step);
        return target;
    }

    internal bool HasRadioLineOfSight(ScreenPlacement s, Vector3 ear)
    {
        if (OcclusionError is not null) return false;

        var aim = s.Audio ??= new SpatialAim();
        var now = clock.ElapsedTicks;
        var maxAge = (long)(RadioLosIntervalMs * Stopwatch.Frequency / 1000.0);
        if (aim.LastRadioLosAt == 0 || now - aim.LastRadioLosAt >= maxAge)
        {
            aim.LastRadioLosBlocked = ProbeOnePoint(s, 0, ear);
            aim.LastRadioLosAt = now;
            Probes++;
        }

        return !aim.LastRadioLosBlocked;
    }

    internal bool HasDirectLineOfSight(ScreenPlacement s, Vector3 ear)
        => OcclusionError is null && !ProbeOnePoint(s, 0, ear);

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
