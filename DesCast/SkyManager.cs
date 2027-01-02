using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using Dalamud.Game;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Graphics.Environment;
using FFXIVClientStructs.FFXIV.Client.System.Framework;

namespace DesCast;

[StructLayout(LayoutKind.Explicit, Size = 0x2F8)]
internal struct RawEnvState
{
    [FieldOffset(0x008)] public uint SkyTextureID;
    [FieldOffset(0x020)] public RawEnvLighting Lighting;
    [FieldOffset(0x098)] public RawEnvStars Stars;
    [FieldOffset(0x0C0)] public RawEnvFog Fog;
    [FieldOffset(0x148)] public RawEnvClouds Clouds;
    [FieldOffset(0x12C)] public float Rain;
    [FieldOffset(0x224)] public EnvColorFilterParameters ColorFilter;
}

[StructLayout(LayoutKind.Explicit, Size = 0x40)]
internal struct RawEnvLighting
{
    [FieldOffset(0x00)] public Vector3 SunlightColor;
    [FieldOffset(0x0C)] public Vector3 MoonlightColor;
    [FieldOffset(0x18)] public Vector3 AmbientColor;
    [FieldOffset(0x24)] public float Unknown1;
    [FieldOffset(0x28)] public float AmbientLightScale;
    [FieldOffset(0x2C)] public float AmbientSaturation;
    [FieldOffset(0x30)] public float Unknown2;
    [FieldOffset(0x34)] public float LightDistance;
    [FieldOffset(0x38)] public float Unknown4;
}

[StructLayout(LayoutKind.Explicit, Size = 0x28)]
internal struct RawEnvStars
{
    [FieldOffset(0x00)] public float ConstellationIntensity;
    [FieldOffset(0x04)] public float ConstellationCount;
    [FieldOffset(0x08)] public float StarCount;
    [FieldOffset(0x0C)] public float GalaxyIntensity;
    [FieldOffset(0x10)] public float StarIntensity;
    [FieldOffset(0x14)] public Vector4 MoonColor;
    [FieldOffset(0x24)] public float MoonBrightness;
}

[StructLayout(LayoutKind.Explicit, Size = 0x28)]
internal struct RawEnvFog
{
    [FieldOffset(0x00)] public Vector4 Color;
    [FieldOffset(0x10)] public float Distance;
    [FieldOffset(0x14)] public float Thickness;
    [FieldOffset(0x18)] public float SkySmoothness;
    [FieldOffset(0x1C)] public float SkyOpacity;
    [FieldOffset(0x20)] public float FogOpacity;
    [FieldOffset(0x24)] public float SunVisibility;
}

[StructLayout(LayoutKind.Explicit, Size = 0x28)]
internal struct RawEnvClouds
{
    [FieldOffset(0x00)] public Vector3 CloudColor1;
    [FieldOffset(0x0C)] public Vector3 CloudColor2;
    [FieldOffset(0x18)] public float ShadowStop;
    [FieldOffset(0x1C)] public float CloudHeight;
    [FieldOffset(0x20)] public uint CloudTexture;
    [FieldOffset(0x24)] public uint CloudSideTexture;
}

internal sealed class EnvbTimeline
{
    private const uint MagicEnvb = 0x42564E45u;
    private const uint MagicEnvs = 0x53564E45u;
    private const uint MarkerV700 = 0x56373030u;
    private const float DaySeconds = 86400f;

    internal readonly struct LightingSample
    {
        public readonly float TimeSeconds;
        public readonly Vector3 SunlightColor;
        public readonly Vector3 MoonlightColor;
        public readonly Vector3 AmbientColor;
        public readonly float AmbientLightScale;
        public readonly float AmbientSaturation;
        public readonly float HueShift;

        public LightingSample(
            float timeSeconds,
            Vector3 sunlightColor,
            Vector3 moonlightColor,
            Vector3 ambientColor,
            float ambientLightScale,
            float ambientSaturation,
            float hueShift)
        {
            TimeSeconds = timeSeconds;
            SunlightColor = sunlightColor;
            MoonlightColor = moonlightColor;
            AmbientColor = ambientColor;
            AmbientLightScale = ambientLightScale;
            AmbientSaturation = ambientSaturation;
            HueShift = hueShift;
        }
    }

    internal readonly struct CloudSample
    {
        public readonly float TimeSeconds;
        public readonly uint MainCloud;
        public readonly uint AltCloud;
        public readonly float MainIntensity;
        public readonly float AltIntensity;
        public readonly Vector3 DiffuseColor;
        public readonly Vector3 AmbientColor;

        public CloudSample(
            float timeSeconds,
            uint mainCloud,
            uint altCloud,
            float mainIntensity,
            float altIntensity,
            Vector3 diffuseColor,
            Vector3 ambientColor)
        {
            TimeSeconds = timeSeconds;
            MainCloud = mainCloud;
            AltCloud = altCloud;
            MainIntensity = mainIntensity;
            AltIntensity = altIntensity;
            DiffuseColor = diffuseColor;
            AmbientColor = ambientColor;
        }
    }

