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

            var denominator = Vector3.Dot(forward, normal);
            if (MathF.Abs(denominator) < EdgeOnEpsilon) continue;

            var distance = Vector3.Dot(s.Position - cam.Position, normal) / denominator;
            if (distance <= 0f) continue;

            var hit = cam.Position + forward * distance;
            var offset = hit - s.Position;

            var u = Vector3.Dot(offset, axisX) / (halfX * halfX);
            var v = Vector3.Dot(offset, axisY) / (halfY * halfY);

            var padWorld = distance * PadTangent;
            var padU = padWorld / halfX;
            var padV = padWorld / halfY;

            if (MathF.Abs(u) > 1f + padU || MathF.Abs(v) > 1f + padV) continue;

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
