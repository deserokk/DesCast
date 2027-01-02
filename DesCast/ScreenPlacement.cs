using System;
using System.Collections.Generic;
using System.Numerics;
using Newtonsoft.Json;

namespace DesCast;

[Serializable]
public class ScreenPlacement
{

    public string Name { get; set; } = "Screen";

    public enum EmitterKind
    {
        Video = 0,
        Info = 1,
        Music = 2,
        Dampener = 3,
        HouseLight = 4,
        PropSwap = 5,
        GlassPane = 6,
        SkySwap = 7,
        Whiteboard = 8,
    }

    public enum BoardSurface
    {
        MatteWhite = 0,
        Chalkboard = 1,
        DarkSlate = 2,
    }

    public enum BoardFrameStyle
    {
        None = 0,
        Aluminum = 1,
        MatteBlack = 2,
        Wood = 3,
    }

    public enum BoardInkStyle
    {
        None = 0,
        Marker = 1,
        Chalk = 2,
    }

    public enum DrawPermission
    {
        Off = 0,
        Editors = 1,
        Everyone = 2,
    }

    public enum IdleScreenMode
    {
        NoSource = 0,
        DvdBounce = 1,
    }

    public enum HouseLightShape
    {
        Spot = 0,
        Flat = 1,
        Point = 2,
    }

    public enum HouseLightFixture
    {
        None = 0,
        SquareCeilingLamp = 1,
    }

    public enum HouseLightEffect
    {
        None = 0,
        Pulse = 1,
        Strobe = 2,
        ColorCycle = 3,
        Sweep = 4,
        Orbit = 5,
    }

    public enum ThicknessStyle
    {
        Box = 0,
        Cutout = 1,
        NeonRelief = 2,
    }

    public enum MountStyle
    {
        None = 0,
        MetalRails = 1,
        AcrylicSheet = 2,
    }

    public enum DoorMotion
    {
        None = 0,
        Slide = 1,
        Swing = 2,
    }

    public enum DoorTriggerMode
    {
        Manual = 0,
        Proximity = 1,
    }

    public enum DoorHandleStyle
    {
        None = 0,
        PullBar = 1,
        Knob = 2,
    }

    public enum DoorHandleFinish
    {
        Steel = 0,
        MatteBlack = 1,
        Brass = 2,
    }

    public enum DoorSoundStyle
    {
        None = 0,
        GlassSlide = 1,
        WoodSwing = 2,
        SciFiSlide = 3,
    }

    public EmitterKind Kind { get; set; } = EmitterKind.Video;

    public IdleScreenMode IdleMode { get; set; } = IdleScreenMode.NoSource;

    public bool IdleAutoOff { get; set; } = true;

    public string Channel { get; set; } = string.Empty;

    public string BoostChannel { get; set; } = string.Empty;

    [NonSerialized] internal bool BoostActive;

    public static bool TryResolveBoostChannel(string? raw, out string channel)
    {
        var norm = NormaliseChannel(raw);
        if (norm.Length == 0)
        {
            channel = string.Empty;
            return false;
        }
        channel = string.Equals(norm, "main", StringComparison.Ordinal) ? string.Empty : norm;
        return true;
    }

    public static string NormaliseChannel(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        Span<char> buf = stackalloc char[32];
        var n = 0;
        var trimmed = raw.Trim();
        for (var i = 0; i < trimmed.Length && n < 32; i++)
        {
            var c = trimmed[i];
            if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_' || c == '-')
                buf[n++] = c;
            else if (c >= 'A' && c <= 'Z')
                buf[n++] = (char)(c + ('a' - 'A'));
        }
        return n == 0 ? string.Empty : new string(buf[..n]);
    }

    [NonSerialized] internal VolumeKeyCache? CachedVolumeKey;

    internal sealed class VolumeKeyCache
    {
        internal ulong House;
        internal Vector3 Pos;
        internal string Key = string.Empty;
    }

    public Vector3 Position { get; set; } = Vector3.Zero;

    public Vector3 RotationDegrees { get; set; } = Vector3.Zero;

    public float Width { get; set; } = 3.0f;

    public float Height { get; set; } = 1.6875f;

    public float Depth { get; set; } = 4.0f;

    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public List<string> AllowedDevices { get; set; } = new();

    public float DampenerStrength { get; set; } = 100f;

    public float DampenerAggression { get; set; } = 50f;

    public bool DampenerContainInside { get; set; } = false;

