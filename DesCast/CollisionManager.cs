using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision.Math;

namespace DesCast;

internal sealed unsafe class CollisionManager : IDisposable
{
    private const int MaxManagedColliders = 128;
    private const ulong WallLayerMask = 1UL;
    private const ulong WallMatVal = 0x7000UL;
    private const ulong WallMatMask = 0UL;

    private readonly record struct BarrierSpec(Vector3 Pos, float Yaw, float HalfW, float HalfH);

    private nint probeSceneWrapperPtr;
    private nint probeColliderPtr;
    private nint managedSceneWrapperPtr;

    private readonly List<BarrierSpec> desiredSpecs = new(16);
    private readonly List<BarrierSpec> liveSpecs = new(16);
    private readonly List<nint> liveColliders = new(16);

    public bool HasProbeCollider => probeColliderPtr != 0;
    public int ActiveManagedCount => liveColliders.Count;

    private static BGCollisionModule* TryGetModule()
    {
        try
        {
            var fw = Framework.Instance();
            if (fw == null) return null;
            var mod = fw->BGCollisionModule;
            if (mod == null || mod->ShuttingDown || mod->SceneManager == null) return null;
            return mod;
        }
        catch
        {
            return null;
        }
    }

    private static SceneWrapper* TryFindLiveScene(BGCollisionModule* mod, nint targetSw)
    {
        var sm = mod->SceneManager;
        if (sm == null) return null;

        SceneWrapper* firstValid = null;
        foreach (var sw in sm->Scenes)
        {
            if (sw == null || sw->Scene == null) continue;
            if (targetSw != 0)
            {
                if ((nint)sw == targetSw) return sw;
            }
            else if (firstValid == null)
            {
                firstValid = sw;
            }
        }

        return targetSw == 0 ? firstValid : null;
    }

    private static SceneWrapper* TryFindSceneContainingCollider(BGCollisionModule* mod, nint targetCol)
    {
        if (targetCol == 0) return null;
        var sm = mod->SceneManager;
        if (sm == null) return null;

        foreach (var sw in sm->Scenes)
        {
            if (sw == null || sw->Scene == null) continue;
            if (IsColliderInScene(sw, targetCol))
                return sw;
        }
        return null;
    }

    private static bool IsColliderInScene(SceneWrapper* sw, nint colPtr)
    {
        if (sw == null || sw->Scene == null || colPtr == 0) return false;
        foreach (var col in sw->Scene->Colliders)
        {
            if ((nint)col == colPtr) return true;
        }
        return false;
    }

    public void ClearAll()
    {
        ClearManaged();
        ClearProbe();
    }

    public void ClearProbe()
    {
        var swPtr = probeSceneWrapperPtr;
        var colPtr = probeColliderPtr;
        probeSceneWrapperPtr = 0;
        probeColliderPtr = 0;

        if (colPtr == 0) return;

        try
        {
            var mod = TryGetModule();
            if (mod == null) return;

            var sw = TryFindLiveScene(mod, swPtr);
            if (sw == null || !IsColliderInScene(sw, colPtr)) return;

            sw->RemoveCollider((Collider*)colPtr);
            sw->UpdateColliders();
        }
        catch (Exception ex)
        {
            try { Plugin.Log.Warning($"[collision] ClearProbe failed: {ex.GetType().Name}: {ex.Message}"); }
            catch { }
        }
    }

    public void ClearManaged()
    {
        if (liveColliders.Count == 0)
        {
            managedSceneWrapperPtr = 0;
            liveSpecs.Clear();
            return;
        }

        var swPtr = managedSceneWrapperPtr;
        managedSceneWrapperPtr = 0;

        try
        {
            var mod = TryGetModule();
            if (mod == null) return;

            var sw = TryFindLiveScene(mod, swPtr);
            if (sw == null) return;

            var removedAny = false;
            for (var i = 0; i < liveColliders.Count; i++)
            {
                var colPtr = liveColliders[i];
                if (colPtr == 0 || !IsColliderInScene(sw, colPtr)) continue;
                sw->RemoveCollider((Collider*)colPtr);
                removedAny = true;
            }
            if (removedAny)
                sw->UpdateColliders();
        }
        catch (Exception ex)
        {
            try { Plugin.Log.Warning($"[collision] ClearManaged failed: {ex.GetType().Name}: {ex.Message}"); }
            catch { }
        }
        finally
        {
            liveColliders.Clear();
            liveSpecs.Clear();
        }
    }

