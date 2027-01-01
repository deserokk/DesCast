using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Plugin.Services;
using DesCast.UI;
using FFXIVClientStructs.FFXIV.Client.System.Framework;

namespace DesCast;

internal sealed class DoorManager
{
    private const float ClickRangeYalms = 3.5f;
    private const float ClickDragTolerancePx = 18f;
    private const long ClickMaxDurationMs = 450;
    private const float ClickMaxCamCos = 0.9985f;
    private const int VkLButton = 0x01;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private ulong activeHouseId;
    private readonly Dictionary<string, bool> localDoorStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, double> proximityHoldUntil = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Vector3> playerPosScratch = new(32);
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private long lastTickTicks;

    private string pressedDoorKey = string.Empty;
    private Vector2 pressedMousePos;
    private Vector3 pressedCamForward;
    private long pressedAtMs;
    private bool pressedDoorActive;
    private bool prevLmbDown;

    public void Clear()
    {
        activeHouseId = 0;
        localDoorStates.Clear();
        proximityHoldUntil.Clear();
        playerPosScratch.Clear();
        lastTickTicks = 0;
        pressedDoorKey = string.Empty;
        pressedDoorActive = false;
        prevLmbDown = false;
    }

    public bool GetDoorOpen(ScreenPlacement s, CastSync cast)
    {
        if (!s.IsDoor) return false;
        if (s.DoorTrigger == ScreenPlacement.DoorTriggerMode.Proximity)
            return s.DoorIsOpen;

        var key = s.DoorStateKey();
        if (key.Length == 0) return false;
        return cast.DoorStateFor(key) ?? (localDoorStates.TryGetValue(key, out var open) && open);
    }

    public void SetDoorOpen(ScreenPlacement s, bool open, CastSync cast)
    {
        if (!s.IsDoor) return;
        var key = s.DoorStateKey();
        if (key.Length == 0) return;

        localDoorStates[key] = open;
        if (s.DoorTrigger == ScreenPlacement.DoorTriggerMode.Manual)
            cast.SetDoorState(key, open);
        s.DoorIsOpen = open;
    }

    public void ToggleDoor(ScreenPlacement s, CastSync cast)
        => SetDoorOpen(s, !GetDoorOpen(s, cast), cast);

    public void TickFramework(
        ulong houseId,
        IReadOnlyList<ScreenPlacement> screens,
        CastSync cast,
        IObjectTable objects)
    {
        if (houseId != activeHouseId)
        {
            activeHouseId = houseId;
            localDoorStates.Clear();
            proximityHoldUntil.Clear();
        }

        var nowTicks = clock.ElapsedTicks;
        var dt = lastTickTicks == 0
            ? 1f / 60f
            : Math.Clamp((float)((nowTicks - lastTickTicks) / (double)Stopwatch.Frequency), 0.001f, 0.25f);
        lastTickTicks = nowTicks;
        var nowSec = clock.Elapsed.TotalSeconds;

        var hasProximityDoor = false;
        for (var i = 0; i < screens.Count; i++)
        {
            var s = screens[i];
            if (s.Enabled && s.Powered && s.IsDoor && s.DoorTrigger == ScreenPlacement.DoorTriggerMode.Proximity)
            {
                hasProximityDoor = true;
                break;
            }
        }

        if (hasProximityDoor)
        {
            playerPosScratch.Clear();
            for (var i = 0; i < objects.Length; i++)
            {
                var obj = objects[i];
                if (obj is not IPlayerCharacter) continue;
                var p = obj.Position;
                playerPosScratch.Add(new Vector3(p.X, p.Y + 1.0f, p.Z));
            }
        }

        for (var i = 0; i < screens.Count; i++)
        {
            var s = screens[i];
            if (!s.IsDoor)
            {
                s.DoorIsOpen = false;
                s.DoorOpenAmount = 0f;
                continue;
            }

            var key = s.DoorStateKey();
            bool targetOpen;
            if (s.DoorTrigger == ScreenPlacement.DoorTriggerMode.Proximity)
            {
                var range = Math.Clamp(s.DoorProximityRange, 0.8f, 5.0f);
                var rangeSq = range * range;
                var someoneNear = false;
                if (s.Enabled && s.Powered)
                {
                    for (var p = 0; p < playerPosScratch.Count; p++)
                    {
                        if (Vector3.DistanceSquared(playerPosScratch[p], s.Position) <= rangeSq)
                        {
                            someoneNear = true;
                            break;
                        }
                    }
                }
                if (someoneNear && key.Length > 0)
                    proximityHoldUntil[key] = nowSec + Math.Clamp(s.DoorAutoCloseSeconds, 0.5f, 15.0f);
                targetOpen = key.Length > 0 && proximityHoldUntil.TryGetValue(key, out var until) && nowSec < until;
            }
            else
            {
                if (key.Length > 0 && cast.DoorStateFor(key) is { } synced)
                {
                    localDoorStates[key] = synced;
                    targetOpen = synced;
                }
                else
                {
                    targetOpen = key.Length > 0 && localDoorStates.TryGetValue(key, out var locOpen) && locOpen;
                }
            }

            s.DoorIsOpen = targetOpen;
            var speed = Math.Clamp(s.DoorSpeedSeconds, 0.15f, 3.00f);
            var step = dt / speed;
            var targetAmt = targetOpen ? 1f : 0f;
            if (s.DoorOpenAmount < targetAmt)
                s.DoorOpenAmount = MathF.Min(targetAmt, s.DoorOpenAmount + step);
            else if (s.DoorOpenAmount > targetAmt)
                s.DoorOpenAmount = MathF.Max(targetAmt, s.DoorOpenAmount - step);
        }
    }