    public static float DampenerRampSeconds(float aggression)
    {
        var a = Math.Clamp(aggression / 100f, 0f, 1f);
        if (a >= 0.999f) return 0f;
        return MathF.Pow(1f - a, 2.0f) * 10.0f;
    }

    public string PriorityGroup { get; set; } = string.Empty;

    public int Priority { get; set; } = 0;

    [NonSerialized] internal bool PriorityDucked;
    [NonSerialized] internal float PriorityGain = 1f;
    [NonSerialized] internal bool DampenerContainsEar;

    public bool AmbientLight { get; set; } = true;

    public Vector3 LightColor { get; set; } = new(1.0f, 0.88f, 0.72f);

    public float LightIntensity { get; set; } = 1.6f;

    public float LightRange { get; set; } = 8.0f;

    public HouseLightShape LightShape { get; set; } = HouseLightShape.Spot;

    public float LightAngle { get; set; } = 75f;

    public float LightSoftness { get; set; } = 45f;

    public float LightWidth { get; set; } = 3.0f;

    public float LightHeight { get; set; } = 3.0f;

    public float LightFalloff { get; set; } = 1.5f;

    public bool LightSpecular { get; set; } = false;

    public bool LightShadows { get; set; } = false;

    public float LightOffset { get; set; } = 0.5f;

    public float LightFadeSeconds { get; set; } = 2.5f;

    public HouseLightFixture LightFixture { get; set; } = HouseLightFixture.None;

    public float LightFixtureSize { get; set; } = 0.70f;

    public bool LightVolumetric { get; set; } = false;

    public float LightBeamDensity { get; set; } = 0.45f;

    public string LightGroup { get; set; } = string.Empty;

    public HouseLightEffect LightEffect { get; set; } = HouseLightEffect.None;

    public float LightEffectSpeed { get; set; } = 120f;

    public float LightSweepAngle { get; set; } = 35f;

    public float LightPhaseOffset { get; set; } = 0f;

    public float NeonGlow { get; set; } = 0f;

    public string PropSwapId { get; set; } = PropSwapManager.DefaultPresetId;

    public string SkyPresetId { get; set; } = SkyManager.DefaultPresetId;

    public bool SkyTimeLocked { get; set; } = false;

    public float SkyTimeHour { get; set; } = 21.0f;

    public float SkyBrightness { get; set; } = 1.0f;

    public float SkyLightBlend { get; set; } = 0f;

    public float SkyFogBlend { get; set; } = 0f;

    [NonSerialized] internal float LastFade = 1f;
    [NonSerialized] internal bool LightDimmed;

    public bool FitToImage { get; set; } = false;

    public bool Enabled { get; set; } = true;

    public bool Powered { get; set; } = true;

    public float Opacity { get; set; } = 1.0f;

    public static readonly (string Name, float W, float H)[] AspectPresets =
    {

        ("Widescreen TV  (16:9)",      16f, 9f),
        ("Cinema screen  (21:9)",      21f, 9f),
        ("Old TV  (4:3)",               4f, 3f),
        ("Square  (1:1)",               1f, 1f),
        ("Long banner  (3:1)",          3f, 1f),
        ("Phone / standee  (9:16)",     9f, 16f),
        ("Tall picture  (3:4)",         3f, 4f),
        ("Movie poster  (2:3)",         2f, 3f),
        ("Sheet of paper, upright",   210f, 297f),
        ("Sheet of paper, sideways",  297f, 210f),
        ("US Letter, upright",        8.5f, 11f),
    };

    public string DescribeAspect(float imageAspect)
    {
        var h = HeightFor(imageAspect);
        if (h <= 0.0001f) return "—";

        var ratio = WidthFor(imageAspect) / h;

        foreach (var (name, pw, ph) in AspectPresets)
            if (MathF.Abs(ratio - pw / ph) < 0.01f) return name;

        return $"{ratio:0.00} : 1";
    }

    public enum Fitting
    {

        Stretch,

        Fill,

        Letterbox,
    }

    public Fitting Fit { get; set; } = Fitting.Letterbox;

    public float Contrast { get; set; } = 1.0f;

    public float Saturation { get; set; } = 1.0f;

    public Vector3 Tint { get; set; } = Vector3.One;

    public float Thickness { get; set; } = 0f;

    public Vector3 EdgeColour { get; set; } = new(0.10f, 0.10f, 0.11f);

    public ThicknessStyle EdgeStyle { get; set; } = ThicknessStyle.Box;

    public MountStyle Mount { get; set; } = MountStyle.None;