    public void Sync(IReadOnlyList<ScreenPlacement> devices, ScreenPlacement? editingSelected, Vector3? playerPos = null)
    {
        desiredSpecs.Clear();

        for (var i = 0; i < devices.Count && desiredSpecs.Count < MaxManagedColliders; i++)
        {
            var s = devices[i];
            if (!s.Enabled || !s.Powered || !s.Collision) continue;
            if (s.Kind is not (ScreenPlacement.EmitterKind.GlassPane or ScreenPlacement.EmitterKind.Video or ScreenPlacement.EmitterKind.Info or ScreenPlacement.EmitterKind.Whiteboard))
                continue;
            if (editingSelected is not null && ReferenceEquals(s, editingSelected))
                continue;
            if (s.Width < 0.05f || s.Height < 0.05f) continue;

            var n = s.Normal;
            if (MathF.Abs(n.Y) > 0.45f) continue;

            var halfW = s.Width * 0.5f;
            var halfH = s.Height * 0.5f;

            if (s.IsDoor)
            {
                if (s.DoorIsOpen || s.DoorOpenAmount > 0.02f) continue;
                if (playerPos is { } p)
                {
                    var rel = p - s.Position;
                    var axLen = s.AxisX.Length();
                    var ayLen = s.AxisY.Length();
                    if (axLen > 1e-4f && ayLen > 1e-4f)
                    {
                        var ux = s.AxisX / axLen;
                        var uy = s.AxisY / ayLen;
                        if (MathF.Abs(Vector3.Dot(rel, n)) < 0.45f
                            && MathF.Abs(Vector3.Dot(rel, ux)) < halfW + 0.25f
                            && MathF.Abs(Vector3.Dot(rel, uy)) < halfH + 0.35f)
                            continue;
                    }
                }
            }

            var flatYaw = MathF.Atan2(n.X, n.Z);

            var isCurved = MathF.Abs(s.CurveDegrees) > 1.0f
                && !(s.Kind == ScreenPlacement.EmitterKind.Info
                    && s.Thickness > 0.0005f
                    && s.EdgeStyle != ScreenPlacement.ThicknessStyle.Box);

            if (!isCurved)
            {
                desiredSpecs.Add(new BarrierSpec(s.Position, flatYaw, halfW, halfH));
                continue;
            }

            var axFlat = new Vector3(s.AxisX.X, 0f, s.AxisX.Z);
            var fn = new Vector3(n.X, 0f, n.Z);
            if (axFlat.LengthSquared() < 1e-6f || fn.LengthSquared() < 1e-6f)
            {
                desiredSpecs.Add(new BarrierSpec(s.Position, flatYaw, halfW, halfH));
                continue;
            }

            axFlat = Vector3.Normalize(axFlat);
            fn = Vector3.Normalize(fn);

            var phi = Math.Clamp(s.CurveDegrees, -180f, 180f) * (MathF.PI / 180f);
            var absPhi = MathF.Abs(phi);
            var halfPhi = absPhi * 0.5f;
            var sgn = phi >= 0f ? 1f : -1f;
            var radius = (2f * halfW) / absPhi;
            var cz = sgn * radius;
            var segs = Math.Clamp((int)MathF.Ceiling(MathF.Abs(s.CurveDegrees) / 22.5f), 2, 8);

            for (var k = 0; k < segs && desiredSpecs.Count < MaxManagedColliders; k++)
            {
                var th0 = -halfPhi + (absPhi * k) / segs;
                var th1 = -halfPhi + (absPhi * (k + 1)) / segs;
                var p0 = s.Position + axFlat * (radius * MathF.Sin(th0)) + fn * (cz - sgn * radius * MathF.Cos(th0));
                var p1 = s.Position + axFlat * (radius * MathF.Sin(th1)) + fn * (cz - sgn * radius * MathF.Cos(th1));
                var segPos = (p0 + p1) * 0.5f;
                var segHalfW = Vector3.Distance(p0, p1) * 0.5f + 0.02f;
                var segDir = p1 - p0;
                var segNorm = new Vector3(-segDir.Z, 0f, segDir.X);
                var segYaw = segNorm.LengthSquared() > 1e-6f ? MathF.Atan2(segNorm.X, segNorm.Z) : flatYaw;
                desiredSpecs.Add(new BarrierSpec(segPos, segYaw, segHalfW, halfH));
            }
        }

        if (desiredSpecs.Count == 0)
        {
            ClearManaged();
            return;
        }

        var mod = TryGetModule();
        var sw = mod != null ? TryFindLiveScene(mod, 0) : null;
        if (sw == null || sw->Scene == null)
        {
            ClearManaged();
            return;
        }

        if ((nint)sw == managedSceneWrapperPtr && SpecsMatch(desiredSpecs, liveSpecs))
            return;

        ClearManaged();

        try
        {
            for (var i = 0; i < desiredSpecs.Count; i++)
            {
                var spec = desiredSpecs[i];
                var pos = spec.Pos;
                var rot = new Vector3(0f, spec.Yaw, 0f);
                var scale = new Vector3(spec.HalfW, spec.HalfH, 1f);
                var col = (Collider*)sw->AddColliderPlaneTwoSided(WallLayerMask, &pos, &rot, &scale);
                if (col == null) continue;
                col->SetMaterial(WallMatVal, WallMatMask);
                liveColliders.Add((nint)col);
                liveSpecs.Add(spec);
            }

            if (liveColliders.Count > 0)
            {
                managedSceneWrapperPtr = (nint)sw;
                sw->UpdateColliders();
                AABB firstBb = default;
                ((Collider*)liveColliders[0])->GetWorldBB(&firstBb);
                Plugin.Log.Information(
                    $"[collision] synced {liveColliders.Count} wall(s) mat=0x{WallMatVal:X}/0x{WallMatMask:X} " +
                    $"firstBB=({FmtV(firstBb.Min)} -> {FmtV(firstBb.Max)})");
            }
        }
        catch (Exception ex)
        {
            try { Plugin.Log.Warning($"[collision] Sync failed: {ex.GetType().Name}: {ex.Message}"); }
            catch { }
            ClearManaged();
        }
    }

