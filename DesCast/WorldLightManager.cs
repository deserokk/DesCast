using System;
using System.Collections.Generic;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using RenderLight = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Light;
using SceneLight = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Light;
using SceneObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object;
using SceneWorld = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.World;

namespace DesCast;

internal sealed unsafe class WorldLightManager : IDisposable
{
    internal const int MaxLights = 64;

    internal readonly record struct LightRequest(
        string Key,
        LightShape Shape,
        Vector3 Position,
        Quaternion Rotation,
        Vector3 Scale,
        Vector3 RawColor,
        bool IsAmbientBounce,
        float BaseIntensity,
        float TargetLevel,
        float Range,
        float SpotAngleDegrees,
        float AngularFalloffDegrees,
        float FalloffFactor,
        bool Specular,
        bool CastShadows,
        float FadeUpSeconds,
        float FadeDownSeconds);

    internal readonly record struct ActiveLightSnapshot(
        string Key,
        Vector3 Position,
        Vector3 Direction,
        Vector3 Color,
        float Intensity,
        float Level,
        float Range,
        float CosOuter,
        float CosInner,
        float FalloffFactor,
        int Shape);

    private sealed class ManagedLight
    {
        public SceneLight* Native;
        public LightShape Shape;
        public Vector3 SmoothColor;
        public float SmoothIntensity;
        public float Level;
        public bool SeenThisFrame;
        public bool Primed;
    }

    private readonly Dictionary<string, ManagedLight> lights = new(StringComparer.Ordinal);
    private readonly List<string> staleKeysScratch = new(MaxLights);
    private readonly object snapshotLock = new();
    private readonly List<ActiveLightSnapshot> activeSnapshot = new(MaxLights);
    private readonly List<ActiveLightSnapshot> stagingSnapshot = new(MaxLights);

    internal void CopySnapshot(List<ActiveLightSnapshot> dst)
    {
        dst.Clear();
        lock (snapshotLock)
        {
            for (var i = 0; i < activeSnapshot.Count; i++)
                dst.Add(activeSnapshot[i]);
        }
    }

    private SceneWorld* activeWorld;
    private ulong activeHouseId;

    internal string? Error { get; private set; }

    internal int ActiveCount => lights.Count;