    public float MountWidth { get; set; } = 0.85f;

    public float MountHeight { get; set; } = 0.85f;

    public float MountAngle { get; set; } = 0f;

    public int MountRungs { get; set; } = 2;

    public float MountStandoff { get; set; } = 0f;

    public float GlassClarity { get; set; } = 0.08f;

    public float GlassFrost { get; set; } = 0f;

    public float GlassReflect { get; set; } = 0.65f;

    public float GlassRain { get; set; } = 0f;

    public float GlassRainSpeed { get; set; } = 1.0f;

    public float GlassRainSill { get; set; } = 0f;

    public float GlassRainStatic { get; set; } = 0.35f;

    [NonSerialized]
    internal bool LoadLosVisible;

    public enum GlassFrameMaterial { Metal = 0, Wood = 1 }

    public int GlassFrameSides { get; set; } = 0;

    public float GlassFrameWidth { get; set; } = 0.035f;

    public GlassFrameMaterial GlassFrameStyle { get; set; } = GlassFrameMaterial.Metal;

    public Vector3 GlassFrameColor { get; set; } = new(0.16f, 0.17f, 0.19f);

    public float CurveDegrees { get; set; } = 0f;

    public bool Collision { get; set; } = false;

    public DoorMotion DoorMode { get; set; } = DoorMotion.None;
    public DoorTriggerMode DoorTrigger { get; set; } = DoorTriggerMode.Manual;
    public bool DoorSlideReverse { get; set; } = false;
    public float DoorSlideFraction { get; set; } = 0.95f;
    public float DoorSlideOffset { get; set; } = -0.06f;
    public bool DoorHingeRight { get; set; } = false;
    public float DoorSwingAngle { get; set; } = 90f;
    public float DoorSpeedSeconds { get; set; } = 0.60f;
    public float DoorProximityRange { get; set; } = 2.2f;
    public float DoorAutoCloseSeconds { get; set; } = 2.5f;
    public string DoorGroup { get; set; } = string.Empty;
    public DoorHandleStyle DoorHandle { get; set; } = DoorHandleStyle.None;
    public DoorHandleFinish DoorHandleMetal { get; set; } = DoorHandleFinish.Steel;
    public bool DoorHandleFlip { get; set; } = false;
    public float DoorHandleHeight { get; set; } = -0.08f;
    public DoorSoundStyle DoorSound { get; set; } = DoorSoundStyle.None;

    [NonSerialized] internal bool DoorIsOpen;
    [NonSerialized] internal float DoorOpenAmount;

    internal bool IsDoor => Kind is EmitterKind.GlassPane or EmitterKind.Info && DoorMode != DoorMotion.None;

    internal string DoorStateKey()
        => !string.IsNullOrWhiteSpace(DoorGroup) ? "grp:" + NormaliseChannel(DoorGroup) : Name.Trim();

    public BoardSurface BoardStyle { get; set; } = BoardSurface.MatteWhite;
    public BoardInkStyle BoardInk { get; set; } = BoardInkStyle.Marker;
    public BoardFrameStyle BoardFrame { get; set; } = BoardFrameStyle.Aluminum;

    public static BoardInkStyle DefaultInkForSurface(BoardSurface surface)
        => surface == BoardSurface.MatteWhite ? BoardInkStyle.Marker : BoardInkStyle.Chalk;
    public bool BoardTray { get; set; } = true;
    public float BoardSheen { get; set; } = 0.55f;
    public bool BoardShared { get; set; } = true;
    public DrawPermission DrawMode { get; set; } = DrawPermission.Off;
    public bool ClearDrawingOnTrackChange { get; set; } = true;

    public float EngageRange { get; set; } = -1f;

    public float EffectiveEngageRange()
    {
        if (EngageRange >= 0f) return Math.Clamp(EngageRange, 0f, 15f);
        return Kind == EmitterKind.Whiteboard ? 5.0f : 0f;
    }

    public bool HasFocusCameraPreset { get; set; }
    public Vector3 FocusCameraPos { get; set; }
    public Vector3 FocusCameraLookAt { get; set; }

    internal string BoardStateKey()
    {
        var trimmed = Name?.Trim() ?? string.Empty;
        return trimmed.Length > 0
            ? trimmed
            : $"board_{Position.X:F2}_{Position.Y:F2}_{Position.Z:F2}";
    }

    public float EdgeSoftness { get; set; } = 0f;

    public float Brightness { get; set; } = 1.0f;

    public ulong HouseId { get; set; }

