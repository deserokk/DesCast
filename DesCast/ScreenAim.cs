using System;
using System.Collections.Generic;
using System.Numerics;

namespace DesCast;

internal static class ScreenAim
{

    private const float PadHalfAngleDegrees = 2.5f;

    private static readonly float PadTangent =
        MathF.Tan(PadHalfAngleDegrees * MathF.PI / 180f);

    private const float EdgeOnEpsilon = 1e-4f;

    internal static ScreenPlacement? Pick(
        GameView.CameraState cam, IReadOnlyList<ScreenPlacement> screens)
    {
        if (Forward(cam) is not { } forward) return null;

        ScreenPlacement? bestReal = null;
        var bestRealDistance = float.MaxValue;

        ScreenPlacement? bestPadded = null;
        var bestPaddedScore = float.MaxValue;

        for (var i = 0; i < screens.Count; i++)
        {
            var s = screens[i];
            if (s.Kind is ScreenPlacement.EmitterKind.Music
                    or ScreenPlacement.EmitterKind.Dampener
                    or ScreenPlacement.EmitterKind.HouseLight
                    or ScreenPlacement.EmitterKind.PropSwap
                    or ScreenPlacement.EmitterKind.GlassPane
                    or ScreenPlacement.EmitterKind.SkySwap
                    or ScreenPlacement.EmitterKind.Whiteboard
                || Plugin.IsSilentSpeaker(s))
                continue;
            var axisX = s.AxisX;
            var axisY = s.AxisY;

            var halfX = axisX.Length();
            var halfY = axisY.Length();
            if (halfX <= 1e-4f || halfY <= 1e-4f) continue;

            var normal = Vector3.Cross(axisX, axisY);
            var normalLength = normal.Length();
            if (normalLength <= 1e-6f) continue;
            normal /= normalLength;

            float distance;
            float u;
            float v;
            float padWorld;
            float padU;
            float padV;

            if (MathF.Abs(s.CurveDegrees) > 0.3f)
            {
                var phi = Math.Clamp(s.CurveDegrees, -180f, 180f) * (MathF.PI / 180f);
                var absPhi = MathF.Abs(phi);
                var halfPhi = absPhi * 0.5f;
                var sgn = phi >= 0f ? 1f : -1f;
                var radius = (2f * halfX) / absPhi;
                var cz = sgn * radius;
                var nx = axisX / halfX;
                var ny = axisY / halfY;

                var relCam = cam.Position - s.Position;
                var roX = Vector3.Dot(relCam, nx);
                var roY = Vector3.Dot(relCam, ny);
                var roZ = Vector3.Dot(relCam, normal);
                var rdX = Vector3.Dot(forward, nx);
                var rdY = Vector3.Dot(forward, ny);
                var rdZ = Vector3.Dot(forward, normal);

                var ox = roX;
                var oz = roZ - cz;
                var qa = rdX * rdX + rdZ * rdZ;
                if (qa < 1e-8f) continue;
                var qb = ox * rdX + oz * rdZ;
                var qc = ox * ox + oz * oz - radius * radius;
                var disc = qb * qb - qa * qc;
                if (disc < 0f) continue;

                var sd = MathF.Sqrt(disc);
                var t0 = (-qb - sd) / qa;
                var t1 = (-qb + sd) / qa;

                var hitFound = false;
                distance = 0f;
                u = 0f;
                v = 0f;
                padWorld = 0f;
                padU = 0f;
                padV = 0f;

                for (var ri = 0; ri < 2; ri++)
                {
                    var tc = ri == 0 ? t0 : t1;
                    if (tc <= 0f) continue;

                    var hx = roX + rdX * tc;
                    var hy = roY + rdY * tc;
                    var hz = roZ + rdZ * tc;
                    var theta = MathF.Atan2(hx, sgn * (cz - hz));
                    var cu = theta / halfPhi;
                    var cv = hy / halfY;
                    var cpw = tc * PadTangent;
                    var cpu = cpw / halfX;
                    var cpv = cpw / halfY;

                    if (MathF.Abs(cu) <= 1f + cpu && MathF.Abs(cv) <= 1f + cpv)
                    {
                        distance = tc;
                        u = cu;
                        v = cv;
                        padWorld = cpw;
                        padU = cpu;
                        padV = cpv;
                        hitFound = true;
                        break;
                    }
                }

                if (!hitFound) continue;
            }
            else
            {
                var denominator = Vector3.Dot(forward, normal);
                if (MathF.Abs(denominator) < EdgeOnEpsilon) continue;

                distance = Vector3.Dot(s.Position - cam.Position, normal) / denominator;
                if (distance <= 0f) continue;

                var hit = cam.Position + forward * distance;
                var offset = hit - s.Position;

                u = Vector3.Dot(offset, axisX) / (halfX * halfX);
                v = Vector3.Dot(offset, axisY) / (halfY * halfY);

                padWorld = distance * PadTangent;
                padU = padWorld / halfX;
                padV = padWorld / halfY;

                if (MathF.Abs(u) > 1f + padU || MathF.Abs(v) > 1f + padV) continue;
            }

            if (MathF.Abs(u) <= 1f && MathF.Abs(v) <= 1f)
            {
                if (distance < bestRealDistance)
                {
                    bestRealDistance = distance;
                    bestReal = s;
                }
                continue;
            }

            var score = MathF.Max(
                (MathF.Abs(u) - 1f) / MathF.Max(padU, 1e-6f),
                (MathF.Abs(v) - 1f) / MathF.Max(padV, 1e-6f));

            if (score < bestPaddedScore)
            {
                bestPaddedScore = score;
                bestPadded = s;
            }
        }

        return bestReal ?? bestPadded;
    }

    private static Vector3? Forward(GameView.CameraState cam)
    {
        if (Unproject(cam.InverseViewProjection, 0.5f) is not { } mid) return null;

        var direction = mid - cam.Position;
        var length = direction.Length();
        return length <= 1e-6f ? null : direction / length;
    }

    private static Vector3? Unproject(Matrix4x4 inverseViewProjection, float z)
    {
        var p = Vector4.Transform(new Vector4(0f, 0f, z, 1f), inverseViewProjection);
        if (MathF.Abs(p.W) <= 1e-9f || !float.IsFinite(p.W)) return null;
        var q = new Vector3(p.X, p.Y, p.Z) / p.W;
        return float.IsFinite(q.X) && float.IsFinite(q.Y) && float.IsFinite(q.Z) ? q : null;
    }
}