    private static bool SpecsMatch(List<BarrierSpec> a, List<BarrierSpec> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            var y = b[i];
            if (Vector3.DistanceSquared(x.Pos, y.Pos) > 1e-6f
                || MathF.Abs(x.Yaw - y.Yaw) > 1e-3f
                || MathF.Abs(x.HalfW - y.HalfW) > 1e-3f
                || MathF.Abs(x.HalfH - y.HalfH) > 1e-3f)
                return false;
        }
        return true;
    }

    public string DumpProbe(Vector3? camPos, Vector3? camFwd, Vector3? playerPos, float? playerRot)
    {
        var sb = new StringBuilder(2048);
        sb.AppendLine($"=== DesCast collprobe ({DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}) ===");

        var mod = TryGetModule();
        if (mod == null || mod->SceneManager == null)
        {
            sb.AppendLine("BGCollisionModule unavailable or shutting down.");
            return sb.ToString();
        }

        var sm = mod->SceneManager;
        sb.AppendLine($"SceneManager=0x{(nint)sm:X} NumScenes={sm->NumScenes} ProbeActive={HasProbeCollider} ManagedActive={ActiveManagedCount}");

        var sceneIdx = 0;
        foreach (var sw in sm->Scenes)
        {
            if (sw == null)
            {
                sceneIdx++;
                continue;
            }
            var sc = sw->Scene;
            if (sc == null)
            {
                sb.AppendLine($"  Scene[{sceneIdx}] sw=0x{(nint)sw:X} scene=null");
                sceneIdx++;
                continue;
            }

            var typeCounts = new Dictionary<ColliderType, int>();
            var tupleCounts = new Dictionary<(ulong Layer, ulong MatVal, ulong MatMask, byte Vis), int>();
            var sampleShapes = new List<string>(6);

            foreach (var col in sc->Colliders)
            {
                if (col == null) continue;
                var ct = col->GetColliderType();
                typeCounts[ct] = typeCounts.TryGetValue(ct, out var cc) ? cc + 1 : 1;

                var key = (col->LayerMask, col->ObjectMaterialValue, col->ObjectMaterialMask, col->VisibilityFlags);
                tupleCounts[key] = tupleCounts.TryGetValue(key, out var tc) ? tc + 1 : 1;

                if (sampleShapes.Count < 6 && ct is ColliderType.Box or ColliderType.Plane or ColliderType.PlaneTwoSided)
                    sampleShapes.Add(DescribeCollider(col));
            }

            var typesText = new StringBuilder();
            foreach (var kv in typeCounts)
            {
                if (typesText.Length > 0) typesText.Append(' ');
                typesText.Append($"{kv.Key}={kv.Value}");
            }

            sb.AppendLine($"  Scene[{sceneIdx}] sw=0x{(nint)sw:X} sc=0x{(nint)sc:X} NumColliders={sc->NumColliders} [{typesText}]");

            var sortedTuples = new List<KeyValuePair<(ulong Layer, ulong MatVal, ulong MatMask, byte Vis), int>>(tupleCounts);
            sortedTuples.Sort((a, b) => b.Value.CompareTo(a.Value));
            var maxTuples = Math.Min(sortedTuples.Count, 12);
            for (var i = 0; i < maxTuples; i++)
            {
                var t = sortedTuples[i];
                sb.AppendLine(
                    $"    flags count={t.Value} layer=0x{t.Key.Layer:X} " +
                    $"matVal=0x{t.Key.MatVal:X} matMask=0x{t.Key.MatMask:X} vis=0x{t.Key.Vis:X}");
            }

            foreach (var sample in sampleShapes)
                sb.AppendLine($"    sample {sample}");

            sceneIdx++;
        }

        if (playerPos is { } pp && playerRot is { } pr)
        {
            var fwd = new Vector3(MathF.Sin(pr), 0f, MathF.Cos(pr));
            var origin = pp + new Vector3(0f, 1.0f, 0f);
            sb.AppendLine(DescribeRaycast("playerFwd", origin, fwd, 10f));
        }

        if (camPos is { } cp && camFwd is { } cf)
        {
            var len = cf.Length();
            if (len > 1e-4f)
                sb.AppendLine(DescribeRaycast("cameraFwd", cp, cf / len, 15f));
        }

        if (liveColliders.Count > 0)
        {
            var managedSw = TryFindLiveScene(mod, managedSceneWrapperPtr);
            sb.AppendLine($"  managed ({liveColliders.Count}, sw=0x{managedSceneWrapperPtr:X}):");
            for (var i = 0; i < liveColliders.Count; i++)
            {
                var colPtr = liveColliders[i];
                if (managedSw != null && IsColliderInScene(managedSw, colPtr))
                    sb.AppendLine($"    [{i}] {DescribeCollider((Collider*)colPtr)}");
                else
                    sb.AppendLine($"    [{i}] ptr=0x{colPtr:X} (stale/not-in-scene)");
            }
        }

        return sb.ToString();
    }

    public string SpawnProbeWall(
        Vector3 playerPos,
        float playerRot,
        bool useBox,
        ulong? overrideLayerMask,
        ulong? overrideMatVal,
        ulong? overrideMatMask)
    {
        ClearProbe();

        var mod = TryGetModule();
        if (mod == null || mod->SceneManager == null)
            return "BGCollisionModule unavailable.";

        SceneWrapper* sw = null;
        var layerMask = overrideLayerMask ?? 0UL;
        ulong? copiedMatVal = overrideMatVal;
        ulong? copiedMatMask = overrideMatMask;

        var fwd = new Vector3(MathF.Sin(playerRot), 0f, MathF.Cos(playerRot));
        var rayOrigin = playerPos + new Vector3(0f, 1.0f, 0f);
        try
        {
            if (BGCollisionModule.RaycastMaterialFilter(rayOrigin, fwd, out var hit, 10f) && hit.Object != null)
            {
                sw = TryFindSceneContainingCollider(mod, (nint)hit.Object);
                if (!overrideLayerMask.HasValue && hit.Object->LayerMask != 0)
                    layerMask = hit.Object->LayerMask;
                if (!copiedMatVal.HasValue && hit.Object->ObjectMaterialValue != 0)
                {
                    copiedMatVal = hit.Object->ObjectMaterialValue;
                    copiedMatMask = hit.Object->ObjectMaterialMask;
                }
            }
        }
        catch { }

        if (sw == null)
            sw = TryFindLiveScene(mod, 0);
        if (sw == null || sw->Scene == null)
            return "No active BGCollision scene found.";

        if (layerMask == 0) layerMask = 1UL;
        if (!copiedMatVal.HasValue)
        {
            copiedMatVal = WallMatVal;
            copiedMatMask = WallMatMask;
        }

        var pos = playerPos + fwd * 2.5f + new Vector3(0f, 1.25f, 0f);
        var rot = new Vector3(0f, playerRot, 0f);
        var scale = useBox
            ? new Vector3(1.5f, 1.25f, 0.08f)
            : new Vector3(1.5f, 1.25f, 1.0f);

        Collider* col;
        string kind;
        if (useBox)
        {
            col = (Collider*)sw->AddColliderBox(layerMask, &pos, &rot, &scale);
            kind = "Box";
        }
        else
        {
            col = (Collider*)sw->AddColliderPlaneTwoSided(layerMask, &pos, &rot, &scale);
            kind = "PlaneTwoSided";
        }

        if (col == null)
            return $"AddCollider{kind} returned null (layer=0x{layerMask:X}).";

        if (copiedMatVal.HasValue)
            col->SetMaterial(copiedMatVal.Value, copiedMatMask ?? 0xFFFFFFFFFFFFFFFFUL);

        sw->UpdateColliders();

        AABB bb = default;
        col->GetWorldBB(&bb);

        probeSceneWrapperPtr = (nint)sw;
        probeColliderPtr = (nint)col;

        var matVal = col->GetMaterialId();
        var matMask = col->GetMaterialMask();
        return $"{kind} active | sw=0x{(nint)sw:X} col=0x{(nint)col:X} layer=0x{col->LayerMask:X} " +
               $"mat=0x{matVal:X}/0x{matMask:X} pos={FmtV(pos)} rot={FmtV(rot)} scale={FmtV(scale)} " +
               $"bb=({FmtV(bb.Min)} -> {FmtV(bb.Max)})";
    }

    private static string DescribeRaycast(string label, Vector3 origin, Vector3 dir, float maxDist)
    {
        try
        {
            if (!BGCollisionModule.RaycastMaterialFilter(origin, dir, out var hit, maxDist))
                return $"  ray[{label}] miss (max={maxDist:0.0}m)";

            var baseLine =
                $"  ray[{label}] hit dist={hit.Distance:0.00}m pt={FmtV(hit.Point)} n={FmtV(hit.Normal)} mat=0x{hit.Material:X}";
            if (hit.Object == null)
                return baseLine + " obj=null";

            return baseLine + " | " + DescribeCollider(hit.Object);
        }
        catch (Exception ex)
        {
            return $"  ray[{label}] err={ex.GetType().Name}: {ex.Message}";
        }
    }

    private static string DescribeCollider(Collider* col)
    {
        var ct = col->GetColliderType();
        Vector3 tr = default, rt = default, sc = default;
        AABB bb = default;
        col->GetTranslation(&tr);
        col->GetRotation(&rt);
        col->GetScale(&sc);
        col->GetWorldBB(&bb);

        return $"type={ct} sc=0x{(nint)col->Scene:X} layer=0x{col->LayerMask:X} " +
               $"matVal=0x{col->ObjectMaterialValue:X} matMask=0x{col->ObjectMaterialMask:X} vis=0x{col->VisibilityFlags:X} " +
               $"tr={FmtV(tr)} rot={FmtV(rt)} scale={FmtV(sc)} bb=({FmtV(bb.Min)} -> {FmtV(bb.Max)})";
    }

    private static string FmtV(Vector3 v)
        => string.Create(CultureInfo.InvariantCulture, $"({v.X:0.00},{v.Y:0.00},{v.Z:0.00})");

    public void Dispose() => ClearAll();
}