    internal void Tick(ulong houseId, IReadOnlyList<LightRequest> requests, float dt)
    {
        if (Error is not null) return;

        try
        {
            var world = SceneWorld.Instance();
            if (world == null)
            {
                DropPointersWithoutFree();
                return;
            }

            if (activeWorld != null && activeWorld != world)
                DropPointersWithoutFree();

            if (houseId == 0 || (activeHouseId != 0 && activeHouseId != houseId))
                ClearAll();

            if (houseId == 0 || requests.Count == 0)
            {
                if (lights.Count > 0) ClearAll();
                else lock (snapshotLock) activeSnapshot.Clear();
                return;
            }

            activeWorld = world;
            activeHouseId = houseId;

            foreach (var ml in lights.Values)
                ml.SeenThisFrame = false;

            stagingSnapshot.Clear();
            var clampedDt = Math.Clamp(dt, 0.001f, 0.25f);
            var ambientAlpha = 1f - MathF.Exp(-clampedDt * 12f);

            for (var i = 0; i < requests.Count; i++)
            {
                var req = requests[i];
                if (lights.TryGetValue(req.Key, out var existing) && existing.Shape != req.Shape)
                {
                    DestroyNative(existing.Native);
                    existing.Native = null;
                }

                if (!lights.TryGetValue(req.Key, out var ml) || ml.Native == null)
                {
                    if (ml is null && req.TargetLevel <= 0.001f) continue;
                    if (ml is null && lights.Count >= MaxLights) continue;

                    var native = SceneLight.Create(req.Shape, "DesCastLight", null);
                    if (native == null || native->RenderLight == null)
                    {
                        lights.Remove(req.Key);
                        continue;
                    }

                    world->AddChild((SceneObject*)native);
                    native->OnAddedToWorld();
                    native->Scale = req.Scale;
                    native->Rotation = req.Rotation;

                    var rlInit = native->RenderLight;
                    rlInit->LightShape = req.Shape;
                    rlInit->FalloffType = LightFalloffType.Quadratic;
                    rlInit->MaxRange = RenderLight.UnlimitedMaxRange;

                    if (ml is null)
                    {
                        ml = new ManagedLight { Native = native, Shape = req.Shape };
                        lights[req.Key] = ml;
                    }
                    else
                    {
                        ml.Native = native;
                        ml.Shape = req.Shape;
                    }
                }

                ml.SeenThisFrame = true;

                Vector3 targetColor;
                float targetIntensity;

                if (req.IsAmbientBounce)
                {
                    ProcessAmbientColor(req.RawColor, out targetColor, out var lumFactor);
                    targetIntensity = MathF.Max(0f, req.BaseIntensity * lumFactor * Math.Clamp(req.TargetLevel, 0f, 1f));

                    if (!ml.Primed)
                    {
                        ml.SmoothColor = targetColor;
                        ml.SmoothIntensity = targetIntensity;
                        ml.Level = req.TargetLevel;
                        ml.Primed = true;
                    }
                    else
                    {
                        ml.SmoothColor = Vector3.Lerp(ml.SmoothColor, targetColor, ambientAlpha);
                        ml.SmoothIntensity += (targetIntensity - ml.SmoothIntensity) * ambientAlpha;
                    }
                }
                else
                {
                    targetColor = Vector3.Clamp(req.RawColor, Vector3.Zero, Vector3.One);
                    var wantLevel = Math.Clamp(req.TargetLevel, 0f, 1f);

                    if (!ml.Primed)
                    {
                        ml.SmoothColor = targetColor;
                        ml.Level = wantLevel;
                        ml.SmoothIntensity = MathF.Max(0f, req.BaseIntensity * ml.Level);
                        ml.Primed = true;
                    }
                    else
                    {
                        ml.SmoothColor = Vector3.Lerp(ml.SmoothColor, targetColor, Math.Clamp(clampedDt * 8f, 0f, 1f));
                        var dur = wantLevel > ml.Level
                            ? MathF.Max(0.1f, req.FadeUpSeconds)
                            : MathF.Max(0.1f, req.FadeDownSeconds);
                        var step = clampedDt / dur;
                        ml.Level = ml.Level < wantLevel
                            ? MathF.Min(wantLevel, ml.Level + step)
                            : MathF.Max(wantLevel, ml.Level - step);
                        ml.SmoothIntensity = MathF.Max(0f, req.BaseIntensity * ml.Level);
                    }
                }

                var nat = ml.Native;
                if (nat == null || nat->RenderLight == null) continue;

                var visible = ml.SmoothIntensity > 0.005f;
                nat->Position = req.Position;
                nat->Rotation = req.Rotation;
                nat->Scale = req.Scale;
                nat->IsVisible = visible;

                var rl = nat->RenderLight;
                if (rl->Transform != null)
                {
                    rl->Transform->Position = req.Position;
                    rl->Transform->Rotation = req.Rotation;
                    rl->Transform->Scale = req.Scale;
                }
                rl->LightShape = req.Shape;
                rl->Color = ml.SmoothColor;
                rl->Intensity = visible ? ml.SmoothIntensity : 0f;
                rl->Range = Math.Clamp(req.Range, 0.5f, 40f);
                rl->MaxRange = RenderLight.UnlimitedMaxRange;
                rl->FalloffType = LightFalloffType.Quadratic;
                rl->FalloffFactor = Math.Clamp(req.FalloffFactor, 0.1f, 10f);
                rl->SpotLightAngleDegrees = Math.Clamp(req.SpotAngleDegrees, 1f, 180f);
                rl->AngularFalloffDegrees = Math.Clamp(req.AngularFalloffDegrees, 0f, 180f);

                LightFlags flags = 0;
                if (req.Specular) flags |= LightFlags.SpecularHighlights;
                if (req.CastShadows) flags |= LightFlags.DynamicShadows | LightFlags.ObjectShadows | LightFlags.CharacterShadows;
                rl->LightFlags = flags;
                rl->ShadowPlaneNear = 0.2f;
                rl->ShadowPlaneFar = rl->Range;
                rl->CharacterShadowRange = req.CastShadows ? rl->Range : 0f;

                nat->NotifyTransformChanged();
                nat->UpdateTransforms(false);
                nat->UpdateCulling();
                nat->UpdateMaterials();
                nat->UpdateRender();

                var fwd = Vector3.Transform(Vector3.UnitZ, req.Rotation);
                var fwdLenSq = fwd.LengthSquared();
                fwd = fwdLenSq > 1e-6f ? fwd / MathF.Sqrt(fwdLenSq) : -Vector3.UnitY;
                var halfAngleDeg = Math.Clamp(req.SpotAngleDegrees * 0.5f, 0.5f, 89.5f);
                var innerAngleDeg = Math.Clamp(halfAngleDeg - Math.Clamp(req.AngularFalloffDegrees, 0f, 180f) * 0.5f, 0f, halfAngleDeg);
                var shapeCode = req.Shape switch
                {
                    LightShape.SpotLight => 0,
                    LightShape.FlatLight => 1,
                    _ => 2,
                };
                stagingSnapshot.Add(new ActiveLightSnapshot(
                    req.Key,
                    req.Position,
                    fwd,
                    ml.SmoothColor,
                    visible ? ml.SmoothIntensity : 0f,
                    ml.Level,
                    rl->Range,
                    MathF.Cos(halfAngleDeg * (MathF.PI / 180f)),
                    MathF.Cos(innerAngleDeg * (MathF.PI / 180f)),
                    rl->FalloffFactor,
                    shapeCode));
            }

            lock (snapshotLock)
            {
                activeSnapshot.Clear();
                for (var i = 0; i < stagingSnapshot.Count; i++)
                    activeSnapshot.Add(stagingSnapshot[i]);
            }

            staleKeysScratch.Clear();
            foreach (var kv in lights)
            {
                if (!kv.Value.SeenThisFrame)
                    staleKeysScratch.Add(kv.Key);
            }

            if (staleKeysScratch.Count > 0)
            {
                var canDestroy = SceneWorld.Instance() == activeWorld;
                for (var i = 0; i < staleKeysScratch.Count; i++)
                {
                    var key = staleKeysScratch[i];
                    if (lights.Remove(key, out var ml) && canDestroy)
                        DestroyNative(ml.Native);
                }
            }
        }
        catch (Exception ex)
        {
            Error = $"{ex.GetType().Name}: {ex.Message}";
            DropPointersWithoutFree();
            try { Plugin.Log.Warning($"[lights] dynamic lighting disabled for this session: {Error}"); }
            catch { }
        }
    }

