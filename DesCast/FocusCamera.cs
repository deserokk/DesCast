using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Hooking;
using Dalamud.Interface;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using DesCast.UI;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using FFXIVClientStructs.FFXIV.Client.UI;
using CsGameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using CsVisibilityFlags = FFXIVClientStructs.FFXIV.Client.Game.Object.VisibilityFlags;
using DalamudObjectKind = Dalamud.Game.ClientState.Objects.Enums.ObjectKind;

namespace DesCast;

internal sealed unsafe class FocusCamera : IDisposable
{
    private const float EaseInSeconds = 0.22f;
    private const float HoldDurationSeconds = 0.75f;
    private const float HoldCancelDragPx1x = 8f;
    private const float HoldRingRadius1x = 18f;
    private const float MinStrokeStepUv = 0.004f;
    private const int MaxProbeStrokes = 64;
    private const int VkLButton = 0x01;
    private const int VkEscape = 0x1B;
    private const CsVisibilityFlags DeadzoneHideFlags = CsVisibilityFlags.Model | CsVisibilityFlags.Nameplate;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private delegate void CameraUpdateDelegate(CameraBase* camera);

    private Hook<CameraUpdateDelegate>? cameraUpdateHook;
    private nint hookedUpdateAddress;
    private string? hookError;
    private bool hookPrewarmed;

    private readonly Stopwatch clock = Stopwatch.StartNew();

    private bool isFocused;
    private ScreenPlacement? focusedScreen;
    private ulong focusedHouseId;
    private uint focusedTerritory;
    private double focusStartedSec;
    private bool diagLoggedAfterFocus;

    private Vector3 startCamPos;
    private Vector3 startLookAt;
    private Vector3 targetCamPos;
    private Vector3 targetLookAt;
    private Vector3 lastWrittenPos;
    private Vector3 lastWrittenLookAt;
    private int hookHitsWhileFocused;

    private bool prevLmbDown;
    private bool prevEscDown;
    private bool swallowEscAfterExit;
    private double swallowEscUntilSec;
    private ScreenPlacement? holdTarget;
    private Vector2 holdStartPos;
    private double holdStartedSec;

    private readonly Vector4[] uiRectsScratch = new Vector4[UiRects.Max];
    private bool nativeUiHovered;
    private bool captureWindowHovered;

    private readonly Dictionary<uint, CsVisibilityFlags> hiddenInDeadzone = new();
    private readonly HashSet<uint> deadzoneNowScratch = new();
    private readonly List<uint> deadzoneRemoveScratch = new();

    private readonly List<List<Vector2>> probeStrokes = new();
    private List<Vector2>? activeProbeStroke;
    private bool activeBoardDrawing;
    private bool textAnchorDragging;
    private WhiteboardManager? boundBoards;
    private float probeScrollTotal;
    private bool hasHoverUv;
    private float hoverU;
    private float hoverV;
    private bool hudHovered;
    private Vector2 lastWatchMousePos;
    private double watchUiAwakeUntilSec;
    private bool hidGameUiForFocus;
    private bool? pendingNativeUiVisible;
    private volatile bool hudPopupOpen;
    private volatile bool closeHudPopupRequested;

    public bool IsFocused => isFocused;
    public bool HoveringInteractable { get; private set; }
    public ScreenPlacement? FocusedScreen => focusedScreen;
    public bool ProbeArmed { get; set; }
    public bool WatchPillAwake => clock.Elapsed.TotalSeconds < watchUiAwakeUntilSec || hudHovered;
    public ImGuiKey ExitKey { get; set; } = ImGuiKey.Escape;
    internal Action<bool>? OnFocusChanged;
    internal bool IsGameUiHidden => pendingNativeUiVisible.HasValue ? !pendingNativeUiVisible.Value : Plugin.GameGui.GameUiHidden;
    internal void SetHudPopupOpen(bool open) => hudPopupOpen = open;

    internal bool ConsumeCloseHudPopupRequested()
    {
        if (!closeHudPopupRequested) return false;
        closeHudPopupRequested = false;
        return true;
    }

    internal void ToggleHideGameUi()
    {
        if (!IsGameUiHidden)
        {
            pendingNativeUiVisible = false;
            hidGameUiForFocus = true;
        }
        else
        {
            pendingNativeUiVisible = true;
            hidGameUiForFocus = false;
        }
    }

    private void ApplyPendingNativeUiVisibility()
    {
        if (pendingNativeUiVisible is not { } wantVisible) return;
        pendingNativeUiVisible = null;
        try
        {
            var mod = RaptureAtkModule.Instance();
            if (mod != null)
                mod->SetUiVisibility(wantVisible);
        }
        catch { }
    }

    internal string FocusedDisplayName => focusedScreen is not null ? DisplayName(focusedScreen) : string.Empty;
    internal bool HasHoverUv => hasHoverUv;
    internal float HoverU => hoverU;
    internal float HoverV => hoverV;
    internal float ProbeScrollTotal => probeScrollTotal;
    internal bool HookOk => hookError is null;
    internal int ProbeStrokeCount => probeStrokes.Count;
    internal void SetHudHovered(bool hovered) => hudHovered = hovered;

    internal void ClearProbeInk()
    {
        probeStrokes.Clear();
        activeProbeStroke = null;
    }

