using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Bindings.ImGuizmo;

namespace DesCast;

public sealed class ScreenGizmo
{
    public bool Enabled { get; set; } = true;
    public bool RotateMode { get; set; }
    public bool LocalSpace { get; set; }
    public bool Snap { get; set; }
    public float MoveSnap { get; set; } = 0.1f;
    public float RotateSnapDeg { get; set; } = 5f;

    private bool wasUsing;

    public bool Draw(GameView game, ScreenPlacement screen, out bool finishedDrag)
    {
        finishedDrag = false;

        if (!Enabled || !game.TryGetGizmoMatrices(out var view, out var proj))
        {
            wasUsing = false;
            return false;
        }

        var vp = ImGui.GetMainViewport();
        if (vp.Size.X < 1f || vp.Size.Y < 1f)
        {
            wasUsing = false;
            return false;
        }

        var blockedByUi = !wasUsing
            && (ImGui.IsAnyItemHovered()
                || ImGui.IsAnyItemActive()
                || ImGui.IsWindowHovered(ImGuiHoveredFlags.AnyWindow));

        ImGuizmo.BeginFrame();
        ImGuizmo.Enable(!blockedByUi);
        ImGuizmo.SetOrthographic(false);
        ImGuizmo.SetDrawlist(ImGui.GetBackgroundDrawList());
        ImGuizmo.AllowAxisFlip(false);
        ImGuizmo.SetID(0x4443);
        ImGuizmo.SetRect(vp.Pos.X, vp.Pos.Y, vp.Size.X, vp.Size.Y);

        var matrix = screen.RotationMatrix;
        matrix.Translation = screen.Position;

        var op = RotateMode ? ImGuizmoOperation.Rotate : ImGuizmoOperation.Translate;
        var mode = LocalSpace ? ImGuizmoMode.Local : ImGuizmoMode.World;

        bool changed;
        if (Snap)
        {
            var delta = Matrix4x4.Identity;
            var snapVec = RotateMode ? new Vector3(RotateSnapDeg) : new Vector3(MoveSnap);
            changed = ImGuizmo.Manipulate(ref view, ref proj, op, mode, ref matrix, ref delta, ref snapVec.X);
        }
        else
        {
            changed = ImGuizmo.Manipulate(ref view, ref proj, op, mode, ref matrix);
        }

        var usingNow = ImGuizmo.IsUsing();
        var overNow = !blockedByUi && ImGuizmo.IsOver();
        if (usingNow || (overNow && !ImGui.IsMouseDown(ImGuiMouseButton.Right)))
            ImGui.SetNextFrameWantCaptureMouse(true);

        finishedDrag = wasUsing && !usingNow;
        wasUsing = usingNow;

        if (!changed) return false;

        if (!RotateMode)
        {
            if (IsFinite(matrix.Translation))
                screen.Position = matrix.Translation;
            return true;
        }

        const float rad2deg = 180f / MathF.PI;
        var pitch = MathF.Asin(Math.Clamp(-matrix.M32, -1f, 1f)) * rad2deg;
        float yaw;
        float roll;
        if (MathF.Abs(matrix.M32) < 0.9999f)
        {
            yaw = MathF.Atan2(matrix.M31, matrix.M33) * rad2deg;
            roll = MathF.Atan2(matrix.M12, matrix.M22) * rad2deg;
        }
        else
        {
            yaw = MathF.Atan2(-matrix.M13, matrix.M11) * rad2deg;
            roll = 0f;
        }

        var nextRot = new Vector3(pitch, yaw, roll);
        if (IsFinite(nextRot))
            screen.RotationDegrees = nextRot;

        return true;
    }

    public void Reset() => wasUsing = false;

    private static bool IsFinite(Vector3 v)
        => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
