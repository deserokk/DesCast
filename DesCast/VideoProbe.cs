using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace DesCast;

internal sealed unsafe class VideoProbe
{

    private const int Samples = 64;

    private const int Idle = 0, Armed = 1, Running = 2;
    private int state = Idle;

    private readonly GameView game;

    public string FilePath { get; }

    public VideoProbe(GameView game, string configDirectory)
    {
        this.game = game;
        FilePath = System.IO.Path.Combine(configDirectory, "video-probe.log");
    }

    public bool Arm() => Interlocked.CompareExchange(ref state, Armed, Idle) == Idle;

    public void TickOnRenderThread()
    {
        if (Interlocked.CompareExchange(ref state, Running, Armed) != Armed) return;

        var report = new ProbeReport();
        var handedOff = false;

        try
        {
            report.Title(typeof(VideoProbe).Assembly.GetName().Version?.ToString() ?? "unknown",
                         DateTimeOffset.UtcNow);

            var haveDevice = game.Ready || game.Initialise();

            QuestionOne(report, haveDevice);
            QuestionTwo(report, haveDevice);

            placeholders = report.Mark();
            report.Question(3, "What media libraries are already loaded in the process?");
            report.Note("Still being gathered — the background half of the probe has not "
                      + "reached this yet. If this line survives, it did not finish.");
            report.Question(4, "Does Media Foundation work here?");
            report.Note("Still being gathered — the background half of the probe has not "
                      + "reached this yet. If this line survives, it did not finish.");

            report.TryWrite(FilePath, out _);

            var worker = new Thread(() => PhaseTwo(report)) { IsBackground = true, Name = "DesCast probe" };
            worker.Start();
            handedOff = true;
        }
        catch (Exception ex)
        {

            try
            {
                report.Failed("the probe itself", ex.ToString());
                report.Close();
                report.TryWrite(FilePath, out _);
            }
            catch {  }
        }
        finally
        {

            if (!handedOff) Interlocked.Exchange(ref state, Idle);
        }
    }

    private int placeholders = -1;

    private void PhaseTwo(ProbeReport report)
    {
        try
        {

            report.RewindTo(placeholders);
            QuestionThree(report);
            QuestionFour(report);
        }
        catch (Exception ex)
        {
            try { report.Failed("the second half of the probe", ex.ToString()); } catch { }
        }
        finally
        {
            string message;
            try
            {
                report.Close();
                message = report.TryWrite(FilePath, out var error)
                    ? $"DesCast: video probe finished. Report written to {FilePath}"
                    : $"DesCast: the probe ran but could not write its report: {error}";
            }
            catch (Exception ex)
            {
                message = $"DesCast: the probe could not finish its report: {ex.Message}";
            }

            try { Plugin.Framework.RunOnFrameworkThread(() => Plugin.Chat.Print(message)); }
            catch (Exception ex) { Plugin.Log.Warning($"Probe could not report: {ex.Message}"); }

            Interlocked.Exchange(ref state, Idle);
        }
    }