    public static bool TryCaptureCurrentCamera(out Vector3 pos, out Vector3 lookAt)
    {
        pos = Vector3.Zero;
        lookAt = Vector3.Zero;
        try
        {
            var mgr = CameraManager.Instance();
            var active = mgr != null ? mgr->GetActiveCamera() : null;
            if (active == null) return false;
            pos = active->CameraBase.SceneCamera.Object.Position;
            lookAt = active->CameraBase.SceneCamera.LookAtVector;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool TryFocus(
        ScreenPlacement screen,
        GameView.HouseLocation? location,
        uint territoryType,
        GameView.CameraState? cam,
        out string message)
    {
        Vector3 goalPos;
        Vector3 goalLook;
        if (screen.HasFocusCameraPreset)
        {
            goalPos = screen.FocusCameraPos;
            goalLook = screen.FocusCameraLookAt;
        }
        else
        {
            var viewerPos = cam?.Position ?? (screen.Position + Vector3.UnitZ);
            if (!ComputeAutoFrame(screen, viewerPos, out goalPos, out goalLook))
            {
                message = "Could not compute focus angle for that screen.";
                return false;
            }
        }

        CaptureStartPose(cam, out startCamPos, out startLookAt);
        targetCamPos = goalPos;
        targetLookAt = goalLook;
        lastWrittenPos = startCamPos;
        lastWrittenLookAt = startLookAt;

        EnsureCameraHook();

        focusedScreen = screen;
        focusedHouseId = location?.Id ?? 0;
        focusedTerritory = territoryType;
        focusStartedSec = clock.Elapsed.TotalSeconds;
        diagLoggedAfterFocus = false;
        hookHitsWhileFocused = 0;

        probeStrokes.Clear();
        activeProbeStroke = null;
        activeBoardDrawing = false;
        probeScrollTotal = 0f;
        hasHoverUv = false;
        hudHovered = false;
        nativeUiHovered = false;
        lastWatchMousePos = ImGui.GetMousePos();
        watchUiAwakeUntilSec = clock.Elapsed.TotalSeconds + 3.0;
        ClearHoldState();

        isFocused = true;
        OnFocusChanged?.Invoke(true);

        var modeText = hookError is null ? "hook active" : $"fallback ({hookError})";
        var presetText = screen.HasFocusCameraPreset ? "custom" : "auto";
        message = $"Focused '{DisplayName(screen)}' ({presetText}, {modeText}). Press Esc to exit.";
        AppendLog(
            $"[camprobe] ENTER '{DisplayName(screen)}' preset={presetText} mode={modeText} "
            + $"target=({targetCamPos.X:F2},{targetCamPos.Y:F2},{targetCamPos.Z:F2}) "
            + $"lookAt=({targetLookAt.X:F2},{targetLookAt.Y:F2},{targetLookAt.Z:F2})");
        return true;
    }

    public void Exit(string reason)
    {
        if (!isFocused) return;

        var name = focusedScreen is not null ? DisplayName(focusedScreen) : "(none)";
        var hiddenCount = hiddenInDeadzone.Count;
        RestoreDeadzoneVisibility();

        AppendLog($"[camprobe] EXIT '{name}' reason={reason} hits={hookHitsWhileFocused} hidden={hiddenCount}");

        isFocused = false;
        focusedScreen = null;
        focusedHouseId = 0;
        focusedTerritory = 0;
        probeStrokes.Clear();
        activeProbeStroke = null;
        activeBoardDrawing = false;
        textAnchorDragging = false;
        boundBoards?.CancelTextDraft();
        boundBoards?.CancelEyedropper();
        boundBoards = null;
        hasHoverUv = false;
        hudHovered = false;
        hudPopupOpen = false;
        closeHudPopupRequested = false;
        nativeUiHovered = false;
        HoveringInteractable = false;
        ClearHoldState();
        if (hidGameUiForFocus)
        {
            hidGameUiForFocus = false;
            if (Plugin.GameGui.GameUiHidden || pendingNativeUiVisible == false)
                pendingNativeUiVisible = true;
        }
        OnFocusChanged?.Invoke(false);
    }

    public void TickFramework(
        bool pluginEnabled,
        bool loggedIn,
        GameView.HouseLocation? location,
        uint territoryType,
        ICondition condition,
        bool isGPosing,
        GameView.CameraState? cam)
    {
        ApplyPendingNativeUiVisibility();

        var fw = Framework.Instance();
        var windowInactive = fw != null && fw->WindowInactive;
        var escDown = !windowInactive
                      && (Plugin.Keys[VirtualKey.ESCAPE] || (GetAsyncKeyState(VkEscape) & 0x8000) != 0);
        var escJustPressed = escDown && !prevEscDown;
        prevEscDown = escDown;

        if (!isFocused)
        {
            if (pluginEnabled && loggedIn && !hookPrewarmed
                && !condition[ConditionFlag.BetweenAreas] && !condition[ConditionFlag.BetweenAreas51])
            {
                var mgr = CameraManager.Instance();
                if (mgr != null && mgr->GetActiveCamera() != null)
                {
                    hookPrewarmed = true;
                    EnsureCameraHook();
                }
            }

            if (swallowEscAfterExit)
            {
                if (escDown || clock.Elapsed.TotalSeconds < swallowEscUntilSec)
                {
                    Plugin.Keys.SetRawValue(VirtualKey.ESCAPE, 0);
                    Plugin.Keys[VirtualKey.ESCAPE] = false;
                }
                else
                {
                    swallowEscAfterExit = false;
                }
            }
            return;
        }

        void ExitNow(string reason)
        {
            Exit(reason);
            ApplyPendingNativeUiVisibility();
        }

        if (hidGameUiForFocus && !pendingNativeUiVisible.HasValue && !Plugin.GameGui.GameUiHidden)
            hidGameUiForFocus = false;

        if (!pluginEnabled) { ExitNow("disabled"); return; }
        if (!loggedIn) { ExitNow("logout"); return; }
        if (location is null || location.Value.Id != focusedHouseId) { ExitNow("left-house"); return; }
        if (territoryType != focusedTerritory) { ExitNow("territory-changed"); return; }
        if (isGPosing) { ExitNow("gpose"); return; }
        if (condition[ConditionFlag.InCombat]) { ExitNow("combat"); return; }
        if (condition[ConditionFlag.OccupiedInCutSceneEvent] || condition[ConditionFlag.WatchingCutscene]) { ExitNow("cutscene"); return; }
        if (condition[ConditionFlag.BetweenAreas] || condition[ConditionFlag.BetweenAreas51]) { ExitNow("zone-transition"); return; }
        if (condition[ConditionFlag.BoundByDuty]) { ExitNow("duty"); return; }

        var gameTyping = IsGameTextInputActive();
        if (ExitKey == ImGuiKey.Escape && escJustPressed && !gameTyping)
        {
            if (hudPopupOpen)
            {
                swallowEscAfterExit = true;
                swallowEscUntilSec = clock.Elapsed.TotalSeconds + 0.25;
                Plugin.Keys.ClearAll();
                Plugin.Keys.SetRawValue(VirtualKey.ESCAPE, 0);
                closeHudPopupRequested = true;
                return;
            }
            if (boundBoards is { EyedropperMode: true })
            {
                swallowEscAfterExit = true;
                swallowEscUntilSec = clock.Elapsed.TotalSeconds + 0.25;
                Plugin.Keys.ClearAll();
                Plugin.Keys.SetRawValue(VirtualKey.ESCAPE, 0);
                boundBoards.CancelEyedropper();
                return;
            }
            if (boundBoards is { HasTextDraft: true })
            {
                swallowEscAfterExit = true;
                swallowEscUntilSec = clock.Elapsed.TotalSeconds + 0.25;
                Plugin.Keys.ClearAll();
                Plugin.Keys.SetRawValue(VirtualKey.ESCAPE, 0);
                boundBoards.CancelTextDraft();
                return;
            }
            swallowEscAfterExit = true;
            swallowEscUntilSec = clock.Elapsed.TotalSeconds + 0.25;
            Plugin.Keys.ClearAll();
            Plugin.Keys.SetRawValue(VirtualKey.ESCAPE, 0);
            ExitNow("exit-key");
            return;
        }

        if (!gameTyping)
            Plugin.Keys.ClearAll();

        UpdateDeadzoneVisibility();

        if (!diagLoggedAfterFocus && clock.Elapsed.TotalSeconds - focusStartedSec >= 0.35)
        {
            diagLoggedAfterFocus = true;
            DumpDiagnostics(cam);
        }
    }

    private void UpdateDeadzoneVisibility()
    {
        if (focusedScreen is not { } s) return;

        var ax = s.AxisX;
        var ay = s.AxisY;
        var halfW = ax.Length();
        var halfH = ay.Length();
        if (halfW <= 1e-4f || halfH <= 1e-4f) return;

        var ux = ax / halfW;
        var uy = ay / halfH;
        var n = Vector3.Cross(ux, uy);
        var nLen = n.Length();
        if (nLen <= 1e-6f) return;
        n /= nLen;

        if (Vector3.Dot(targetCamPos - s.Position, n) < 0f)
            n = -n;

        var camDist = Vector3.Distance(targetCamPos, s.Position);
        deadzoneNowScratch.Clear();

        var objects = Plugin.Objects;
        for (var i = 0; i < objects.Length; i++)
        {
            var obj = objects[i];
            if (obj is null || obj.Address == 0) continue;
            if (obj is not Dalamud.Game.ClientState.Objects.SubKinds.IPlayerCharacter
                && obj.ObjectKind != DalamudObjectKind.Companion) continue;

            var p = obj.Position + new Vector3(0f, 1.0f, 0f);
            var rel = p - s.Position;
            var lx = Vector3.Dot(rel, ux);
            var ly = Vector3.Dot(rel, uy);
            var lz = Vector3.Dot(rel, n);

            if (lz < -0.45f || lz > camDist + 0.65f) continue;
            if (MathF.Abs(lx) > halfW + 0.65f || MathF.Abs(ly) > halfH + 1.15f) continue;

            var id = obj.EntityId;
            deadzoneNowScratch.Add(id);
            var go = (CsGameObject*)obj.Address;
            if (!hiddenInDeadzone.ContainsKey(id))
                hiddenInDeadzone[id] = go->RenderFlags & DeadzoneHideFlags;
            go->RenderFlags |= DeadzoneHideFlags;
        }

        if (hiddenInDeadzone.Count == 0) return;

        deadzoneRemoveScratch.Clear();
        foreach (var kv in hiddenInDeadzone)
        {
            if (!deadzoneNowScratch.Contains(kv.Key))
                deadzoneRemoveScratch.Add(kv.Key);
        }

        for (var r = 0; r < deadzoneRemoveScratch.Count; r++)
        {
            var id = deadzoneRemoveScratch[r];
            var origBits = hiddenInDeadzone[id];
            hiddenInDeadzone.Remove(id);

            for (var i = 0; i < objects.Length; i++)
            {
                var obj = objects[i];
                if (obj is null || obj.Address == 0 || obj.EntityId != id) continue;
                var go = (CsGameObject*)obj.Address;
                go->RenderFlags = (go->RenderFlags & ~DeadzoneHideFlags) | origBits;
                break;
            }
        }
    }

    private void RestoreDeadzoneVisibility()
    {
        if (hiddenInDeadzone.Count == 0) return;

        try
        {
            var objects = Plugin.Objects;
            for (var i = 0; i < objects.Length; i++)
            {
                var obj = objects[i];
                if (obj is null || obj.Address == 0) continue;
                if (hiddenInDeadzone.TryGetValue(obj.EntityId, out var origBits))
                {
                    var go = (CsGameObject*)obj.Address;
                    go->RenderFlags = (go->RenderFlags & ~DeadzoneHideFlags) | origBits;
                }
            }
        }
        catch { }
        hiddenInDeadzone.Clear();
    }

    private static bool IsGameTextInputActive()
    {
        try
        {
            var mod = RaptureAtkModule.Instance();
            return mod != null && mod->IsTextInputActive();
        }
        catch
        {
            return false;
        }
    }

    public void DrawCaptureSurface(bool uiHidden)
    {
        if (!isFocused)
        {
            nativeUiHovered = false;
            captureWindowHovered = false;
            return;
        }

        var fw = Framework.Instance();
        var windowInactive = fw != null && fw->WindowInactive;
        var vp = ImGui.GetMainViewport();
        var mouse = ImGui.GetMousePos();
        var mouseValid = !windowInactive
                         && float.IsFinite(mouse.X) && mouse.X > -10000f
                         && float.IsFinite(mouse.Y) && mouse.Y > -10000f;

        var dragging = activeBoardDrawing || textAnchorDragging || activeProbeStroke is not null;
        if (uiHidden)
        {
            nativeUiHovered = false;
        }
        else if (!dragging && mouseValid && vp.Size.X > 1f && vp.Size.Y > 1f)
        {
            var mx = mouse.X - vp.Pos.X;
            var my = mouse.Y - vp.Pos.Y;
            var rectCount = UiRects.Collect(uiRectsScratch, vp.Size.X, vp.Size.Y, interactiveOnly: true);
            var hitUi = false;
            for (var i = 0; i < rectCount; i++)
            {
                var r = uiRectsScratch[i];
                if (mx >= r.X && mx <= r.Z && my >= r.Y && my <= r.W)
                {
                    hitUi = true;
                    break;
                }
            }
            nativeUiHovered = hitUi;
        }
        else if (!dragging)
        {
            nativeUiHovered = false;
        }

        if (nativeUiHovered)
        {
            captureWindowHovered = false;
            return;
        }

        ImGui.SetNextFrameWantCaptureMouse(true);
        if (!IsGameTextInputActive())
            ImGui.SetNextFrameWantCaptureKeyboard(true);

        ImGui.SetNextWindowPos(vp.Pos, ImGuiCond.Always);
        ImGui.SetNextWindowSize(vp.Size, ImGuiCond.Always);
        const ImGuiWindowFlags captureFlags =
            ImGuiWindowFlags.NoDecoration
            | ImGuiWindowFlags.NoBackground
            | ImGuiWindowFlags.NoMove
            | ImGuiWindowFlags.NoSavedSettings
            | ImGuiWindowFlags.NoBringToFrontOnFocus
            | ImGuiWindowFlags.NoFocusOnAppearing
            | ImGuiWindowFlags.NoNav;

        if (ImGui.Begin("##descast-focus-capture", captureFlags))
        {
            var sinkHovered = ImGui.IsWindowHovered(ImGuiHoveredFlags.None);
            var wheel = ImGui.GetIO().MouseWheel;
            if (!windowInactive && MathF.Abs(wheel) > 0.0001f)
                probeScrollTotal += wheel;

            ImGui.SetCursorScreenPos(vp.Pos);
            ImGui.InvisibleButton("##descast-focus-sink", vp.Size);
            var sinkActive = ImGui.IsItemActive();
            captureWindowHovered = sinkHovered
                || (sinkActive && ImGui.IsWindowHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem));
        }
        else
        {
            captureWindowHovered = false;
        }
        ImGui.End();
    }

    public void DrawOverlay(
        GameView.CameraState? cam,
        GameView.HouseLocation? location,
        uint territoryType,
        IReadOnlyList<ScreenPlacement> screens,
        ScreenPlacement? editingSelected,
        bool uiHidden,
        WhiteboardManager boards,
        CastSync cast,
        bool isHostOrEditor,
        Vector3? playerPos)
    {
        boundBoards = boards;
        var fw = Framework.Instance();
        var windowInactive = fw != null && fw->WindowInactive;

        var lmbDown = !windowInactive
                      && (ImGui.IsMouseDown(ImGuiMouseButton.Left) || (GetAsyncKeyState(VkLButton) & 0x8000) != 0);
        var lmbJustPressed = lmbDown && !prevLmbDown;
        var lmbJustReleased = !lmbDown && prevLmbDown;
        prevLmbDown = lmbDown;

        if (isFocused && focusedScreen is { } target)
        {
            HoveringInteractable = false;
            var curMouse = ImGui.GetMousePos();
            if (!windowInactive
                && float.IsFinite(curMouse.X) && float.IsFinite(curMouse.Y)
                && Vector2.DistanceSquared(curMouse, lastWatchMousePos) > 9f)
            {
                lastWatchMousePos = curMouse;
                watchUiAwakeUntilSec = clock.Elapsed.TotalSeconds + 2.8;
            }

            if (ExitKey != ImGuiKey.Escape
                && !windowInactive
                && !ImGui.GetIO().WantTextInput
                && ImGui.IsKeyPressed(ExitKey))
            {
                Exit("exit-key");
                return;
            }

            if (target.Kind is ScreenPlacement.EmitterKind.Whiteboard or ScreenPlacement.EmitterKind.Video)
            {
                var canDrawNow = boards.CanDraw(target, isHostOrEditor, cast);
                DrawFocusedBoardInput(target, cam, lmbDown, lmbJustPressed, windowInactive, canDrawNow, boards, cast);
            }
            else
            {
                DrawFocusedProbeInkAndReticle(target, cam, lmbDown, lmbJustPressed, windowInactive);
            }
            return;
        }

        if (uiHidden || windowInactive || cam is not { } c)
        {
            HoveringInteractable = false;
            if (holdTarget is not null) ClearHoldState();
            return;
        }

        DrawHoldRingOverlay(
            c, location, territoryType, screens, editingSelected,
            lmbDown, lmbJustPressed, lmbJustReleased, boards, cast, isHostOrEditor, playerPos);
    }

    private void DrawFocusedBoardInput(
        ScreenPlacement target,
        GameView.CameraState? cam,
        bool lmbDown,
        bool lmbJustPressed,
        bool windowInactive,
        bool canDrawNow,
        WhiteboardManager boards,
        CastSync cast)
    {
        if (cam is not { } c) return;

        var vp = ImGui.GetMainViewport();
        var mouse = ImGui.GetMousePos();
        var mouseValid = !windowInactive
                         && float.IsFinite(mouse.X) && mouse.X > -10000f
                         && float.IsFinite(mouse.Y) && mouse.Y > -10000f;
        var uiClear = captureWindowHovered && !hudHovered && !nativeUiHovered;

        hasHoverUv = false;
        if (!canDrawNow && target.Kind == ScreenPlacement.EmitterKind.Video)
        {
            if (activeBoardDrawing)
            {
                activeBoardDrawing = false;
                boards.EndStroke(target, cast);
            }
            textAnchorDragging = false;
            return;
        }

        var altDropper = !boards.EyedropperMode && !boards.EraserMode && !boards.TextMode && ImGui.GetIO().KeyAlt;
        if (boards.EyedropperMode || altDropper)
        {
            if (activeBoardDrawing)
            {
                activeBoardDrawing = false;
                boards.EndStroke(target, cast);
            }
            textAnchorDragging = false;

            if (mouseValid && uiClear && TryRaycastScreenUv(c, target, mouse, vp, out var eu, out var ev, out _))
            {
                hasHoverUv = true;
                hoverU = eu;
                hoverV = ev;
                var hitInk = boards.TrySampleInkColor(target, eu, ev, out var sampledRgb);
                if (canDrawNow && lmbJustPressed && hitInk)
                {
                    boards.ApplySampledColor(target, sampledRgb);
                    return;
                }

                if (TryProjectUvToScreen(c, target, vp, eu, ev, out var loupe))
                {
                    var dl = ImGui.GetBackgroundDrawList(vp);
                    var s = Chrome.Scale;
                    var r = 14f * s;
                    var dark = ImGui.ColorConvertFloat4ToU32(new Vector4(0f, 0f, 0f, 0.78f));
                    var light = ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 0.92f));
                    if (hitInk)
                    {
                        var col = ImGui.ColorConvertFloat4ToU32(new Vector4(sampledRgb, 1f));
                        dl.AddCircle(loupe, r, col, 28, MathF.Max(5f, 5.5f * s));
                    }
                    else
                    {
                        dl.AddCircle(loupe, r, dark, 28, MathF.Max(3f, 3.2f * s));
                        dl.AddLine(loupe - new Vector2(r * 0.45f, 0f), loupe + new Vector2(r * 0.45f, 0f), light, 1.3f);
                        dl.AddLine(loupe - new Vector2(0f, r * 0.45f), loupe + new Vector2(0f, r * 0.45f), light, 1.3f);
                    }
                    dl.AddCircle(loupe, r + 3.2f * s, dark, 28, 1.4f);
                    dl.AddCircle(loupe, r + 2.2f * s, light, 28, 1.2f);
                    dl.AddCircleFilled(loupe, MathF.Max(1.8f, 2f * s), light);
                }
            }
            return;
        }