    internal readonly struct StarSample
    {
        public readonly float TimeSeconds;
        public readonly float AIntensity;
        public readonly float BIntensity;
        public readonly float CIntensity;
        public readonly float Unknown;
        public readonly Vector4 MoonColor;
        public readonly float Unknown2;
        public readonly float ProceduralStarIntensity;

        public StarSample(
            float timeSeconds,
            float aIntensity,
            float bIntensity,
            float cIntensity,
            float unknown,
            Vector4 moonColor,
            float unknown2,
            float proceduralStarIntensity)
        {
            TimeSeconds = timeSeconds;
            AIntensity = aIntensity;
            BIntensity = bIntensity;
            CIntensity = cIntensity;
            Unknown = unknown;
            MoonColor = moonColor;
            Unknown2 = unknown2;
            ProceduralStarIntensity = proceduralStarIntensity;
        }
    }

    internal readonly struct VerticalFogSample
    {
        public readonly float TimeSeconds;
        public readonly Vector4 Color;
        public readonly float StartDistance;
        public readonly float Intensity0;
        public readonly float FadeDistance;
        public readonly float Intensity1;
        public readonly float Parameter;
        public readonly float Blend;

        public VerticalFogSample(
            float timeSeconds,
            Vector4 color,
            float startDistance,
            float intensity0,
            float fadeDistance,
            float intensity1,
            float parameter,
            float blend)
        {
            TimeSeconds = timeSeconds;
            Color = color;
            StartDistance = startDistance;
            Intensity0 = intensity0;
            FadeDistance = fadeDistance;
            Intensity1 = intensity1;
            Parameter = parameter;
            Blend = blend;
        }
    }

    internal struct EvalResult
    {
        public uint SkyTextureId;
        public bool HasLighting;
        public LightingSample Lighting;
        public bool HasClouds;
        public CloudSample Clouds;
        public bool HasStars;
        public StarSample Stars;
        public bool HasFog;
        public VerticalFogSample Fog;
    }

    public string Path { get; }
    public uint WeatherId { get; }
    public uint SkyTextureId { get; }
    public bool HasLighting => lightingKeys.Length > 0;
    public bool HasClouds => cloudKeys.Length > 0;
    public bool HasStars => starKeys.Length > 0;
    public bool HasFog => fogKeys.Length > 0;

    private readonly LightingSample[] lightingKeys;
    private readonly CloudSample[] cloudKeys;
    private readonly StarSample[] starKeys;
    private readonly VerticalFogSample[] fogKeys;

    private EnvbTimeline(
        string path,
        uint weatherId,
        uint skyTextureId,
        LightingSample[] lightingKeys,
        CloudSample[] cloudKeys,
        StarSample[] starKeys,
        VerticalFogSample[] fogKeys)
    {
        Path = path;
        WeatherId = weatherId;
        SkyTextureId = skyTextureId;
        this.lightingKeys = lightingKeys;
        this.cloudKeys = cloudKeys;
        this.starKeys = starKeys;
        this.fogKeys = fogKeys;
    }