    private void QuestionOne(ProbeReport report, bool haveDevice)
    {
        report.Question(1, "Is the game's ID3D11Device wrapped or proxied?");

        if (!haveDevice)
        {
            report.Failed("reaching the game's D3D11 device",
                $"GameView could not hand one over: {game.Error ?? "no reason given"}. "
                + "Nothing below could be measured. This normally means the probe was run "
                + "before the game finished starting — log in fully and run it again.");
            report.Answer("Not measured. The device was not available.");
            return;
        }

        var device = game.Device!;
        var context = game.Context!;
        var devPtr = device.NativePointer;
        var ctxPtr = context.NativePointer;

        report.Pointer("ID3D11Device we hold", devPtr);
        report.Pointer("ID3D11DeviceContext we hold", ctxPtr);

        var matches = 0;
        var checks = 0;

        try
        {
            var flags = device.CreationFlags;
            report.Fact("device creation flags", $"0x{(uint)flags:X4}  ({flags})");
            report.Fact("created with VIDEO_SUPPORT", (flags & DeviceCreationFlags.VideoSupport) != 0);
            report.Fact("created with BGRA_SUPPORT", (flags & DeviceCreationFlags.BgraSupport) != 0);
            report.Fact("feature level", device.FeatureLevel.ToString());
        }
        catch (Exception ex)
        {
            report.Failed("reading the device's creation flags", ex.Message);
        }

        try
        {
            using var videoDevice = device.QueryInterfaceOrNull<ID3D11VideoDevice>();
            report.Fact("ID3D11VideoDevice obtainable", videoDevice is not null);
            if (videoDevice is not null)
                report.Pointer("ID3D11VideoDevice pointer", videoDevice.NativePointer);
            else
                report.Note("Without ID3D11VideoDevice there is no hardware video decode and no "
                    + "Media Foundation DXVA path on this device, whatever the rest of this says.");

            using var videoContext = context.QueryInterfaceOrNull<ID3D11VideoContext>();
            report.Fact("ID3D11VideoContext obtainable", videoContext is not null);

            if (videoContext is not null)
            {
                report.Pointer("ID3D11VideoContext pointer", videoContext.NativePointer);

                using var back = videoContext.Device;
                var backPtr = back?.NativePointer ?? 0;
                report.Pointer("video context -> GetDevice", backPtr);
                checks++;
                if (backPtr == devPtr) matches++;
                report.Fact("  agrees with our device", backPtr == devPtr);
            }
        }
        catch (Exception ex)
        {
            report.Failed("the video-interface round trip", ex.Message);
        }

        try
        {
            using var immediate = device.ImmediateContext;
            var immPtr = immediate?.NativePointer ?? 0;
            report.Pointer("device -> GetImmediateContext", immPtr);
            checks++;
            if (immPtr == ctxPtr) matches++;
            report.Fact("  agrees with our context", immPtr == ctxPtr);
        }
        catch (Exception ex)
        {
            report.Failed("the immediate-context round trip", ex.Message);
        }

        try
        {
            using var probeChild = device.CreateQuery(new QueryDescription { QueryType = QueryType.Event });
            using var back = probeChild.Device;
            var backPtr = back?.NativePointer ?? 0;
            report.Pointer("a resource we created -> GetDevice", backPtr);
            checks++;
            if (backPtr == devPtr) matches++;
            report.Fact("  agrees with our device", backPtr == devPtr);
        }
        catch (Exception ex)
        {
            report.Failed("the device-child round trip", ex.Message);
        }

        try
        {
            using var mt = context.QueryInterfaceOrNull<ID3D11Multithread>()
                           ?? device.QueryInterfaceOrNull<ID3D11Multithread>();
            if (mt is null)
                report.Fact("multithread protection", "ID3D11Multithread not available");
            else
                report.Fact("multithread protection already on", (bool)mt.GetMultithreadProtected());
        }
        catch (Exception ex)
        {
            report.Failed("reading multithread protection", ex.Message);
        }

        if (checks == 0)
            report.Answer("Not measured — none of the three round trips could be taken.");
        else if (matches == checks)
            report.Answer($"All {checks} round trips came back to the same pointer, so by this "
                + "evidence the device is NOT proxied and Media Foundation's device-identity "
                + "check would pass. Cross-check against section 3b, which lists any graphics "
                + "DLL loaded from outside Windows — a proxy usually arrives as one of those.");
        else
            report.Answer($"{checks - matches} of {checks} round trips came back to a DIFFERENT "
                + "pointer, so the device is PROXIED — something in this process has wrapped "
                + "it. Media Foundation compares these pointers and refuses when they "
                + "disagree, so the Media Foundation route is closed on this client. "
                + "Section 3b probably names the wrapper.");
    }

