using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace DesCast;

internal sealed unsafe class PreUiComposite : IDisposable
{
    private const int MaxCapturedEvents = 400;
    private const long ProbeTimeoutMs = 2000;
    private static readonly long MaxFrameAgeTicks = Stopwatch.Frequency / 4;

    private volatile int probeState;
    private volatile bool renderActive;
    private volatile bool sawTonemapToSwapBb;
    private volatile bool compositedInCurrentProcess;
    private Texture* matchedTonemapTarget;
    private int compositedSinceLastPresent;

    private long statProcCmd;
    private long statSwapBbSeen;
    private long statComposites;
    private long statCompOnExit;
    private long statPresentHit;
    private long statPresentFallback;
    private long statMultiPerPresent;
    private long statSkipNotReady;
    private long statSkipNoWork;
    private long statSkipStale;
    private long statSkipNullRtv;
    private long statUsedCachedRtv;
    private long statRtvMismatch;
    private long statRenderFalse;

    private nint cachedSwapBbTexPtr;
    private ID3D11RenderTargetView? cachedSwapBbRtv;

    private delegate void AtkServerDrawDelegate(AtkServer* self, byte a2);
    private delegate void DoSetTargetDelegate(ImmediateContext* self, RenderCommandSetTarget* cmd);
    private delegate void ProcessCommandsDelegate(ImmediateContext* self, RenderCommandBufferGroup* group, uint count);

    private readonly GameView game;
    private readonly ScreenRenderer renderer;
    private readonly Hook<AtkServerDrawDelegate>? atkDrawHook;
    private readonly Hook<DoSetTargetDelegate>? doSetTargetHook;
    private readonly Hook<ProcessCommandsDelegate>? processCommandsHook;

    private readonly object hookLock = new();
    private readonly object frameLock = new();
    private readonly object execLock = new();
    private readonly object captureLock = new();

    private readonly D3D11StateSnapshot d3dSnapshot = new();

    private readonly List<ScreenRenderer.Panel> pendingPanels = new(16);
    private readonly List<ScreenRenderer.VolumetricBeam> pendingBeams = new(WorldLightManager.MaxLights);
    private readonly List<ScreenRenderer.SceneLightData> pendingLights = new(WorldLightManager.MaxLights);
    private GameView.CameraState pendingCam;
    private bool pendingAnyReceiveLighting;
    private bool pendingDisableOcclusion;
    private float pendingTimeSec;
    private Vector3 pendingEnvAmbient = new(0.42f, 0.42f, 0.44f);
    private long publishedAtTicks;
    private bool hasWork;

    private readonly List<ScreenRenderer.Panel> execPanels = new(16);
    private readonly List<ScreenRenderer.VolumetricBeam> execBeams = new(WorldLightManager.MaxLights);
    private readonly List<ScreenRenderer.SceneLightData> execLights = new(WorldLightManager.MaxLights);

    private readonly List<string> events = new(512);
    private readonly Stopwatch probeClock = new();
    private string probeHeader = string.Empty;
    private string probeOutputPath = string.Empty;
    private Action<string>? probeOnComplete;
    private int inAtkDraw;
    private int inProcessCommands;
    private int atkDrawDepth;
    private int processDepth;
    private int eventCount;
    private int truncated;

    internal string? Error { get; private set; }

    internal bool Available => atkDrawHook is not null && doSetTargetHook is not null && processCommandsHook is not null;

    public PreUiComposite(IGameInteropProvider gameInterop, GameView game, ScreenRenderer renderer)
    {
        this.game = game;
        this.renderer = renderer;

        try
        {
            var atkDrawAddr = AtkServer.Addresses.Draw.Value;
            var doSetTargetAddr = ImmediateContext.Addresses.DoSetTargetCommand.Value;
            var processCmdsAddr = ImmediateContext.Addresses.ProcessCommands.Value;

            if (atkDrawAddr == 0 || doSetTargetAddr == 0 || processCmdsAddr == 0)
            {
                Error = $"address missing (atk={atkDrawAddr:X}, setTarget={doSetTargetAddr:X}, process={processCmdsAddr:X})";
                return;
            }

            atkDrawHook = gameInterop.HookFromAddress<AtkServerDrawDelegate>(atkDrawAddr, DetourAtkServerDraw);
            doSetTargetHook = gameInterop.HookFromAddress<DoSetTargetDelegate>(doSetTargetAddr, DetourDoSetTarget);
            processCommandsHook = gameInterop.HookFromAddress<ProcessCommandsDelegate>(processCmdsAddr, DetourProcessCommands);
            processCommandsHook.Enable();
            doSetTargetHook.Enable();
        }
        catch (Exception ex)
        {
            Error = $"{ex.GetType().Name}: {ex.Message}";
            DisposeHooks();
        }
    }