        if (boards.TextMode)
        {
            if (activeBoardDrawing)
            {
                activeBoardDrawing = false;
                boards.EndStroke(target, cast);
            }

            if (mouseValid && uiClear && TryRaycastScreenUv(c, target, mouse, vp, out var tu, out var tv, out _))
            {
                hasHoverUv = true;
                hoverU = tu;
                hoverV = tv;

                if (canDrawNow && lmbDown)
                {
                    if (lmbJustPressed)
                    {
                        textAnchorDragging = true;
                        boards.BeginOrMoveTextDraft(target, new Vector2(tu, tv));
                    }
                    else if (textAnchorDragging && boards.IsTextDraftOn(target))
                    {
                        boards.BeginOrMoveTextDraft(target, new Vector2(tu, tv));
                    }
                }
            }

            if (!lmbDown || !canDrawNow)
                textAnchorDragging = false;

            var textDrawList = ImGui.GetBackgroundDrawList(vp);
            var tScale = Chrome.Scale;
            if (boards.IsTextDraftOn(target)
                && TryProjectUvToScreen(c, target, vp, boards.TextDraftAnchor.X, boards.TextDraftAnchor.Y, out var anchorPt))
            {
                var arm = 5f * tScale;
                var darkCol = ImGui.ColorConvertFloat4ToU32(new Vector4(0f, 0f, 0f, 0.48f));
                var accentCol = ImGui.ColorConvertFloat4ToU32(new Vector4(Neon.Accent.X, Neon.Accent.Y, Neon.Accent.Z, 0.65f));
                textDrawList.AddLine(anchorPt - new Vector2(arm, 0f), anchorPt + new Vector2(arm, 0f), darkCol, 2.8f);
                textDrawList.AddLine(anchorPt - new Vector2(0f, arm), anchorPt + new Vector2(0f, arm), darkCol, 2.8f);
                textDrawList.AddLine(anchorPt - new Vector2(arm, 0f), anchorPt + new Vector2(arm, 0f), accentCol, 1.3f);
                textDrawList.AddLine(anchorPt - new Vector2(0f, arm), anchorPt + new Vector2(0f, arm), accentCol, 1.3f);

                var tickLen = 12f * tScale;
                var (tx0, tx1) = boards.TextAlign switch
                {
                    1 => (anchorPt.X - tickLen * 0.5f, anchorPt.X + tickLen * 0.5f),
                    2 => (anchorPt.X - tickLen, anchorPt.X),
                    _ => (anchorPt.X, anchorPt.X + tickLen),
                };
                var ty = anchorPt.Y + arm + 3f * tScale;
                textDrawList.AddLine(new Vector2(tx0, ty), new Vector2(tx1, ty), darkCol, 2.6f);
                textDrawList.AddLine(new Vector2(tx0, ty), new Vector2(tx1, ty), accentCol, 1.3f);
            }

            if (boards.TryGetTextCaretUv(target, out var caretTopUv, out var caretBotUv, out var caretVisible) && caretVisible)
            {
                WhiteboardManager.GetInnerClipUv(target, out var padU, out var padV);
                if (caretTopUv.X >= padU && caretTopUv.X <= 1f - padU && caretBotUv.Y >= padV && caretBotUv.Y <= 1f - padV)
                {
                    var topY = Math.Clamp(caretTopUv.Y, padV, 1f - padV);
                    var botY = Math.Clamp(caretBotUv.Y, padV, 1f - padV);
                    if (TryProjectUvToScreen(c, target, vp, caretTopUv.X, topY, out var pTop)
                        && TryProjectUvToScreen(c, target, vp, caretTopUv.X, botY, out var pBot))
                    {
                        var argb = boards.ActiveColorArgb(target);
                        var cr = ((argb >> 16) & 0xFF) / 255f;
                        var cg = ((argb >> 8) & 0xFF) / 255f;
                        var cb = (argb & 0xFF) / 255f;
                        var luma = 0.2126f * cr + 0.7152f * cg + 0.0722f * cb;
                        var backCol = luma >= 0.25f
                            ? ImGui.ColorConvertFloat4ToU32(new Vector4(0f, 0f, 0f, 0.65f))
                            : ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 0.72f));
                        var foreCol = ImGui.ColorConvertFloat4ToU32(new Vector4(cr, cg, cb, 1f));
                        textDrawList.AddLine(pTop, pBot, backCol, MathF.Max(4f, 4.2f * tScale));
                        textDrawList.AddLine(pTop, pBot, foreCol, MathF.Max(2f, 2.2f * tScale));
                    }
                }
            }

            if (uiClear && hasHoverUv && canDrawNow && TryProjectUvToScreen(c, target, vp, hoverU, hoverV, out var ibeam))
            {
                var halfH = 9f * tScale;
                var capW = 4f * tScale;
                var darkCol = ImGui.ColorConvertFloat4ToU32(new Vector4(0f, 0f, 0f, 0.75f));
                var lightCol = ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 0.95f));
                textDrawList.AddLine(ibeam - new Vector2(0f, halfH), ibeam + new Vector2(0f, halfH), darkCol, 3.2f);
                textDrawList.AddLine(ibeam + new Vector2(-capW, -halfH), ibeam + new Vector2(capW, -halfH), darkCol, 3.2f);
                textDrawList.AddLine(ibeam + new Vector2(-capW, halfH), ibeam + new Vector2(capW, halfH), darkCol, 3.2f);
                textDrawList.AddLine(ibeam - new Vector2(0f, halfH), ibeam + new Vector2(0f, halfH), lightCol, 1.4f);
                textDrawList.AddLine(ibeam + new Vector2(-capW, -halfH), ibeam + new Vector2(capW, -halfH), lightCol, 1.4f);
                textDrawList.AddLine(ibeam + new Vector2(-capW, halfH), ibeam + new Vector2(capW, halfH), lightCol, 1.4f);
            }
            return;
        }

        if (boards.StampMode)
        {
            if (activeBoardDrawing)
            {
                activeBoardDrawing = false;
                boards.EndStroke(target, cast);
            }
            textAnchorDragging = false;

            if (mouseValid && uiClear && TryRaycastScreenUv(c, target, mouse, vp, out var su, out var sv, out _))
            {
                hasHoverUv = true;
                hoverU = su;
                hoverV = sv;

                var wheel = ImGui.GetIO().MouseWheel;
                if (MathF.Abs(wheel) > 0.001f)
                    boards.RotateStampStep(wheel > 0f ? 1 : -1);

                if (!windowInactive && ImGui.IsMouseClicked(ImGuiMouseButton.Right))
                    boards.StampFlipX = !boards.StampFlipX;

                WhiteboardManager.GetInnerClipUv(target, out var padU, out var padV);
                su = Math.Clamp(su, padU, 1f - padU);
                sv = Math.Clamp(sv, padV, 1f - padV);

                if (canDrawNow && lmbJustPressed)
                    boards.PlaceStamp(target, new Vector2(su, sv), cast.LocalTag, cast);

                var minScreenSpan = 480f;
                if (TryProjectUvToScreen(c, target, vp, 0.5f, 0f, out var topMid)
                    && TryProjectUvToScreen(c, target, vp, 0.5f, 1f, out var botMid)
                    && TryProjectUvToScreen(c, target, vp, 0f, 0.5f, out var leftMid)
                    && TryProjectUvToScreen(c, target, vp, 1f, 0.5f, out var rightMid))
                {
                    var hPx = Vector2.Distance(topMid, botMid);
                    var wPx = Vector2.Distance(leftMid, rightMid);
                    minScreenSpan = MathF.Max(64f, MathF.Min(wPx, hPx));
                }
                var radiusPx = Math.Clamp(boards.ActiveStampSizeNorm() * minScreenSpan * 0.5f, 6f, 220f);

                if (TryProjectUvToScreen(c, target, vp, su, sv, out var ghostPos))
                {
                    var dl = ImGui.GetBackgroundDrawList(vp);
                    var argb = boards.ActiveColorArgb(target);
                    var gr = ((argb >> 16) & 0xFF) / 255f;
                    var gg = ((argb >> 8) & 0xFF) / 255f;
                    var gb = (argb & 0xFF) / 255f;
                    var ghostCol = ImGui.ColorConvertFloat4ToU32(new Vector4(gr, gg, gb, 0.72f));
                    var luma = 0.2126f * gr + 0.7152f * gg + 0.0722f * gb;
                    var cutoutCol = luma < 0.25f
                        ? ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 0.40f))
                        : ImGui.ColorConvertFloat4ToU32(new Vector4(0f, 0f, 0f, 0.40f));
                    WhiteboardManager.DrawStampImGui(
                        dl, ghostPos, radiusPx, boards.ActiveStampId(), boards.StampRotationDeg, boards.StampFlipX, ghostCol, cutoutCol);
                }
            }
            return;
        }

        textAnchorDragging = false;
        if (mouseValid && uiClear && TryRaycastScreenUv(c, target, mouse, vp, out var u, out var v, out _))
        {
            hasHoverUv = true;
            hoverU = u;
            hoverV = v;

            if (canDrawNow && lmbDown)
            {
                if (!activeBoardDrawing)
                {
                    if (lmbJustPressed)
                    {
                        activeBoardDrawing = true;
                        boards.BeginStroke(target, new Vector2(u, v), cast.LocalTag);
                    }
                }
                else
                {
                    boards.AppendStrokePoint(target, new Vector2(u, v), cast);
                }
            }
        }

        if ((!lmbDown || !canDrawNow || !uiClear) && activeBoardDrawing)
        {
            activeBoardDrawing = false;
            boards.EndStroke(target, cast);
        }

        var drawList = ImGui.GetBackgroundDrawList(vp);
        if (boards.GetLivePreviewStroke(target, out var isActiveDrag) is { Points.Count: > 0 } preview)
        {
            var rgb = new Vector3(
                ((preview.ColorArgb >> 16) & 0xFF) / 255f,
                ((preview.ColorArgb >> 8) & 0xFF) / 255f,
                (preview.ColorArgb & 0xFF) / 255f);
            var alpha = ((preview.ColorArgb >> 24) & 0xFF) / 255f;

            if (target.Kind == ScreenPlacement.EmitterKind.Whiteboard)
            {
                rgb *= target.Brightness * target.Tint;
                rgb = (rgb - new Vector3(0.5f)) * target.Contrast + new Vector3(0.5f);
                var lumaPre = Vector3.Dot(rgb, new Vector3(0.2126f, 0.7152f, 0.0722f));
                rgb = Vector3.Lerp(new Vector3(lumaPre), rgb, target.Saturation);
                rgb = Vector3.Clamp(rgb, Vector3.Zero, Vector3.One);
                if (!target.AmbientLight)
                {
                    var faceN = Vector3.Cross(target.AxisX, target.AxisY);
                    var nLen = faceN.Length();
                    faceN = nLen > 1e-6f ? faceN / nLen : Vector3.UnitZ;
                    if (Vector3.Dot(c.Position - target.Position, faceN) < 0f)
                        faceN = -faceN;
                    var hemi = 0.90f + 0.18f * Math.Clamp(faceN.Y * 0.5f + 0.5f, 0f, 1f);
                    var lit = Vector3.Clamp(
                        SkyManager.SampleRoomAmbient() * hemi,
                        new Vector3(0.28f, 0.28f, 0.30f),
                        new Vector3(1.40f));
                    rgb *= lit;
                }
            }
            rgb = Vector3.Clamp(rgb, Vector3.Zero, Vector3.One);
            var colU32 = ImGui.ColorConvertFloat4ToU32(new Vector4(rgb, alpha));

            var minScreenSpan = 480f;
            if (TryProjectUvToScreen(c, target, vp, 0.5f, 0f, out var topMid)
                && TryProjectUvToScreen(c, target, vp, 0.5f, 1f, out var botMid)
                && TryProjectUvToScreen(c, target, vp, 0f, 0.5f, out var leftMid)
                && TryProjectUvToScreen(c, target, vp, 1f, 0.5f, out var rightMid))
            {
                var hPx = Vector2.Distance(topMid, botMid);
                var wPx = Vector2.Distance(leftMid, rightMid);
                minScreenSpan = MathF.Max(64f, MathF.Min(wPx, hPx));
            }
            var strokePx = Math.Clamp(preview.WidthNorm * minScreenSpan, 2f, 40f);
            WhiteboardManager.GetInnerClipUv(target, out var padU, out var padV);

            Vector2 ClampPreviewUv(Vector2 p) => new(
                Math.Clamp(p.X, padU, 1f - padU),
                Math.Clamp(p.Y, padV, 1f - padV));

            void DrawPass(uint passCol, float passWidth, Vector2 offset)
            {
                if (preview.Points.Count == 1)
                {
                    var p0 = ClampPreviewUv(preview.Points[0]);
                    if (TryProjectUvToScreen(c, target, vp, p0.X, p0.Y, out var s0))
                        drawList.AddCircleFilled(s0 + offset, passWidth * 0.5f, passCol, 16);
                }
                else
                {
                    var prevOk = false;
                    var prevPos = Vector2.Zero;
                    for (var i = 0; i < preview.Points.Count; i++)
                    {
                        var uv = ClampPreviewUv(preview.Points[i]);
                        if (TryProjectUvToScreen(c, target, vp, uv.X, uv.Y, out var curPos))
                        {
                            var pt = curPos + offset;
                            if (prevOk)
                                drawList.AddLine(prevPos, pt, passCol, passWidth);
                            drawList.AddCircleFilled(pt, passWidth * 0.5f, passCol, 12);
                            prevPos = pt;
                            prevOk = true;
                        }
                        else
                        {
                            prevOk = false;
                        }
                    }
                }
            }

            if (isActiveDrag)
            {
                var luma = Vector3.Dot(rgb, new Vector3(0.2126f, 0.7152f, 0.0722f));
                var shadowCol = luma < 0.14f
                    ? ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 0.18f))
                    : ImGui.ColorConvertFloat4ToU32(new Vector4(0f, 0f, 0f, 0.26f));
                DrawPass(shadowCol, strokePx + 2f, new Vector2(2f, 2f) * Chrome.Scale);
            }

            DrawPass(colU32, strokePx, Vector2.Zero);
        }

        if (uiClear && hasHoverUv && canDrawNow && TryProjectUvToScreen(c, target, vp, hoverU, hoverV, out var reticle))
        {
            var scale = Chrome.Scale;
            var edgePx = boards.ActiveWidthNorm() * 240f * scale;
            var r = Math.Clamp(edgePx, 4f * scale, 22f * scale);
            if (boards.EraserMode)
            {
                drawList.AddCircle(reticle, r, ImGui.ColorConvertFloat4ToU32(new Vector4(0f, 0f, 0f, 0.7f)), 24, 3f);
                drawList.AddCircle(reticle, r, ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 0.95f)), 24, 1.5f);
            }
            else
            {
                var argb = boards.ActiveColorArgb(target);
                var bCol = new Vector4(
                    ((argb >> 16) & 0xFF) / 255f,
                    ((argb >> 8) & 0xFF) / 255f,
                    (argb & 0xFF) / 255f,
                    0.95f);
                drawList.AddCircleFilled(reticle, MathF.Max(2.5f, r * 0.65f), ImGui.ColorConvertFloat4ToU32(bCol));
                drawList.AddCircle(reticle, MathF.Max(3.5f, r * 0.65f + 1f), ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 0.75f)), 20, 1.2f);
            }
        }
    }

    private void DrawFocusedProbeInkAndReticle(
        ScreenPlacement target,
        GameView.CameraState? cam,
        bool lmbDown,
        bool lmbJustPressed,
        bool windowInactive)
    {
        if (cam is not { } c) return;

        var vp = ImGui.GetMainViewport();
        var mouse = ImGui.GetMousePos();
        var mouseValid = !windowInactive
                         && float.IsFinite(mouse.X) && mouse.X > -10000f
                         && float.IsFinite(mouse.Y) && mouse.Y > -10000f;
        var uiClear = captureWindowHovered && !hudHovered && !nativeUiHovered;

        hasHoverUv = false;
        if (mouseValid && uiClear && TryRaycastScreenUv(c, target, mouse, vp, out var u, out var v, out _))
        {
            hasHoverUv = true;
            hoverU = u;
            hoverV = v;

            if (lmbDown)
            {
                if (activeProbeStroke is null)
                {
                    if (lmbJustPressed)
                        activeProbeStroke = new List<Vector2> { new(u, v) };
                }
                else
                {
                    var last = activeProbeStroke[^1];
                    if (Vector2.Distance(last, new Vector2(u, v)) >= MinStrokeStepUv)
                        activeProbeStroke.Add(new Vector2(u, v));
                }
            }
        }

        if (!lmbDown && activeProbeStroke is not null)
        {
            if (activeProbeStroke.Count >= 1)
            {
                if (probeStrokes.Count >= MaxProbeStrokes)
                    probeStrokes.RemoveAt(0);
                probeStrokes.Add(activeProbeStroke);
            }
            activeProbeStroke = null;
        }

        var scale = Chrome.Scale;
        var fg = ImGui.GetForegroundDrawList();
        var strokeCol = Neon.U(Neon.Accent);
        var thickness = MathF.Max(2f, 2.8f * scale);

        for (var i = 0; i < probeStrokes.Count; i++)
            DrawStroke(fg, c, target, vp, probeStrokes[i], strokeCol, thickness);
        if (activeProbeStroke is not null)
            DrawStroke(fg, c, target, vp, activeProbeStroke, Neon.U(Neon.Green), thickness);

        if (hasHoverUv && TryProjectUvToScreen(c, target, vp, hoverU, hoverV, out var reticle))
        {
            var r = 6f * scale;
            var rc = Neon.U(Neon.Green);
            fg.AddCircle(reticle, r, rc, 20, MathF.Max(1.5f, 1.5f * scale));
            fg.AddLine(reticle - new Vector2(r + 4f * scale, 0f), reticle - new Vector2(r - 2f * scale, 0f), rc, 1.5f);
            fg.AddLine(reticle + new Vector2(r - 2f * scale, 0f), reticle + new Vector2(r + 4f * scale, 0f), rc, 1.5f);
            fg.AddLine(reticle - new Vector2(0f, r + 4f * scale), reticle - new Vector2(0f, r - 2f * scale), rc, 1.5f);
            fg.AddLine(reticle + new Vector2(0f, r - 2f * scale), reticle + new Vector2(0f, r + 4f * scale), rc, 1.5f);
        }
    }

    private void DrawHoldRingOverlay(
        GameView.CameraState cam,
        GameView.HouseLocation? location,
        uint territoryType,
        IReadOnlyList<ScreenPlacement> screens,
        ScreenPlacement? editingSelected,
        bool lmbDown,
        bool lmbJustPressed,
        bool lmbJustReleased,
        WhiteboardManager boards,
        CastSync cast,
        bool isHostOrEditor,
        Vector3? playerPos)
    {
        if (ImGui.IsWindowHovered(ImGuiHoveredFlags.AnyWindow)
            || ImGui.IsAnyItemHovered()
            || ImGui.IsAnyItemActive()
            || ImGui.GetIO().WantCaptureMouse)
        {
            HoveringInteractable = false;
            ClearHoldState();
            return;
        }

        var mouse = ImGui.GetMousePos();
        if (!float.IsFinite(mouse.X) || mouse.X <= -10000f || !float.IsFinite(mouse.Y) || mouse.Y <= -10000f)
        {
            HoveringInteractable = false;
            ClearHoldState();
            return;
        }

        var vp = ImGui.GetMainViewport();
        if (vp.Size.X < 1f || vp.Size.Y < 1f)
        {
            HoveringInteractable = false;
            return;
        }

        if (lmbJustReleased)
        {
            ClearHoldState();
            HoveringInteractable = FindHoldTarget(
                cam, screens, editingSelected, mouse, vp, boards, cast, isHostOrEditor, playerPos) is not null;
            return;
        }

        var hovered = FindHoldTarget(
            cam, screens, editingSelected, mouse, vp, boards, cast, isHostOrEditor, playerPos);

        if (lmbJustPressed && hovered is not null)
        {
            holdTarget = hovered;
            holdStartPos = mouse;
            holdStartedSec = clock.Elapsed.TotalSeconds;
        }

        HoveringInteractable = holdTarget is not null || hovered is not null;

        if (holdTarget is null) return;
        if (!lmbDown)
        {
            ClearHoldState();
            return;
        }

        var scale = Chrome.Scale;
        if (Vector2.Distance(mouse, holdStartPos) > HoldCancelDragPx1x * scale)
        {
            ClearHoldState();
            return;
        }

        var progress = Math.Clamp((float)((clock.Elapsed.TotalSeconds - holdStartedSec) / HoldDurationSeconds), 0f, 1f);
        var fg = ImGui.GetForegroundDrawList();
        var radius = HoldRingRadius1x * scale;
        var stroke = MathF.Max(2.5f, 3.2f * scale);

        fg.AddCircle(holdStartPos, radius, ImGui.ColorConvertFloat4ToU32(new Vector4(0f, 0f, 0f, 0.55f)), 32, stroke + 2f);
        fg.AddCircle(holdStartPos, radius, ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 0.25f)), 32, stroke);

        const float startAng = -MathF.PI * 0.5f;
        var endAng = startAng + MathF.PI * 2f * progress;
        fg.PathClear();
        fg.PathArcTo(holdStartPos, radius, startAng, endAng, 32);
        fg.PathStroke(Neon.U(Neon.Accent), ImDrawFlags.None, stroke);

        if (progress >= 1f)
        {
            var picked = holdTarget;
            ClearHoldState();
            TryFocus(picked, location, territoryType, cam, out _);
        }
    }

    private ScreenPlacement? FindHoldTarget(
        GameView.CameraState cam,
        IReadOnlyList<ScreenPlacement> screens,
        ScreenPlacement? editingSelected,
        Vector2 mouse,
        ImGuiViewportPtr vp,
        WhiteboardManager boards,
        CastSync cast,
        bool isHostOrEditor,
        Vector3? playerPos)
    {
        ScreenPlacement? best = null;
        var bestDist = float.MaxValue;
        for (var i = 0; i < screens.Count; i++)
        {
            var s = screens[i];
            if (!CanHoldFocus(s, boards, cast, isHostOrEditor)) continue;
            if (editingSelected is not null && ReferenceEquals(s, editingSelected)) continue;
            if (!TryRaycastScreenUv(cam, s, mouse, vp, out _, out _, out var hitWorld)) continue;
            if ((s.Kind == ScreenPlacement.EmitterKind.Whiteboard || s.Thickness > 0.0005f)
                && Vector3.Dot(cam.Position - hitWorld, s.Normal) <= 0f) continue;
            var maxRange = s.EffectiveEngageRange();
            if (maxRange > 0f && playerPos is { } pPos && DistanceToScreenSurface(pPos, s, hitWorld) > maxRange)
                continue;
            var d = Vector3.Distance(cam.Position, hitWorld);
            if (d < bestDist)
            {
                bestDist = d;
                best = s;
            }
        }
        return best;
    }

    private static float DistanceToScreenSurface(Vector3 p, ScreenPlacement s, Vector3 hitWorld)
    {
        var ax = s.AxisX;
        var ay = s.AxisY;
        var halfW = ax.Length();
        var halfH = ay.Length();
        if (halfW <= 1e-4f || halfH <= 1e-4f)
            return Vector3.Distance(p, hitWorld);

        var ux = ax / halfW;
        var uy = ay / halfH;
        var rel = p - s.Position;
        var lx = Math.Clamp(Vector3.Dot(rel, ux), -halfW, halfW);
        var ly = Math.Clamp(Vector3.Dot(rel, uy), -halfH, halfH);
        var closest = s.Position + ux * lx + uy * ly;
        return MathF.Min(Vector3.Distance(p, closest), Vector3.Distance(p, hitWorld));
    }

    private bool CanHoldFocus(ScreenPlacement s, WhiteboardManager boards, CastSync cast, bool isHostOrEditor)
    {
        if (!s.Enabled || !s.Powered || s.IsDoor) return false;
        if (s.Kind == ScreenPlacement.EmitterKind.Whiteboard)
            return boards.CanDraw(s, isHostOrEditor, cast) || ProbeArmed;
        if (s.Kind == ScreenPlacement.EmitterKind.Video)
            return true;
        return ProbeArmed && s.Kind == ScreenPlacement.EmitterKind.Info;
    }

    private void ClearHoldState()
    {
        holdTarget = null;
        holdStartPos = Vector2.Zero;
        holdStartedSec = 0;
    }

    private void EnsureCameraHook()
    {
        try
        {
            var mgr = CameraManager.Instance();
            if (mgr == null)
            {
                hookError = "CameraManager null";
                return;
            }

            var active = mgr->GetActiveCamera();
            if (active == null || active->CameraBase.VirtualTable == null)
            {
                hookError = "active camera vtable null";
                return;
            }

            var addr = (nint)active->CameraBase.VirtualTable->Update;
            if (addr == 0)
            {
                hookError = "CameraBase.Update addr 0";
                return;
            }

            if (cameraUpdateHook is not null && hookedUpdateAddress == addr)
            {
                hookError = null;
                return;
            }

            cameraUpdateHook?.Dispose();
            cameraUpdateHook = Plugin.GameInterop.HookFromAddress<CameraUpdateDelegate>(addr, OnCameraUpdate);
            cameraUpdateHook.Enable();
            hookedUpdateAddress = addr;
            hookError = null;
        }
        catch (Exception ex)
        {
            hookError = $"{ex.GetType().Name}: {ex.Message}";
            Plugin.Log.Warning($"[camprobe] Camera hook unavailable, degrading to mouse capture: {hookError}");
        }
    }

    private void OnCameraUpdate(CameraBase* camBase)
    {
        cameraUpdateHook!.Original(camBase);

        if (!isFocused || camBase == null) return;

        var mgr = CameraManager.Instance();
        if (mgr == null || (CameraBase*)mgr->GetActiveCamera() != camBase) return;

        var rawT = Math.Clamp((float)((clock.Elapsed.TotalSeconds - focusStartedSec) / EaseInSeconds), 0f, 1f);
        var t = rawT * rawT * (3f - 2f * rawT);
        var curPos = Vector3.Lerp(startCamPos, targetCamPos, t);
        var curLook = Vector3.Lerp(startLookAt, targetLookAt, t);

        camBase->SceneCamera.Object.Position = curPos;
        camBase->SceneCamera.LookAtVector = curLook;
        camBase->SceneCamera.Vector_1 = Vector3.UnitY;

        var gameCam = (Camera*)camBase;
        gameCam->InputDeltaH = 0f;
        gameCam->InputDeltaV = 0f;
        gameCam->InputDeltaHAdjusted = 0f;
        gameCam->InputDeltaVAdjusted = 0f;

        lastWrittenPos = curPos;
        lastWrittenLookAt = curLook;
        hookHitsWhileFocused++;
    }

    private static void CaptureStartPose(GameView.CameraState? cam, out Vector3 pos, out Vector3 lookAt)
    {
        if (TryCaptureCurrentCamera(out pos, out lookAt)) return;
        pos = cam?.Position ?? Vector3.Zero;
        lookAt = pos + Vector3.UnitZ;
    }

    private static Vector3? TryReadLiveRenderOrigin()
    {
        try
        {
            var mgr = CameraManager.Instance();
            var active = mgr != null ? mgr->GetActiveCamera() : null;
            if (active == null || active->CameraBase.SceneCamera.RenderCamera == null) return null;
            return active->CameraBase.SceneCamera.RenderCamera->Origin;
        }
        catch
        {
            return null;
        }
    }

    private static bool ComputeAutoFrame(
        ScreenPlacement s,
        Vector3 viewerPos,
        out Vector3 camPos,
        out Vector3 lookAt)
    {
        camPos = Vector3.Zero;
        lookAt = s.Position;

        var axisX = s.AxisX;
        var axisY = s.AxisY;
        var halfW = axisX.Length();
        var halfH = axisY.Length();
        if (halfW <= 1e-4f || halfH <= 1e-4f) return false;

        var normal = Vector3.Cross(axisX, axisY);
        var nLen = normal.Length();
        if (nLen <= 1e-6f) return false;
        normal /= nLen;

        if (Vector3.Dot(viewerPos - s.Position, normal) < 0f)
            normal = -normal;

        var fov = 0.78f;
        try
        {
            var mgr = CameraManager.Instance();
            var active = mgr != null ? mgr->GetActiveCamera() : null;
            if (active != null)
                fov = Math.Clamp(active->FoV, 0.35f, 1.4f);
        }
        catch { }

        var vp = ImGui.GetMainViewport();
        var aspect = vp.Size.Y > 1f ? vp.Size.X / vp.Size.Y : 16f / 9f;
        var tanHalfV = MathF.Tan(fov * 0.5f);
        var tanHalfH = tanHalfV * aspect;
        const float fill = 0.76f;

        var distV = halfH / MathF.Max(1e-4f, tanHalfV * fill);
        var distH = halfW / MathF.Max(1e-4f, tanHalfH * fill);
        var dist = Math.Clamp(MathF.Max(distV, distH), 0.75f, 9.0f);

        lookAt = s.Position;
        camPos = s.Position + normal * dist;
        return true;
    }

    private static bool TryRaycastScreenUv(
        GameView.CameraState cam,
        ScreenPlacement s,
        Vector2 mouse,
        ImGuiViewportPtr vp,
        out float u,
        out float v,
        out Vector3 hitWorld)
    {
        u = v = 0f;
        hitWorld = Vector3.Zero;
        if (vp.Size.X < 1f || vp.Size.Y < 1f) return false;

        var ndcX = ((mouse.X - vp.Pos.X) / vp.Size.X) * 2f - 1f;
        var ndcY = 1f - ((mouse.Y - vp.Pos.Y) / vp.Size.Y) * 2f;
        var mid4 = Vector4.Transform(new Vector4(ndcX, ndcY, 0.5f, 1f), cam.InverseViewProjection);
        if (MathF.Abs(mid4.W) <= 1e-9f || !float.IsFinite(mid4.W)) return false;

        var worldMid = new Vector3(mid4.X, mid4.Y, mid4.Z) / mid4.W;
        var dir = worldMid - cam.Position;
        var dirLen = dir.Length();
        if (dirLen <= 1e-6f || !float.IsFinite(dirLen)) return false;
        dir /= dirLen;

        var axisX = s.AxisX;
        var axisY = s.AxisY;
        var halfX = axisX.Length();
        var halfY = axisY.Length();
        if (halfX <= 1e-4f || halfY <= 1e-4f) return false;

        var normal = Vector3.Cross(axisX, axisY);
        var nLen = normal.Length();
        if (nLen <= 1e-6f) return false;
        normal /= nLen;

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
            var rdX = Vector3.Dot(dir, nx);
            var rdY = Vector3.Dot(dir, ny);
            var rdZ = Vector3.Dot(dir, normal);

            var ox = roX;
            var oz = roZ - cz;
            var qa = rdX * rdX + rdZ * rdZ;
            if (qa < 1e-8f) return false;
            var qb = 2f * (ox * rdX + oz * rdZ);
            var qc = ox * ox + oz * oz - radius * radius;
            var disc = qb * qb - 4f * qa * qc;
            if (disc < 0f) return false;

            var sqrtDisc = MathF.Sqrt(disc);
            var bestT = float.MaxValue;
            float bestTheta = 0f;
            float bestY = 0f;
            for (var root = 0; root < 2; root++)
            {
                var rt = root == 0 ? (-qb - sqrtDisc) / (2f * qa) : (-qb + sqrtDisc) / (2f * qa);
                if (rt <= 0.05f || rt >= bestT) continue;
                var hx = roX + rdX * rt;
                var hy = roY + rdY * rt;
                var hz = roZ + rdZ * rt;
                var theta = MathF.Atan2(hx, (cz - hz) * sgn);
                if (MathF.Abs(theta) > halfPhi || MathF.Abs(hy) > halfY) continue;
                bestT = rt;
                bestTheta = theta;
                bestY = hy;
            }

            if (bestT >= float.MaxValue) return false;
            u = Math.Clamp(0.5f + bestTheta / absPhi, 0f, 1f);
            v = Math.Clamp(0.5f - bestY / (2f * halfY), 0f, 1f);
            hitWorld = cam.Position + dir * bestT;
            return true;
        }

        var denom = Vector3.Dot(dir, normal);
        if (MathF.Abs(denom) < 1e-4f) return false;
        var dist = Vector3.Dot(s.Position - cam.Position, normal) / denom;
        if (dist <= 0.05f) return false;

        var hit = cam.Position + dir * dist;
        var rel = hit - s.Position;
        var lx = Vector3.Dot(rel, axisX) / (halfX * halfX);
        var ly = Vector3.Dot(rel, axisY) / (halfY * halfY);
        if (MathF.Abs(lx) > 1f || MathF.Abs(ly) > 1f) return false;

        u = (lx + 1f) * 0.5f;
        v = (1f - ly) * 0.5f;
        hitWorld = hit;
        return true;
    }

    private static bool TryProjectUvToScreen(
        GameView.CameraState cam,
        ScreenPlacement s,
        ImGuiViewportPtr vp,
        float u,
        float v,
        out Vector2 screenPos)
    {
        screenPos = Vector2.Zero;
        var world = UvToWorld(s, u, v);
        var clip = Vector4.Transform(new Vector4(world, 1f), cam.ViewProjection);
        if (clip.W <= 0.01f || !float.IsFinite(clip.W)) return false;

        var ndcX = clip.X / clip.W;
        var ndcY = clip.Y / clip.W;
        screenPos = new Vector2(
            vp.Pos.X + (ndcX * 0.5f + 0.5f) * vp.Size.X,
            vp.Pos.Y + (0.5f - ndcY * 0.5f) * vp.Size.Y);
        return true;
    }

    private static Vector3 UvToWorld(ScreenPlacement s, float u, float v)
    {
        var lx = u * 2f - 1f;
        var ly = 1f - v * 2f;
        var axisX = s.AxisX;
        var axisY = s.AxisY;

        if (MathF.Abs(s.CurveDegrees) > 0.3f)
        {
            var halfX = axisX.Length();
            var halfY = axisY.Length();
            var normal = Vector3.Cross(axisX, axisY);
            var nLen = normal.Length();
            if (halfX > 1e-4f && halfY > 1e-4f && nLen > 1e-6f)
            {
                normal /= nLen;
                var phi = Math.Clamp(s.CurveDegrees, -180f, 180f) * (MathF.PI / 180f);
                var absPhi = MathF.Abs(phi);
                var sgn = phi >= 0f ? 1f : -1f;
                var radius = (2f * halfX) / absPhi;
                var theta = lx * (absPhi * 0.5f);
                var px = MathF.Sin(theta) * radius;
                var pz = sgn * radius * (1f - MathF.Cos(theta));
                return s.Position + (axisX / halfX) * px + axisY * ly + normal * pz;
            }
        }

        return s.Position + axisX * lx + axisY * ly;
    }

    private static void DrawStroke(
        ImDrawListPtr dl,
        GameView.CameraState cam,
        ScreenPlacement s,
        ImGuiViewportPtr vp,
        List<Vector2> pts,
        uint color,
        float thickness)
    {
        if (pts.Count == 0) return;
        if (pts.Count == 1)
        {
            if (TryProjectUvToScreen(cam, s, vp, pts[0].X, pts[0].Y, out var p))
                dl.AddCircleFilled(p, thickness * 0.7f, color);
            return;
        }

        var prevOk = TryProjectUvToScreen(cam, s, vp, pts[0].X, pts[0].Y, out var prev);
        for (var i = 1; i < pts.Count; i++)
        {
            var curOk = TryProjectUvToScreen(cam, s, vp, pts[i].X, pts[i].Y, out var cur);
            if (prevOk && curOk)
                dl.AddLine(prev, cur, color, thickness);
            prev = cur;
            prevOk = curOk;
        }
    }

    public string DumpDiagnostics(GameView.CameraState? cam)
    {
        var liveRender = TryReadLiveRenderOrigin();
        var delta = liveRender is { } lr ? Vector3.Distance(lastWrittenPos, lr) : -1f;
        var msg =
            $"[camprobe] DUMP focused={isFocused} armed={ProbeArmed} "
            + $"hook={(hookError is null ? "ok" : hookError)} hits={hookHitsWhileFocused} "
            + $"target=({targetCamPos.X:F2},{targetCamPos.Y:F2},{targetCamPos.Z:F2}) "
            + $"renderOrigin={(liveRender is { } r ? $"({r.X:F2},{r.Y:F2},{r.Z:F2})" : "null")} "
            + $"camPosDelta={(delta >= 0f ? $"{delta:F4}y" : "n/a")} "
            + $"hidden={hiddenInDeadzone.Count} scroll={probeScrollTotal:F2}";
        AppendLog(msg);
        return msg;
    }

    private static string DisplayName(ScreenPlacement s)
        => string.IsNullOrWhiteSpace(s.Name) ? s.Kind.ToString() : s.Name;

    private static void AppendLog(string line)
    {
        Plugin.Log.Information(line);
        try
        {
            var dir = Plugin.PluginInterface.ConfigDirectory;
            if (!dir.Exists) dir.Create();
            var path = Path.Combine(dir.FullName, "camprobe.log");
            File.AppendAllText(path, $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}] {line}{Environment.NewLine}");
        }
        catch { }
    }

    public void Dispose()
    {
        Exit("dispose");
        ApplyPendingNativeUiVisibility();
        RestoreDeadzoneVisibility();
        try
        {
            cameraUpdateHook?.Disable();
            cameraUpdateHook?.Dispose();
        }
        catch { }
        cameraUpdateHook = null;
        hookedUpdateAddress = 0;
    }
}