    private void QuestionTwo(ProbeReport report, bool haveDevice)
    {
        report.Question(2, "How long does a frame upload take on the render thread?");

        if (!haveDevice)
        {
            report.Failed("timing an upload", "no D3D11 device — see question 1.");
            report.Answer("Not measured.");
            return;
        }

        report.Note("Dynamic / B8G8R8A8_UNorm / CPU write, Map(WriteDiscard) + full-frame copy "
            + $"+ Unmap, {Samples} samples each, taken inside the draw callback.");
        report.Blank();

        var okHd = MeasureUpload(report, 1920, 1080);
        report.Blank();
        var okSd = MeasureUpload(report, 1280, 720);
        report.Blank();
        MeasureHeapControl(report, 1920 * 1080 * 4L);

        if (!okHd && !okSd)
        {
            report.Answer("Not measured — no texture could be created or mapped. "
                + "The FAILED lines above say why.");
            return;
        }

        report.Answer("Compare the 1080p median against the heap control on the same line "
            + "count. If they are close, the upload is plain memory bandwidth and the only "
            + "lever is fewer pixels. If the mapped copy is several times the control, the "
            + "cost is the mapped path itself and a decoder change cannot help — that is the "
            + "case where the copy has to leave the render thread or go away entirely. "
            + "Read p95 and max, not the median: a 16.6ms frame budget is broken by the "
            + "worst upload in twenty, not by the typical one.");
    }

    private bool MeasureUpload(ProbeReport report, int width, int height)
    {
        var label = $"{width}x{height}";
        var rowBytes = (long)width * 4;
        var frameBytes = rowBytes * height;

        ID3D11Texture2D? texture = null;
        void* source = null;

        try
        {
            try
            {
                texture = game.Device!.CreateTexture2D(new Texture2DDescription
                {
                    Width = (uint)width,
                    Height = (uint)height,
                    MipLevels = 1u,
                    ArraySize = 1u,
                    Format = Format.B8G8R8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Dynamic,

                    BindFlags = BindFlags.ShaderResource,
                    CPUAccessFlags = CpuAccessFlags.Write,
                });
            }
            catch (Exception ex)
            {
                report.Failed($"creating the {label} staging texture", ex.Message);
                return false;
            }

            source = NativeMemory.Alloc((nuint)frameBytes);

            new Span<byte>(source, (int)frameBytes).Fill(0xA5);

            var mapMs = new double[Samples];
            var copyMs = new double[Samples];
            var unmapMs = new double[Samples];
            var wholeMs = new double[Samples];
            var ticksPerMs = Stopwatch.Frequency / 1000.0;
            var context = game.Context!;
            uint pitch = 0;

            var taken = 0;

            for (var i = 0; i < Samples; i++)
            {
                var t0 = Stopwatch.GetTimestamp();

                var hr = context.Map(texture, 0u, MapMode.WriteDiscard,
                                     Vortice.Direct3D11.MapFlags.None, out var mapped);
                var t1 = Stopwatch.GetTimestamp();

                if (hr.Failure)
                {
                    report.Failed($"mapping the {label} texture on sample {i + 1}",
                        $"Map returned 0x{(uint)hr.Code:X8} ({hr.Description}). "
                        + "No Unmap was issued for this sample. Whatever was measured before "
                        + "it is reported below.");
                    break;
                }

                pitch = mapped.RowPitch;

                if (mapped.RowPitch == rowBytes)
                {
                    Buffer.MemoryCopy(source, (void*)mapped.DataPointer, frameBytes, frameBytes);
                }
                else
                {
                    for (var y = 0; y < height; y++)
                        Buffer.MemoryCopy(
                            (byte*)source + y * rowBytes,
                            (byte*)mapped.DataPointer + y * mapped.RowPitch,
                            rowBytes, rowBytes);
                }

                var t2 = Stopwatch.GetTimestamp();
                context.Unmap(texture, 0u);
                var t3 = Stopwatch.GetTimestamp();

                mapMs[i] = (t1 - t0) / ticksPerMs;
                copyMs[i] = (t2 - t1) / ticksPerMs;
                unmapMs[i] = (t3 - t2) / ticksPerMs;
                wholeMs[i] = (t3 - t0) / ticksPerMs;
                taken++;
            }

            report.Fact($"{label} frame size", $"{frameBytes / (1024.0 * 1024.0):F2} MiB, "
                + $"row {rowBytes} bytes, mapped row pitch {pitch} bytes"
                + (pitch == rowBytes ? " (unpadded)" : " (PADDED - copy row by row)"));

            report.Timing($"{label} Map(WriteDiscard)", Taken(mapMs, taken), 0);
            report.Timing($"{label} full-frame copy", Taken(copyMs, taken), frameBytes);
            report.Timing($"{label} Unmap", Taken(unmapMs, taken), 0);
            report.Timing($"{label} MAP+COPY+UNMAP", Taken(wholeMs, taken), frameBytes);
            return taken > 0;
        }
        catch (Exception ex)
        {
            report.Failed($"timing the {label} upload", ex.ToString());
            return false;
        }
        finally
        {
            if (source != null) NativeMemory.Free(source);
            texture?.Dispose();
        }
    }