    public static EnvbTimeline? TryLoad(IDataManager data, string path, uint targetWeatherId, out string? error)
    {
        error = null;
        try
        {
            var file = data.GetFile(path);
            if (file == null || file.Data == null || file.Data.Length < 0x24)
            {
                error = $"file missing or too small: '{path}'";
                return null;
            }

            var b = file.Data;
            if (ReadU32(b, 0x00) != MagicEnvb || ReadU32(b, 0x0C) != MagicEnvs)
            {
                error = $"invalid ENVB/ENVS header in '{path}'";
                return null;
            }

            var weatherCount = ReadU32(b, 0x1C);
            if (weatherCount == 0 || 0x24L + weatherCount * 16L > b.Length)
            {
                error = $"bad weatherCount={weatherCount} in '{path}'";
                return null;
            }

            var matchedBase = -1;
            uint matchedWeatherId = 0;
            for (uint w = 0; w < weatherCount; w++)
            {
                var wBase = 0x24 + (int)w * 16;
                var wid = ReadU32(b, wBase + 8);
                if (wid == targetWeatherId)
                {
                    matchedBase = wBase;
                    matchedWeatherId = wid;
                    break;
                }
            }

            if (matchedBase < 0)
            {
                error = $"weatherId={targetWeatherId} not found in '{path}'";
                return null;
            }

            var tStart = matchedBase + ReadI32(b, matchedBase + 0);
            var trackCount = ReadU32(b, matchedBase + 4);
            var footerPos = matchedBase + ReadI32(b, matchedBase + 12);
            if (tStart < 0 || tStart + trackCount * 12L > b.Length || footerPos < 0 || footerPos + 12 > b.Length)
            {
                error = $"weather section bounds invalid in '{path}'";
                return null;
            }

            var skyTextureId = ReadU32(b, footerPos + 4);
            var lights = new List<LightingSample>();
            var clouds = new List<CloudSample>();
            var stars = new List<StarSample>();
            var fogs = new List<VerticalFogSample>();

            for (uint t = 0; t < trackCount; t++)
            {
                var tb = tStart + (int)t * 12;
                var dataPos = tb + ReadI32(b, tb + 0);
                var kfCount = ReadU32(b, tb + 4);
                var trackType = ReadU32(b, tb + 8);
                if (kfCount == 0 || dataPos < 0 || dataPos + kfCount * 4L > b.Length)
                    continue;

                if (trackType == 0)
                {
                    for (uint k = 0; k < kfCount; k++)
                    {
                        var kf = dataPos + ReadI32(b, dataPos + (int)k * 4);
                        if (kf < 0 || kf + 44 > b.Length) continue;
                        var timeSec = ReadF32(b, kf);
                        var sunCol = ReadPackedRgbIntensity(b, kf + ReadI32(b, kf + 4));
                        var ambScale = ReadF32(b, kf + 8);
                        var ambSat = ReadF32(b, kf + 12);
                        var ambCol = ReadPackedRgbIntensity(b, kf + ReadI32(b, kf + 20));
                        var moonCol = ReadPackedRgbIntensity(b, kf + ReadI32(b, kf + 24));
                        var hueShift = 0f;
                        if (kf + 52 <= b.Length && ReadU32(b, kf + 44) == MarkerV700)
                            hueShift = ReadF32(b, kf + 48);
                        lights.Add(new LightingSample(timeSec, sunCol, moonCol, ambCol, ambScale, ambSat, hueShift));
                    }
                }
                else if (trackType == 2)
                {
                    for (uint k = 0; k < kfCount; k++)
                    {
                        var kf = dataPos + ReadI32(b, dataPos + (int)k * 4);
                        if (kf < 0 || kf + 28 > b.Length) continue;
                        var timeSec = ReadF32(b, kf);
                        var mainCloud = ReadU32(b, kf + 4);
                        var altCloud = ReadU32(b, kf + 8);
                        var mainIntensity = ReadF32(b, kf + 12);
                        var altIntensity = ReadF32(b, kf + 16);
                        var diffuseCol = ReadPackedRgbIntensity(b, kf + ReadI32(b, kf + 20));
                        var ambientCol = ReadPackedRgbIntensity(b, kf + ReadI32(b, kf + 24));
                        clouds.Add(new CloudSample(timeSec, mainCloud, altCloud, mainIntensity, altIntensity, diffuseCol, ambientCol));
                    }
                }
                else if (trackType == 12)
                {
                    for (uint k = 0; k < kfCount; k++)
                    {
                        var kf = dataPos + ReadI32(b, dataPos + (int)k * 4);
                        if (kf < 0 || kf + 32 > b.Length) continue;
                        var timeSec = ReadF32(b, kf);
                        var aInt = ReadF32(b, kf + 4);
                        var bInt = ReadF32(b, kf + 8);
                        var cInt = ReadF32(b, kf + 12);
                        var unk = ReadF32(b, kf + 16);
                        var moonCol = ReadPackedRgbaIntensity(b, kf + ReadI32(b, kf + 20));
                        var unk2 = ReadF32(b, kf + 24);
                        var procStar = ReadF32(b, kf + 28);
                        stars.Add(new StarSample(timeSec, aInt, bInt, cInt, unk, moonCol, unk2, procStar));
                    }
                }
                else if (trackType == 13)
                {
                    for (uint k = 0; k < kfCount; k++)
                    {
                        var kf = dataPos + ReadI32(b, dataPos + (int)k * 4);
                        if (kf < 0 || kf + 32 > b.Length) continue;
                        var timeSec = ReadF32(b, kf);
                        var fogCol = ReadPackedRgbaIntensity(b, kf + ReadI32(b, kf + 4));
                        var startDist = ReadF32(b, kf + 8);
                        var int0 = ReadF32(b, kf + 12);
                        var fadeDist = ReadF32(b, kf + 16);
                        var int1 = ReadF32(b, kf + 20);
                        var param = ReadF32(b, kf + 24);
                        var blend = ReadF32(b, kf + 28);
                        fogs.Add(new VerticalFogSample(timeSec, fogCol, startDist, int0, fadeDist, int1, param, blend));
                    }
                }
            }

            lights.Sort((x, y) => x.TimeSeconds.CompareTo(y.TimeSeconds));
            clouds.Sort((x, y) => x.TimeSeconds.CompareTo(y.TimeSeconds));
            stars.Sort((x, y) => x.TimeSeconds.CompareTo(y.TimeSeconds));
            fogs.Sort((x, y) => x.TimeSeconds.CompareTo(y.TimeSeconds));

            return new EnvbTimeline(
                path,
                matchedWeatherId,
                skyTextureId,
                lights.ToArray(),
                clouds.ToArray(),
                stars.ToArray(),
                fogs.ToArray());
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            return null;
        }
    }

