using System;
using System.Collections.Generic;
using System.Numerics;
using Newtonsoft.Json;

namespace DesCast;

public sealed class Manifest
{
    [JsonProperty("version")] public int Version { get; set; } = 1;

    [JsonProperty("screens", ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public List<ManifestScreen> Screens { get; set; } = new();
}

public sealed class ManifestScreen
{

    [JsonProperty("id")] public string Id { get; set; } = string.Empty;

    [JsonProperty("name")] public string Name { get; set; } = "Screen";

    [JsonProperty("house")] public string House { get; set; } = string.Empty;

    [JsonProperty("where")] public string Where { get; set; } = string.Empty;

    [JsonProperty("pos")] public float[] Pos { get; set; } = new float[3];
    [JsonProperty("rot")] public float[] Rot { get; set; } = new float[3];

    [JsonProperty("width")] public float Width { get; set; } = 3f;
    [JsonProperty("height")] public float Height { get; set; } = 1.6875f;

    [JsonProperty("fit")] public bool Fit { get; set; } = false;

    [JsonProperty("smartSize", NullValueHandling = NullValueHandling.Ignore)]
    public bool? SmartSize { get; set; }

    [JsonProperty("opacity")] public float Opacity { get; set; } = 1f;

    [JsonProperty("brightness")] public float Brightness { get; set; } = 1f;
    [JsonProperty("contrast")] public float Contrast { get; set; } = 1f;
    [JsonProperty("saturation")] public float Saturation { get; set; } = 1f;
    [JsonProperty("edge")] public float EdgeSoftness { get; set; }

    [JsonProperty("thickness")] public float Thickness { get; set; }

    [JsonProperty("edgeColour")] public float[]? EdgeColour { get; set; }

    [JsonProperty("edgeStyle", NullValueHandling = NullValueHandling.Ignore)]
    public string? EdgeStyle { get; set; }

    [JsonProperty("mount", NullValueHandling = NullValueHandling.Ignore)]
    public string? Mount { get; set; }

    [JsonProperty("mountWidth", NullValueHandling = NullValueHandling.Ignore)]
    public float? MountWidth { get; set; }

    [JsonProperty("mountHeight", NullValueHandling = NullValueHandling.Ignore)]
    public float? MountHeight { get; set; }

    [JsonProperty("mountAngle", NullValueHandling = NullValueHandling.Ignore)]
    public float? MountAngle { get; set; }

    [JsonProperty("mountRungs", NullValueHandling = NullValueHandling.Ignore)]
    public int? MountRungs { get; set; }

    [JsonProperty("mountStandoff", NullValueHandling = NullValueHandling.Ignore)]
    public float? MountStandoff { get; set; }

    [JsonProperty("glassClarity", NullValueHandling = NullValueHandling.Ignore)]
    public float? GlassClarity { get; set; }

    [JsonProperty("glassFrost", NullValueHandling = NullValueHandling.Ignore)]
    public float? GlassFrost { get; set; }

    [JsonProperty("glassReflect", NullValueHandling = NullValueHandling.Ignore)]
    public float? GlassReflect { get; set; }

    [JsonProperty("glassRain", NullValueHandling = NullValueHandling.Ignore)]
    public float? GlassRain { get; set; }

    [JsonProperty("glassRainSpeed", NullValueHandling = NullValueHandling.Ignore)]
    public float? GlassRainSpeed { get; set; }

    [JsonProperty("glassRainSill", NullValueHandling = NullValueHandling.Ignore)]
    public float? GlassRainSill { get; set; }

    [JsonProperty("glassRainStatic", NullValueHandling = NullValueHandling.Ignore)]
    public float? GlassRainStatic { get; set; }

    [JsonProperty("glassFrameSides", NullValueHandling = NullValueHandling.Ignore)]
    public int? GlassFrameSides { get; set; }

    [JsonProperty("glassFrameWidth", NullValueHandling = NullValueHandling.Ignore)]
    public float? GlassFrameWidth { get; set; }

    [JsonProperty("glassFrameStyle", NullValueHandling = NullValueHandling.Ignore)]
    public string? GlassFrameStyle { get; set; }

    [JsonProperty("glassFrameColor", NullValueHandling = NullValueHandling.Ignore)]
    public float[]? GlassFrameColor { get; set; }

    [JsonProperty("curve", NullValueHandling = NullValueHandling.Ignore)]
    public float? Curve { get; set; }

    [JsonProperty("collision", NullValueHandling = NullValueHandling.Ignore)]
    public bool? Collision { get; set; }

    [JsonProperty("doorMode", NullValueHandling = NullValueHandling.Ignore)]
    public string? DoorMode { get; set; }

    [JsonProperty("doorTrigger", NullValueHandling = NullValueHandling.Ignore)]
    public string? DoorTrigger { get; set; }

    [JsonProperty("doorSlideRev", NullValueHandling = NullValueHandling.Ignore)]
    public bool? DoorSlideReverse { get; set; }

    [JsonProperty("doorSlideDist", NullValueHandling = NullValueHandling.Ignore)]
    public float? DoorSlideFraction { get; set; }

    [JsonProperty("doorSlideOffset", NullValueHandling = NullValueHandling.Ignore)]
    public float? DoorSlideOffset { get; set; }

    [JsonProperty("doorHingeRight", NullValueHandling = NullValueHandling.Ignore)]
    public bool? DoorHingeRight { get; set; }

    [JsonProperty("doorSwingAngle", NullValueHandling = NullValueHandling.Ignore)]
    public float? DoorSwingAngle { get; set; }

    [JsonProperty("doorSpeed", NullValueHandling = NullValueHandling.Ignore)]
    public float? DoorSpeedSeconds { get; set; }

    [JsonProperty("doorProxRange", NullValueHandling = NullValueHandling.Ignore)]
    public float? DoorProximityRange { get; set; }

    [JsonProperty("doorProxDelay", NullValueHandling = NullValueHandling.Ignore)]
    public float? DoorAutoCloseSeconds { get; set; }

    [JsonProperty("doorGroup", NullValueHandling = NullValueHandling.Ignore)]
    public string? DoorGroup { get; set; }

    [JsonProperty("doorHandle", NullValueHandling = NullValueHandling.Ignore)]
    public string? DoorHandle { get; set; }

    [JsonProperty("doorHandleMetal", NullValueHandling = NullValueHandling.Ignore)]
    public string? DoorHandleMetal { get; set; }

    [JsonProperty("doorHandleFlip", NullValueHandling = NullValueHandling.Ignore)]
    public bool? DoorHandleFlip { get; set; }

    [JsonProperty("doorHandleHeight", NullValueHandling = NullValueHandling.Ignore)]
    public float? DoorHandleHeight { get; set; }

    [JsonProperty("doorSound", NullValueHandling = NullValueHandling.Ignore)]
    public string? DoorSound { get; set; }

    [JsonProperty("boardStyle", NullValueHandling = NullValueHandling.Ignore)]
    public string? BoardStyle { get; set; }

    [JsonProperty("boardInk", NullValueHandling = NullValueHandling.Ignore)]
    public string? BoardInk { get; set; }

    [JsonProperty("boardFrame", NullValueHandling = NullValueHandling.Ignore)]
    public string? BoardFrame { get; set; }

    [JsonProperty("boardTray", NullValueHandling = NullValueHandling.Ignore)]
    public bool? BoardTray { get; set; }

    [JsonProperty("boardSheen", NullValueHandling = NullValueHandling.Ignore)]
    public float? BoardSheen { get; set; }

    [JsonProperty("engageRange", NullValueHandling = NullValueHandling.Ignore)]
    public float? EngageRange { get; set; }

    [JsonProperty("boardShared", NullValueHandling = NullValueHandling.Ignore)]
    public bool? BoardShared { get; set; }

    [JsonProperty("drawMode", NullValueHandling = NullValueHandling.Ignore)]
    public string? DrawMode { get; set; }

    [JsonProperty("clearDrawTrack", NullValueHandling = NullValueHandling.Ignore)]
    public bool? ClearDrawTrack { get; set; }

    [JsonProperty("focusCamPos", NullValueHandling = NullValueHandling.Ignore)]
    public float[]? FocusCamPos { get; set; }

    [JsonProperty("focusCamLook", NullValueHandling = NullValueHandling.Ignore)]
    public float[]? FocusCamLook { get; set; }

    [JsonProperty("tint")] public float[]? Tint { get; set; }

    [JsonProperty("fitting")] public string Fitting { get; set; } = "letterbox";

    [JsonProperty("dwell")] public float Dwell { get; set; } = 15f;

    [JsonProperty("change")] public string Change { get; set; } = "crossfade";

    [JsonProperty("changeSeconds")] public float ChangeSeconds { get; set; } = 0.8f;

    [JsonProperty("kind", NullValueHandling = NullValueHandling.Ignore)]
    public string? Kind { get; set; }

    [JsonProperty("channel", NullValueHandling = NullValueHandling.Ignore)]
    public string? Channel { get; set; }

    [JsonProperty("depth", NullValueHandling = NullValueHandling.Ignore)]
    public float? Depth { get; set; }

    [JsonProperty("allowedDevices", NullValueHandling = NullValueHandling.Ignore)]
    public List<string>? AllowedDevices { get; set; }

    [JsonProperty("dampStrength", NullValueHandling = NullValueHandling.Ignore)]
    public float? DampenerStrength { get; set; }

    [JsonProperty("dampAggression", NullValueHandling = NullValueHandling.Ignore)]
    public float? DampenerAggression { get; set; }

    [JsonProperty("dampContain", NullValueHandling = NullValueHandling.Ignore)]
    public bool? DampenerContain { get; set; }

    [JsonProperty("priorityGroup", NullValueHandling = NullValueHandling.Ignore)]
    public string? PriorityGroup { get; set; }

    [JsonProperty("priority", NullValueHandling = NullValueHandling.Ignore)]
    public int? Priority { get; set; }

    [JsonProperty("ambientLight", NullValueHandling = NullValueHandling.Ignore)]
    public bool? AmbientLight { get; set; }

    [JsonProperty("lightColor", NullValueHandling = NullValueHandling.Ignore)]
    public float[]? LightColor { get; set; }

    [JsonProperty("lightIntensity", NullValueHandling = NullValueHandling.Ignore)]
    public float? LightIntensity { get; set; }

    [JsonProperty("lightRange", NullValueHandling = NullValueHandling.Ignore)]
    public float? LightRange { get; set; }

    [JsonProperty("lightOffset", NullValueHandling = NullValueHandling.Ignore)]
    public float? LightOffset { get; set; }

    [JsonProperty("lightFade", NullValueHandling = NullValueHandling.Ignore)]
    public float? LightFade { get; set; }

    [JsonProperty("lightShape", NullValueHandling = NullValueHandling.Ignore)]
    public string? LightShape { get; set; }

    [JsonProperty("lightAngle", NullValueHandling = NullValueHandling.Ignore)]
    public float? LightAngle { get; set; }

    [JsonProperty("lightSoftness", NullValueHandling = NullValueHandling.Ignore)]
    public float? LightSoftness { get; set; }

    [JsonProperty("lightWidth", NullValueHandling = NullValueHandling.Ignore)]
    public float? LightWidth { get; set; }

    [JsonProperty("lightHeight", NullValueHandling = NullValueHandling.Ignore)]
    public float? LightHeight { get; set; }

    [JsonProperty("lightFalloff", NullValueHandling = NullValueHandling.Ignore)]
    public float? LightFalloff { get; set; }

    [JsonProperty("lightSpecular", NullValueHandling = NullValueHandling.Ignore)]
    public bool? LightSpecular { get; set; }

    [JsonProperty("lightShadows", NullValueHandling = NullValueHandling.Ignore)]
    public bool? LightShadows { get; set; }

    [JsonProperty("lightFixture", NullValueHandling = NullValueHandling.Ignore)]
    public string? LightFixture { get; set; }

    [JsonProperty("lightFixtureSize", NullValueHandling = NullValueHandling.Ignore)]
    public float? LightFixtureSize { get; set; }

    [JsonProperty("lightVolumetric", NullValueHandling = NullValueHandling.Ignore)]
    public bool? LightVolumetric { get; set; }

    [JsonProperty("lightBeamDensity", NullValueHandling = NullValueHandling.Ignore)]
    public float? LightBeamDensity { get; set; }

    [JsonProperty("lightGroup", NullValueHandling = NullValueHandling.Ignore)]
    public string? LightGroup { get; set; }

    [JsonProperty("lightEffect", NullValueHandling = NullValueHandling.Ignore)]
    public string? LightEffect { get; set; }

    [JsonProperty("lightEffectSpeed", NullValueHandling = NullValueHandling.Ignore)]
    public float? LightEffectSpeed { get; set; }

    [JsonProperty("lightSweepAngle", NullValueHandling = NullValueHandling.Ignore)]
    public float? LightSweepAngle { get; set; }

    [JsonProperty("lightPhase", NullValueHandling = NullValueHandling.Ignore)]
    public float? LightPhaseOffset { get; set; }

    [JsonProperty("neonGlow", NullValueHandling = NullValueHandling.Ignore)]
    public float? NeonGlow { get; set; }

    [JsonProperty("idleMode", NullValueHandling = NullValueHandling.Ignore)]
    public string? IdleMode { get; set; }

    [JsonProperty("idleAutoOff", NullValueHandling = NullValueHandling.Ignore)]
    public bool? IdleAutoOff { get; set; }

    [JsonProperty("boostChannel", NullValueHandling = NullValueHandling.Ignore)]
    public string? BoostChannel { get; set; }

    [JsonProperty("propSwap", NullValueHandling = NullValueHandling.Ignore)]
    public string? PropSwap { get; set; }

    [JsonProperty("skyPreset", NullValueHandling = NullValueHandling.Ignore)]
    public string? SkyPreset { get; set; }

    [JsonProperty("skyTimeLocked", NullValueHandling = NullValueHandling.Ignore)]
    public bool? SkyTimeLocked { get; set; }

    [JsonProperty("skyTimeHour", NullValueHandling = NullValueHandling.Ignore)]
    public float? SkyTimeHour { get; set; }

    [JsonProperty("skyBrightness", NullValueHandling = NullValueHandling.Ignore)]
    public float? SkyBrightness { get; set; }

    [JsonProperty("skyLight", NullValueHandling = NullValueHandling.Ignore)]
    public float? SkyLight { get; set; }

    [JsonProperty("skyFog", NullValueHandling = NullValueHandling.Ignore)]
    public float? SkyFog { get; set; }

    [JsonProperty("sources", ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public List<string> Sources { get; set; } = new();

    public ScreenPlacement? ToPlacement()
    {
        if (!ulong.TryParse(House, out var houseId) || houseId == 0) return null;

        var srcs = Sources ?? new List<string>();
        var parsedKind = Kind?.ToLowerInvariant() switch
        {
            "info" => ScreenPlacement.EmitterKind.Info,
            "music" => ScreenPlacement.EmitterKind.Music,
            "dampener" => ScreenPlacement.EmitterKind.Dampener,
            "houselight" => ScreenPlacement.EmitterKind.HouseLight,
            "propswap" => ScreenPlacement.EmitterKind.PropSwap,
            "glasspane" or "glass" => ScreenPlacement.EmitterKind.GlassPane,
            "skyswap" or "sky" => ScreenPlacement.EmitterKind.SkySwap,
            "whiteboard" or "board" => ScreenPlacement.EmitterKind.Whiteboard,
            "video" => ScreenPlacement.EmitterKind.Video,
            _ => AllMusicSources(srcs) ? ScreenPlacement.EmitterKind.Music : ScreenPlacement.EmitterKind.Video,
        };
        var isInfo = parsedKind == ScreenPlacement.EmitterKind.Info;
        var isLegacyVideoFit = parsedKind == ScreenPlacement.EmitterKind.Video && SmartSize is null && Fit;
        var parsedMount = ParseMountStyle(Mount);

        return new ScreenPlacement
        {
            Name = string.IsNullOrWhiteSpace(Name) ? "Screen" : Name,
            Kind = parsedKind,
            IdleMode = IdleMode?.ToLowerInvariant() switch
            {
                "dvd" or "dvdbounce" => ScreenPlacement.IdleScreenMode.DvdBounce,
                _ => ScreenPlacement.IdleScreenMode.NoSource,
            },
            IdleAutoOff = IdleAutoOff ?? true,
            Channel = ScreenPlacement.NormaliseChannel(Channel),
            BoostChannel = ScreenPlacement.NormaliseChannel(BoostChannel),
            Depth = Depth is > 0.1f ? Depth.Value : 4.0f,
            AllowedDevices = AllowedDevices is not null ? new List<string>(AllowedDevices) : new List<string>(),
            DampenerStrength = DampenerStrength is { } ds ? Math.Clamp(ds, 0f, 100f) : 100f,
            DampenerAggression = DampenerAggression is { } da ? Math.Clamp(da, 0f, 100f) : 50f,
            DampenerContainInside = DampenerContain ?? false,
            PriorityGroup = ScreenPlacement.NormaliseChannel(PriorityGroup),
            Priority = Priority ?? 0,
            AmbientLight = parsedKind is ScreenPlacement.EmitterKind.PropSwap
                or ScreenPlacement.EmitterKind.GlassPane
                or ScreenPlacement.EmitterKind.SkySwap
                or ScreenPlacement.EmitterKind.Whiteboard
                ? false
                : (AmbientLight ?? (parsedKind == ScreenPlacement.EmitterKind.Video || (isInfo && Brightness >= 0.95f))),
            LightColor = LightColor is { Length: >= 3 } lc
                ? new Vector3(lc[0], lc[1], lc[2])
                : new Vector3(1.0f, 0.88f, 0.72f),
            LightIntensity = parsedKind == ScreenPlacement.EmitterKind.HouseLight
                ? (LightIntensity is { } hlInt ? Math.Clamp(hlInt, 0f, 8.0f) : 1.6f)
                : (LightIntensity is > 0.01f ? LightIntensity.Value : (isInfo ? 1.0f : 1.6f)),
            LightRange = LightRange is > 0.5f ? LightRange.Value : (isInfo ? 5.0f : 8.0f),
            LightOffset = LightOffset is > 0.05f ? LightOffset.Value : (isInfo ? 0.35f : 0.5f),
            LightFadeSeconds = LightFade is > 0.1f ? LightFade.Value : 2.5f,
            LightShape = LightShape?.ToLowerInvariant() switch
            {
                "spot" => ScreenPlacement.HouseLightShape.Spot,
                "flat" => ScreenPlacement.HouseLightShape.Flat,
                "point" => ScreenPlacement.HouseLightShape.Point,
                _ => ScreenPlacement.HouseLightShape.Point,
            },
            LightAngle = LightAngle is { } la ? Math.Clamp(la, 1f, 180f) : 75f,
            LightSoftness = LightSoftness is { } ls ? Math.Clamp(ls, 0f, 180f) : 45f,
            LightWidth = LightWidth is > 0.1f ? Math.Clamp(LightWidth.Value, 0.2f, 20f) : 3.0f,
            LightHeight = LightHeight is > 0.1f ? Math.Clamp(LightHeight.Value, 0.2f, 20f) : 3.0f,
            LightFalloff = LightFalloff is > 0.05f ? Math.Clamp(LightFalloff.Value, 0.2f, 8.0f) : 1.5f,
            LightSpecular = LightSpecular ?? false,
            LightShadows = LightShadows ?? false,
            LightFixture = LightFixture?.ToLowerInvariant() switch
            {
                "square" or "squareceilinglamp" => ScreenPlacement.HouseLightFixture.SquareCeilingLamp,
                _ => ScreenPlacement.HouseLightFixture.None,
            },
            LightFixtureSize = LightFixtureSize is > 0.05f ? Math.Clamp(LightFixtureSize.Value, 0.15f, 2.5f) : 0.70f,
            LightVolumetric = LightVolumetric ?? false,
            LightBeamDensity = LightBeamDensity is > 0.01f ? Math.Clamp(LightBeamDensity.Value, 0.05f, 1.5f) : 0.45f,
            LightGroup = ScreenPlacement.NormaliseChannel(LightGroup),
            LightEffect = LightEffect?.ToLowerInvariant() switch
            {
                "pulse" => ScreenPlacement.HouseLightEffect.Pulse,
                "strobe" => ScreenPlacement.HouseLightEffect.Strobe,
                "colorcycle" => ScreenPlacement.HouseLightEffect.ColorCycle,
                "sweep" => ScreenPlacement.HouseLightEffect.Sweep,
                "orbit" => ScreenPlacement.HouseLightEffect.Orbit,
                _ => ScreenPlacement.HouseLightEffect.None,
            },
            LightEffectSpeed = LightEffectSpeed is { } les ? Math.Clamp(les, 20f, 240f) : 120f,
            LightSweepAngle = LightSweepAngle is { } lsa ? Math.Clamp(lsa, 5f, 85f) : 35f,
            LightPhaseOffset = LightPhaseOffset is { } lpo ? Math.Clamp(lpo, 0f, 1f) : 0f,
            NeonGlow = NeonGlow is { } ng ? Math.Clamp(ng, 0f, 1f) : 0f,
            PropSwapId = !string.IsNullOrWhiteSpace(PropSwap)
                ? PropSwap.Trim().ToLowerInvariant()
                : PropSwapManager.DefaultPresetId,
            SkyPresetId = !string.IsNullOrWhiteSpace(SkyPreset)
                ? SkyPreset.Trim().ToLowerInvariant()
                : SkyManager.DefaultPresetId,
            SkyTimeLocked = SkyTimeLocked ?? false,
            SkyTimeHour = SkyTimeHour is { } sth ? Math.Clamp(sth, 0f, 24f) : 21.0f,
            SkyBrightness = SkyBrightness is { } sb ? Math.Clamp(sb, 0f, 1.5f) : 1.0f,
            SkyLightBlend = SkyLight is { } sl ? Math.Clamp(sl, 0f, 1f) : 0f,
            SkyFogBlend = SkyFog is { } sf ? Math.Clamp(sf, 0f, 1f) : 0f,
            HouseId = houseId,
            Position = new Vector3(At(Pos, 0), At(Pos, 1), At(Pos, 2)),
            RotationDegrees = new Vector3(At(Rot, 0), At(Rot, 1), At(Rot, 2)),
            Width = Width,
            Height = Height,
            FitToImage = parsedKind == ScreenPlacement.EmitterKind.Video ? (SmartSize ?? false) : (SmartSize ?? Fit),
            Opacity = Opacity,
            Brightness = Brightness,
            Contrast = Contrast,
            Saturation = Saturation,
            EdgeSoftness = EdgeSoftness,
            Thickness = Thickness,
            EdgeColour = EdgeColour is { Length: >= 3 } ec
                ? new Vector3(ec[0], ec[1], ec[2])
                : new Vector3(0.10f, 0.10f, 0.11f),
            EdgeStyle = ParseThicknessStyle(EdgeStyle),
            Mount = parsedMount,
            MountWidth = MountWidth is { } mw ? Math.Clamp(mw, 0.15f, 1.15f) : (parsedMount == ScreenPlacement.MountStyle.AcrylicSheet ? 1.05f : 0.85f),
            MountHeight = MountHeight is { } mh ? Math.Clamp(mh, 0.15f, 1.15f) : (parsedMount == ScreenPlacement.MountStyle.AcrylicSheet ? 1.05f : 0.85f),
            MountAngle = MountAngle is { } ma ? Math.Clamp(ma, -90f, 90f) : 0f,
            MountRungs = MountRungs is { } mr ? Math.Clamp(mr, 0, 6) : 2,
            MountStandoff = MountStandoff is { } ms ? Math.Clamp(ms, 0f, 0.30f) : 0f,
            GlassClarity = GlassClarity is { } gc ? Math.Clamp(gc, 0f, 0.95f) : 0.08f,
            GlassFrost = GlassFrost is { } gf ? Math.Clamp(gf, 0f, 1f) : 0f,
            GlassReflect = GlassReflect is { } gr ? Math.Clamp(gr, 0f, 1.5f) : 0.65f,
            GlassRain = GlassRain is { } grn ? Math.Clamp(grn, 0f, 1f) : 0f,
            GlassRainSpeed = GlassRainSpeed is { } grs ? Math.Clamp(grs, 0.1f, 3.0f) : 1.0f,
            GlassRainSill = GlassRainSill is { } grl ? Math.Clamp(grl, 0f, 0.5f) : 0f,
            GlassRainStatic = GlassRainStatic is { } grst ? Math.Clamp(grst, 0f, 1f) : 0.35f,
            GlassFrameSides = GlassFrameSides is { } gfs ? (gfs & 15) : 0,
            GlassFrameWidth = GlassFrameWidth is { } gfw ? Math.Clamp(gfw, 0.01f, 0.15f) : 0.035f,
            GlassFrameStyle = GlassFrameStyle?.Trim().ToLowerInvariant() == "wood"
                ? ScreenPlacement.GlassFrameMaterial.Wood
                : ScreenPlacement.GlassFrameMaterial.Metal,
            GlassFrameColor = GlassFrameColor is { Length: >= 3 } gfc
                ? new Vector3(Math.Clamp(gfc[0], 0f, 1f), Math.Clamp(gfc[1], 0f, 1f), Math.Clamp(gfc[2], 0f, 1f))
                : new Vector3(0.16f, 0.17f, 0.19f),
            CurveDegrees = Curve is { } cv ? Math.Clamp(cv, -180f, 180f) : 0f,
            Collision = Collision ?? false,
            DoorMode = DoorMode?.Trim().ToLowerInvariant() switch
            {
                "slide" => ScreenPlacement.DoorMotion.Slide,
                "swing" => ScreenPlacement.DoorMotion.Swing,
                _ => ScreenPlacement.DoorMotion.None,
            },
            DoorTrigger = DoorTrigger?.Trim().ToLowerInvariant() switch
            {
                "proximity" or "prox" => ScreenPlacement.DoorTriggerMode.Proximity,
                _ => ScreenPlacement.DoorTriggerMode.Manual,
            },
            DoorSlideReverse = DoorSlideReverse ?? false,
            DoorSlideFraction = DoorSlideFraction is { } dsf ? Math.Clamp(dsf, 0.20f, 1.50f) : 0.95f,
            DoorSlideOffset = DoorSlideOffset is { } dso ? Math.Clamp(dso, -0.30f, 0.30f) : -0.06f,
            DoorHingeRight = DoorHingeRight ?? false,
            DoorSwingAngle = DoorSwingAngle is { } dsa ? Math.Clamp(dsa, -150f, 150f) : 90f,
            DoorSpeedSeconds = DoorSpeedSeconds is { } dss ? Math.Clamp(dss, 0.15f, 3.00f) : 0.60f,
            DoorProximityRange = DoorProximityRange is { } dpr ? Math.Clamp(dpr, 0.8f, 5.0f) : 2.2f,
            DoorAutoCloseSeconds = DoorAutoCloseSeconds is { } dac ? Math.Clamp(dac, 0.5f, 15.0f) : 2.5f,
            DoorGroup = ScreenPlacement.NormaliseChannel(DoorGroup),
            DoorHandle = DoorHandle?.Trim().ToLowerInvariant() switch
            {
                "pull" or "pullbar" or "bar" => ScreenPlacement.DoorHandleStyle.PullBar,
                "knob" => ScreenPlacement.DoorHandleStyle.Knob,
                _ => ScreenPlacement.DoorHandleStyle.None,
            },
            DoorHandleMetal = DoorHandleMetal?.Trim().ToLowerInvariant() switch
            {
                "black" or "matteblack" => ScreenPlacement.DoorHandleFinish.MatteBlack,
                "brass" => ScreenPlacement.DoorHandleFinish.Brass,
                _ => ScreenPlacement.DoorHandleFinish.Steel,
            },
            DoorHandleFlip = DoorHandleFlip ?? false,
            DoorHandleHeight = DoorHandleHeight is { } dhh ? Math.Clamp(dhh, -0.45f, 0.45f) : -0.08f,
            DoorSound = DoorSound?.Trim().ToLowerInvariant() switch
            {
                "glass" or "glassslide" => ScreenPlacement.DoorSoundStyle.GlassSlide,
                "wood" or "woodswing" => ScreenPlacement.DoorSoundStyle.WoodSwing,
                "scifi" or "scifislide" => ScreenPlacement.DoorSoundStyle.SciFiSlide,
                _ => ScreenPlacement.DoorSoundStyle.None,
            },
            BoardStyle = BoardStyle?.Trim().ToLowerInvariant() switch
            {
                "chalk" or "chalkboard" => ScreenPlacement.BoardSurface.Chalkboard,
                "dark" or "slate" or "darkslate" => ScreenPlacement.BoardSurface.DarkSlate,
                _ => ScreenPlacement.BoardSurface.MatteWhite,
            },
            BoardInk = BoardInk?.Trim().ToLowerInvariant() switch
            {
                "none" or "flat" => ScreenPlacement.BoardInkStyle.None,
                "marker" => ScreenPlacement.BoardInkStyle.Marker,
                "chalk" => ScreenPlacement.BoardInkStyle.Chalk,
                _ => BoardStyle?.Trim().ToLowerInvariant() is "chalk" or "chalkboard" or "dark" or "slate" or "darkslate"
                    ? ScreenPlacement.BoardInkStyle.Chalk
                    : ScreenPlacement.BoardInkStyle.Marker,
            },
            BoardFrame = BoardFrame?.Trim().ToLowerInvariant() switch
            {
                "none" => ScreenPlacement.BoardFrameStyle.None,
                "black" or "matteblack" => ScreenPlacement.BoardFrameStyle.MatteBlack,
                "wood" => ScreenPlacement.BoardFrameStyle.Wood,
                _ => ScreenPlacement.BoardFrameStyle.Aluminum,
            },
            BoardTray = BoardTray ?? true,
            BoardSheen = BoardSheen is { } bs
                ? Math.Clamp(bs, 0f, 1.5f)
                : (BoardStyle?.Trim().ToLowerInvariant() is "chalk" or "chalkboard" ? 0f : 0.55f),
            EngageRange = EngageRange is { } er ? Math.Clamp(er, 0f, 15f) : -1f,
            BoardShared = BoardShared ?? true,
            DrawMode = DrawMode?.Trim().ToLowerInvariant() switch
            {
                "all" or "everyone" => ScreenPlacement.DrawPermission.Everyone,
                "editors" or "editor" => ScreenPlacement.DrawPermission.Editors,
                "off" => ScreenPlacement.DrawPermission.Off,
                _ => parsedKind == ScreenPlacement.EmitterKind.Whiteboard
                    ? ScreenPlacement.DrawPermission.Everyone
                    : ScreenPlacement.DrawPermission.Off,
            },
            ClearDrawingOnTrackChange = ClearDrawTrack ?? true,
            HasFocusCameraPreset = FocusCamPos is { Length: >= 3 } && FocusCamLook is { Length: >= 3 },
            FocusCameraPos = FocusCamPos is { Length: >= 3 } fcp ? new Vector3(fcp[0], fcp[1], fcp[2]) : Vector3.Zero,
            FocusCameraLookAt = FocusCamLook is { Length: >= 3 } fcl ? new Vector3(fcl[0], fcl[1], fcl[2]) : Vector3.Zero,
            Tint = Tint is { Length: >= 3 } t ? new Vector3(t[0], t[1], t[2]) : Vector3.One,
            Fit = isLegacyVideoFit
                ? ScreenPlacement.Fitting.Letterbox
                : Fitting?.ToLowerInvariant() switch
                {
                    "stretch" => ScreenPlacement.Fitting.Stretch,
                    "fill" => ScreenPlacement.Fitting.Fill,
                    _ => ScreenPlacement.Fitting.Letterbox,
                },
            DwellSeconds = Dwell,
            Change = Change?.ToLowerInvariant() switch
            {
                "cut" => ScreenPlacement.Transition.Cut,
                "wipedown" => ScreenPlacement.Transition.WipeDown,
                "wipeup" => ScreenPlacement.Transition.WipeUp,
                "wiperight" => ScreenPlacement.Transition.WipeRight,
                "wipeleft" => ScreenPlacement.Transition.WipeLeft,
                _ => ScreenPlacement.Transition.Crossfade,
            },
            ChangeSeconds = ChangeSeconds,
            Sources = srcs,
            Enabled = true,
        };
    }

    private static ScreenPlacement.ThicknessStyle ParseThicknessStyle(string? raw)
        => raw?.Trim().ToLowerInvariant() switch
        {
            "cutout" => ScreenPlacement.ThicknessStyle.Cutout,
            "neon" or "neonrelief" or "neontubes" => ScreenPlacement.ThicknessStyle.NeonRelief,
            _ => ScreenPlacement.ThicknessStyle.Box,
        };

    private static ScreenPlacement.MountStyle ParseMountStyle(string? raw)
        => raw?.Trim().ToLowerInvariant() switch
        {
            "rails" or "metalrails" => ScreenPlacement.MountStyle.MetalRails,
            "acrylic" or "acrylicsheet" => ScreenPlacement.MountStyle.AcrylicSheet,
            _ => ScreenPlacement.MountStyle.None,
        };

    private static bool AllMusicSources(List<string> srcs)
    {
        if (srcs.Count == 0) return false;
        for (var i = 0; i < srcs.Count; i++)
            if (!srcs[i].TrimStart().StartsWith("music:", StringComparison.OrdinalIgnoreCase))
                return false;
        return true;
    }

    private static float At(float[]? a, int i) => a is not null && a.Length > i ? a[i] : 0f;

    public static ManifestScreen From(ScreenPlacement s, string whereLabel)
    {
        var hasAmbient = s.Kind is ScreenPlacement.EmitterKind.Video or ScreenPlacement.EmitterKind.Info && s.AmbientLight;
        var hasLight = s.Kind == ScreenPlacement.EmitterKind.HouseLight || hasAmbient;
        var hasMount = s.Kind == ScreenPlacement.EmitterKind.Info && s.EdgeStyle != ScreenPlacement.ThicknessStyle.Box && s.Mount != ScreenPlacement.MountStyle.None;
        return new()
        {
            Id = Guid.NewGuid().ToString("N")[..8],
            Name = s.Name,
            House = s.HouseId.ToString(),
            Where = whereLabel,
            Pos = new[] { s.Position.X, s.Position.Y, s.Position.Z },
            Rot = new[] { s.RotationDegrees.X, s.RotationDegrees.Y, s.RotationDegrees.Z },
            Width = s.Width,
            Height = s.Height,
            Fit = s.FitToImage,
            SmartSize = s.FitToImage ? true : null,
            Opacity = s.Opacity,
            Brightness = s.Brightness,
            Contrast = s.Contrast,
            Saturation = s.Saturation,
            EdgeSoftness = s.EdgeSoftness,
            Thickness = s.Thickness,
            EdgeColour = new[] { s.EdgeColour.X, s.EdgeColour.Y, s.EdgeColour.Z },
            EdgeStyle = s.Kind == ScreenPlacement.EmitterKind.Info && s.EdgeStyle != ScreenPlacement.ThicknessStyle.Box
                ? (s.EdgeStyle == ScreenPlacement.ThicknessStyle.NeonRelief ? "neon" : "cutout")
                : null,
            Mount = hasMount
                ? (s.Mount == ScreenPlacement.MountStyle.AcrylicSheet ? "acrylic" : "rails")
                : null,
            MountWidth = hasMount ? Math.Clamp(s.MountWidth, 0.15f, 1.15f) : null,
            MountHeight = hasMount ? Math.Clamp(s.MountHeight, 0.15f, 1.15f) : null,
            MountAngle = hasMount && s.Mount == ScreenPlacement.MountStyle.MetalRails ? Math.Clamp(s.MountAngle, -90f, 90f) : null,
            MountRungs = hasMount && s.Mount == ScreenPlacement.MountStyle.MetalRails ? Math.Clamp(s.MountRungs, 0, 6) : null,
            MountStandoff = hasMount && s.MountStandoff > 0.0005f ? Math.Clamp(s.MountStandoff, 0f, 0.30f) : null,
            GlassClarity = s.Kind == ScreenPlacement.EmitterKind.GlassPane ? Math.Clamp(s.GlassClarity, 0f, 0.95f) : null,
            GlassFrost = s.Kind == ScreenPlacement.EmitterKind.GlassPane ? Math.Clamp(s.GlassFrost, 0f, 1f) : null,
            GlassReflect = s.Kind == ScreenPlacement.EmitterKind.GlassPane ? Math.Clamp(s.GlassReflect, 0f, 1.5f) : null,
            GlassRain = s.Kind == ScreenPlacement.EmitterKind.GlassPane ? Math.Clamp(s.GlassRain, 0f, 1f) : null,
            GlassRainSpeed = s.Kind == ScreenPlacement.EmitterKind.GlassPane && s.GlassRain > 0.005f ? Math.Clamp(s.GlassRainSpeed, 0.1f, 3.0f) : null,
            GlassRainSill = s.Kind == ScreenPlacement.EmitterKind.GlassPane && s.GlassRain > 0.005f && s.GlassRainSill > 0.0005f ? Math.Clamp(s.GlassRainSill, 0f, 0.5f) : null,
            GlassRainStatic = s.Kind == ScreenPlacement.EmitterKind.GlassPane && s.GlassRain > 0.005f ? Math.Clamp(s.GlassRainStatic, 0f, 1f) : null,
            GlassFrameSides = s.Kind == ScreenPlacement.EmitterKind.GlassPane && (s.GlassFrameSides & 15) != 0 ? (s.GlassFrameSides & 15) : null,
            GlassFrameWidth = s.Kind == ScreenPlacement.EmitterKind.GlassPane && (s.GlassFrameSides & 15) != 0 ? Math.Clamp(s.GlassFrameWidth, 0.01f, 0.15f) : null,
            GlassFrameStyle = s.Kind == ScreenPlacement.EmitterKind.GlassPane && (s.GlassFrameSides & 15) != 0
                ? (s.GlassFrameStyle == ScreenPlacement.GlassFrameMaterial.Wood ? "wood" : "metal")
                : null,
            GlassFrameColor = s.Kind == ScreenPlacement.EmitterKind.GlassPane && (s.GlassFrameSides & 15) != 0
                ? new[] { Math.Clamp(s.GlassFrameColor.X, 0f, 1f), Math.Clamp(s.GlassFrameColor.Y, 0f, 1f), Math.Clamp(s.GlassFrameColor.Z, 0f, 1f) }
                : null,
            Curve = s.Kind is ScreenPlacement.EmitterKind.Video or ScreenPlacement.EmitterKind.Info or ScreenPlacement.EmitterKind.GlassPane or ScreenPlacement.EmitterKind.Whiteboard
                && MathF.Abs(s.CurveDegrees) > 0.05f
                ? Math.Clamp(s.CurveDegrees, -180f, 180f)
                : null,
            Collision = s.Kind is ScreenPlacement.EmitterKind.GlassPane or ScreenPlacement.EmitterKind.Video or ScreenPlacement.EmitterKind.Info or ScreenPlacement.EmitterKind.Whiteboard
                && s.Collision
                ? true
                : null,
            BoardStyle = s.Kind == ScreenPlacement.EmitterKind.Whiteboard
                ? s.BoardStyle switch
                {
                    ScreenPlacement.BoardSurface.Chalkboard => "chalk",
                    ScreenPlacement.BoardSurface.DarkSlate => "dark",
                    _ => "white",
                }
                : null,
            BoardInk = s.Kind == ScreenPlacement.EmitterKind.Whiteboard
                       && s.BoardInk != ScreenPlacement.DefaultInkForSurface(s.BoardStyle)
                ? s.BoardInk switch
                {
                    ScreenPlacement.BoardInkStyle.None => "none",
                    ScreenPlacement.BoardInkStyle.Marker => "marker",
                    ScreenPlacement.BoardInkStyle.Chalk => "chalk",
                    _ => null,
                }
                : null,
            BoardFrame = s.Kind == ScreenPlacement.EmitterKind.Whiteboard
                ? s.BoardFrame switch
                {
                    ScreenPlacement.BoardFrameStyle.None => "none",
                    ScreenPlacement.BoardFrameStyle.MatteBlack => "black",
                    ScreenPlacement.BoardFrameStyle.Wood => "wood",
                    _ => null,
                }
                : null,
            BoardTray = s.Kind == ScreenPlacement.EmitterKind.Whiteboard && !s.BoardTray ? false : null,
            BoardSheen = s.Kind == ScreenPlacement.EmitterKind.Whiteboard
                         && MathF.Abs(s.BoardSheen - (s.BoardStyle == ScreenPlacement.BoardSurface.Chalkboard ? 0f : 0.55f)) > 0.005f
                ? MathF.Round(Math.Clamp(s.BoardSheen, 0f, 1.5f), 3)
                : null,
            EngageRange = s.Kind is ScreenPlacement.EmitterKind.Whiteboard or ScreenPlacement.EmitterKind.Video
                          && MathF.Abs(s.EffectiveEngageRange() - (s.Kind == ScreenPlacement.EmitterKind.Whiteboard ? 5.0f : 0f)) > 0.01f
                ? MathF.Round(Math.Clamp(s.EffectiveEngageRange(), 0f, 15f), 2)
                : null,
            BoardShared = s.Kind == ScreenPlacement.EmitterKind.Whiteboard && !s.BoardShared ? false : null,
            DrawMode = s.Kind is ScreenPlacement.EmitterKind.Whiteboard or ScreenPlacement.EmitterKind.Video
                ? s.DrawMode switch
                {
                    ScreenPlacement.DrawPermission.Everyone => s.Kind == ScreenPlacement.EmitterKind.Whiteboard ? null : "all",
                    ScreenPlacement.DrawPermission.Editors => "editors",
                    ScreenPlacement.DrawPermission.Off => s.Kind == ScreenPlacement.EmitterKind.Video ? null : "off",
                    _ => null,
                }
                : null,
            ClearDrawTrack = s.Kind == ScreenPlacement.EmitterKind.Video && !s.ClearDrawingOnTrackChange ? false : null,
            FocusCamPos = s.HasFocusCameraPreset && s.Kind is ScreenPlacement.EmitterKind.Whiteboard or ScreenPlacement.EmitterKind.Video or ScreenPlacement.EmitterKind.Info
                ? new[] { s.FocusCameraPos.X, s.FocusCameraPos.Y, s.FocusCameraPos.Z }
                : null,
            FocusCamLook = s.HasFocusCameraPreset && s.Kind is ScreenPlacement.EmitterKind.Whiteboard or ScreenPlacement.EmitterKind.Video or ScreenPlacement.EmitterKind.Info
                ? new[] { s.FocusCameraLookAt.X, s.FocusCameraLookAt.Y, s.FocusCameraLookAt.Z }
                : null,
            DoorMode = s.IsDoor ? (s.DoorMode == ScreenPlacement.DoorMotion.Swing ? "swing" : "slide") : null,
            DoorTrigger = s.IsDoor && s.DoorTrigger == ScreenPlacement.DoorTriggerMode.Proximity ? "proximity" : null,
            DoorSlideReverse = s.IsDoor && s.DoorMode == ScreenPlacement.DoorMotion.Slide && s.DoorSlideReverse ? true : null,
            DoorSlideFraction = s.IsDoor && s.DoorMode == ScreenPlacement.DoorMotion.Slide && MathF.Abs(s.DoorSlideFraction - 0.95f) > 0.005f
                ? Math.Clamp(s.DoorSlideFraction, 0.20f, 1.50f)
                : null,
            DoorSlideOffset = s.IsDoor && s.DoorMode == ScreenPlacement.DoorMotion.Slide && MathF.Abs(s.DoorSlideOffset - (-0.06f)) > 0.001f
                ? Math.Clamp(s.DoorSlideOffset, -0.30f, 0.30f)
                : null,
            DoorHingeRight = s.IsDoor && s.DoorMode == ScreenPlacement.DoorMotion.Swing && s.DoorHingeRight ? true : null,
            DoorSwingAngle = s.IsDoor && s.DoorMode == ScreenPlacement.DoorMotion.Swing && MathF.Abs(s.DoorSwingAngle - 90f) > 0.5f
                ? Math.Clamp(s.DoorSwingAngle, -150f, 150f)
                : null,
            DoorSpeedSeconds = s.IsDoor && MathF.Abs(s.DoorSpeedSeconds - 0.60f) > 0.005f
                ? Math.Clamp(s.DoorSpeedSeconds, 0.15f, 3.00f)
                : null,
            DoorProximityRange = s.IsDoor && s.DoorTrigger == ScreenPlacement.DoorTriggerMode.Proximity && MathF.Abs(s.DoorProximityRange - 2.2f) > 0.01f
                ? Math.Clamp(s.DoorProximityRange, 0.8f, 5.0f)
                : null,
            DoorAutoCloseSeconds = s.IsDoor && s.DoorTrigger == ScreenPlacement.DoorTriggerMode.Proximity && MathF.Abs(s.DoorAutoCloseSeconds - 2.5f) > 0.01f
                ? Math.Clamp(s.DoorAutoCloseSeconds, 0.5f, 15.0f)
                : null,
            DoorGroup = s.IsDoor && !string.IsNullOrWhiteSpace(s.DoorGroup) ? ScreenPlacement.NormaliseChannel(s.DoorGroup) : null,
            DoorHandle = s.IsDoor && s.DoorHandle != ScreenPlacement.DoorHandleStyle.None
                ? (s.DoorHandle == ScreenPlacement.DoorHandleStyle.Knob ? "knob" : "pullbar")
                : null,
            DoorHandleMetal = s.IsDoor && s.DoorHandle != ScreenPlacement.DoorHandleStyle.None && s.DoorHandleMetal != ScreenPlacement.DoorHandleFinish.Steel
                ? (s.DoorHandleMetal == ScreenPlacement.DoorHandleFinish.MatteBlack ? "black" : "brass")
                : null,
            DoorHandleFlip = s.IsDoor && s.DoorHandle != ScreenPlacement.DoorHandleStyle.None && s.DoorHandleFlip ? true : null,
            DoorHandleHeight = s.IsDoor && s.DoorHandle != ScreenPlacement.DoorHandleStyle.None && MathF.Abs(s.DoorHandleHeight - (-0.08f)) > 0.002f
                ? Math.Clamp(s.DoorHandleHeight, -0.45f, 0.45f)
                : null,
            DoorSound = s.IsDoor && s.DoorSound != ScreenPlacement.DoorSoundStyle.None
                ? s.DoorSound switch
                {
                    ScreenPlacement.DoorSoundStyle.GlassSlide => "glass",
                    ScreenPlacement.DoorSoundStyle.WoodSwing => "wood",
                    ScreenPlacement.DoorSoundStyle.SciFiSlide => "scifi",
                    _ => null,
                }
                : null,
            Tint = s.Tint == Vector3.One ? null : new[] { s.Tint.X, s.Tint.Y, s.Tint.Z },
            Fitting = s.Fit.ToString().ToLowerInvariant(),
            Dwell = s.DwellSeconds,
            Change = s.Change.ToString().ToLowerInvariant(),
            ChangeSeconds = s.ChangeSeconds,
            Kind = s.Kind == ScreenPlacement.EmitterKind.Video ? null : s.Kind.ToString().ToLowerInvariant(),
            IdleMode = s.Kind == ScreenPlacement.EmitterKind.Video && s.IdleMode == ScreenPlacement.IdleScreenMode.DvdBounce ? "dvd" : null,
            IdleAutoOff = s.Kind == ScreenPlacement.EmitterKind.Video && !s.IdleAutoOff ? false : null,
            Channel = string.IsNullOrEmpty(s.Channel) ? null : ScreenPlacement.NormaliseChannel(s.Channel),
            BoostChannel = s.Kind == ScreenPlacement.EmitterKind.Music && !string.IsNullOrEmpty(s.BoostChannel)
                ? ScreenPlacement.NormaliseChannel(s.BoostChannel)
                : null,
            Depth = s.Kind == ScreenPlacement.EmitterKind.Dampener ? s.Depth : null,
            AllowedDevices = s.Kind == ScreenPlacement.EmitterKind.Dampener && s.AllowedDevices.Count > 0
                ? new List<string>(s.AllowedDevices)
                : null,
            DampenerStrength = s.Kind == ScreenPlacement.EmitterKind.Dampener ? s.DampenerStrength : null,
            DampenerAggression = s.Kind == ScreenPlacement.EmitterKind.Dampener ? s.DampenerAggression : null,
            DampenerContain = s.Kind == ScreenPlacement.EmitterKind.Dampener && s.DampenerContainInside ? true : null,
            PriorityGroup = s.PriorityGroup.Length > 0 ? s.PriorityGroup : null,
            Priority = s.Priority != 0 ? s.Priority : null,
            AmbientLight = s.Kind is ScreenPlacement.EmitterKind.Video or ScreenPlacement.EmitterKind.Info
                ? s.AmbientLight
                : null,
            LightColor = s.Kind == ScreenPlacement.EmitterKind.HouseLight
                ? new[] { s.LightColor.X, s.LightColor.Y, s.LightColor.Z }
                : null,
            LightIntensity = hasLight ? s.LightIntensity : null,
            LightRange = hasLight ? s.LightRange : null,
            LightOffset = hasAmbient ? s.LightOffset : null,
            LightFade = s.Kind == ScreenPlacement.EmitterKind.HouseLight ? s.LightFadeSeconds : null,
            LightShape = s.Kind == ScreenPlacement.EmitterKind.HouseLight ? s.LightShape.ToString().ToLowerInvariant() : null,
            LightAngle = s.Kind == ScreenPlacement.EmitterKind.HouseLight ? s.LightAngle : null,
            LightSoftness = s.Kind == ScreenPlacement.EmitterKind.HouseLight ? s.LightSoftness : null,
            LightWidth = s.Kind == ScreenPlacement.EmitterKind.HouseLight ? s.LightWidth : null,
            LightHeight = s.Kind == ScreenPlacement.EmitterKind.HouseLight ? s.LightHeight : null,
            LightFalloff = s.Kind == ScreenPlacement.EmitterKind.HouseLight ? s.LightFalloff : null,
            LightSpecular = s.Kind == ScreenPlacement.EmitterKind.HouseLight && s.LightSpecular ? true : null,
            LightShadows = s.Kind == ScreenPlacement.EmitterKind.HouseLight && s.LightShadows ? true : null,
            LightFixture = s.Kind == ScreenPlacement.EmitterKind.HouseLight && s.LightFixture != ScreenPlacement.HouseLightFixture.None
                ? s.LightFixture.ToString().ToLowerInvariant()
                : null,
            LightFixtureSize = s.Kind == ScreenPlacement.EmitterKind.HouseLight && s.LightFixture != ScreenPlacement.HouseLightFixture.None
                ? s.LightFixtureSize
                : null,
            LightVolumetric = s.Kind == ScreenPlacement.EmitterKind.HouseLight && s.LightVolumetric ? true : null,
            LightBeamDensity = s.Kind == ScreenPlacement.EmitterKind.HouseLight && s.LightVolumetric ? s.LightBeamDensity : null,
            LightGroup = s.Kind == ScreenPlacement.EmitterKind.HouseLight && !string.IsNullOrEmpty(s.LightGroup)
                ? ScreenPlacement.NormaliseChannel(s.LightGroup)
                : null,
            LightEffect = s.Kind == ScreenPlacement.EmitterKind.HouseLight && s.LightEffect != ScreenPlacement.HouseLightEffect.None
                ? s.LightEffect.ToString().ToLowerInvariant()
                : null,
            LightEffectSpeed = s.Kind == ScreenPlacement.EmitterKind.HouseLight && s.LightEffect != ScreenPlacement.HouseLightEffect.None
                ? Math.Clamp(s.LightEffectSpeed, 20f, 240f)
                : null,
            LightSweepAngle = s.Kind == ScreenPlacement.EmitterKind.HouseLight && s.LightEffect is ScreenPlacement.HouseLightEffect.Sweep or ScreenPlacement.HouseLightEffect.Orbit
                ? Math.Clamp(s.LightSweepAngle, 5f, 85f)
                : null,
            LightPhaseOffset = s.Kind == ScreenPlacement.EmitterKind.HouseLight && s.LightEffect != ScreenPlacement.HouseLightEffect.None && s.LightPhaseOffset > 0.001f
                ? Math.Clamp(s.LightPhaseOffset, 0f, 1f)
                : null,
            NeonGlow = s.Kind == ScreenPlacement.EmitterKind.Info && s.NeonGlow > 0.001f ? Math.Clamp(s.NeonGlow, 0f, 1f) : null,
            PropSwap = s.Kind == ScreenPlacement.EmitterKind.PropSwap
                ? (string.IsNullOrWhiteSpace(s.PropSwapId) ? PropSwapManager.DefaultPresetId : s.PropSwapId.Trim().ToLowerInvariant())
                : null,
            SkyPreset = s.Kind == ScreenPlacement.EmitterKind.SkySwap
                ? (string.IsNullOrWhiteSpace(s.SkyPresetId) ? SkyManager.DefaultPresetId : s.SkyPresetId.Trim().ToLowerInvariant())
                : null,
            SkyTimeLocked = s.Kind == ScreenPlacement.EmitterKind.SkySwap && s.SkyTimeLocked ? true : null,
            SkyTimeHour = s.Kind == ScreenPlacement.EmitterKind.SkySwap && s.SkyTimeLocked
                ? Math.Clamp(s.SkyTimeHour, 0f, 24f)
                : null,
            SkyBrightness = s.Kind == ScreenPlacement.EmitterKind.SkySwap && MathF.Abs(s.SkyBrightness - 1f) > 0.005f
                ? Math.Clamp(s.SkyBrightness, 0f, 1.5f)
                : null,
            SkyLight = s.Kind == ScreenPlacement.EmitterKind.SkySwap && s.SkyLightBlend > 0.001f
                ? Math.Clamp(s.SkyLightBlend, 0f, 1f)
                : null,
            SkyFog = s.Kind == ScreenPlacement.EmitterKind.SkySwap && s.SkyFogBlend > 0.001f
                ? Math.Clamp(s.SkyFogBlend, 0f, 1f)
                : null,
            Sources = new List<string>(s.Sources),
        };
    }
}
