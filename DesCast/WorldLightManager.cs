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
    private const int MaxLights = 16;

    internal readonly record struct LightRequest(
        string Key,
        Vector3 Position,
        Vector3 RawColor,
        bool IsAmbientBounce,
        float BaseIntensity,
        float TargetLevel,
        float Range,
        float FadeUpSeconds,
        float FadeDownSeconds);

    private sealed class ManagedLight
    {
        public SceneLight* Native;
        public Vector3 SmoothColor;
        public float SmoothIntensity;
        public float Level;
        public bool SeenThisFrame;
        public bool Primed;
    }

    private readonly Dictionary<string, ManagedLight> lights = new(StringComparer.Ordinal);
    private readonly List<string> staleKeysScratch = new(16);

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
                return;
            }

            activeWorld = world;
            activeHouseId = houseId;

            foreach (var ml in lights.Values)
                ml.SeenThisFrame = false;

            var clampedDt = Math.Clamp(dt, 0.001f, 0.25f);
            var ambientAlpha = 1f - MathF.Exp(-clampedDt * 12f);

            for (var i = 0; i < requests.Count; i++)
            {
                var req = requests[i];
                if (!lights.TryGetValue(req.Key, out var ml))
                {
                    if (lights.Count >= MaxLights) continue;

                    var native = SceneLight.Create(LightShape.PointLight, "DesCastLight", null);
                    if (native == null || native->RenderLight == null) continue;

                    world->AddChild((SceneObject*)native);
                    native->OnAddedToWorld();
                    native->Scale = Vector3.One;
                    native->Rotation = Quaternion.Identity;

                    var rlInit = native->RenderLight;
                    rlInit->LightShape = LightShape.PointLight;
                    rlInit->LightFlags = LightFlags.SpecularHighlights;
                    rlInit->FalloffType = LightFalloffType.Quadratic;
                    rlInit->FalloffFactor = 1.0f;
                    rlInit->MaxRange = RenderLight.UnlimitedMaxRange;

                    ml = new ManagedLight { Native = native };
                    lights[req.Key] = ml;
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
                nat->IsVisible = visible;

                var rl = nat->RenderLight;
                if (rl->Transform != null)
                    rl->Transform->Position = req.Position;
                rl->Color = ml.SmoothColor;
                rl->Intensity = visible ? ml.SmoothIntensity : 0f;
                rl->Range = Math.Clamp(req.Range, 0.5f, 40f);
                rl->MaxRange = RenderLight.UnlimitedMaxRange;

                nat->NotifyTransformChanged();
                nat->UpdateCulling();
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
    }

    public void Dispose() => ClearAll();

    private void DropPointersWithoutFree()
    {
        lights.Clear();
        activeWorld = null;
        activeHouseId = 0;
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