    public EvalResult Evaluate(float dayTimeSeconds)
    {
        var t = WrapDayTime(dayTimeSeconds);
        EvalResult res = default;
        res.SkyTextureId = SkyTextureId;

        if (lightingKeys.Length > 0)
        {
            res.HasLighting = true;
            GetBracket(lightingKeys.Length, t, i => lightingKeys[i].TimeSeconds, out var a, out var b, out var u);
            var ka = lightingKeys[a];
            var kb = lightingKeys[b];
            res.Lighting = new LightingSample(
                t,
                Vector3.Lerp(ka.SunlightColor, kb.SunlightColor, u),
                Vector3.Lerp(ka.MoonlightColor, kb.MoonlightColor, u),
                Vector3.Lerp(ka.AmbientColor, kb.AmbientColor, u),
                Lerp(ka.AmbientLightScale, kb.AmbientLightScale, u),
                Lerp(ka.AmbientSaturation, kb.AmbientSaturation, u),
                Lerp(ka.HueShift, kb.HueShift, u));
        }

        if (cloudKeys.Length > 0)
        {
            res.HasClouds = true;
            GetBracket(cloudKeys.Length, t, i => cloudKeys[i].TimeSeconds, out var a, out var b, out var u);
            var ka = cloudKeys[a];
            var kb = cloudKeys[b];
            res.Clouds = new CloudSample(
                t,
                u < 0.5f ? ka.MainCloud : kb.MainCloud,
                u < 0.5f ? ka.AltCloud : kb.AltCloud,
                Lerp(ka.MainIntensity, kb.MainIntensity, u),
                Lerp(ka.AltIntensity, kb.AltIntensity, u),
                Vector3.Lerp(ka.DiffuseColor, kb.DiffuseColor, u),
                Vector3.Lerp(ka.AmbientColor, kb.AmbientColor, u));
        }

        if (starKeys.Length > 0)
        {
            res.HasStars = true;
            GetBracket(starKeys.Length, t, i => starKeys[i].TimeSeconds, out var a, out var b, out var u);
            var ka = starKeys[a];
            var kb = starKeys[b];
            res.Stars = new StarSample(
                t,
                Lerp(ka.AIntensity, kb.AIntensity, u),
                Lerp(ka.BIntensity, kb.BIntensity, u),
                Lerp(ka.CIntensity, kb.CIntensity, u),
                Lerp(ka.Unknown, kb.Unknown, u),
                Vector4.Lerp(ka.MoonColor, kb.MoonColor, u),
                Lerp(ka.Unknown2, kb.Unknown2, u),
                Lerp(ka.ProceduralStarIntensity, kb.ProceduralStarIntensity, u));
        }

        if (fogKeys.Length > 0)
        {
            res.HasFog = true;
            GetBracket(fogKeys.Length, t, i => fogKeys[i].TimeSeconds, out var a, out var b, out var u);
            var ka = fogKeys[a];
            var kb = fogKeys[b];
            res.Fog = new VerticalFogSample(
                t,
                Vector4.Lerp(ka.Color, kb.Color, u),
                Lerp(ka.StartDistance, kb.StartDistance, u),
                Lerp(ka.Intensity0, kb.Intensity0, u),
                Lerp(ka.FadeDistance, kb.FadeDistance, u),
                Lerp(ka.Intensity1, kb.Intensity1, u),
                Lerp(ka.Parameter, kb.Parameter, u),
                Lerp(ka.Blend, kb.Blend, u));
        }

        return res;
    }

    private static float WrapDayTime(float seconds)
    {
        if (!float.IsFinite(seconds)) return 0f;
        var m = seconds % DaySeconds;
        return m < 0f ? m + DaySeconds : m;
    }