    internal void PublishFrame(
        List<ScreenRenderer.Panel> panels,
        List<ScreenRenderer.VolumetricBeam> beams,
        List<ScreenRenderer.SceneLightData> lights,
        GameView.CameraState cam,
        bool anyReceiveLighting,
        bool disableOcclusion,
        float timeSec,
        Vector3 envAmbient)
    {
        var active = Error is null && Available && (panels.Count > 0 || beams.Count > 0);
        lock (frameLock)
        {
            pendingPanels.Clear();
            pendingBeams.Clear();
            pendingLights.Clear();

            if (active)
            {
                for (var i = 0; i < panels.Count; i++) pendingPanels.Add(panels[i]);
                for (var i = 0; i < beams.Count; i++) pendingBeams.Add(beams[i]);
                for (var i = 0; i < lights.Count; i++) pendingLights.Add(lights[i]);
                pendingCam = cam;
                pendingAnyReceiveLighting = anyReceiveLighting;
                pendingDisableOcclusion = disableOcclusion;
                pendingTimeSec = timeSec;
                pendingEnvAmbient = envAmbient;
                publishedAtTicks = Stopwatch.GetTimestamp();
            }

            hasWork = active;
        }

        SetRenderActive(active);
    }

    internal void ClearFrameAndDeactivate()
    {
        lock (frameLock)
        {
            hasWork = false;
            pendingPanels.Clear();
            pendingBeams.Clear();
            pendingLights.Clear();
        }

        SetRenderActive(false);

        lock (execLock)
        {
            execPanels.Clear();
            execBeams.Clear();
            execLights.Clear();
            ReleaseCachedSwapBbRtv();
        }

        Interlocked.Exchange(ref compositedSinceLastPresent, 0);
    }

    internal bool ConsumeDidCompositeThisFrame()
    {
        var count = Interlocked.Exchange(ref compositedSinceLastPresent, 0);
        if (count > 0)
        {
            Interlocked.Increment(ref statPresentHit);
            if (count > 1)
                Interlocked.Increment(ref statMultiPerPresent);
            return true;
        }
        Interlocked.Increment(ref statPresentFallback);
        return false;
    }

    internal string FormatStats(bool reset = false)
    {
        long proc, swapBb, comp, compExit, hit, fb, multi, notReady, noWork, stale, nullRtv, cachedRtv, mismatch, renderFalse;
        if (reset)
        {
            proc = Interlocked.Exchange(ref statProcCmd, 0);
            swapBb = Interlocked.Exchange(ref statSwapBbSeen, 0);
            comp = Interlocked.Exchange(ref statComposites, 0);
            compExit = Interlocked.Exchange(ref statCompOnExit, 0);
            hit = Interlocked.Exchange(ref statPresentHit, 0);
            fb = Interlocked.Exchange(ref statPresentFallback, 0);
            multi = Interlocked.Exchange(ref statMultiPerPresent, 0);
            notReady = Interlocked.Exchange(ref statSkipNotReady, 0);
            noWork = Interlocked.Exchange(ref statSkipNoWork, 0);
            stale = Interlocked.Exchange(ref statSkipStale, 0);
            nullRtv = Interlocked.Exchange(ref statSkipNullRtv, 0);
            cachedRtv = Interlocked.Exchange(ref statUsedCachedRtv, 0);
            mismatch = Interlocked.Exchange(ref statRtvMismatch, 0);
            renderFalse = Interlocked.Exchange(ref statRenderFalse, 0);
        }
        else
        {
            proc = Interlocked.Read(ref statProcCmd);
            swapBb = Interlocked.Read(ref statSwapBbSeen);
            comp = Interlocked.Read(ref statComposites);
            compExit = Interlocked.Read(ref statCompOnExit);
            hit = Interlocked.Read(ref statPresentHit);
            fb = Interlocked.Read(ref statPresentFallback);
            multi = Interlocked.Read(ref statMultiPerPresent);
            notReady = Interlocked.Read(ref statSkipNotReady);
            noWork = Interlocked.Read(ref statSkipNoWork);
            stale = Interlocked.Read(ref statSkipStale);
            nullRtv = Interlocked.Read(ref statSkipNullRtv);
            cachedRtv = Interlocked.Read(ref statUsedCachedRtv);
            mismatch = Interlocked.Read(ref statRtvMismatch);
            renderFalse = Interlocked.Read(ref statRenderFalse);
        }

        var prefix = reset ? "pre-ui stats (reset): " : "pre-ui stats: ";
        return prefix
             + $"avail={Available} active={renderActive} err={(Error ?? "none")} | "
             + $"presentHit={hit} fallback={fb} multi={multi} | "
             + $"proc={proc} swapBb={swapBb} comp={comp} compExit={compExit} cachedRtv={cachedRtv} | "
             + $"skip[notReady={notReady} noWork={noWork} stale={stale} nullRtv={nullRtv} rtvMismatch={mismatch} renderFalse={renderFalse}]";
    }