internal sealed class FocusHudWindow : Window
{
    private readonly Plugin plugin;
    private readonly FocusCamera focus;
    private readonly Stopwatch hudClock = Stopwatch.StartNew();
    private string saveNameInput = string.Empty;
    private string saveStatusMsg = string.Empty;
    private double saveStatusUntilSec;

    public FocusHudWindow(Plugin plugin, FocusCamera focus)
        : base("DesHome Focus##descast-focus-hud")
    {
        this.plugin = plugin;
        this.focus = focus;
        RespectCloseHotkey = false;
        Flags = ImGuiWindowFlags.NoDecoration
              | ImGuiWindowFlags.AlwaysAutoResize
              | ImGuiWindowFlags.NoMove
              | ImGuiWindowFlags.NoSavedSettings
              | ImGuiWindowFlags.NoFocusOnAppearing
              | ImGuiWindowFlags.NoNav;
    }

    public override bool DrawConditions()
    {
        if (!focus.IsFocused || focus.FocusedScreen is not { } target)
            return false;

        if (target.Kind == ScreenPlacement.EmitterKind.Video
            && !plugin.Boards.CanDraw(target, plugin.IsHostOrEditorHere(plugin.Game.GetLocation()), plugin.Cast))
        {
            if (plugin.IsAdvancedSeekOpen)
                return false;
            return focus.WatchPillAwake;
        }

        return true;
    }