    internal void ClearAll()
    {
        if (lights.Count == 0)
        {
            activeWorld = null;
            activeHouseId = 0;
            return;
        }

        try
        {
            var world = SceneWorld.Instance();
            var canDestroy = world != null && world == activeWorld;
            foreach (var ml in lights.Values)
            {
                if (canDestroy)
                    DestroyNative(ml.Native);
            }
        }
        catch { }

        lights.Clear();
        activeWorld = null;
        activeHouseId = 0;
        lock (snapshotLock) activeSnapshot.Clear();
    }

    public void Dispose() => ClearAll();

    private void DropPointersWithoutFree()
    {
        lights.Clear();
        activeWorld = null;
        activeHouseId = 0;
        lock (snapshotLock) activeSnapshot.Clear();
    }

    private static void DestroyNative(SceneLight* native)
    {
        if (native == null) return;
        try
        {
            native->IsVisible = false;
            native->CleanupRender();
            native->Dtor(1);
        }
        catch { }
    }

    internal static void ProcessAmbientColor(Vector3 rawRgb, out Vector3 outColor, out float lumFactor)
    {
        var r = Math.Clamp(rawRgb.X, 0f, 1f);
        var g = Math.Clamp(rawRgb.Y, 0f, 1f);
        var b = Math.Clamp(rawRgb.Z, 0f, 1f);

        var l = Math.Clamp(0.2126f * r + 0.7152f * g + 0.0722f * b, 0f, 1f);
        lumFactor = l <= 0.002f ? 0f : MathF.Pow(l, 0.4f);

        var maxC = MathF.Max(r, MathF.Max(g, b));
        var minC = MathF.Min(r, MathF.Min(g, b));
        if (maxC <= 0.01f)
        {
            outColor = Vector3.One;
            return;
        }

        var nr = r / maxC;
        var ng = g / maxC;
        var nb = b / maxC;

        var sat = (maxC - minC) / maxC;
        if (sat > 0.001f)
        {
            var targetSat = Math.Clamp(MathF.Pow(sat, 0.75f), 0f, 0.88f);
            var scale = targetSat / sat;
            nr = 1f - (1f - nr) * scale;
            ng = 1f - (1f - ng) * scale;
            nb = 1f - (1f - nb) * scale;
        }

        outColor = new Vector3(
            Math.Clamp(nr, 0f, 1f),
            Math.Clamp(ng, 0f, 1f),
            Math.Clamp(nb, 0f, 1f));
    }
}