    internal bool ArmProbe(string outputPath, Action<string> onComplete)
    {
        if (!Available)
        {
            onComplete($"uipass probe unavailable: {Error}");
            return false;
        }

        if (probeState != 0)
            return false;

        lock (captureLock)
        {
            events.Clear();
            probeHeader = BuildHeader();
            probeOutputPath = outputPath;
            probeOnComplete = onComplete;
            inAtkDraw = 0;
            inProcessCommands = 0;
            atkDrawDepth = 0;
            processDepth = 0;
            eventCount = 0;
            truncated = 0;
            probeClock.Restart();
            probeState = 1;
        }

        lock (hookLock)
        {
            try
            {
                atkDrawHook!.Enable();
                if (!processCommandsHook!.IsEnabled) processCommandsHook.Enable();
                if (!doSetTargetHook!.IsEnabled) doSetTargetHook.Enable();
                return true;
            }
            catch (Exception ex)
            {
                probeState = 0;
                SyncHooksLocked();
                Error = $"{ex.GetType().Name}: {ex.Message}";
                onComplete($"uipass probe failed to enable hooks: {Error}");
                return false;
            }
        }
    }

    internal void Tick()
    {
        var state = probeState;
        if (state == 0) return;

        if (state is 1 or 2 && probeClock.ElapsedMilliseconds >= ProbeTimeoutMs)
            probeState = 3;

        if (probeState != 3) return;

        string header;
        string[] lines;
        string path;
        Action<string>? callback;
        int wasTruncated;
        long elapsedMs;

        lock (captureLock)
        {
            header = probeHeader;
            lines = events.ToArray();
            events.Clear();
            path = probeOutputPath;
            callback = probeOnComplete;
            probeOnComplete = null;
            wasTruncated = truncated;
            elapsedMs = probeClock.ElapsedMilliseconds;
            probeClock.Stop();
            probeState = 0;
        }

        lock (hookLock)
        {
            SyncHooksLocked();
        }

        var sb = new StringBuilder(header.Length + lines.Length * 96 + 128);
        sb.Append(header);
        for (var i = 0; i < lines.Length; i++)
            sb.Append(lines[i]).Append('\n');
        if (wasTruncated != 0)
            sb.Append($"--- truncated at {MaxCapturedEvents} events ---\n");
        sb.Append($"--- captured {lines.Length} event(s) in {elapsedMs} ms ---\n");

        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, sb.ToString());
            callback?.Invoke($"UI pass probe saved {lines.Length} event(s) to uipass.log ({elapsedMs} ms).");
        }
        catch (Exception ex)
        {
            callback?.Invoke($"UI pass probe could not write uipass.log: {ex.Message}");
        }
    }

    public void Dispose()
    {
        lock (frameLock)
        {
            hasWork = false;
            pendingPanels.Clear();
            pendingBeams.Clear();
            pendingLights.Clear();
        }
        renderActive = false;
        probeState = 0;
        DisposeHooks();
        lock (execLock)
        {
            execPanels.Clear();
            execBeams.Clear();
            execLights.Clear();
            ReleaseCachedSwapBbRtv();
        }
    }

    private void ReleaseCachedSwapBbRtv()
    {
        cachedSwapBbRtv?.Dispose();
        cachedSwapBbRtv = null;
        cachedSwapBbTexPtr = 0;
    }

    private ID3D11RenderTargetView? EnsureSwapBbRtv(Texture* swapBb)
    {
        var dev = game.Device;
        if (dev == null || swapBb == null || swapBb->D3D11Texture2D == null)
            return null;

        var texPtr = (nint)swapBb->D3D11Texture2D;
        if (cachedSwapBbRtv != null && cachedSwapBbTexPtr == texPtr)
            return cachedSwapBbRtv;

        ReleaseCachedSwapBbRtv();
        try
        {
            Marshal.AddRef(texPtr);
            using var tex = new ID3D11Texture2D(texPtr);
            var desc = tex.Description;
            if ((desc.BindFlags & BindFlags.RenderTarget) == 0)
                return null;

            var fmt = desc.Format switch
            {
                Format.B8G8R8A8_Typeless => Format.B8G8R8A8_UNorm,
                Format.R8G8B8A8_Typeless => Format.R8G8B8A8_UNorm,
                Format.R16G16B16A16_Typeless => Format.R16G16B16A16_Float,
                _ => desc.Format,
            };

            cachedSwapBbRtv = dev.CreateRenderTargetView(tex, new RenderTargetViewDescription
            {
                Format = fmt,
                ViewDimension = RenderTargetViewDimension.Texture2D,
                Texture2D = new Texture2DRenderTargetView { MipSlice = 0u },
            });
            cachedSwapBbTexPtr = texPtr;
            return cachedSwapBbRtv;
        }
        catch
        {
            ReleaseCachedSwapBbRtv();
            return null;
        }
    }

    private void SetRenderActive(bool active)
    {
        renderActive = active;
    }

    private void SyncHooksLocked()
    {
        if (!Available) return;
        var needProbe = probeState != 0;

        try
        {
            if (needProbe && !atkDrawHook!.IsEnabled) atkDrawHook.Enable();
            else if (!needProbe && atkDrawHook!.IsEnabled) atkDrawHook.Disable();

            if (needProbe && !processCommandsHook!.IsEnabled) processCommandsHook.Enable();
            if (needProbe && !doSetTargetHook!.IsEnabled) doSetTargetHook.Enable();
        }
        catch (Exception ex)
        {
            Error = $"{ex.GetType().Name}: {ex.Message}";
            renderActive = false;
            try { atkDrawHook?.Disable(); } catch { }
            try { processCommandsHook?.Disable(); } catch { }
            try { doSetTargetHook?.Disable(); } catch { }
            try { Plugin.Log.Warning($"[pre-ui] hook toggle failed, falling back to ImGui: {Error}"); }
            catch { }
        }
    }

    private void DisposeHooks()
    {
        lock (hookLock)
        {
            try { atkDrawHook?.Disable(); } catch { }
            try { doSetTargetHook?.Disable(); } catch { }
            try { processCommandsHook?.Disable(); } catch { }
            try { atkDrawHook?.Dispose(); } catch { }
            try { doSetTargetHook?.Dispose(); } catch { }
            try { processCommandsHook?.Dispose(); } catch { }
        }
    }

    private void DetourAtkServerDraw(AtkServer* self, byte a2)
    {
        var depth = Interlocked.Increment(ref atkDrawDepth);
        Interlocked.Exchange(ref inAtkDraw, 1);

        if (probeState == 2)
            Record($"ATK_DRAW ENTER depth={depth} a2={a2} t={probeClock.ElapsedMilliseconds}ms");

        try
        {
            atkDrawHook!.Original(self, a2);
        }
        finally
        {
            if (probeState == 2)
                Record($"ATK_DRAW EXIT  depth={depth} a2={a2} t={probeClock.ElapsedMilliseconds}ms");

            var after = Interlocked.Decrement(ref atkDrawDepth);
            if (after <= 0)
            {
                Interlocked.Exchange(ref inAtkDraw, 0);
                if (probeState == 1)
                {
                    probeState = 2;
                    Record($"--- capture started after AtkServer.Draw exit t={probeClock.ElapsedMilliseconds}ms ---");
                }
                else if (probeState == 2)
                {
                    probeState = 3;
                }
            }
        }
    }

    private void DetourProcessCommands(ImmediateContext* self, RenderCommandBufferGroup* group, uint count)
    {
        if (!renderActive && probeState == 0 && Volatile.Read(ref processDepth) == 0)
        {
            processCommandsHook!.Original(self, group, count);
            return;
        }

        var depth = Interlocked.Increment(ref processDepth);
        if (depth == 1)
        {
            sawTonemapToSwapBb = false;
            compositedInCurrentProcess = false;
            matchedTonemapTarget = null;
            if (renderActive)
                Interlocked.Increment(ref statProcCmd);
        }
        Interlocked.Exchange(ref inProcessCommands, 1);

        if (probeState == 2)
            Record($"PROC_CMD ENTER depth={depth} count={count} inAtk={Volatile.Read(ref inAtkDraw)} t={probeClock.ElapsedMilliseconds}ms");

        try
        {
            processCommandsHook!.Original(self, group, count);

            if (depth == 1 && renderActive && sawTonemapToSwapBb && !compositedInCurrentProcess)
            {
                var target = matchedTonemapTarget;
                if (target != null && TryCompositeNow(target, fromProcessExit: true))
                    compositedInCurrentProcess = true;
            }
        }
        finally
        {
            if (probeState == 2)
                Record($"PROC_CMD EXIT  depth={depth} count={count} inAtk={Volatile.Read(ref inAtkDraw)} t={probeClock.ElapsedMilliseconds}ms");

            if (Interlocked.Decrement(ref processDepth) <= 0)
            {
                matchedTonemapTarget = null;
                Interlocked.Exchange(ref inProcessCommands, 0);
            }
        }
    }

    private void DetourDoSetTarget(ImmediateContext* self, RenderCommandSetTarget* cmd)
    {
        if (!renderActive && probeState == 0)
        {
            doSetTargetHook!.Original(self, cmd);
            return;
        }

        var rtm = SafeRtm();
        var swapBb = rtm != null ? rtm->SwapChainBackBuffer : null;
        var toneSrc = rtm != null ? rtm->ToneAdjustSource : null;
        var dev = SafeDevice();
        var sc = dev != null ? dev->SwapChain : null;
        var scBb = sc != null ? sc->BackBuffer : null;
        Texture* rt0 = null;
        var rtCount = cmd != null ? cmd->RenderTargetCount : 0;
        if (cmd != null && rtCount > 0)
        {
            var rts = cmd->RenderTargets;
            if (rts.Length > 0) rt0 = rts[0].Value;
        }

        if (probeState == 2 && cmd != null)
        {
            try
            {
                var rtLabel = LabelRt(rt0, rtm, sc);
                var dsLabel = LabelDs(cmd->DepthBuffer, rtm, sc);
                Record(
                    $"SET_TGT inAtk={Volatile.Read(ref inAtkDraw)} inProc={Volatile.Read(ref inProcessCommands)} "
                    + $"type={cmd->Type} n={rtCount} "
                    + $"rt0=[{rtLabel}] ds=[{dsLabel}]");
            }
            catch (Exception ex)
            {
                Record($"SET_TGT ERR {ex.GetType().Name}: {ex.Message}");
            }
        }

        if (renderActive && Volatile.Read(ref inProcessCommands) != 0 && !compositedInCurrentProcess && cmd != null)
        {
            if (!sawTonemapToSwapBb)
            {
                if (rt0 != null && cmd->DepthBuffer == null
                    && ((toneSrc != null && rt0 == toneSrc)
                        || (swapBb != null && rt0 == swapBb)
                        || (scBb != null && rt0 == scBb)))
                {
                    sawTonemapToSwapBb = true;
                    matchedTonemapTarget = rt0;
                    Interlocked.Increment(ref statSwapBbSeen);
                }
            }
            else if (matchedTonemapTarget != null && TryCompositeNow(matchedTonemapTarget, fromProcessExit: false))
            {
                compositedInCurrentProcess = true;
            }
        }

        doSetTargetHook!.Original(self, cmd);
    }

    private bool TryCompositeNow(Texture* swapBb, bool fromProcessExit)
    {
        if (Error is not null || !game.Ready || !renderer.Initialised || swapBb == null)
        {
            Interlocked.Increment(ref statSkipNotReady);
            return false;
        }

        var ctx = game.Context;
        if (ctx == null)
        {
            Interlocked.Increment(ref statSkipNotReady);
            return false;
        }

        lock (execLock)
        {
            GameView.CameraState cam;
            bool anyReceiveLighting;
            bool disableOcclusion;
            float timeSec;
            Vector3 envAmbient;

            lock (frameLock)
            {
                if (!hasWork)
                {
                    Interlocked.Increment(ref statSkipNoWork);
                    return false;
                }
                if (Stopwatch.GetTimestamp() - publishedAtTicks > MaxFrameAgeTicks)
                {
                    Interlocked.Increment(ref statSkipStale);
                    return false;
                }

                execPanels.Clear();
                execBeams.Clear();
                execLights.Clear();
                for (var i = 0; i < pendingPanels.Count; i++) execPanels.Add(pendingPanels[i]);
                for (var i = 0; i < pendingBeams.Count; i++) execBeams.Add(pendingBeams[i]);
                for (var i = 0; i < pendingLights.Count; i++) execLights.Add(pendingLights[i]);
                cam = pendingCam;
                anyReceiveLighting = pendingAnyReceiveLighting;
                disableOcclusion = pendingDisableOcclusion;
                timeSec = pendingTimeSec;
                envAmbient = pendingEnvAmbient;
            }

            if (execPanels.Count == 0 && execBeams.Count == 0)
            {
                Interlocked.Increment(ref statSkipNoWork);
                return false;
            }

            var width = (int)swapBb->ActualWidth;
            var height = (int)swapBb->ActualHeight;
            if (width <= 0 || height <= 0) return false;

            var composited = false;
            d3dSnapshot.Capture(ctx);
            try
            {
                var targetRtv = d3dSnapshot.PrimaryRtv;
                if (targetRtv != null)
                {
                    try
                    {
                        using var res = targetRtv.Resource;
                        using var src = res?.QueryInterfaceOrNull<ID3D11Texture2D>();
                        if (src != null && src.NativePointer != (nint)swapBb->D3D11Texture2D)
                        {
                            Interlocked.Increment(ref statRtvMismatch);
                            targetRtv = null;
                        }
                    }
                    catch
                    {
                        targetRtv = null;
                    }
                }

                if (targetRtv == null)
                {
                    targetRtv = EnsureSwapBbRtv(swapBb);
                    if (targetRtv != null)
                    {
                        Interlocked.Increment(ref statUsedCachedRtv);
                    }
                    else
                    {
                        Interlocked.Increment(ref statSkipNullRtv);
                        return false;
                    }
                }

                game.CaptureDepth();
                if (anyReceiveLighting)
                    game.CaptureSceneColor(targetRtv);

                if (d3dSnapshot.HasGeometryShader) ctx.GSSetShader(null);
                if (d3dSnapshot.HasHullShader) ctx.HSSetShader(null);
                if (d3dSnapshot.HasDomainShader) ctx.DSSetShader(null);

                var drew = renderer.Render(
                    width, height,
                    cam,
                    CollectionsMarshal.AsSpan(execPanels),
                    reverseDepth: true,
                    disableOcclusion,
                    avoidGameUi: false,
                    CollectionsMarshal.AsSpan(execBeams),
                    CollectionsMarshal.AsSpan(execLights),
                    timeSec,
                    directTargetRtv: targetRtv,
                    envAmbient: envAmbient);

                if (drew)
                {
                    composited = true;
                    Interlocked.Increment(ref statComposites);
                    if (fromProcessExit)
                        Interlocked.Increment(ref statCompOnExit);
                    Interlocked.Increment(ref compositedSinceLastPresent);
                }
                else
                {
                    Interlocked.Increment(ref statRenderFalse);
                }

                if (probeState == 2)
                    Record($"PRE_UI_COMPOSITE drew={drew} exit={fromProcessExit} {width}x{height} panels={execPanels.Count} beams={execBeams.Count}");
            }
            catch (Exception ex)
            {
                Error = $"{ex.GetType().Name}: {ex.Message}";
                lock (frameLock)
                {
                    hasWork = false;
                }
                renderActive = false;
                try { Plugin.Log.Warning($"[pre-ui] disabled for this session, falling back to ImGui: {Error}"); }
                catch { }
            }
            finally
            {
                d3dSnapshot.Restore(ctx);
            }

            return composited;
        }
    }

    private void Record(string line)
    {
        lock (captureLock)
        {
            if (probeState != 2) return;
            if (eventCount >= MaxCapturedEvents)
            {
                truncated = 1;
                probeState = 3;
                return;
            }
            events.Add(line);
            eventCount++;
        }
    }

    private static string BuildHeader()
    {
        var sb = new StringBuilder(512);
        sb.Append($"=== DesCast uipass probe ({DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}) ===\n");
        try
        {
            var rtm = SafeRtm();
            var dev = SafeDevice();
            var sc = dev != null ? dev->SwapChain : null;

            if (rtm != null)
            {
                sb.Append($"RTM Resolution={rtm->Resolution_Width}x{rtm->Resolution_Height} ")
                  .Append($"RenderHeight={rtm->RenderHeight} ")
                  .Append($"UpscalerRenderScale={rtm->UpscalerRenderScale:F4}\n");
                sb.Append($"  SWAP_BB  = {FmtTex(rtm->SwapChainBackBuffer)}\n");
                sb.Append($"  TONE_SRC = {FmtTex(rtm->ToneAdjustSource)}\n");
                sb.Append($"  SCENE_DS = {FmtTex(rtm->DepthStencil)}\n");
                sb.Append($"  SWAP_DS  = {FmtTex(rtm->SwapChainDepthStencil)}\n");
            }
            if (sc != null)
            {
                sb.Append($"  SC_BB    = {FmtTex(sc->BackBuffer)}\n");
                sb.Append($"  SC_DS    = {FmtTex(sc->DepthStencil)}\n");
            }
        }
        catch (Exception ex)
        {
            sb.Append($"header error: {ex.GetType().Name}: {ex.Message}\n");
        }
        sb.Append("--- events ---\n");
        return sb.ToString();
    }

    private static string LabelRt(Texture* tex, RenderTargetManager* rtm, SwapChain* sc)
    {
        if (tex == null) return "null";
        string tag;
        if (rtm != null && tex == rtm->SwapChainBackBuffer) tag = "SWAP_BB";
        else if (sc != null && tex == sc->BackBuffer) tag = "SC_BB";
        else if (rtm != null && tex == rtm->ToneAdjustSource) tag = "TONE_SRC";
        else tag = $"0x{(nint)tex:X}";
        return $"{tag} {tex->ActualWidth}x{tex->ActualHeight} {tex->TextureFormat}";
    }

    private static string LabelDs(Texture* tex, RenderTargetManager* rtm, SwapChain* sc)
    {
        if (tex == null) return "null";
        string tag;
        if (rtm != null && tex == rtm->DepthStencil) tag = "SCENE_DS";
        else if (rtm != null && tex == rtm->SwapChainDepthStencil) tag = "SWAP_DS";
        else if (sc != null && tex == sc->DepthStencil) tag = "SC_DS";
        else tag = $"0x{(nint)tex:X}";
        return $"{tag} {tex->ActualWidth}x{tex->ActualHeight} {tex->TextureFormat}";
    }

    private static string FmtTex(Texture* tex)
        => tex == null ? "null" : $"0x{(nint)tex:X} ({tex->ActualWidth}x{tex->ActualHeight} {tex->TextureFormat})";

    private static RenderTargetManager* SafeRtm()
    {
        try { return RenderTargetManager.Instance(); }
        catch { return null; }
    }

    private static Device* SafeDevice()
    {
        try { return Device.Instance(); }
        catch { return null; }
    }

    private sealed class D3D11StateSnapshot
    {
        private readonly ID3D11RenderTargetView[] rtvs = new ID3D11RenderTargetView[8];
        private ID3D11DepthStencilView? dsv;

        private ID3D11BlendState? blendState;
        private Color4 blendFactor;
        private uint sampleMask;

        private ID3D11DepthStencilState? depthState;
        private uint stencilRef;

        private ID3D11RasterizerState? rsState;
        private readonly Viewport[] viewports = new Viewport[16];
        private uint viewportCount;
        private readonly RawRect[] scissors = new RawRect[16];
        private uint scissorCount;

        private PrimitiveTopology topology;
        private ID3D11InputLayout? inputLayout;

        private ID3D11VertexShader? vs;
        private ID3D11PixelShader? ps;
        private ID3D11GeometryShader? gs;
        private ID3D11HullShader? hs;
        private ID3D11DomainShader? ds;

        private readonly ID3D11SamplerState[] psSamplers = new ID3D11SamplerState[1];
        private readonly ID3D11Buffer[] psCbs = new ID3D11Buffer[3];
        private readonly ID3D11ShaderResourceView[] psSrvs = new ID3D11ShaderResourceView[5];

        public ID3D11RenderTargetView? PrimaryRtv => rtvs[0];
        public bool HasGeometryShader => gs != null;
        public bool HasHullShader => hs != null;
        public bool HasDomainShader => ds != null;

        public void Capture(ID3D11DeviceContext ctx)
        {
            ctx.OMGetRenderTargets(8u, rtvs, out dsv);
            blendState = ctx.OMGetBlendState(out blendFactor, out sampleMask);
            ctx.OMGetDepthStencilState(out depthState, out stencilRef);

            rsState = ctx.RSGetState();
            viewportCount = (uint)viewports.Length;
            ctx.RSGetViewports(ref viewportCount, viewports.AsSpan());
            scissorCount = (uint)scissors.Length;
            ctx.RSGetScissorRects(ref scissorCount, scissors);

            topology = ctx.IAGetPrimitiveTopology();
            inputLayout = ctx.IAGetInputLayout();

            vs = ctx.VSGetShader();
            ps = ctx.PSGetShader();
            gs = ctx.GSGetShader();
            hs = ctx.HSGetShader();
            ds = ctx.DSGetShader();

            ctx.PSGetSamplers(0u, 1u, psSamplers);
            ctx.PSGetConstantBuffers(0u, 3u, psCbs);
            ctx.PSGetShaderResources(0u, 5u, psSrvs);
        }

        public void Restore(ID3D11DeviceContext ctx)
        {
            try
            {
                ctx.PSSetShaderResources(0u, 5u, psSrvs);
                ctx.PSSetConstantBuffers(0u, 3u, psCbs);
                ctx.PSSetSamplers(0u, 1u, psSamplers);

                ctx.VSSetShader(vs);
                ctx.PSSetShader(ps);
                ctx.GSSetShader(gs);
                ctx.HSSetShader(hs);
                ctx.DSSetShader(ds);

                ctx.IASetInputLayout(inputLayout);
                ctx.IASetPrimitiveTopology(topology);

                if (scissorCount > 0) ctx.RSSetScissorRects(scissorCount, scissors.AsSpan(0, (int)scissorCount));
                if (viewportCount > 0) ctx.RSSetViewports(viewportCount, viewports);
                ctx.RSSetState(rsState);

                ctx.OMSetDepthStencilState(depthState, stencilRef);
                ctx.OMSetBlendState(blendState, blendFactor, sampleMask);
                ctx.OMSetRenderTargets(8u, rtvs, dsv);
            }
            finally
            {
                DisposeArray(psSrvs);
                DisposeArray(psCbs);
                DisposeArray(psSamplers);

                ds?.Dispose(); ds = null;
                hs?.Dispose(); hs = null;
                gs?.Dispose(); gs = null;
                ps?.Dispose(); ps = null;
                vs?.Dispose(); vs = null;

                inputLayout?.Dispose(); inputLayout = null;
                rsState?.Dispose(); rsState = null;
                depthState?.Dispose(); depthState = null;
                blendState?.Dispose(); blendState = null;

                DisposeArray(rtvs);
                dsv?.Dispose(); dsv = null;
                viewportCount = 0;
                scissorCount = 0;
            }
        }

        private static void DisposeArray<T>(T[] arr) where T : class, IDisposable
        {
            for (var i = 0; i < arr.Length; i++)
            {
                arr[i]?.Dispose();
                arr[i] = null!;
            }
        }
    }
}