    private static void GetBracket(int count, float t, Func<int, float> timeAt, out int a, out int b, out float u)
    {
        if (count <= 1)
        {
            a = 0;
            b = 0;
            u = 0f;
            return;
        }

        var firstT = timeAt(0);
        var lastT = timeAt(count - 1);
        if (t < firstT || t >= lastT)
        {
            a = count - 1;
            b = 0;
            var span = (DaySeconds - lastT) + firstT;
            if (span <= 0.001f) { u = 0f; return; }
            var dist = t >= lastT ? (t - lastT) : ((DaySeconds - lastT) + t);
            u = Math.Clamp(dist / span, 0f, 1f);
            return;
        }

        for (var i = 0; i < count - 1; i++)
        {
            var t0 = timeAt(i);
            var t1 = timeAt(i + 1);
            if (t >= t0 && t < t1)
            {
                a = i;
                b = i + 1;
                var span = t1 - t0;
                u = span <= 0.001f ? 0f : Math.Clamp((t - t0) / span, 0f, 1f);
                return;
            }
        }

        a = count - 1;
        b = count - 1;
        u = 0f;
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;

    private static uint ReadU32(byte[] b, int off)
        => off >= 0 && off + 4 <= b.Length ? BitConverter.ToUInt32(b, off) : 0u;

    private static int ReadI32(byte[] b, int off)
        => off >= 0 && off + 4 <= b.Length ? BitConverter.ToInt32(b, off) : 0;

    private static float ReadF32(byte[] b, int off)
    {
        if (off < 0 || off + 4 > b.Length) return 0f;
        var v = BitConverter.ToSingle(b, off);
        return float.IsFinite(v) ? v : 0f;
    }

    private static Vector3 ReadPackedRgbIntensity(byte[] b, int off)
    {
        if (off < 0 || off + 8 > b.Length) return Vector3.Zero;
        var intensity = ReadF32(b, off + 4);
        return new Vector3(b[off] / 255f, b[off + 1] / 255f, b[off + 2] / 255f) * intensity;
    }

    private static Vector4 ReadPackedRgbaIntensity(byte[] b, int off)
    {
        if (off < 0 || off + 8 > b.Length) return Vector4.Zero;
        var intensity = ReadF32(b, off + 4);
        return new Vector4(
            b[off] / 255f * intensity,
            b[off + 1] / 255f * intensity,
            b[off + 2] / 255f * intensity,
            b[off + 3] / 255f);
    }
}

internal sealed unsafe class SkyManager : IDisposable
{
    private const string UpdateEnvSig = "0F 10 42 08 0F 11 41 08 F2 0F 10 4A 18";
    private const long DaySecondsInt = 86400L;

    internal readonly record struct SkyPreset(
        string Id,
        string Label,
        string ShortLabel,
        string Description,
        string EnvbPath,
        uint WeatherId);

    internal const string DefaultPresetId = "garlemald_grey";

    internal static readonly SkyPreset[] Presets =
    {
        new(
            Id: "garlemald_grey",
            Label: "Garlemald Overcast",
            ShortLabel: "Garlemald Grey",
            Description: "Brooding grey overcast clouds with a moody rainy-day look even at midday.",
            EnvbPath: "bgcommon/env/global/ex4_genv/genv_mid_m5/genv_m5_fld/genv_m5f2.envb",
            WeatherId: 3),
        new(
            Id: "garlemald_fog",
            Label: "Garlemald Heavy Fog",
            ShortLabel: "Garlemald Fog",
            Description: "Thick muted grey sky with subdued low-contrast light.",
            EnvbPath: "bgcommon/env/global/ex4_genv/genv_mid_m5/genv_m5_fld/genv_m5f2.envb",
            WeatherId: 4),
        new(
            Id: "empyreum",
            Label: "Empyreum",
            ShortLabel: "Empyreum",
            Description: "Crisp mountain daylight and a deep starry night sky with drifting clouds.",
            EnvbPath: "bgcommon/env/global/ffxiv_genv/genv_roc_r1/genv_r1_hou/genv_r1h1.envb",
            WeatherId: 2),
        new(
            Id: "mist",
            Label: "Mist (Coastal Blue)",
            ShortLabel: "Mist",
            Description: "Bright coastal blue daytime sky and clear evening stars.",
            EnvbPath: "bgcommon/env/global/ffxiv_genv/genv_sea_s1/genv_s1_hou/genv_s1h1.envb",
            WeatherId: 2),
        new(
            Id: "ultimathule",
            Label: "Ultima Thule (Deep Space)",
            ShortLabel: "Ultima Thule",
            Description: "Deep cosmic space starfield outside the build.",
            EnvbPath: "bgcommon/env/global/ex4_genv/genv_uvs_u5/genv_u5_fld/genv_u5f2.envb",
            WeatherId: 2),
        new(
            Id: "mare",
            Label: "Mare Lamentorum (Moonlit Void)",
            ShortLabel: "Mare",
            Description: "Stark lunar void and crisp starfield.",
            EnvbPath: "bgcommon/env/global/ex4_genv/genv_uvs_u5/genv_u5_fld/genv_u5f1.envb",
            WeatherId: 2),
        new(
            Id: "elpis",
            Label: "Elpis (Golden Sky)",
            ShortLabel: "Elpis",
            Description: "Bright airy golden sky suited to open sunlit builds.",
            EnvbPath: "bgcommon/env/global/ex4_genv/genv_nvt_n5/genv_n5_fld/genv_n5f1.envb",
            WeatherId: 2),
        new(
            Id: "solution_nine",
            Label: "Solution Nine",
            ShortLabel: "Solution Nine",
            Description: "Sleek cyberpunk night sky from inside Solution Nine.",
            EnvbPath: "bgcommon/env/global/ex5_genv/genv_xkt_x6/genv_x6_twn/genv_x6t1.envb",
            WeatherId: 2),
        new(
            Id: "heritage_found",
            Label: "Heritage Found (Stormy Violet)",
            ShortLabel: "Heritage Found",
            Description: "Moody violet overcast sky from outside Solution Nine's dome.",
            EnvbPath: "bgcommon/env/global/ex5_genv/genv_xkt_x6/genv_x6_fld/genv_x6f2.envb",
            WeatherId: 3),
    };