    private static double[] Taken(double[] all, int count)
        => count == all.Length ? all : all[..count];

    private static void MeasureHeapControl(ProbeReport report, long bytes)
    {
        void* a = null, b = null;
        try
        {
            a = NativeMemory.Alloc((nuint)bytes);
            b = NativeMemory.Alloc((nuint)bytes);
            new Span<byte>(a, (int)bytes).Fill(0xA5);
            new Span<byte>(b, (int)bytes).Fill(0x5A);

            var ms = new double[Samples];
            var ticksPerMs = Stopwatch.Frequency / 1000.0;
            for (var i = 0; i < Samples; i++)
            {
                var t0 = Stopwatch.GetTimestamp();
                Buffer.MemoryCopy(a, b, bytes, bytes);
                ms[i] = (Stopwatch.GetTimestamp() - t0) / ticksPerMs;
            }

            report.Timing("CONTROL heap->heap, same bytes", ms, bytes);
        }
        catch (Exception ex)
        {
            report.Failed("the heap control copy", ex.Message);
        }
        finally
        {
            if (a != null) NativeMemory.Free(a);
            if (b != null) NativeMemory.Free(b);
        }
    }

    private static readonly string[] MediaPrefixes = { "av", "sws", "swr", "libvlc", "mpv", "mf" };

    private static readonly string[] GraphicsNames =
    {
        "d3d11.dll", "d3d10.dll", "d3d12.dll", "d3d9.dll", "dxgi.dll",
        "opengl32.dll", "dinput8.dll", "winmm.dll", "version.dll",
    };