    public static void ComputeTransform(
        ScreenPlacement s,
        Vector3 basePos,
        Vector3 baseAxisX,
        Vector3 baseAxisY,
        out Vector3 pos,
        out Vector3 axisX,
        out Vector3 axisY)
    {
        pos = basePos;
        axisX = baseAxisX;
        axisY = baseAxisY;

        if (!s.IsDoor || s.DoorOpenAmount <= 0.0001f)
            return;

        var t = Math.Clamp(s.DoorOpenAmount, 0f, 1f);

        if (s.DoorMode == ScreenPlacement.DoorMotion.Slide)
        {
            var offset = Math.Clamp(s.DoorSlideOffset, -0.30f, 0.30f);
            float stepT;
            float slideT;
            if (MathF.Abs(offset) > 0.002f)
            {
                stepT = SmoothStep(Math.Clamp(t / 0.22f, 0f, 1f));
                slideT = SmoothStep(Math.Clamp((t - 0.22f) / 0.78f, 0f, 1f));
            }
            else
            {
                stepT = 0f;
                slideT = SmoothStep(t);
            }

            var n = Vector3.Cross(baseAxisX, baseAxisY);
            var nLen = n.Length();
            n = nLen > 1e-6f ? n / nLen : s.Normal;

            var dir = s.DoorSlideReverse ? -1f : 1f;
            var slideVec = (baseAxisX * 2f) * (dir * Math.Clamp(s.DoorSlideFraction, 0.20f, 1.50f) * slideT);
            pos = basePos + n * (offset * stepT) + slideVec;
        }
        else if (s.DoorMode == ScreenPlacement.DoorMotion.Swing)
        {
            var ayLen = baseAxisY.Length();
            if (ayLen < 1e-5f) return;

            var up = baseAxisY / ayLen;
            var hinge = basePos + (s.DoorHingeRight ? baseAxisX : -baseAxisX);
            var r = basePos - hinge;
            var angleRad = SmoothStep(t) * Math.Clamp(s.DoorSwingAngle, -150f, 150f) * (MathF.PI / 180f);
            var signedRad = s.DoorHingeRight ? angleRad : -angleRad;
            var q = Quaternion.CreateFromAxisAngle(up, signedRad);
            pos = hinge + Vector3.Transform(r, q);
            axisX = Vector3.Transform(baseAxisX, q);
        }
    }