    public short Ward { get; set; } = -1;
    public short Plot { get; set; } = -1;
    public short Room { get; set; } = -1;

    public string ImagePath { get; set; } = string.Empty;

    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public List<string> Sources { get; set; } = new();

    public enum Transition
    {
        Cut,
        Crossfade,
        WipeDown,
        WipeUp,
        WipeRight,
        WipeLeft,
    }

    public Transition Change { get; set; } = Transition.Crossfade;

    public float ChangeSeconds { get; set; } = 0.8f;

    public float DwellSeconds { get; set; } = 15f;

    public int SlideIndexAt(DateTimeOffset now)
    {
        if (Sources.Count <= 1) return 0;
        var dwell = MathF.Max(DwellSeconds, 1f);
        return (int)(now.ToUnixTimeMilliseconds() / 1000.0 / dwell % Sources.Count);
    }

    public string CurrentSource(DateTimeOffset now)
        => Sources.Count == 0 ? string.Empty : Sources[SlideIndexAt(now)];

    public string NextSource(DateTimeOffset now)
        => Sources.Count <= 1 ? string.Empty : Sources[(SlideIndexAt(now) + 1) % Sources.Count];

    public float ChangeProgressAt(DateTimeOffset now, int slideCount)
    {
        if (slideCount <= 1 || Change == Transition.Cut) return 0f;

        var dwell = MathF.Max(DwellSeconds, 1f);
        var fade = Math.Clamp(ChangeSeconds, 0f, dwell * 0.9f);
        if (fade <= 0.001f) return 0f;

        var seconds = now.ToUnixTimeMilliseconds() / 1000.0;
        var into = (float)(seconds % dwell);

        var start = dwell - fade;
        return into < start ? 0f : Math.Clamp((into - start) / fade, 0f, 1f);
    }

    public bool MigrateSources()
    {
        if (Sources.Count > 0 || string.IsNullOrWhiteSpace(ImagePath)) return false;
        Sources.Add(ImagePath);
        ImagePath = string.Empty;
        return true;
    }

    public Matrix4x4 RotationMatrix => Matrix4x4.CreateFromYawPitchRoll(
        RotationDegrees.Y * MathF.PI / 180f,
        RotationDegrees.X * MathF.PI / 180f,
        RotationDegrees.Z * MathF.PI / 180f);

    internal SpatialAim? Audio;

    public Vector3 AxisX => Vector3.Transform(Vector3.UnitX * (Width * 0.5f), RotationMatrix);

    public Vector3 AxisY => Vector3.Transform(Vector3.UnitY * (Height * 0.5f), RotationMatrix);

    public Vector3 AxisZ => Vector3.Transform(Vector3.UnitZ * (Depth * 0.5f), RotationMatrix);

    public bool ContainsPoint(Vector3 point)
    {
        var rot = RotationMatrix;
        var ux = Vector3.Transform(Vector3.UnitX, rot);
        var uy = Vector3.Transform(Vector3.UnitY, rot);
        var uz = Vector3.Transform(Vector3.UnitZ, rot);
        var delta = point - Position;
        return MathF.Abs(Vector3.Dot(delta, ux)) <= Width * 0.5f
            && MathF.Abs(Vector3.Dot(delta, uy)) <= Height * 0.5f
            && MathF.Abs(Vector3.Dot(delta, uz)) <= Depth * 0.5f;
    }

    public float WidthFor(float imageAspect)
    {
        if (!FitToImage || imageAspect <= 0.0001f || Height <= 0.0001f) return Width;
        var h = Width / imageAspect;
        return h > Height ? Height * imageAspect : Width;
    }

    public float HeightFor(float imageAspect)
    {
        if (!FitToImage || imageAspect <= 0.0001f) return Height;
        var h = Width / imageAspect;
        return Height > 0.0001f && h > Height ? Height : h;
    }

    public Vector3 AxisXFor(float imageAspect)
        => Vector3.Transform(Vector3.UnitX * (WidthFor(imageAspect) * 0.5f), RotationMatrix);

    public Vector3 AxisYFor(float imageAspect)
        => Vector3.Transform(Vector3.UnitY * (HeightFor(imageAspect) * 0.5f), RotationMatrix);

    public Vector3 Normal => Vector3.Normalize(Vector3.Cross(AxisX, AxisY));

    public void FaceToward(Vector3 target)
    {
        var d = target - Position;
        d.Y = 0f;
        if (d.LengthSquared() < 1e-6f) return;
        d = Vector3.Normalize(d);
        RotationDegrees = new Vector3(0f, MathF.Atan2(d.X, d.Z) * 180f / MathF.PI, 0f);
    }