    private void QuestionThree(ProbeReport report)
    {
        report.Question(3, "What media libraries are already loaded in the process?");

        try
        {
            using var process = Process.GetCurrentProcess();
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

            var media = new List<string>();
            var graphics = new List<string>();
            var total = 0;

            foreach (ProcessModule module in process.Modules)
            {
                total++;
                string name, path;
                try
                {
                    name = (module.ModuleName ?? string.Empty).ToLowerInvariant();
                    path = module.FileName ?? "(path unavailable)";
                }
                catch (Exception ex)
                {
                    media.Add($"(a module could not be read: {ex.Message})");
                    continue;
                }

                var inWindows = !string.IsNullOrEmpty(windows)
                    && path.StartsWith(windows, StringComparison.OrdinalIgnoreCase);

                foreach (var prefix in MediaPrefixes)
                {
                    if (!name.StartsWith(prefix, StringComparison.Ordinal)) continue;
                    media.Add($"{module.ModuleName}{(inWindows ? "   [Windows] " : "   [NOT Windows] ")}{path}");
                    break;
                }

                if (Array.IndexOf(GraphicsNames, name) >= 0 || name.Contains("reshade", StringComparison.Ordinal))
                    graphics.Add($"{module.ModuleName}{(inWindows ? "   [Windows] " : "   [NOT Windows] ")}{path}");
            }

            report.Fact("modules loaded in total", total.ToString());
            report.Blank();
            report.Raw("  3a. media libraries");

            if (media.Count == 0)
                report.Fact("", "none matched av* sws* swr* libvlc* mpv* mf*");
            else
                foreach (var line in media) report.Raw("      " + line);

            report.Blank();
            report.Note("⚠ The av* pattern also catches Windows' own avrt.dll and the mf* "
                + "pattern catches mf.dll, mfplat.dll and friends, which are always present "
                + "and are not another plugin's copy of anything. What matters is a name "
                + "marked [NOT Windows], or the same name appearing twice.");

            report.Blank();
            report.Raw("  3b. graphics DLLs, for question 1");
            if (graphics.Count == 0)
                report.Fact("", "none found, which is itself unusual");
            else
                foreach (var line in graphics) report.Raw("      " + line);

            report.Answer("Any line above marked [NOT Windows] is a library shipped by "
                + "something in this process rather than by the operating system. In 3a that "
                + "is a version-collision hazard: the loader resolves by module name, so "
                + "whichever copy loaded first wins and ours would never be used. In 3b it is "
                + "near-certain evidence of a graphics wrapper, and the direct explanation "
                + "for a proxied device in question 1.");
        }
        catch (Exception ex)
        {
            report.Failed("walking the loaded modules", ex.ToString());
            report.Answer("Not measured.");
        }
    }

    private const uint MfVersion = (0x0002u << 16) | 0x0070u;
    private const uint MfStartupFull = 0;
    private const uint ClsctxInprocServer = 1;

    private static readonly Guid ClsidMediaEngineClassFactory =
        new("b44392da-499b-446b-a4cb-005fead0e6d5");
    private static readonly Guid IidMediaEngineClassFactory =
        new("4d645ace-26aa-4688-9be1-df3516990b93");

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFStartup(uint version, uint flags);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateDXGIDeviceManager(out uint resetToken, out nint manager);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateAttributes(out nint attributes, uint initialSize);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(nint reserved, uint coInit);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(
        in Guid clsid, nint unkOuter, uint context, in Guid iid, out nint instance);

    private static int ResetDevice(nint manager, nint device, uint token)
    {
        var vtable = *(void***)manager;
        return ((delegate* unmanaged[Stdcall]<nint, nint, uint, int>)vtable[7])(manager, device, token);
    }