    private sealed class ActiveSkyConfig
    {
        public string PresetId { get; init; } = string.Empty;
        public EnvbTimeline Target { get; init; } = null!;
        public bool TimeLocked { get; init; }
        public float LockedTimeSeconds { get; init; }
        public float SkyBrightness { get; init; }
        public float LightBlend { get; init; }
        public float FogBlend { get; init; }
    }

    private delegate nint UpdateEnvironmentDelegate(RawEnvState* dst, RawEnvState* src);

    private readonly IDataManager data;
    private readonly Hook<UpdateEnvironmentDelegate>? updateHook;
    private readonly bool[] presetAvailable;
    private readonly Dictionary<string, EnvbTimeline> timelineCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object lockObj = new();

    private volatile ActiveSkyConfig? activeConfig;
    private bool lastActive;
    private string lastPresetId = string.Empty;
    private bool lastTimeLocked;
    private float lastTimeHour;
    private float lastBrightness;
    private float lastLightBlend;
    private float lastFogBlend;
    private bool wasTimeLocked;
    private long hookCalls;
    private bool disposed;

    public string? Error { get; }
    public bool Available => updateHook != null;
    public nint SigAddress { get; }
    public bool HookEnabled => updateHook?.IsEnabled ?? false;
    public long HookCalls => Interlocked.Read(ref hookCalls);

    internal static SkyPreset? FindPreset(string? id)
    {
        var idx = PresetIndexOf(id);
        return idx >= 0 ? Presets[idx] : null;
    }