    public static bool AppendHandlePanels(
        ScreenPlacement s,
        Vector3 dPos,
        Vector3 dAx,
        Vector3 dAy,
        float entryFade,
        List<ScreenRenderer.Panel> drawList)
    {
        if (!s.IsDoor || s.DoorHandle == ScreenPlacement.DoorHandleStyle.None)
            return false;

        var halfW = dAx.Length();
        var halfH = dAy.Length();
        if (halfW < 0.05f || halfH < 0.05f) return false;

        var ux = dAx / halfW;
        var uy = dAy / halfH;
        var n = Vector3.Cross(ux, uy);
        var nLen = n.Length();
        if (nLen < 1e-6f) return false;
        n /= nLen;

        var (metalCol, metallic, gloss) = s.DoorHandleMetal switch
        {
            ScreenPlacement.DoorHandleFinish.MatteBlack => (new Vector3(0.11f, 0.12f, 0.13f), 0.55f, 0.45f),
            ScreenPlacement.DoorHandleFinish.Brass => (new Vector3(0.54f, 0.40f, 0.24f), 0.88f, 0.64f),
            _ => (new Vector3(0.58f, 0.61f, 0.66f), 0.94f, 0.82f),
        };

        var sideSign = s.DoorMode == ScreenPlacement.DoorMotion.Swing
            ? (s.DoorHingeRight ? -1f : 1f)
            : (s.DoorSlideReverse ? 1f : -1f);
        if (s.DoorHandleFlip) sideSign = -sideSign;

        var edgeInset = MathF.Min(0.11f, halfW * 0.28f);
        var xOff = sideSign * MathF.Max(0f, halfW - edgeInset);
        var yOff = Math.Clamp(s.DoorHandleHeight, -0.45f, 0.45f) * (halfH * 2f);
        var hCenter = dPos + ux * xOff + uy * yOff;
        var doorT = MathF.Max(s.Thickness, 0.008f);
        var opacity = Math.Clamp(entryFade, 0f, 1f);

        if (s.DoorHandle == ScreenPlacement.DoorHandleStyle.PullBar)
        {
            var barHalfH = Math.Clamp(halfH * 0.17f, 0.10f, 0.23f);
            var boxHalfW = 0.017f;
            var protrude = 0.044f;

            drawList.Add(MakeMetalBox(hCenter + n * protrude, ux * boxHalfW, uy * barHalfH, protrude, metalCol, opacity, new Vector4(1f, 1f, metallic, gloss)));
            drawList.Add(MakeMetalBox(hCenter - n * doorT, ux * boxHalfW, uy * barHalfH, protrude, metalCol, opacity, new Vector4(1f, -1f, metallic, gloss)));
        }
        else if (s.DoorHandle == ScreenPlacement.DoorHandleStyle.Knob)
        {
            var boxHalf = 0.022f;
            var protrude = 0.036f;

            drawList.Add(MakeMetalBox(hCenter + n * protrude, ux * boxHalf, uy * boxHalf, protrude, metalCol, opacity, new Vector4(2f, 1f, metallic, gloss)));
            drawList.Add(MakeMetalBox(hCenter - n * doorT, ux * boxHalf, uy * boxHalf, protrude, metalCol, opacity, new Vector4(2f, -1f, metallic, gloss)));
        }

        return true;
    }