    public void SnapYawTo90()
    {
        var snapped = MathF.Round(RotationDegrees.Y / 90f) * 90f;
        snapped %= 360f;
        if (snapped > 180f) snapped -= 360f;
        else if (snapped <= -180f) snapped += 360f;
        if (MathF.Abs(snapped) < 0.001f) snapped = 0f;
        RotationDegrees = RotationDegrees with { Y = snapped };
    }

    public void AimToward(Vector3 target)
    {
        var d = target - Position;
        if (d.LengthSquared() < 1e-6f) return;
        d = Vector3.Normalize(d);
        var yaw = MathF.Atan2(d.X, d.Z) * 180f / MathF.PI;
        var pitch = Math.Clamp(-MathF.Asin(Math.Clamp(d.Y, -1f, 1f)) * 180f / MathF.PI, -90f, 90f);
        RotationDegrees = new Vector3(pitch, yaw, 0f);
    }

    public static void EvaluateLightEffect(
        ScreenPlacement s,
        long nowMs,
        bool allowFlashing,
        out Matrix4x4 rotMatrix,
        out Vector3 color,
        out float levelMult,
        out bool fastModulation)
    {
        rotMatrix = s.RotationMatrix;
        color = Vector3.Clamp(s.LightColor, Vector3.Zero, Vector3.One);
        levelMult = 1f;
        fastModulation = false;

        if (s.LightEffect == HouseLightEffect.None) return;

        var bpm = Math.Clamp(s.LightEffectSpeed, 20f, 240f);
        var phase = Math.Clamp(s.LightPhaseOffset, 0f, 1f);
        var beats = (nowMs / 1000.0) * (bpm / 60.0) + phase;
        var frac = (float)(beats - Math.Floor(beats));

        switch (s.LightEffect)
        {
            case HouseLightEffect.Pulse:
                levelMult = 0.25f + 0.75f * (0.5f + 0.5f * MathF.Sin(frac * MathF.Tau));
                fastModulation = true;
                break;

            case HouseLightEffect.Strobe:
                if (!allowFlashing)
                {
                    var sf = (float)(((nowMs / 1000.0) * 0.5 + phase) % 1.0);
                    if (sf < 0f) sf += 1f;
                    levelMult = 0.45f + 0.55f * (0.5f + 0.5f * MathF.Sin(sf * MathF.Tau));
                }
                else
                {
                    levelMult = frac < 0.25f ? 1f : 0f;
                }
                fastModulation = true;
                break;

            case HouseLightEffect.ColorCycle:
            {
                var hue = (float)(((beats / 8.0) % 1.0 + 1.0) % 1.0);
                color = HsvToRgb(hue, 0.92f, 1.0f);
                break;
            }

            case HouseLightEffect.Sweep:
            {
                var amp = Math.Clamp(s.LightSweepAngle, 5f, 85f) * (MathF.PI / 180f);
                var pan = MathF.Sin((float)((beats / 4.0) * MathF.Tau)) * amp;
                rotMatrix = Matrix4x4.CreateRotationY(pan) * s.RotationMatrix;
                break;
            }

            case HouseLightEffect.Orbit:
            {
                var amp = Math.Clamp(s.LightSweepAngle, 5f, 85f) * (MathF.PI / 180f);
                var a = (float)((beats / 4.0) * MathF.Tau);
                var pan = MathF.Sin(a) * amp;
                var tilt = MathF.Sin(a * 2f) * (amp * 0.5f);
                rotMatrix = Matrix4x4.CreateRotationX(tilt) * Matrix4x4.CreateRotationY(pan) * s.RotationMatrix;
                break;
            }
        }
    }

    private static Vector3 HsvToRgb(float h, float s, float v)
    {
        var i = (int)MathF.Floor(h * 6f);
        var f = h * 6f - i;
        var p = v * (1f - s);
        var q = v * (1f - f * s);
        var t = v * (1f - (1f - f) * s);
        return (i % 6) switch
        {
            0 => new Vector3(v, t, p),
            1 => new Vector3(q, v, p),
            2 => new Vector3(p, v, t),
            3 => new Vector3(p, q, v),
            4 => new Vector3(t, p, v),
            _ => new Vector3(v, p, q),
        };
    }

    public ScreenPlacement Clone() => (ScreenPlacement)MemberwiseClone();
}