    public override void PreDraw()
    {
        Neon.Push();
        RespectCloseHotkey = false;

        var scale = Chrome.Scale;
        var pad = 10f * scale;
        var vp = ImGui.GetMainViewport();
        var bottomOffset = plugin.IsAdvancedSeekOpen ? 104f * scale : 34f * scale;

        ImGui.SetNextWindowPos(
            new Vector2(vp.Pos.X + vp.Size.X * 0.5f, vp.Pos.Y + vp.Size.Y - bottomOffset),
            ImGuiCond.Always,
            new Vector2(0.5f, 1f));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 12f * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(pad * 1.2f, pad * 0.8f));
        ImGui.PushStyleColor(ImGuiCol.WindowBg, Neon.Panel);
        ImGui.PushStyleColor(ImGuiCol.Border, Neon.EdgeStrong);
    }

    public override void PostDraw()
    {
        ImGui.PopStyleColor(2);
        ImGui.PopStyleVar(2);
        Neon.Pop();
    }

    public override void OnClose()
    {
        if (focus.IsFocused)
            focus.Exit("exit-key");
    }

    public override void Draw()
    {
        if (!focus.IsFocused || focus.FocusedScreen is not { } target)
        {
            focus.SetHudHovered(false);
            IsOpen = false;
            return;
        }

        focus.SetHudHovered(ImGui.IsWindowHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem));

        var scale = Chrome.Scale;
        if (target.Kind is ScreenPlacement.EmitterKind.Whiteboard or ScreenPlacement.EmitterKind.Video)
        {
            DrawBrushToolbar(target, scale);
            return;
        }

        var hudText = focus.HasHoverUv
            ? $"FOCUS PROBE: {focus.FocusedDisplayName}  |  UV=({focus.HoverU:F2}, {focus.HoverV:F2})  |  Scroll: {focus.ProbeScrollTotal:F1}  |  Hook: {(focus.HookOk ? "ok" : "fallback")}  |  ESC to exit"
            : $"FOCUS PROBE: {focus.FocusedDisplayName}  |  Scroll: {focus.ProbeScrollTotal:F1}  |  Hook: {(focus.HookOk ? "ok" : "fallback")}  |  ESC to exit";

        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Neon.Body, hudText);

        if (focus.ProbeStrokeCount > 0)
        {
            ImGui.SameLine(0f, 10f * scale);
            if (Chrome.NeonButton("Clear Ink##camprobe-clear", Neon.Accent))
                focus.ClearProbeInk();
        }

        ImGui.SameLine(0f, 8f * scale);
        if (Chrome.NeonButton("Dump Log##camprobe-dump", Neon.Accent))
            focus.DumpDiagnostics(plugin.Game.GetCamera());

        ImGui.SameLine(0f, 8f * scale);
        if (Chrome.NeonButton("Exit (ESC)##camprobe-exit", Neon.Red))
            focus.Exit("exit-button");
    }

    private void DrawBrushToolbar(ScreenPlacement target, float scale)
    {
        var boards = plugin.Boards;
        var cast = plugin.CastFor(ScreenPlacement.NormaliseChannel(target.Channel));
        var boardCast = plugin.Cast;
        var isHost = plugin.IsHostOrEditorHere(plugin.Game.GetLocation());
        var canDraw = boards.CanDraw(target, isHost, boardCast);
        var key = target.BoardStateKey();
        var btnBox = MathF.Round(28f * scale);

        if (isHost)
        {
            var reqs = boardCast.PendingDrawRequests(key);
            if (reqs.Count > 0)
            {
                var reqTag = reqs[0];
                var reqName = plugin.NameForTag(reqTag);
                if (string.IsNullOrWhiteSpace(reqName)) reqName = "Guest";

                ImGui.AlignTextToFramePadding();
                ImGui.TextColored(Neon.Amber, $"{reqName} wants to draw");
                ImGui.SameLine(0f, 8f * scale);
                if (Chrome.NeonButton("Allow##req-allow", Neon.Green))
                    boardCast.GrantDrawAccess(key, reqTag);
                ImGui.SameLine(0f, 6f * scale);
                if (Chrome.NeonButton("Deny##req-deny", Neon.Red))
                    boardCast.DenyDrawAccess(key, reqTag);
                ImGui.Separator();
                ImGui.Spacing();
            }
        }

        if (!canDraw)
        {
            if (target.Kind == ScreenPlacement.EmitterKind.Video)
            {
                if (Chrome.IconPill("##focus-remote", FontAwesomeIcon.Tv, btnBox, Neon.Accent, lit: plugin.RemoteWindowOpen))
                    plugin.OpenRemoteFor(target);
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("Open TV Remote");

                if (!isHost && target.DrawMode != ScreenPlacement.DrawPermission.Off)
                {
                    ImGui.SameLine(0f, 6f * scale);
                    if (Chrome.NeonButton("Request Drawing##focus-req-draw", Neon.Accent))
                        boardCast.RequestDrawAccess(key);
                }

                if (boards.HasStrokes(target))
                {
                    ImGui.SameLine(0f, 6f * scale);
                    if (Chrome.IconPill("##focus-save", FontAwesomeIcon.Save, btnBox, Neon.Accent))
                        ImGui.OpenPopup("##wb-save-pop");
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip("Export PNG / Share code");
                }

                var watchUiHidden = focus.IsGameUiHidden;
                ImGui.SameLine(0f, 6f * scale);
                if (Chrome.IconPill("##focus-hide-ui", FontAwesomeIcon.EyeSlash, btnBox, watchUiHidden ? Neon.Amber : Neon.Accent, lit: watchUiHidden))
                    focus.ToggleHideGameUi();
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(watchUiHidden ? "Show game UI" : "Hide game UI");

                ImGui.SameLine(0f, 6f * scale);
                if (Chrome.NeonButton("Exit (ESC)##focus-exit", Neon.Red))
                    focus.Exit("exit-button");

                DrawSavePopup(target, boards, boardCast, canDraw: false, hasStrokes: boards.HasStrokes(target), scale);
                return;
            }

            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Neon.Dim, $"Viewing '{focus.FocusedDisplayName}' (drawing locked)");
            ImGui.SameLine(0f, 10f * scale);
            if (Chrome.NeonButton("Request Drawing##focus-req-draw", Neon.Accent))
                boardCast.RequestDrawAccess(key);
            ImGui.SameLine(0f, 8f * scale);
            if (Chrome.IconPill("##focus-save", FontAwesomeIcon.Save, btnBox, Neon.Accent))
                ImGui.OpenPopup("##wb-save-pop");
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Export PNG / Share code");
            var lockedUiHidden = focus.IsGameUiHidden;
            ImGui.SameLine(0f, 6f * scale);
            if (Chrome.IconPill("##focus-hide-ui", FontAwesomeIcon.EyeSlash, btnBox, lockedUiHidden ? Neon.Amber : Neon.Accent, lit: lockedUiHidden))
                focus.ToggleHideGameUi();
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(lockedUiHidden ? "Show game UI" : "Hide game UI");
            ImGui.SameLine(0f, 6f * scale);
            if (Chrome.NeonButton("Exit (ESC)##focus-exit", Neon.Red))
                focus.Exit("exit-button");
            DrawSavePopup(target, boards, boardCast, canDraw: false, hasStrokes: boards.HasStrokes(target), scale);
            return;
        }

        var draw = ImGui.GetWindowDrawList();
        for (var i = 0; i < WhiteboardManager.Palette.Length; i++)
        {
            if (i > 0) ImGui.SameLine(0f, 5f * scale);
            var (name, argb) = WhiteboardManager.Palette[i];
            if (i == WhiteboardManager.Palette.Length - 1)
            {
                var isLight = target.Kind == ScreenPlacement.EmitterKind.Whiteboard
                              && target.BoardStyle == ScreenPlacement.BoardSurface.MatteWhite;
                argb = isLight ? 0xFF141418u : 0xFFF5F5F7u;
            }
            var col = new Vector4(
                ((argb >> 16) & 0xFF) / 255f,
                ((argb >> 8) & 0xFF) / 255f,
                (argb & 0xFF) / 255f,
                1f);
            var active = !boards.EraserMode && !boards.EyedropperMode && !boards.UseCustomColor && boards.PaletteIndex == i;
            var swPos = ImGui.GetCursorScreenPos();
            var swSize = new Vector2(btnBox * 0.88f, btnBox);
            if (ImGui.InvisibleButton($"##wb-col-{i}", swSize))
            {
                boards.PaletteIndex = i;
                boards.UseCustomColor = false;
                boards.EraserMode = false;
                boards.EyedropperMode = false;
                boards.MarkTextDraftStyleChanged(target);
            }
            var rounding = 6f * scale;
            draw.AddRectFilled(swPos + new Vector2(2f, 2f), swPos + swSize - new Vector2(2f, 2f), ImGui.ColorConvertFloat4ToU32(col), rounding);
            if (active)
                draw.AddRect(swPos, swPos + swSize, Neon.U(Neon.Green), rounding, ImDrawFlags.None, MathF.Max(2f, 2f * scale));
            else
                draw.AddRect(swPos + new Vector2(1f, 1f), swPos + swSize - new Vector2(1f, 1f), Neon.U(Neon.EdgeStrong), rounding, ImDrawFlags.None, 1f);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(name);
        }

        ImGui.SameLine(0f, 5f * scale);
        var customCol = boards.CustomColor;
        var customActive = !boards.EraserMode && !boards.EyedropperMode && boards.UseCustomColor;
        ImGui.SetNextItemWidth(btnBox);
        if (ImGui.ColorEdit3("##wb-custom-col", ref customCol, ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.NoLabel))
        {
            boards.CustomColor = customCol;
            boards.UseCustomColor = true;
            boards.EraserMode = false;
            boards.EyedropperMode = false;
            boards.MarkTextDraftStyleChanged(target);
        }
        if (customActive && ImGui.IsItemHovered())
            ImGui.SetTooltip("Custom marker color (active)");
        else if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Custom marker color");

        ImGui.SameLine(0f, 5f * scale);
        if (Chrome.IconPill("##wb-palette-toggle", FontAwesomeIcon.Palette, btnBox, Neon.Accent, lit: boards.PaletteOpen))
            boards.PaletteOpen = !boards.PaletteOpen;
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Custom color palette");

        ImGui.SameLine(0f, 10f * scale);

        for (var sIdx = 0; sIdx < WhiteboardManager.BrushSizes.Length; sIdx++)
        {
            if (sIdx > 0) ImGui.SameLine(0f, 4f * scale);
            var (label, _) = WhiteboardManager.BrushSizes[sIdx];
            if (Chrome.NeonButton($"{label}##wb-sz-{sIdx}", Neon.Accent, primary: boards.SizeIndex == sIdx))
                boards.SizeIndex = sIdx;
        }

        ImGui.SameLine(0f, 10f * scale);

        var markerActive = !boards.EraserMode && !boards.TextMode && !boards.EyedropperMode && !boards.StampMode;
        if (Chrome.IconPill("##wb-marker", FontAwesomeIcon.Pen, btnBox, Neon.Accent, lit: markerActive))
        {
            boards.EraserMode = false;
            boards.EyedropperMode = false;
            boards.TextMode = false;
            boards.StampMode = false;
            boards.CancelTextDraft(target);
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Marker");

        ImGui.SameLine(0f, 5f * scale);

        if (Chrome.IconPill("##wb-eraser", FontAwesomeIcon.Eraser, btnBox, Neon.Amber, lit: boards.EraserMode))
        {
            boards.EraserMode = !boards.EraserMode;
            if (boards.EraserMode)
            {
                boards.EyedropperMode = false;
                boards.TextMode = false;
                boards.StampMode = false;
                boards.CancelTextDraft(target);
            }
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Eraser");

        ImGui.SameLine(0f, 5f * scale);
        if (Chrome.IconPill("##wb-eyedropper", FontAwesomeIcon.EyeDropper, btnBox, Neon.Accent, lit: boards.EyedropperMode))
            boards.EnterEyedropper();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Eyedropper (or Alt+Click board)");

        ImGui.SameLine(0f, 5f * scale);
        if (Chrome.IconPill("##wb-text-tool", FontAwesomeIcon.Font, btnBox, Neon.Accent, lit: boards.TextMode))
        {
            boards.TextMode = !boards.TextMode;
            if (boards.TextMode)
            {
                boards.EraserMode = false;
                boards.EyedropperMode = false;
                boards.StampMode = false;
            }
            else
            {
                boards.CancelTextDraft(target);
            }
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Text tool");

        ImGui.SameLine(0f, 5f * scale);
        if (Chrome.IconPill("##wb-stamp-tool", FontAwesomeIcon.Stamp, btnBox, Neon.Accent, lit: boards.StampMode))
        {
            boards.StampMode = !boards.StampMode;
            if (boards.StampMode)
            {
                boards.EraserMode = false;
                boards.EyedropperMode = false;
                boards.TextMode = false;
                boards.CancelTextDraft(target);
            }
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Stamps (scroll wheel to rotate)");

        ImGui.SameLine(0f, 5f * scale);
        if (Chrome.IconPill("##wb-undo", FontAwesomeIcon.Undo, btnBox, Neon.Accent, disabled: !boards.HasStrokes(target)))
            boards.UndoLast(target, boardCast.LocalTag, canUndoAny: isHost, boardCast);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Undo last stroke");

        var hasStrokes = boards.HasStrokes(target);
        var clearCtrl = ImGui.GetIO().KeyCtrl;
        var clearArmed = clearCtrl && hasStrokes;
        ImGui.SameLine(0f, 5f * scale);
        if (Chrome.IconPill("##wb-clear", FontAwesomeIcon.Trash, btnBox, Neon.Red,
                            disabled: !clearArmed,
                            glow: clearArmed ? MathF.Round(8f * scale) : 0f))
            boards.ClearBoard(target, boardCast);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(!hasStrokes ? "Board is already clear"
                : clearCtrl ? "Clear board"
                : "Hold Ctrl to clear board");

        ImGui.SameLine(0f, 5f * scale);
        if (Chrome.IconPill("##wb-save", FontAwesomeIcon.Save, btnBox, Neon.Accent))
            ImGui.OpenPopup("##wb-save-pop");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Export PNG / Save & Load board");

        if (target.Kind == ScreenPlacement.EmitterKind.Video && (isHost || cast.RemotePassed) && cast.Current is { } cur)
        {
            ImGui.SameLine(0f, 10f * scale);
            var paused = cur.HeldAtMs is not null;
            if (Chrome.IconPill("##wb-tv-pp", paused ? FontAwesomeIcon.Play : FontAwesomeIcon.Pause, btnBox, Neon.Green, lit: paused))
            {
                if (paused) cast.ResumeCast();
                else cast.PauseCast();
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(paused ? "Play video" : "Pause video");
        }

        var uiHidden = focus.IsGameUiHidden;
        ImGui.SameLine(0f, 10f * scale);
        if (Chrome.IconPill("##wb-hide-ui", FontAwesomeIcon.EyeSlash, btnBox, uiHidden ? Neon.Amber : Neon.Accent, lit: uiHidden))
            focus.ToggleHideGameUi();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(uiHidden ? "Show game UI" : "Hide game UI");

        ImGui.SameLine(0f, 6f * scale);
        if (Chrome.NeonButton("Exit (ESC)##wb-exit", Neon.Red))
            focus.Exit("exit-button");

        DrawSavePopup(target, boards, boardCast, canDraw: true, hasStrokes: hasStrokes, scale);

        if (boards.PaletteOpen)
            DrawCustomPaletteRow(target, boards, btnBox, scale);

        if (boards.StampMode)
            DrawStampRow(target, boards, btnBox, scale);

        if (!boards.TextMode) return;

        ImGui.Separator();
        ImGui.Spacing();

        var fontIdx = Math.Clamp(boards.TextFontIndex, 0, WhiteboardManager.TextFonts.Length - 1);
        ImGui.SetNextItemWidth(96f * scale);
        if (ImGui.Combo("##wb-font", ref fontIdx, FontLabels, FontLabels.Length))
        {
            boards.TextFontIndex = fontIdx;
            boards.MarkTextDraftStyleChanged(target);
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Font");

        ImGui.SameLine(0f, 8f * scale);
        for (var tsIdx = 0; tsIdx < WhiteboardManager.TextSizes.Length; tsIdx++)
        {
            if (tsIdx > 0) ImGui.SameLine(0f, 4f * scale);
            var (label, _) = WhiteboardManager.TextSizes[tsIdx];
            if (Chrome.NeonButton($"{label}##wb-tsz-{tsIdx}", Neon.Accent, primary: boards.TextSizeIndex == tsIdx))
            {
                boards.TextSizeIndex = tsIdx;
                boards.MarkTextDraftStyleChanged(target);
            }
        }

        ImGui.SameLine(0f, 10f * scale);
        if (Chrome.IconPill("##wb-bold", FontAwesomeIcon.Bold, btnBox, Neon.Accent, lit: boards.TextBold))
        {
            boards.TextBold = !boards.TextBold;
            boards.MarkTextDraftStyleChanged(target);
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Bold");

        ImGui.SameLine(0f, 4f * scale);
        if (Chrome.IconPill("##wb-italic", FontAwesomeIcon.Italic, btnBox, Neon.Accent, lit: boards.TextItalic))
        {
            boards.TextItalic = !boards.TextItalic;
            boards.MarkTextDraftStyleChanged(target);
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Italic");

        ImGui.SameLine(0f, 4f * scale);
        if (Chrome.IconPill("##wb-ul", FontAwesomeIcon.Underline, btnBox, Neon.Accent, lit: boards.TextUnderline))
        {
            boards.TextUnderline = !boards.TextUnderline;
            boards.MarkTextDraftStyleChanged(target);
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Underline");

        ImGui.SameLine(0f, 10f * scale);
        if (Chrome.IconPill("##wb-al-l", FontAwesomeIcon.AlignLeft, btnBox, Neon.Accent, lit: boards.TextAlign == 0))
        {
            boards.TextAlign = 0;
            boards.MarkTextDraftStyleChanged(target);
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Align left");

        ImGui.SameLine(0f, 4f * scale);
        if (Chrome.IconPill("##wb-al-c", FontAwesomeIcon.AlignCenter, btnBox, Neon.Accent, lit: boards.TextAlign == 1))
        {
            boards.TextAlign = 1;
            boards.MarkTextDraftStyleChanged(target);
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Align center");

        ImGui.SameLine(0f, 4f * scale);
        if (Chrome.IconPill("##wb-al-r", FontAwesomeIcon.AlignRight, btnBox, Neon.Accent, lit: boards.TextAlign == 2))
        {
            boards.TextAlign = 2;
            boards.MarkTextDraftStyleChanged(target);
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Align right");

        ImGui.Spacing();
        if (boards.IsTextDraftOn(target))
        {
            var txt = boards.TextDraftContent;
            var prevLen = txt.Length;
            if (boards.ConsumeTextDraftJustOpened())
                ImGui.SetKeyboardFocusHere();
            ImGui.InputTextMultiline("##wb-text-in", ref txt, 300, new Vector2(360f * scale, 52f * scale));
            var io = ImGui.GetIO();
            var ctrlEnterPlace = ImGui.IsItemActive()
                                 && io.KeyCtrl
                                 && (ImGui.IsKeyPressed(ImGuiKey.Enter) || ImGui.IsKeyPressed(ImGuiKey.KeypadEnter));
            if (ctrlEnterPlace && txt.Length > prevLen && txt.EndsWith('\n'))
                txt = txt[..^1];
            boards.UpdateTextDraft(target, txt);

            ImGui.SameLine(0f, 8f * scale);
            ImGui.BeginGroup();
            var canPlace = !string.IsNullOrWhiteSpace(txt);
            if (Chrome.NeonButton("Place##wb-text-place", Neon.Green, primary: canPlace) && canPlace)
                boards.CommitTextDraft(target, boardCast.LocalTag, boardCast);
            if (Chrome.NeonButton("Cancel##wb-text-cancel", Neon.Red))
                boards.CancelTextDraft(target);
            ImGui.EndGroup();

            if (ctrlEnterPlace && canPlace)
                boards.CommitTextDraft(target, boardCast.LocalTag, boardCast);

            ImGui.TextColored(Neon.Dim, "Click board to move · Ctrl+Enter to place · Esc to cancel");
        }
        else
        {
            ImGui.TextColored(Neon.Dim, "Click anywhere on the board to place text");
        }
    }

    private void DrawStampRow(ScreenPlacement target, WhiteboardManager boards, float btnBox, float scale)
    {
        ImGui.Separator();
        ImGui.Spacing();

        var draw = ImGui.GetWindowDrawList();
        var rounding = 6f * scale;
        var activeArgb = boards.ActiveColorArgb(target);
        var ar = ((activeArgb >> 16) & 0xFF) / 255f;
        var ag = ((activeArgb >> 8) & 0xFF) / 255f;
        var ab = (activeArgb & 0xFF) / 255f;
        var activeColU32 = ImGui.ColorConvertFloat4ToU32(new Vector4(ar, ag, ab, 1f));
        var bodyColU32 = Neon.U(Neon.Body);
        var wellColU32 = Neon.U(Neon.Well);

        for (var i = 0; i < WhiteboardManager.Stamps.Length; i++)
        {
            if (i > 0) ImGui.SameLine(0f, 4f * scale);
            var (id, label) = WhiteboardManager.Stamps[i];
            var selected = boards.StampIndex == i;
            var pos = ImGui.GetCursorScreenPos();
            var sz = new Vector2(btnBox, btnBox);
            if (ImGui.InvisibleButton($"##wb-st-{i}", sz))
                boards.StampIndex = i;
            var hovered = ImGui.IsItemHovered();

            draw.AddRectFilled(pos, pos + sz, wellColU32, rounding);
            draw.AddRect(
                pos,
                pos + sz,
                Neon.U(selected ? Neon.Green : hovered ? Neon.Accent : Neon.Edge),
                rounding,
                ImDrawFlags.None,
                MathF.Max(1f, selected ? 2f * scale : scale));

            var center = pos + sz * 0.5f;
            var ink = selected ? activeColU32 : bodyColU32;
            WhiteboardManager.DrawStampImGui(draw, center, btnBox * 0.34f, id, 0f, boards.StampFlipX, ink, wellColU32);

            if (hovered)
                ImGui.SetTooltip(label);
        }

        ImGui.SameLine(0f, 10f * scale);
        for (var sIdx = 0; sIdx < WhiteboardManager.StampSizes.Length; sIdx++)
        {
            if (sIdx > 0) ImGui.SameLine(0f, 4f * scale);
            var (label, _) = WhiteboardManager.StampSizes[sIdx];
            if (Chrome.NeonButton($"{label}##wb-ssz-{sIdx}", Neon.Accent, primary: boards.StampSizeIndex == sIdx))
                boards.StampSizeIndex = sIdx;
        }

        ImGui.SameLine(0f, 10f * scale);
        var rotDeg = (int)MathF.Round(boards.StampRotationDeg) % 360;
        if (rotDeg < 0) rotDeg += 360;
        if (Chrome.NeonButton($"{rotDeg}°##wb-st-rot", Neon.Accent, primary: rotDeg != 0))
            boards.StampRotationDeg = 0f;
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Scroll wheel on board to rotate · Click to reset to 0°");

        ImGui.SameLine(0f, 4f * scale);
        if (Chrome.NeonButton("Flip##wb-st-flip", Neon.Accent, primary: boards.StampFlipX))
            boards.StampFlipX = !boards.StampFlipX;
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Mirror stamp horizontally · Right-click on board to flip");
    }

    private void DrawCustomPaletteRow(ScreenPlacement target, WhiteboardManager boards, float btnBox, float scale)
    {
        ImGui.Separator();
        ImGui.Spacing();

        var palette = plugin.Config.WhiteboardPalette;
        while (palette.Count < 12)
            palette.Add(0u);

        var curArgb = boards.ActiveColorArgb(target);
        var curRgb24 = curArgb & 0x00FFFFFFu;

        if (Chrome.IconPill("##wb-pal-add", FontAwesomeIcon.Plus, btnBox, Neon.Green))
        {
            var slot = -1;
            for (var i = 0; i < 12; i++)
            {
                if (palette[i] == 0u) { slot = i; break; }
            }
            if (slot < 0) slot = 11;
            palette[slot] = 0xFF000000u | curRgb24;
            plugin.Config.Save();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Save current color to next empty slot");

        var draw = ImGui.GetWindowDrawList();
        var swSize = new Vector2(btnBox * 0.88f, btnBox);
        var rounding = 6f * scale;
        var shift = ImGui.GetIO().KeyShift;

        for (var i = 0; i < 12; i++)
        {
            ImGui.SameLine(0f, 5f * scale);
            var val = palette[i];
            var filled = (val & 0xFF000000u) != 0;
            var swPos = ImGui.GetCursorScreenPos();
            var clicked = ImGui.InvisibleButton($"##wb-cpal-{i}", swSize);
            var hovered = ImGui.IsItemHovered();
            var rightClicked = hovered && ImGui.IsMouseClicked(ImGuiMouseButton.Right);

            if (filled)
            {
                var r = ((val >> 16) & 0xFF) / 255f;
                var g = ((val >> 8) & 0xFF) / 255f;
                var b = (val & 0xFF) / 255f;
                var rgb = new Vector3(r, g, b);
                var active = !boards.EraserMode && !boards.EyedropperMode && boards.UseCustomColor
                             && MathF.Abs(boards.CustomColor.X - r) < 0.008f
                             && MathF.Abs(boards.CustomColor.Y - g) < 0.008f
                             && MathF.Abs(boards.CustomColor.Z - b) < 0.008f;

                if (clicked)
                {
                    boards.CustomColor = rgb;
                    boards.UseCustomColor = true;
                    boards.EraserMode = false;
                    boards.EyedropperMode = false;
                    boards.MarkTextDraftStyleChanged(target);
                }
                else if (rightClicked)
                {
                    palette[i] = shift ? 0u : (0xFF000000u | curRgb24);
                    plugin.Config.Save();
                }

                draw.AddRectFilled(
                    swPos + new Vector2(2f, 2f),
                    swPos + swSize - new Vector2(2f, 2f),
                    ImGui.ColorConvertFloat4ToU32(new Vector4(rgb, 1f)),
                    rounding);
                if (active)
                    draw.AddRect(swPos, swPos + swSize, Neon.U(Neon.Green), rounding, ImDrawFlags.None, MathF.Max(2f, 2f * scale));
                else
                    draw.AddRect(swPos + new Vector2(1f, 1f), swPos + swSize - new Vector2(1f, 1f), Neon.U(Neon.EdgeStrong), rounding, ImDrawFlags.None, 1f);

                if (hovered)
                    ImGui.SetTooltip("Click to use · Right-click to overwrite · Shift+Right-click to clear");
            }
            else
            {
                if (clicked || rightClicked)
                {
                    palette[i] = 0xFF000000u | curRgb24;
                    plugin.Config.Save();
                }

                draw.AddRectFilled(swPos + new Vector2(1f, 1f), swPos + swSize - new Vector2(1f, 1f), Neon.U(Neon.Well), rounding);
                draw.AddRect(swPos + new Vector2(1f, 1f), swPos + swSize - new Vector2(1f, 1f), Neon.U(hovered ? Neon.EdgeStrong : Neon.Edge), rounding, ImDrawFlags.None, 1f);
                Chrome.IconCentred(swPos, swSize, FontAwesomeIcon.Plus, hovered ? Neon.Body : Neon.Muted);

                if (hovered)
                    ImGui.SetTooltip("Empty slot · Click to save current color");
            }
        }
    }

    private void DrawSavePopup(
        ScreenPlacement target,
        WhiteboardManager boards,
        CastSync boardCast,
        bool canDraw,
        bool hasStrokes,
        float scale)
    {
        var popupOpen = ImGui.BeginPopup("##wb-save-pop");
        focus.SetHudPopupOpen(popupOpen);
        if (!popupOpen) return;

        if (focus.ConsumeCloseHudPopupRequested())
        {
            focus.SetHudPopupOpen(false);
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        if (ImGui.IsWindowHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem))
            focus.SetHudHovered(true);

        var ctrl = ImGui.GetIO().KeyCtrl;

        Chrome.SectionLabel("Export");
        if (Chrome.NeonButton("Export PNG##wb-exp-png", Neon.Accent))
        {
            boards.ExportBoardPng(target, out _, out var msg);
            SetSaveStatus(msg);
        }
        ImGui.SameLine(0f, 6f * scale);
        if (Chrome.NeonButton("Open Folder##wb-exp-dir", Neon.Accent))
        {
            try
            {
                var dir = WhiteboardManager.GetExportDirectory();
                Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
            }
            catch (Exception ex)
            {
                SetSaveStatus($"Could not open folder: {ex.Message}");
            }
        }

        ImGui.Spacing();
        if (Chrome.NeonButton("Copy Share Code##wb-exp-code", Neon.Accent, disabled: !hasStrokes))
        {
            if (boards.TryBuildShareCode(target, out var code, out var msg))
                ImGui.SetClipboardText(code);
            SetSaveStatus(msg);
        }
        if (canDraw)
        {
            var importNeedsCtrl = hasStrokes;
            var importArmed = !importNeedsCtrl || ctrl;
            ImGui.SameLine(0f, 6f * scale);
            if (Chrome.NeonButton("Import Code##wb-imp-code", importNeedsCtrl ? Neon.Amber : Neon.Green,
                                  primary: importNeedsCtrl && ctrl, disabled: !importArmed))
            {
                var raw = ImGui.GetClipboardText() ?? string.Empty;
                boards.TryImportShareCode(target, raw, boardCast, out var msg);
                SetSaveStatus(msg);
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(importNeedsCtrl && !ctrl
                    ? "Hold Ctrl to replace the current board with clipboard code"
                    : "Paste and load a DesHome board code from clipboard");
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        Chrome.SectionLabel("Saved Boards");
        ImGui.SetNextItemWidth(170f * scale);
        ImGui.InputTextWithHint("##wb-save-name", "Board name...", ref saveNameInput, 48);
        ImGui.SameLine(0f, 6f * scale);
        if (Chrome.NeonButton("Save##wb-save-snap", Neon.Green, disabled: !hasStrokes))
        {
            if (boards.SaveBoardSnapshot(target, saveNameInput, out var msg))
                saveNameInput = string.Empty;
            SetSaveStatus(msg);
        }

        var snaps = boards.GetSavedSnapshots();
        if (snaps.Count == 0)
        {
            ImGui.TextColored(Neon.Dim, "No saved boards yet.");
        }
        else
        {
            ImGui.Spacing();
            var listH = MathF.Min(180f * scale, snaps.Count * 30f * scale + 8f * scale);
            if (ImGui.BeginChild("##wb-snap-list", new Vector2(280f * scale, listH), false))
            {
                var rowBox = MathF.Round(22f * scale);
                for (var i = 0; i < snaps.Count; i++)
                {
                    var snap = snaps[i];
                    ImGui.AlignTextToFramePadding();
                    ImGui.TextColored(Neon.Body, $"{Chrome.Fit(snap.Name, 145f * scale)}");
                    ImGui.SameLine(0f, 4f * scale);
                    ImGui.TextColored(Neon.Muted, $"({snap.StrokeCount})");

                    var rightOffset = (canDraw ? 84f : 28f) * scale;
                    ImGui.SameLine(MathF.Max(160f * scale, ImGui.GetWindowContentRegionMax().X - rightOffset));
                    if (canDraw)
                    {
                        var loadArmed = !hasStrokes || ctrl;
                        if (Chrome.NeonButton($"Load##wb-ld-{i}", hasStrokes ? Neon.Amber : Neon.Accent, disabled: !loadArmed))
                        {
                            boards.LoadBoardSnapshot(target, i, boardCast, out var msg);
                            SetSaveStatus(msg);
                        }
                        if (ImGui.IsItemHovered())
                            ImGui.SetTooltip(hasStrokes && !ctrl
                                ? "Hold Ctrl to replace the current board"
                                : $"Load \"{snap.Name}\" onto this board");
                        ImGui.SameLine(0f, 4f * scale);
                    }

                    if (Chrome.IconPill($"##wb-del-{i}", FontAwesomeIcon.Trash, rowBox, Neon.Red, disabled: !ctrl))
                    {
                        boards.DeleteSavedSnapshot(i);
                        SetSaveStatus($"Deleted \"{snap.Name}\".");
                        break;
                    }
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip(ctrl ? "Delete saved board" : "Hold Ctrl to delete");
                }
            }
            ImGui.EndChild();
        }

        if (saveStatusMsg.Length > 0 && hudClock.Elapsed.TotalSeconds < saveStatusUntilSec)
        {
            ImGui.Spacing();
            ImGui.TextColored(Neon.Green, saveStatusMsg);
        }

        ImGui.EndPopup();
    }

    private void SetSaveStatus(string msg)
    {
        saveStatusMsg = msg;
        saveStatusUntilSec = hudClock.Elapsed.TotalSeconds + 3.5;
    }

    private static readonly string[] FontLabels = BuildFontLabels();

    private static string[] BuildFontLabels()
    {
        var arr = new string[WhiteboardManager.TextFonts.Length];
        for (var i = 0; i < arr.Length; i++)
            arr[i] = WhiteboardManager.TextFonts[i].Label;
        return arr;
    }
}