    public void TickClickAndHover(
        GameView.CameraState? cam,
        IReadOnlyList<ScreenPlacement> screens,
        Vector3? ear,
        ScreenPlacement? editingSelected,
        bool uiHidden,
        Action<ScreenPlacement> onToggle)
    {
        var windowInactive = false;
        unsafe
        {
            var fw = Framework.Instance();
            windowInactive = fw != null && fw->WindowInactive;
        }
        if (windowInactive)
        {
            prevLmbDown = false;
            pressedDoorActive = false;
            pressedDoorKey = string.Empty;
            return;
        }

        var lmbDown = ImGui.IsMouseDown(ImGuiMouseButton.Left) || (GetAsyncKeyState(VkLButton) & 0x8000) != 0;
        var lmbJustPressed = lmbDown && !prevLmbDown;
        var lmbJustReleased = !lmbDown && prevLmbDown;
        prevLmbDown = lmbDown;

        var camForward = Vector3.Zero;
        var hasCamForward = false;
        if (cam is { } camVal)
        {
            var center4 = Vector4.Transform(new Vector4(0f, 0f, 0.5f, 1f), camVal.InverseViewProjection);
            if (MathF.Abs(center4.W) > 1e-9f && float.IsFinite(center4.W))
            {
                var centerWorld = new Vector3(center4.X, center4.Y, center4.Z) / center4.W;
                var cf = centerWorld - camVal.Position;
                var cfLen = cf.Length();
                if (cfLen > 1e-6f && float.IsFinite(cfLen))
                {
                    camForward = cf / cfLen;
                    hasCamForward = true;
                }
            }
        }

        var mouse = ImGui.GetMousePos();
        var mouseValid = float.IsFinite(mouse.X) && mouse.X > -10000f
                      && float.IsFinite(mouse.Y) && mouse.Y > -10000f;

        if (pressedDoorActive && lmbJustReleased)
        {
            var elapsedMs = clock.ElapsedMilliseconds - pressedAtMs;
            var camDot = hasCamForward ? Vector3.Dot(camForward, pressedCamForward) : 1f;
            var dragOk = !mouseValid || Vector2.Distance(mouse, pressedMousePos) < ClickDragTolerancePx;
            if (!uiHidden && elapsedMs <= ClickMaxDurationMs && camDot > ClickMaxCamCos && dragOk)
            {
                for (var i = 0; i < screens.Count; i++)
                {
                    var s = screens[i];
                    if (!s.Enabled || !s.Powered || !s.IsDoor || s.DoorTrigger != ScreenPlacement.DoorTriggerMode.Manual)
                        continue;
                    if (editingSelected is not null && ReferenceEquals(s, editingSelected))
                        continue;
                    if (string.Equals(s.DoorStateKey(), pressedDoorKey, StringComparison.OrdinalIgnoreCase))
                    {
                        onToggle(s);
                        break;
                    }
                }
            }
            pressedDoorActive = false;
            pressedDoorKey = string.Empty;
        }

        if (uiHidden || cam is not { } c || ear is not { } e)
            return;

        if (ImGui.IsWindowHovered(ImGuiHoveredFlags.AnyWindow)
            || ImGui.IsAnyItemHovered()
            || ImGui.IsAnyItemActive()
            || ImGui.GetIO().WantCaptureMouse)
            return;

        var vp = ImGui.GetMainViewport();
        if (vp.Size.X < 1f || vp.Size.Y < 1f || !mouseValid) return;

        var ndcX = ((mouse.X - vp.Pos.X) / vp.Size.X) * 2f - 1f;
        var ndcY = 1f - ((mouse.Y - vp.Pos.Y) / vp.Size.Y) * 2f;
        var mid4 = Vector4.Transform(new Vector4(ndcX, ndcY, 0.5f, 1f), c.InverseViewProjection);
        if (MathF.Abs(mid4.W) <= 1e-9f || !float.IsFinite(mid4.W)) return;
        var worldMid = new Vector3(mid4.X, mid4.Y, mid4.Z) / mid4.W;
        var dir = worldMid - c.Position;
        var dirLen = dir.Length();
        if (dirLen <= 1e-6f || !float.IsFinite(dirLen)) return;
        dir /= dirLen;

        ScreenPlacement? hovered = null;
        var bestDist = float.MaxValue;

        for (var i = 0; i < screens.Count; i++)
        {
            var s = screens[i];
            if (!s.Enabled || !s.Powered || !s.IsDoor || s.DoorTrigger != ScreenPlacement.DoorTriggerMode.Manual)
                continue;
            if (editingSelected is not null && ReferenceEquals(s, editingSelected))
                continue;

            ComputeTransform(s, s.Position, s.AxisX, s.AxisY, out var dPos, out var dAx, out var dAy);
            if (Vector3.Distance(e, s.Position) > ClickRangeYalms && Vector3.Distance(e, dPos) > ClickRangeYalms)
                continue;

            var axLenSq = dAx.LengthSquared();
            var ayLenSq = dAy.LengthSquared();
            if (axLenSq < 1e-6f || ayLenSq < 1e-6f) continue;

            var n = Vector3.Cross(dAx, dAy);
            var nLen = n.Length();
            if (nLen < 1e-6f) continue;
            n /= nLen;

            var denom = Vector3.Dot(dir, n);
            if (MathF.Abs(denom) < 1e-4f) continue;

            var dist = Vector3.Dot(dPos - c.Position, n) / denom;
            if (dist <= 0.05f || dist >= bestDist) continue;

            var hit = c.Position + dir * dist - dPos;
            var u = Vector3.Dot(hit, dAx) / axLenSq;
            var v = Vector3.Dot(hit, dAy) / ayLenSq;
            if (MathF.Abs(u) > 1.0f || MathF.Abs(v) > 1.0f) continue;

            bestDist = dist;
            hovered = s;
        }

        if (hovered is not null)
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            DrawHoverLabel(vp, mouse, hovered.DoorIsOpen ? $"Close {hovered.Name}" : $"Open {hovered.Name}");

            if (lmbJustPressed)
            {
                var key = hovered.DoorStateKey();
                if (key.Length > 0)
                {
                    pressedDoorKey = key;
                    pressedMousePos = mouse;
                    pressedCamForward = hasCamForward ? camForward : Vector3.UnitZ;
                    pressedAtMs = clock.ElapsedMilliseconds;
                    pressedDoorActive = true;
                }
            }
        }
    }

    private static void DrawHoverLabel(ImGuiViewportPtr vp, Vector2 mouse, string text)
    {
        var padX = 8f * Chrome.Scale;
        var padY = 4f * Chrome.Scale;
        var textSize = ImGui.CalcTextSize(text);
        var boxSize = new Vector2(textSize.X + padX * 2f, textSize.Y + padY * 2f);
        var pos = mouse + new Vector2(16f, 16f);
        var maxX = vp.Pos.X + vp.Size.X - boxSize.X - 6f;
        var maxY = vp.Pos.Y + vp.Size.Y - boxSize.Y - 6f;
        pos.X = Math.Clamp(pos.X, vp.Pos.X + 6f, MathF.Max(vp.Pos.X + 6f, maxX));
        pos.Y = Math.Clamp(pos.Y, vp.Pos.Y + 6f, MathF.Max(vp.Pos.Y + 6f, maxY));

        var dl = ImGui.GetForegroundDrawList();
        var end = pos + boxSize;
        var rnd = 4f * Chrome.Scale;
        dl.AddRectFilled(pos, end, Neon.U(new Vector4(0.05f, 0.06f, 0.08f, 0.88f)), rnd);
        dl.AddRect(pos, end, Neon.U(new Vector4(1f, 1f, 1f, 0.20f)), rnd, ImDrawFlags.None, 1f);
        dl.AddText(pos + new Vector2(padX, padY), Neon.U(new Vector4(0.95f, 0.97f, 1f, 0.96f)), text);
    }

    private static ScreenRenderer.Panel MakeMetalBox(
        Vector3 center, Vector3 ax, Vector3 ay, float thickness, Vector3 metalCol, float opacity, Vector4 mountParams)
        => new(
            center,
            ax,
            ay,
            opacity,
            1f, 1f, 1f,
            metalCol,
            0f,
            Vector2.One,
            false,
            thickness,
            metalCol,
            0,
            0,
            Vector2.One,
            0f,
            0,
            ReceiveLighting: true,
            FixtureMode: 3,
            FixtureLevel: 1f,
            MountParams: mountParams);

    private static float SmoothStep(float u) => u * u * (3f - 2f * u);
}
