using System;
using System.Collections.Generic;
using System.Numerics;
using Newtonsoft.Json;

namespace DesCast;

[Serializable]
public class ScreenPlacement
{

    public string Name { get; set; } = "Screen";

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

    public bool FitToImage { get; set; } = true;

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

    public Fitting Fit { get; set; } = Fitting.Fill;

    public float Contrast { get; set; } = 1.0f;

    public float Saturation { get; set; } = 1.0f;

    public Vector3 Tint { get; set; } = Vector3.One;

    public float Thickness { get; set; } = 0f;

    public Vector3 EdgeColour { get; set; } = new(0.10f, 0.10f, 0.11f);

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

    public ScreenPlacement Clone() => (ScreenPlacement)MemberwiseClone();
}