    internal static int PresetIndexOf(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return -1;
        var norm = id.Trim();
        for (var i = 0; i < Presets.Length; i++)
        {
            if (string.Equals(Presets[i].Id, norm, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    internal bool IsPresetAvailable(string? presetId)
    {
        if (!Available) return false;
        var idx = PresetIndexOf(string.IsNullOrWhiteSpace(presetId) ? DefaultPresetId : presetId);
        return idx >= 0 && presetAvailable[idx];
    }

    public SkyManager(ISigScanner sigScanner, IGameInteropProvider gameInterop, IDataManager data)
    {
        this.data = data;
        presetAvailable = new bool[Presets.Length];
        for (var i = 0; i < Presets.Length; i++)
        {
            try { presetAvailable[i] = data.FileExists(Presets[i].EnvbPath); }
            catch { presetAvailable[i] = false; }
        }

        try
        {
            if (sigScanner.TryScanText(UpdateEnvSig, out var addr) && addr != 0)
            {
                SigAddress = addr;
                updateHook = gameInterop.HookFromAddress<UpdateEnvironmentDelegate>(addr, DetourUpdateEnvironment);
            }
            else
            {
                Error = "UpdateEnvironment signature not found";
            }
        }
        catch (Exception ex)
        {
            Error = $"{ex.GetType().Name}: {ex.Message}";
            updateHook = null;
        }
    }

    public void SyncHouseSky(
        bool active,
        string? presetId,
        bool timeLocked,
        float timeHour,
        float skyBrightness,
        float lightBlend,
        float fogBlend)
    {
        var normPreset = string.IsNullOrWhiteSpace(presetId) ? DefaultPresetId : presetId.Trim().ToLowerInvariant();
        var clampedHour = WrapHour(timeHour);
        var clampedBright = Math.Clamp(float.IsFinite(skyBrightness) ? skyBrightness : 1f, 0f, 1.5f);
        var clampedLight = Math.Clamp(float.IsFinite(lightBlend) ? lightBlend : 0f, 0f, 1f);
        var clampedFog = Math.Clamp(float.IsFinite(fogBlend) ? fogBlend : 0f, 0f, 1f);

        if (active == lastActive
            && string.Equals(normPreset, lastPresetId, StringComparison.Ordinal)
            && timeLocked == lastTimeLocked
            && MathF.Abs(clampedHour - lastTimeHour) < 0.0005f
            && MathF.Abs(clampedBright - lastBrightness) < 0.0005f
            && MathF.Abs(clampedLight - lastLightBlend) < 0.0005f
            && MathF.Abs(clampedFog - lastFogBlend) < 0.0005f)
        {
            return;
        }

        lock (lockObj)
        {
            if (disposed) return;

            lastActive = active;
            lastPresetId = normPreset;
            lastTimeLocked = timeLocked;
            lastTimeHour = clampedHour;
            lastBrightness = clampedBright;
            lastLightBlend = clampedLight;
            lastFogBlend = clampedFog;

            if (!active || updateHook == null)
            {
                activeConfig = null;
                DisableHookLocked();
                if (wasTimeLocked)
                {
                    wasTimeLocked = false;
                    RestoreEorzeaTime();
                }
                return;
            }

            var idx = PresetIndexOf(normPreset);
            var preset = idx >= 0 ? Presets[idx] : Presets[0];
            var cacheKey = $"{preset.EnvbPath}#{preset.WeatherId}";
            if (!timelineCache.TryGetValue(cacheKey, out var timeline))
            {
                timeline = EnvbTimeline.TryLoad(data, preset.EnvbPath, preset.WeatherId, out _);
                if (timeline == null)
                {
                    activeConfig = null;
                    DisableHookLocked();
                    if (wasTimeLocked)
                    {
                        wasTimeLocked = false;
                        RestoreEorzeaTime();
                    }
                    return;
                }
                timelineCache[cacheKey] = timeline;
            }

            if (wasTimeLocked && !timeLocked)
                RestoreEorzeaTime();
            wasTimeLocked = timeLocked;

            activeConfig = new ActiveSkyConfig
            {
                PresetId = preset.Id,
                Target = timeline,
                TimeLocked = timeLocked,
                LockedTimeSeconds = clampedHour * 3600f,
                SkyBrightness = clampedBright,
                LightBlend = clampedLight,
                FogBlend = clampedFog,
            };
            EnableHookLocked();
        }
    }

    public string DescribeStatus()
    {
        var cfg = activeConfig;
        var core = string.Create(CultureInfo.InvariantCulture,
            $"sigAddr=0x{SigAddress:X} hookAvailable={Available} hookEnabled={HookEnabled} hookCalls={HookCalls} " +
            $"preset={(cfg?.PresetId ?? "off")} locked={(cfg?.TimeLocked ?? false)} " +
            $"bright={(cfg?.SkyBrightness ?? 1f):0.00} light={(cfg?.LightBlend ?? 0f):0.00} fog={(cfg?.FogBlend ?? 0f):0.00}");
        if (Error != null) core += $" err='{Error}'";
        return core;
    }

    private nint DetourUpdateEnvironment(RawEnvState* dst, RawEnvState* src)
    {
        var hook = updateHook;
        if (hook == null) return 0;

        var ret = hook.Original(dst, src);
        var cfg = activeConfig;
        if (cfg == null) return ret;

        var mgr = EnvManager.Instance();
        if (mgr == null || (nint)dst != (nint)mgr + 0x58) return ret;

        var hm = HousingManager.Instance();
        if (hm == null || !hm->IsInside()) return ret;

        Interlocked.Increment(ref hookCalls);

        var evalTime = mgr->DayTimeSeconds;
        if (cfg.TimeLocked)
        {
            evalTime = cfg.LockedTimeSeconds;
            mgr->DayTimeSeconds = evalTime;
        }

        var eval = cfg.Target.Evaluate(evalTime);
        dst->SkyTextureID = eval.SkyTextureId;

        var br = cfg.SkyBrightness;
        if (eval.HasStars)
        {
            dst->Stars.ConstellationIntensity = eval.Stars.AIntensity * br;
            dst->Stars.ConstellationCount = eval.Stars.BIntensity;
            dst->Stars.StarCount = eval.Stars.CIntensity;
            dst->Stars.GalaxyIntensity = eval.Stars.Unknown * br;
            dst->Stars.StarIntensity = eval.Stars.ProceduralStarIntensity * br;
            dst->Stars.MoonColor = new Vector4(
                eval.Stars.MoonColor.X * br,
                eval.Stars.MoonColor.Y * br,
                eval.Stars.MoonColor.Z * br,
                eval.Stars.MoonColor.W);
            dst->Stars.MoonBrightness = eval.Stars.Unknown2 * br;
        }
        else
        {
            dst->Stars = default;
        }

        if (eval.HasClouds)
        {
            dst->Clouds.CloudColor1 = eval.Clouds.DiffuseColor * br;
            dst->Clouds.CloudColor2 = eval.Clouds.AmbientColor * br;
            dst->Clouds.ShadowStop = eval.Clouds.AltIntensity;
            dst->Clouds.CloudHeight = eval.Clouds.MainIntensity;
            dst->Clouds.CloudTexture = eval.Clouds.MainCloud;
            dst->Clouds.CloudSideTexture = eval.Clouds.AltCloud;
        }
        else
        {
            dst->Clouds = default;
        }

        var fb = cfg.FogBlend;
        var dim = br < 1f ? Math.Clamp(1f - br, 0f, 1f) : 0f;
        if (eval.HasFog)
        {
            var cScale = br < 1f ? br * br : br;
            dst->Fog.Color = new Vector4(
                eval.Fog.Color.X * cScale,
                eval.Fog.Color.Y * cScale,
                eval.Fog.Color.Z * cScale,
                eval.Fog.Color.W);
            dst->Fog.SkySmoothness = eval.Fog.FadeDistance;
            dst->Fog.SkyOpacity = Math.Clamp(eval.Fog.Intensity1 + dim * 0.85f, 0f, 0.96f);
            dst->Fog.SunVisibility = Math.Clamp(eval.Fog.Blend * br, 0f, 1.5f);
            dst->Fog.Distance = Lerp(dst->Fog.Distance, eval.Fog.StartDistance, fb);
            dst->Fog.Thickness = eval.Fog.Intensity0 * fb;
            dst->Fog.FogOpacity = eval.Fog.Parameter * fb;
        }
        else
        {
            dst->Fog = default;
            if (dim > 0.001f)
            {
                dst->Fog.Color = new Vector4(0f, 0f, 0f, 1f);
                dst->Fog.SkySmoothness = 1000f;
                dst->Fog.SkyOpacity = Math.Clamp(dim * 0.85f, 0f, 0.96f);
            }
        }

        if (cfg.LightBlend > 0.001f && eval.HasLighting)
        {
            var lb = cfg.LightBlend;
            dst->Lighting.SunlightColor = Vector3.Lerp(dst->Lighting.SunlightColor, eval.Lighting.SunlightColor, lb);
            dst->Lighting.MoonlightColor = Vector3.Lerp(dst->Lighting.MoonlightColor, eval.Lighting.MoonlightColor, lb);
            dst->Lighting.AmbientColor = Vector3.Lerp(dst->Lighting.AmbientColor, eval.Lighting.AmbientColor, lb);
            dst->Lighting.AmbientLightScale = Lerp(dst->Lighting.AmbientLightScale, eval.Lighting.AmbientLightScale, lb);
            dst->Lighting.AmbientSaturation = Lerp(dst->Lighting.AmbientSaturation, eval.Lighting.AmbientSaturation, lb);
        }

        return ret;
    }

    internal static unsafe Vector3 SampleRoomAmbient()
    {
        var fallback = new Vector3(0.42f, 0.42f, 0.44f);
        try
        {
            var env = EnvManager.Instance();
            if (env == null) return fallback;
            var st = (RawEnvState*)((nint)env + 0x58);
            var scale = float.IsFinite(st->Lighting.AmbientLightScale)
                ? Math.Clamp(st->Lighting.AmbientLightScale, 0.25f, 2.5f)
                : 1.0f;
            var amb = st->Lighting.AmbientColor * scale;
            var sun = st->Lighting.SunlightColor;
            if (float.IsFinite(sun.X) && float.IsFinite(sun.Y) && float.IsFinite(sun.Z))
                amb += sun * 0.15f;

            if (!float.IsFinite(amb.X) || !float.IsFinite(amb.Y) || !float.IsFinite(amb.Z)
                || amb.X < 0f || amb.Y < 0f || amb.Z < 0f)
                return fallback;

            var luma = Vector3.Dot(amb, new Vector3(0.2126f, 0.7152f, 0.0722f));
            var targetLuma = Math.Clamp(0.30f + luma * 0.25f, 0.30f, 0.62f);
            var rawTint = amb / MathF.Max(luma, 0.05f);
            var clampedTint = Vector3.Clamp(rawTint, new Vector3(0.80f), new Vector3(1.20f));
            var tint = Vector3.Lerp(Vector3.One, clampedTint, 0.45f);
            return tint * targetLuma;
        }
        catch
        {
            return fallback;
        }
    }

    private static void RestoreEorzeaTime()
    {
        try
        {
            var env = EnvManager.Instance();
            var fw = Framework.Instance();
            if (env == null || fw == null) return;
            var eorzea = fw->ClientTime.EorzeaTime;
            if (eorzea <= 0) return;
            env->DayTimeSeconds = (float)(eorzea % DaySecondsInt);
        }
        catch { }
    }

    private static float WrapHour(float hour)
    {
        if (!float.IsFinite(hour)) return 0f;
        var m = hour % 24f;
        return m < 0f ? m + 24f : m;
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;

    private void EnableHookLocked()
    {
        try
        {
            if (updateHook != null && !updateHook.IsEnabled)
                updateHook.Enable();
        }
        catch { }
    }

    private void DisableHookLocked()
    {
        try
        {
            if (updateHook != null && updateHook.IsEnabled)
                updateHook.Disable();
        }
        catch { }
    }

    public void Dispose()
    {
        lock (lockObj)
        {
            if (disposed) return;
            disposed = true;
            activeConfig = null;
            try { updateHook?.Disable(); } catch { }
            try { updateHook?.Dispose(); } catch { }
            if (wasTimeLocked)
            {
                wasTimeLocked = false;
                RestoreEorzeaTime();
            }
        }
    }
}
