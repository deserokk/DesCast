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

    [JsonProperty("include", ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public List<string> Include { get; set; } = new();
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

    [JsonProperty("fit")] public bool Fit { get; set; } = true;

    [JsonProperty("opacity")] public float Opacity { get; set; } = 1f;

    [JsonProperty("brightness")] public float Brightness { get; set; } = 1f;
    [JsonProperty("contrast")] public float Contrast { get; set; } = 1f;
    [JsonProperty("saturation")] public float Saturation { get; set; } = 1f;
    [JsonProperty("edge")] public float EdgeSoftness { get; set; }

    [JsonProperty("thickness")] public float Thickness { get; set; }

    [JsonProperty("edgeColour")] public float[]? EdgeColour { get; set; }

    [JsonProperty("tint")] public float[]? Tint { get; set; }

    [JsonProperty("fitting")] public string Fitting { get; set; } = "fill";

    [JsonProperty("dwell")] public float Dwell { get; set; } = 15f;

    [JsonProperty("change")] public string Change { get; set; } = "crossfade";

    [JsonProperty("changeSeconds")] public float ChangeSeconds { get; set; } = 0.8f;

    [JsonProperty("sources", ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public List<string> Sources { get; set; } = new();

    public ScreenPlacement? ToPlacement()
    {
        if (!ulong.TryParse(House, out var houseId) || houseId == 0) return null;

        return new ScreenPlacement
        {
            Name = string.IsNullOrWhiteSpace(Name) ? "Screen" : Name,
            HouseId = houseId,
            Position = new Vector3(At(Pos, 0), At(Pos, 1), At(Pos, 2)),
            RotationDegrees = new Vector3(At(Rot, 0), At(Rot, 1), At(Rot, 2)),
            Width = Width,
            Height = Height,
            FitToImage = Fit,
            Opacity = Opacity,
            Brightness = Brightness,
            Contrast = Contrast,
            Saturation = Saturation,
            EdgeSoftness = EdgeSoftness,
            Thickness = Thickness,
            EdgeColour = EdgeColour is { Length: >= 3 } ec
                ? new Vector3(ec[0], ec[1], ec[2])
                : new Vector3(0.10f, 0.10f, 0.11f),
            Tint = Tint is { Length: >= 3 } t ? new Vector3(t[0], t[1], t[2]) : Vector3.One,
            Fit = Fitting?.ToLowerInvariant() switch
            {
                "stretch" => ScreenPlacement.Fitting.Stretch,
                "letterbox" => ScreenPlacement.Fitting.Letterbox,
                _ => ScreenPlacement.Fitting.Fill,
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
            Sources = Sources ?? new List<string>(),
            Enabled = true,
        };
    }

    private static float At(float[]? a, int i) => a is not null && a.Length > i ? a[i] : 0f;

    public static ManifestScreen From(ScreenPlacement s, string whereLabel) => new()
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
        Opacity = s.Opacity,
        Brightness = s.Brightness,
        Contrast = s.Contrast,
        Saturation = s.Saturation,
        EdgeSoftness = s.EdgeSoftness,
        Thickness = s.Thickness,
        EdgeColour = new[] { s.EdgeColour.X, s.EdgeColour.Y, s.EdgeColour.Z },
        Tint = s.Tint == Vector3.One ? null : new[] { s.Tint.X, s.Tint.Y, s.Tint.Z },
        Fitting = s.Fit.ToString().ToLowerInvariant(),
        Dwell = s.DwellSeconds,
        Change = s.Change.ToString().ToLowerInvariant(),
        ChangeSeconds = s.ChangeSeconds,
        Sources = new List<string>(s.Sources),
    };
}