    private void QuestionFour(ProbeReport report)
    {
        report.Question(4, "Does Media Foundation work here?");

        var device = game.Device;
        if (device is null)
        {
            report.Failed("the Media Foundation attempt", "no D3D11 device — see question 1.");
            report.Answer("Not measured.");
            return;
        }

        var apartment = 0;
        var apartmentOwned = false;
        nint manager = 0, factory = 0, attributes = 0;

        try
        {

            apartment = CoInitializeEx(0, 0);
            apartmentOwned = apartment >= 0;
            report.Hresult("CoInitializeEx(MTA) on our thread", apartment,
                apartment == 0 ? "S_OK" : apartment == 1 ? "S_FALSE, already initialised" : null);

            try
            {
                report.Hresult("MFStartup(MF_VERSION, FULL)", MFStartup(MfVersion, MfStartupFull));
                report.Note("Not balanced with MFShutdown, deliberately — the count is "
                    + "process-wide and ending it under the game or another plugin would "
                    + "break them. One extra reference for the rest of the session.");
            }
            catch (Exception ex)
            {
                report.Failed("MFStartup", $"{ex.GetType().Name}: {ex.Message}. "
                    + "A DllNotFoundException here means mfplat.dll is absent, which happens "
                    + "on Windows 'N' editions and on Server installs without the Media "
                    + "Foundation feature — and would rule the whole approach out on that machine.");
                report.Answer("Media Foundation could not be started. See the FAILED line above.");
                return;
            }

            try
            {

                var hrManager = MFCreateDXGIDeviceManager(out var token, out manager);
                if (hrManager < 0) manager = 0;

                report.Hresult("MFCreateDXGIDeviceManager", hrManager);
                report.Fact("reset token", token.ToString());
                report.Pointer("IMFDXGIDeviceManager", manager);

                if (manager != 0)
                {

                    var hr = ResetDevice(manager, device.NativePointer, token);
                    report.Hresult("ResetDevice(game device)", hr,
                        hr == unchecked((int)0x80070057) ? "E_INVALIDARG" : null);
                }
            }
            catch (Exception ex)
            {
                report.Failed("the DXGI device manager", $"{ex.GetType().Name}: {ex.Message}");
            }

            try
            {
                var hr = CoCreateInstance(ClsidMediaEngineClassFactory, 0, ClsctxInprocServer,
                                          IidMediaEngineClassFactory, out factory);

                if (hr < 0) factory = 0;
                report.Hresult("CoCreateInstance(MFMediaEngineClassFactory)", hr,
                    hr == unchecked((int)0x80040154) ? "REGDB_E_CLASSNOTREG, no Media Engine here"
                    : hr == unchecked((int)0x800401F0) ? "CO_E_NOTINITIALIZED" : null);
                report.Pointer("IMFMediaEngineClassFactory", factory);
            }
            catch (Exception ex)
            {
                report.Failed("creating the Media Engine class factory", $"{ex.GetType().Name}: {ex.Message}");
            }

            try
            {
                var hr = MFCreateAttributes(out attributes, 4u);
                if (hr < 0) attributes = 0;
                report.Hresult("MFCreateAttributes", hr);
                report.Pointer("IMFAttributes", attributes);
            }
            catch (Exception ex)
            {
                report.Failed("creating an attribute store", $"{ex.GetType().Name}: {ex.Message}");
            }

            report.Skipped("IMFMediaEngineClassFactory::CreateInstance",
                "Creating the media engine itself needs three more hand-written COM "
                + "interfaces and a live IMFMediaEngineNotify callback object that Media "
                + "Foundation calls back from its own worker threads, so it has to stay "
                + "resident after the probe ends. That is a piece of the feature, not an "
                + "instrument — and every vtable index in it would be one unrecoverable "
                + "access violation away from closing the game, which no try/catch can "
                + "intercept. The information it would add is already covered: question 1 "
                + "measures the device-pointer identity that is the documented reason Media "
                + "Foundation refuses a wrapped device, and ResetDevice above measures "
                + "whether it accepts this device at all. If both of those pass, what remains "
                + "is ordinary code rather than an unknown about this machine.");

            report.Answer("Read the HRESULT lines in order; the first FAILED is the one that "
                + "matters. MFStartup failing means Media Foundation is absent from this "
                + "Windows install. ResetDevice failing means Media Foundation will not take "
                + "the game's device, and a shared-device design is dead regardless of "
                + "anything else. The class factory failing means the Media Engine component "
                + "is not registered, which also rules out the frame-server design. All three "
                + "succeeding, together with a non-proxied answer to question 1, is the green "
                + "light — the one remaining unknown would then be decode performance, which "
                + "is a different measurement.");
        }
        catch (Exception ex)
        {
            report.Failed("the Media Foundation section", ex.ToString());
            report.Answer("Not measured.");
        }
        finally
        {

            if (attributes != 0) Marshal.Release(attributes);
            if (factory != 0) Marshal.Release(factory);
            if (manager != 0) Marshal.Release(manager);

            if (apartmentOwned) CoUninitialize();
        }
    }
}
