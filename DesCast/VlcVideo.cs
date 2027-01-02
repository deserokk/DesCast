using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using LibVLCSharp.Shared;
using Vortice.Direct3D11;
using Vortice.DXGI;
using MapFlags = Vortice.Direct3D11.MapFlags;

namespace DesCast;

internal sealed class VlcVideo : IDisposable, ICastPlayer
{

    private static LibVLC? shared;

    private static readonly object SharedLock = new();

    private sealed class Repeat
    {
        public int Count;
        public readonly Stopwatch Since = Stopwatch.StartNew();
    }

    private static readonly Dictionary<string, Repeat> spam = new();

    private static readonly object SpamLock = new();

    private static readonly TimeSpan SpamWindow = TimeSpan.FromSeconds(60);

    public static string? Prepare(string nativeDirectory, Action<string> log)
    {
        lock (SharedLock)
        {
            if (shared is not null) return null;

            try
            {

                Core.Initialize(nativeDirectory);

                var instance = new LibVLC(

                    "--vout=none",

                    "--no-video-title-show",

                    "--http-reconnect",

                    "--prefetch-buffer-size=4096");

                instance.Log += (_, e) =>
                {
                    if (e.Level < LogLevel.Error) return;

                    var line = MediaFetch.Scrub($"[{e.Module}] {e.Message}");

                    int burst;
                    lock (SpamLock)
                    {
                        if (!spam.TryGetValue(line, out var seen))
                            seen = spam[line] = new Repeat();

                        seen.Count++;
                        if (seen.Count > 1 && seen.Since.Elapsed < SpamWindow) return;

                        burst = seen.Count;
                        seen.Count = 0;
                        seen.Since.Restart();
                    }

                    log("vlc: " + line + (burst > 1 ? $"  (x{burst} in the last minute)" : string.Empty));
                };

                shared = instance;
                log($"vlc: LibVLC {instance.Version} loaded from our own folder");
                return null;
            }
            catch (Exception ex)
            {

                log("vlc: LibVLC would not load: " + ex);
                return "LibVLC would not load — type /descast deps to check the install";
            }
        }
    }

    public static void Shutdown()
    {
        lock (SharedLock)
        {
            try { shared?.Dispose(); } catch { }
            shared = null;
        }
    }

    private readonly GameView game;
    private readonly Action<string> log;

    private readonly MediaPlayer.LibVLCVideoFormatCb formatCb;

    private readonly MediaPlayer.LibVLCVideoLockCb lockCb;
    private readonly MediaPlayer.LibVLCVideoDisplayCb displayCb;
    private readonly MediaPlayer.LibVLCVideoCleanupCb cleanupCb;

    private MediaPlayer? player;
    private Media? media;
    private readonly object mediaLock = new();
    private string? openedPath;
    private bool openedIsUrl;
    private bool openedComplete;
    private SlidingStreamProxy? streamProxy;
    private double streamAnchorSeconds;
    private volatile bool reopening;
    private volatile bool recoveringWriteHead;
    private double lastPresentedSeconds;

    private bool audioOnly;

    public bool AudioOnly => audioOnly;

    private const float SpatialRampSeconds = 0.22f;

    private const double UnaimedGraceMs = 250.0;

    private float spatialGain;

    private bool spatialPrimed;

    private float spatialMuffle;

    private float spatialDull;

    private float aimGain;
    private float aimMuffle;
    private float aimDull;

    private float aimUserGain = 1f;

    private float loudnessTrimDb;

    private float appliedTrimDb;

    private bool spatialAimed;

    private volatile int appliedVolume = -1;

    private volatile bool focusMuted = VolumeControl.FocusMuted;

    private volatile bool audioOutputSynced;
    private volatile bool needEqReapply;
    private int audioSyncAttempts;

    private Equalizer? eq;

    private float[]? bandHz;

    private float[]? appliedAmps;

    private bool eqInstalled;

    private float appliedPreampDb = float.NaN;

    private long audioStartedAt;
    private bool rampArrivalLogged;
    private int volumeWrites;
    private int spatialTicks;

    private const double TraceIntervalMs = 50.0;

    private const int TraceSamples = 40;

    private int traceTaken;
    private long traceDueAt;

    private long lastSpatialTicks;

    private bool spatialSilenced;

    private readonly object swap = new();

    private nint decodeBuffer;

    private nint readyBuffer;

    private int bufferBytes;

    private uint pitch;

    private uint lines;

    private int codedWidth;

    private int codedHeight;

    private volatile int displayWidth;

    private volatile int displayHeight;

    private long frameCounter;

    private long uploadedCounter;

    private int readyWidth, readyHeight;

    private uint readyPitch;

    private volatile bool stopping;
    private bool disposed;

    private ID3D11Texture2D? texture;
    private ID3D11ShaderResourceView? srv;
    private int texWidth, texHeight;

    private readonly Stopwatch since = Stopwatch.StartNew();

    private volatile bool heardSomething;
    private volatile bool isWatched = true;
    private volatile int appliedMute = -1;

    private long firstFrameAtMs = -1;
    private volatile bool endReached;
    private volatile string? error;

    public VlcVideo(GameView game, Action<string> log)
    {
        this.game = game;
        this.log = log;

        formatCb = VideoFormat;
        lockCb = Lock;
        displayCb = Display;
        cleanupCb = VideoCleanup;
    }

    public int Width
    {
        get
        {
            var d = displayWidth;
            if (d > 0) return d;
            lock (swap) return codedWidth;
        }
    }

    public int Height
    {
        get
        {
            var d = displayHeight;
            if (d > 0) return d;
            lock (swap) return codedHeight;
        }
    }

    public float Aspect
    {
        get
        {
            var w = Width;
            var h = Height;
            return h > 0 ? (float)w / h : 0f;
        }
    }

    public string? Error => error;

    public bool Running
    {
        get
        {
            if (stopping || endReached || error is not null) return false;
            if (reopening || recoveringWriteHead) return true;
            var p = player;
            if (p is null) return false;

            return p.State is VLCState.Opening or VLCState.Buffering
                or VLCState.Playing or VLCState.Paused;
        }
    }

    public bool Finished => endReached;

    public long FramesShown => Interlocked.Read(ref frameCounter);

    public bool EverPlayed => audioOnly
        ? heardSomething || PresentedSeconds > 0.001
        : Interlocked.Read(ref frameCounter) > 0;

    public TimeSpan Elapsed => since.Elapsed;

    public double PresentedSeconds
    {
        get
        {
            try
            {
                if (player is { } p
                    && (p.Time > 0
                        || (streamProxy is not null && p.Time == 0
                            && p.State is VLCState.Playing or VLCState.Paused)))
                {
                    var sec = Volatile.Read(ref streamAnchorSeconds) + p.Time / 1000.0;
                    Volatile.Write(ref lastPresentedSeconds, sec);
                    return sec;
                }
                return 0.0;
            }
            catch { return 0.0; }
        }
    }

    public double KnownDurationSeconds { get; set; }

    public double LengthSeconds
    {
        get
        {
            double vlcLen;
            try { vlcLen = player is { } p && p.Length > 0 ? p.Length / 1000.0 : 0.0; }
            catch { vlcLen = 0.0; }
            return Math.Max(vlcLen, KnownDurationSeconds);
        }
    }

    private static readonly TimeSpan FirstFrameDeadline = TimeSpan.FromSeconds(45);

    public string? WatchdogFailure()
    {

        if (audioOnly)
        {
            if (heardSomething || PresentedSeconds > 0.001) { heardSomething = true; return null; }
            if (!isWatched || player is { State: VLCState.Paused }) { since.Restart(); return null; }
            if (since.Elapsed < FirstFrameDeadline) return null;
            return $"no first frame after {FirstFrameDeadline.TotalSeconds:F0}s";
        }

        if (Interlocked.Read(ref frameCounter) > 0) return null;
        if (!isWatched || player is { State: VLCState.Paused }) { since.Restart(); return null; }
        if (since.Elapsed < FirstFrameDeadline) return null;
        return $"no first frame after {FirstFrameDeadline.TotalSeconds:F0}s";
    }

    private static readonly TimeSpan StallWindow = TimeSpan.FromSeconds(30);

    private const double StallRatio = 0.25;

    private double stallFromPosition = -1;
    private readonly Stopwatch stallClock = Stopwatch.StartNew();

    public string? StallFailure()
    {
        var p = player;
        if (p is null || stopping || disposed) return null;

        if (reopening || recoveringWriteHead || p.State != VLCState.Playing)
        {
            stallFromPosition = -1;
            stallClock.Restart();
            return null;
        }

        var now = PresentedSeconds;

        if (stallFromPosition < 0 || now < stallFromPosition)
        {
            stallFromPosition = now;
            stallClock.Restart();
            return null;
        }

        if (stallClock.Elapsed < StallWindow) return null;

        var gained = now - stallFromPosition;
        var ratio = gained / stallClock.Elapsed.TotalSeconds;

        stallFromPosition = now;
        stallClock.Restart();

        if (ratio >= StallRatio) return null;

        return $"playback stalled at {now:F0}s — only {gained:F1}s of video in "
             + $"{StallWindow.TotalSeconds:F0}s of real time";
    }

    private long beatFrames;
    private readonly Stopwatch beatClock = Stopwatch.StartNew();

    private long firstBeatMem;

    public string Heartbeat()
    {
        var shown = Interlocked.Read(ref frameCounter);
        var sinceLast = beatClock.Elapsed.TotalSeconds;
        var delta = shown - beatFrames;
        beatFrames = shown;
        beatClock.Restart();

        var fps = sinceLast > 0.01 ? delta / sinceLast : 0.0;
        var pos = TimeSpan.FromSeconds(PresentedSeconds);

        var state = "gone";
        var lost = -1;
        var lostAudio = -1;
        var disc = -1;
        var bitrate = 0.0;

        try
        {
            var p = player;
            if (p is not null)
            {
                state = p.State.ToString().ToLowerInvariant();

                var stats = p.Media?.Statistics;
                if (stats is { } s)
                {
                    lost = s.LostPictures;
                    lostAudio = s.LostAudioBuffers;
                    disc = s.DemuxDiscontinuity;
                    bitrate = s.InputBitrate * 8.0 / 1000.0;
                }
            }
        }
        catch { }

        var mem = 0L;
        try { mem = Process.GetCurrentProcess().WorkingSet64 / (1024 * 1024); } catch { }

        if (firstBeatMem == 0) firstBeatMem = mem;
        var grown = mem - firstBeatMem;

        return audioOnly
            ? $"beat {pos:hh\\:mm\\:ss} {state} audio-only"
              + (lostAudio >= 0 ? $" audio-lost={lostAudio} disc={disc}" : string.Empty)
              + (bitrate > 0.01 ? $" in={bitrate:F0}kbps" : string.Empty)
              + $" mem={mem}MB ({grown:+#;-#;0}MB since the first beat)"
            : $"beat {pos:hh\\:mm\\:ss} {state} {fps:F2}fps shown={shown}"
              + (lost >= 0 ? $" lost={lost} audio-lost={lostAudio} disc={disc}" : string.Empty)
              + (bitrate > 0.01 ? $" in={bitrate:F0}kbps" : string.Empty)
              + $" mem={mem}MB ({grown:+#;-#;0}MB since the first beat)";
    }

    public readonly record struct InitialAudio(
        float Gain,
        float Muffle,
        float Dull,
        float UserGain,
        float TrimDb,
        bool Primed);

    public bool Start(string mediaPath, bool isUrl, string? audioSlaveUrl,
                      IReadOnlyDictionary<string, string>? headers, int volumePercent,
                      bool audioOnly = false, double startAtSeconds = 0,
                      InitialAudio? initialAudio = null,
                      SlidingStreamProxy? proxy = null)
    {

        streamProxy = proxy;

        LibVLC instance;
        lock (SharedLock)
        {
            if (shared is null)
            {
                error = "LibVLC is not loaded";
                return false;
            }

            instance = shared;
        }

        var proxyAnchor = 0.0;
        if (proxy is not null)
        {
            proxyAnchor = Math.Max(0.0, startAtSeconds);
            Volatile.Write(ref streamAnchorSeconds, proxyAnchor);
            mediaPath = proxy.StreamUrl(proxyAnchor);
            isUrl = true;
            audioSlaveUrl = null;
            headers = null;
        }
        else
        {
            Volatile.Write(ref streamAnchorSeconds, 0.0);
        }

        this.audioOnly = audioOnly;
        openedPath = mediaPath;
        openedIsUrl = isUrl;
        openedComplete = !isUrl && !System.IO.File.Exists(mediaPath + ".incomplete");

        try
        {
            media = new Media(instance, mediaPath,
                isUrl ? FromType.FromLocation : FromType.FromPath);

            if (isUrl)
            {

                media.AddOption(proxy is not null ? ":network-caching=2000" : ":network-caching=3000");
                media.AddOption(":clock-jitter=0");

                if (headers is { Count: > 0 })
                    foreach (var kv in headers)
                        if (string.Equals(kv.Key, "User-Agent", StringComparison.OrdinalIgnoreCase))
                            media.AddOption(":http-user-agent=" + kv.Value);

                if (audioSlaveUrl is { Length: > 0 })
                    media.AddOption(":input-slave=" + audioSlaveUrl);
            }
            else
            {

                media.AddOption(":file-caching=3000");
            }

            log(proxy is not null
                ? $"vlc: handing over sliding-window stream at {proxyAnchor:F1}s"
                : $"vlc: handing over {(isUrl ? MediaResolver.Redact(mediaPath) : System.IO.Path.GetFileName(mediaPath))}"
                  + $" ({(isUrl ? "url" : "local file")})");

            media.AddOption(":avcodec-hw=none");
            media.AddOption(":no-input-fast-seek");

            if (audioOnly)
                media.AddOption(":no-video");

            if (proxy is null && startAtSeconds > 0.001)
                media.AddOption(":start-time="
                    + startAtSeconds.ToString("0.000", CultureInfo.InvariantCulture));

            player = new MediaPlayer(instance);

            if (!audioOnly)
            {

                player.SetVideoFormatCallbacks(formatCb, cleanupCb);
                player.SetVideoCallbacks(lockCb, null, displayCb);
            }

            player.EndReached += (_, _) =>
            {
                if (!stopping && !disposed && !openedIsUrl
                    && openedPath is { Length: > 0 } path
                    && System.IO.File.Exists(path + ".incomplete"))
                {
                    var resumeAt = Math.Max(PresentedSeconds, Volatile.Read(ref lastPresentedSeconds));
                    RecoverFromWriteHead(path, resumeAt);
                    return;
                }

                log("vlc: the media reached its end");
                endReached = true;
            };

            player.Opening += (_, _) => log("vlc: opening");
            player.Playing += (_, _) => log("vlc: playing");
            player.Stopped += (_, _) => log("vlc: stopped");
            player.Buffering += (_, e) =>
            {
                if (e.Cache >= 100f) log("vlc: buffered");
            };

            player.EncounteredError += (_, _) =>
            {

                error ??= "VLC could not play it";
            };

            player.Mute = false;
            appliedMute = 0;
            if (initialAudio is { } init)
            {
                spatialGain = init.Gain;
                spatialMuffle = init.Muffle;
                spatialDull = init.Dull;
                aimGain = init.Gain;
                aimMuffle = init.Muffle;
                aimDull = init.Dull;
                aimUserGain = init.UserGain;
                loudnessTrimDb = init.TrimDb;
                appliedTrimDb = init.TrimDb;
                spatialAimed = init.Primed;
                spatialPrimed = init.Primed;

                InstallEqualizer(player);
                var (initVol, initPreampDb, initBoostDb) = ComputeAudioMix(
                    init.Gain, init.UserGain, init.TrimDb, eqInstalled);
                if (!init.Primed || focusMuted || VolumeControl.FocusMuted) initVol = 0;
                player.Volume = initVol;
                appliedVolume = initVol;
                ApplyEqualizer(player, initPreampDb, initBoostDb, init.Muffle, init.Dull);
            }
            else
            {
                var startVol = (volumePercent <= 0 || focusMuted || VolumeControl.FocusMuted) ? 0 : Math.Clamp(volumePercent, 0, BaselineVolume);
                player.Volume = startVol;
                appliedVolume = startVol;
                InstallEqualizer(player);
            }

            player.Media = media;
            audioStartedAt = Stopwatch.GetTimestamp();

            var accepted = player.Play();
            log($"vlc: Play() returned {accepted}");

            if (!accepted)
            {
                error = "VLC refused to start playing it";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = "could not start the video: " + ex.Message;
            log("vlc: start failed: " + ex);
            return false;
        }
    }

    private static uint Align32(uint v) => v % 32 == 0 ? v : (v / 32 + 1) * 32;

    private uint VideoFormat(ref nint opaque, nint chroma, ref uint width, ref uint height,
                             ref uint pitches, ref uint linesOut)
    {
        lock (swap)
        {
            if (disposed) return 0;

            var rv32 = System.Text.Encoding.ASCII.GetBytes("RV32");
            Marshal.Copy(rv32, 0, chroma, 4);

            codedWidth = (int)width;
            codedHeight = (int)height;

            pitch = Align32(width * 4);
            lines = Align32(height);

            pitches = pitch;
            linesOut = lines;

            var needed = (int)(pitch * lines);
            if (needed != bufferBytes)
            {
                FreeBuffersLocked();

                try
                {
                    decodeBuffer = Marshal.AllocHGlobal(needed);
                    readyBuffer = Marshal.AllocHGlobal(needed);
                    bufferBytes = needed;
                }
                catch (Exception ex)
                {
                    error = "could not allocate a frame buffer: " + ex.Message;
                    FreeBuffersLocked();
                    return 0;
                }

                Zero(decodeBuffer, needed);
                Zero(readyBuffer, needed);
            }

            readyWidth = 0;
            readyHeight = 0;

            log($"vlc: decoder gives {codedWidth}x{codedHeight}, buffer {pitch / 4}x{lines} "
                + $"({needed / 1024} KB)");

            return 1;
        }
    }

    private nint Lock(nint opaque, nint planes)
    {
        lock (swap)
        {
            if (!disposed && decodeBuffer != 0) Marshal.WriteIntPtr(planes, decodeBuffer);
        }

        return 0;
    }

    private void Display(nint opaque, nint picture)
    {
        lock (swap)
        {
            if (disposed || stopping) return;
            if (decodeBuffer == 0 || readyBuffer == 0) return;

            (decodeBuffer, readyBuffer) = (readyBuffer, decodeBuffer);

            readyWidth = codedWidth;
            readyHeight = codedHeight;
            readyPitch = pitch;

            Interlocked.Increment(ref frameCounter);

            if (firstFrameAtMs < 0)
            {
                firstFrameAtMs = since.ElapsedMilliseconds;
                log($"vlc: first frame after {firstFrameAtMs} ms");
            }
        }
    }

    private void VideoCleanup(ref nint opaque)
    {
    }

    public nint PumpOnRenderThread()
    {

        if (audioOnly) return 0;

        if (stopping) return 0;
        if (game.Device is not { } dev || game.Context is not { } ctx) return 0;

        RefreshDisplaySize();

        lock (swap)
        {
            if (disposed) return 0;

            if (Interlocked.Read(ref frameCounter) == uploadedCounter)
                return uploadedCounter > 0 ? Handle : 0;

            if (readyBuffer == 0 || readyWidth <= 0 || readyHeight <= 0)
                return uploadedCounter > 0 ? Handle : 0;

            var dw = displayWidth;
            var dh = displayHeight;
            var cropWidth = dw > 0 ? Math.Min(dw, readyWidth) : readyWidth;
            var cropHeight = dh > 0 ? Math.Min(dh, readyHeight) : readyHeight;

            if (cropWidth <= 0 || cropHeight <= 0)
                return uploadedCounter > 0 ? Handle : 0;

            if (texture is null || texWidth != cropWidth || texHeight != cropHeight)
            {
                if (!CreateTextureLocked(dev, cropWidth, cropHeight))
                    return uploadedCounter > 0 ? Handle : 0;
            }

            unsafe
            {

                var map = ctx.Map(texture!, 0u, MapMode.WriteDiscard, MapFlags.None);
                try
                {
                    var src = (byte*)readyBuffer;
                    var rowBytes = cropWidth * 4;
                    var srcPitch = (int)readyPitch;
                    var dst = (byte*)map.DataPointer;
                    var dstPitch = (int)map.RowPitch;

                    for (var y = 0; y < cropHeight; y++)
                        Buffer.MemoryCopy(src + (long)y * srcPitch, dst + (long)y * dstPitch,
                                          rowBytes, rowBytes);
                }
                finally
                {
                    ctx.Unmap(texture!, 0u);
                }

                var sampleNowMs = since.ElapsedMilliseconds;
                if (sampleNowMs - lastAmbientSampleMs >= 66)
                {
                    lastAmbientSampleMs = sampleNowMs;
                    SampleAmbientCropped((byte*)readyBuffer, cropWidth, cropHeight, (int)readyPitch);
                }
            }

            uploadedCounter = Interlocked.Read(ref frameCounter);
            return Handle;
        }
    }

    private long lastAmbientSampleMs = -1000;
    private volatile float ambientR;
    private volatile float ambientG;
    private volatile float ambientB;
    private volatile bool ambientReady;

    public bool TryGetAmbientRgb(out System.Numerics.Vector3 rgb)
    {
        if (!ambientReady || stopping || disposed)
        {
            rgb = System.Numerics.Vector3.Zero;
            return false;
        }
        rgb = new System.Numerics.Vector3(ambientR, ambientG, ambientB);
        return true;
    }

    private unsafe void SampleAmbientCropped(byte* buffer, int width, int height, int pitchBytes)
    {
        if (buffer == null || width < 4 || height < 4) return;

        var x0 = (int)(width * 0.15f);
        var x1 = Math.Max(x0 + 1, (int)(width * 0.85f));
        var y0 = (int)(height * 0.15f);
        var y1 = Math.Max(y0 + 1, (int)(height * 0.85f));

        const int gridX = 16;
        const int gridY = 12;
        var spanX = x1 - x0;
        var spanY = y1 - y0;

        long sumR = 0;
        long sumG = 0;
        long sumB = 0;
        var count = 0;

        for (var gy = 0; gy < gridY; gy++)
        {
            var py = Math.Clamp(y0 + (gy * spanY) / gridY, 0, height - 1);
            var row = buffer + (long)py * pitchBytes;
            for (var gx = 0; gx < gridX; gx++)
            {
                var px = Math.Clamp(x0 + (gx * spanX) / gridX, 0, width - 1);
                var p = row + px * 4;
                sumB += p[0];
                sumG += p[1];
                sumR += p[2];
                count++;
            }
        }

        if (count <= 0) return;
        var inv = 1f / (255f * count);
        ambientR = sumR * inv;
        ambientG = sumG * inv;
        ambientB = sumB * inv;
        ambientReady = true;
    }

    private void RefreshDisplaySize()
    {
        if (displayWidth > 0 && displayHeight > 0) return;

        try
        {
            if (player is not { } p) return;

            uint w = 0, h = 0;
            if (!p.Size(0, ref w, ref h)) return;
            if (w == 0 || h == 0) return;

            displayWidth = (int)w;
            displayHeight = (int)h;

            int cw, ch;
            lock (swap)
            {
                cw = codedWidth;
                ch = codedHeight;
            }

            log($"vlc: display size {w}x{h}"
                + (cw != (int)w || ch != (int)h
                    ? $" — cropping the decoder's {cw}x{ch} down to it"
                    : " — the decoder agreed"));
        }
        catch
        {

        }
    }

    private nint Handle => srv?.NativePointer ?? 0;

    private bool CreateTextureLocked(ID3D11Device dev, int w, int h)
    {
        try
        {
            srv?.Dispose();
            srv = null;
            texture?.Dispose();
            texture = null;

            texture = dev.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)w,
                Height = (uint)h,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Dynamic,
                BindFlags = BindFlags.ShaderResource,

                CPUAccessFlags = CpuAccessFlags.Write,
                MiscFlags = ResourceOptionFlags.None,
            });

            srv = dev.CreateShaderResourceView(texture);
            texWidth = w;
            texHeight = h;
            return true;
        }
        catch (Exception ex)
        {
            error ??= "could not make a texture for the video: " + ex.Message;
            srv?.Dispose();
            srv = null;
            texture?.Dispose();
            texture = null;
            texWidth = texHeight = 0;
            return false;
        }
    }

    public void SetFocusMuted(bool muted)
    {
        if (focusMuted == muted) return;
        focusMuted = muted;
        if (stopping) return;
        var p = player;
        if (p is null) return;
        try
        {
            if (muted)
            {
                appliedVolume = 0;
                p.Volume = 0;
            }
            else
            {
                appliedVolume = -1;
            }
        }
        catch { }
    }

    public void SetWatched(bool watched)
    {
        var wasWatched = isWatched;
        isWatched = watched;
        if (stopping) return;
        var p = player;
        if (p is null) return;

        try
        {
            if (!watched)
            {
                if (appliedMute != 1 || (p.State == VLCState.Playing && !p.Mute))
                {
                    p.Mute = true;
                    appliedMute = 1;
                }
                if (p.State == VLCState.Playing) p.SetPause(true);
                audioOutputSynced = false;
                audioSyncAttempts = 0;
            }
            else
            {
                if (!wasWatched)
                {
                    audioOutputSynced = false;
                    audioSyncAttempts = 0;
                }

                if (p.State == VLCState.Paused)
                    p.SetPause(false);

                if (appliedMute != 0 || p.Mute)
                {
                    p.Mute = false;
                    if (!p.Mute) appliedMute = 0;
                }
            }
        }
        catch
        {

        }
    }

    public bool SeekSeconds(double seconds)
    {
        if (stopping || disposed || reopening || recoveringWriteHead) return false;
        var p = player;
        if (p is null) return false;

        if (streamProxy is { } proxy)
        {
            var clamped = Math.Max(0.0, seconds);
            if (KnownDurationSeconds > 2.0)
                clamped = Math.Min(clamped, KnownDurationSeconds - 1.0);
            ReopenStreamProxyAt(proxy, clamped);
            stallFromPosition = -1;
            stallClock.Restart();
            return true;
        }

        try
        {
            var targetMs = (long)Math.Max(0, seconds * 1000.0);
            var vlcLenMs = p.Length;

            if (vlcLenMs <= 0 || targetMs >= vlcLenMs || !p.IsSeekable)
            {
                if (!openedComplete && !openedIsUrl && openedPath is { Length: > 0 } path
                    && !System.IO.File.Exists(path + ".incomplete"))
                {
                    ReopenAt(path, seconds);
                    stallFromPosition = -1;
                    stallClock.Restart();
                    return true;
                }

                return false;
            }

            p.Time = targetMs;
            stallFromPosition = -1;
            stallClock.Restart();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void ReopenStreamProxyAt(SlidingStreamProxy proxy, double seconds)
    {
        if (reopening || stopping || disposed) return;
        reopening = true;

        Task.Run(() =>
        {
            try
            {
                ReopenStreamProxySync(proxy, seconds);
            }
            finally
            {
                reopening = false;
            }
        });
    }

    private void ReopenStreamProxySync(SlidingStreamProxy proxy, double seconds)
    {
        try
        {
            LibVLC? instance;
            lock (SharedLock) instance = shared;
            if (instance is null || stopping || disposed) return;

            var next = new Media(instance, proxy.StreamUrl(seconds), FromType.FromLocation);
            next.AddOption(":network-caching=2000");
            next.AddOption(":clock-jitter=0");
            next.AddOption(":avcodec-hw=none");
            next.AddOption(":no-input-fast-seek");
            if (audioOnly)
                next.AddOption(":no-video");

            lock (mediaLock)
            {
                var p = player;
                if (stopping || disposed || p is null)
                {
                    try { next.Dispose(); } catch { }
                    return;
                }

                var old = media;
                try { p.Stop(); } catch { }
                Volatile.Write(ref streamAnchorSeconds, seconds);
                p.Media = next;
                media = next;
                appliedVolume = -1;
                appliedMute = -1;
                audioOutputSynced = false;
                audioSyncAttempts = 0;
                needEqReapply = true;
                try
                {
                    p.Mute = !isWatched;
                    appliedMute = isWatched ? 0 : 1;
                    if (eqInstalled && eq is not null)
                        p.SetEqualizer(eq);
                }
                catch { }
                p.Play();
                try { old?.Dispose(); } catch { }
            }

            log($"vlc: jumped sliding stream to {seconds:F1}s");
        }
        catch (Exception ex)
        {
            log($"vlc: sliding stream seek failed: {ex.Message}");
        }
    }

    private void ReopenAt(string path, double seconds)
    {
        if (reopening || stopping || disposed) return;
        reopening = true;

        Task.Run(() =>
        {
            try
            {
                ReopenMediaSync(path, seconds, "reopened finished file");
            }
            finally
            {
                reopening = false;
            }
        });
    }

    private void RecoverFromWriteHead(string path, double resumeSeconds)
    {
        if (recoveringWriteHead || reopening || stopping || disposed) return;
        recoveringWriteHead = true;

        Task.Run(async () =>
        {
            try
            {
                var startSize = SafeFileLength(path);
                log($"vlc: hit download write head at {resumeSeconds:F1}s ({startSize / (1024 * 1024)} MB on disk) — waiting for more data instead of advancing");

                var waitClock = Stopwatch.StartNew();
                while (!stopping && !disposed && waitClock.Elapsed < TimeSpan.FromSeconds(90))
                {
                    if (!System.IO.File.Exists(path + ".incomplete")
                        || SafeFileLength(path) >= startSize + 2L * 1024 * 1024)
                    {
                        ReopenMediaSync(path, resumeSeconds, "resumed after download caught up");
                        return;
                    }

                    await Task.Delay(250).ConfigureAwait(false);
                }

                if (!stopping && !disposed)
                {
                    log("vlc: download did not advance past write head after 90s");
                    error ??= "Download stalled before playback finished";
                }
            }
            catch (Exception ex)
            {
                log($"vlc: write-head recovery failed: {ex.Message}");
            }
            finally
            {
                recoveringWriteHead = false;
            }
        });
    }

    private void ReopenMediaSync(string path, double seconds, string reason)
    {
        try
        {
            LibVLC? instance;
            lock (SharedLock) instance = shared;
            if (instance is null || stopping || disposed) return;

            var next = new Media(instance, path, FromType.FromPath);
            next.AddOption(":file-caching=3000");
            next.AddOption(":avcodec-hw=none");
            next.AddOption(":no-input-fast-seek");
            if (audioOnly)
                next.AddOption(":no-video");
            if (seconds > 0.001)
                next.AddOption(":start-time="
                    + seconds.ToString("0.000", CultureInfo.InvariantCulture));

            lock (mediaLock)
            {
                var p = player;
                if (stopping || disposed || p is null)
                {
                    try { next.Dispose(); } catch { }
                    return;
                }

                var old = media;
                try { p.Stop(); } catch { }
                p.Media = next;
                media = next;
                openedComplete = !System.IO.File.Exists(path + ".incomplete");
                appliedVolume = -1;
                appliedMute = -1;
                audioOutputSynced = false;
                audioSyncAttempts = 0;
                needEqReapply = true;
                try
                {
                    p.Mute = !isWatched;
                    appliedMute = isWatched ? 0 : 1;
                    if (eqInstalled && eq is not null)
                        p.SetEqualizer(eq);
                }
                catch { }
                p.Play();
                try { old?.Dispose(); } catch { }
            }

            log($"vlc: {reason} at {seconds:F1}s");
        }
        catch (Exception ex)
        {
            log($"vlc: reopen failed: {ex.Message}");
        }
    }

    private static long SafeFileLength(string path)
    {
        try { return new System.IO.FileInfo(path).Length; }
        catch { return 0; }
    }

    private const float MuffleMaxCutDb = 20f;

    private const float MuffleCornerHz = 600f;

    private const float MuffleFullHz = 3000f;

    private const float DullMaxCutDb = 6f;

    private const float DullFromHz = 2000f;

    private const float AmpEpsilonDb = 0.25f;

    private const int BaselineVolume = 100;

    private const float MuteGain = 1e-3f;

    private const float EqualizerUnityPreampDb = 12.041f;

    private const float PreampFloorDb = -20f - EqualizerUnityPreampDb;

    public void AimSpatial(float gain, float muffle, float dull, float userGain)
    {
        if (!spatialAimed)
        {
            spatialAimed = true;
            aimGain = gain;
            aimMuffle = muffle;
            aimDull = dull;
            aimUserGain = userGain;
            return;
        }

        if (gain > aimGain) aimGain = gain;
        if (muffle < aimMuffle) aimMuffle = muffle;
        if (dull < aimDull) aimDull = dull;

        if (userGain > aimUserGain) aimUserGain = userGain;
    }

    public void SetLoudnessTrimDb(float db)
        => loudnessTrimDb = float.IsFinite(db) ? Math.Clamp(db, -20f, 12f) : 0f;

    public void TickSpatial()
    {
        if (stopping || spatialSilenced) return;
        var p = player;
        if (p is null) return;

        var now = Stopwatch.GetTimestamp();
        var dt = lastSpatialTicks == 0
            ? 1f / 60f
            : (float)((now - lastSpatialTicks) / (double)Stopwatch.Frequency);
        lastSpatialTicks = now;

        if (dt > 0.25f) dt = 0.25f;

        var step = dt / SpatialRampSeconds;

        var spatialAimedThisTick = spatialAimed;
        var targetGain = spatialAimedThisTick ? aimGain : 0f;
        var targetMuffle = spatialAimedThisTick ? aimMuffle : spatialMuffle;
        var targetDull = spatialAimedThisTick ? aimDull : spatialDull;
        spatialAimed = false;

        spatialTicks++;

        if (!spatialPrimed && !spatialAimedThisTick)
        {
            var waitedMs = (now - audioStartedAt) * 1000.0 / Stopwatch.Frequency;
            if (waitedMs < UnaimedGraceMs) return;

            spatialPrimed = true;
        }

        if (!spatialPrimed && spatialAimedThisTick)
        {
            spatialPrimed = true;
            spatialGain = targetGain;
            spatialMuffle = targetMuffle;
            spatialDull = targetDull;
            appliedTrimDb = loudnessTrimDb;
        }
        else
        {
            spatialGain = Approach(spatialGain, targetGain, step);
            spatialMuffle = Approach(spatialMuffle, targetMuffle, step);
            spatialDull = Approach(spatialDull, targetDull, step);

            appliedTrimDb = !EverPlayed
                ? loudnessTrimDb
                : Approach(appliedTrimDb, loudnessTrimDb, step * 20f);
        }

        try
        {

            var (volume, preampDb, extraBoostDb) = ComputeAudioMix(
                spatialGain, (focusMuted || VolumeControl.FocusMuted) ? 0f : aimUserGain, appliedTrimDb, eqInstalled);

            var baseline = volume;

            var isPlaying = p.State == VLCState.Playing;
            if (!audioOutputSynced && isWatched && isPlaying)
            {
                var liveVol = p.Volume;
                var wasMuted = p.Mute;
                if (wasMuted || appliedMute != 0)
                {
                    p.Mute = false;
                    appliedMute = 0;
                }
                if (appliedVolume != volume || liveVol != volume)
                {
                    appliedVolume = volume;
                    p.Volume = volume;
                    volumeWrites++;
                }
                if (needEqReapply && eqInstalled && eq is not null)
                {
                    needEqReapply = false;
                    appliedPreampDb = float.NaN;
                    if (appliedAmps is not null)
                        Array.Fill(appliedAmps, float.NaN);
                }
                ApplyEqualizer(p, preampDb, extraBoostDb, spatialMuffle, spatialDull);

                if (liveVol >= 0)
                {
                    var afterVol = p.Volume;
                    var afterMuted = p.Mute;
                    if ((afterVol == volume && !afterMuted) || ++audioSyncAttempts >= 60)
                    {
                        audioOutputSynced = true;
                        audioSyncAttempts = 0;
                        if (wasMuted || (liveVol >= 0 && liveVol != volume))
                            log($"vlc: synced live audio output (vol {liveVol}->{afterVol}, muted {wasMuted}->{afterMuted})");
                    }
                }
            }
            else
            {
                if (volume != appliedVolume)
                {
                    appliedVolume = volume;
                    p.Volume = volume;
                    volumeWrites++;
                }
                ApplyEqualizer(p, preampDb, extraBoostDb, spatialMuffle, spatialDull);
            }

            if (traceTaken < TraceSamples)
            {
                var at = Stopwatch.GetTimestamp();
                if (traceDueAt == 0 || at >= traceDueAt)
                {
                    traceDueAt = at + (long)(TraceIntervalMs * Stopwatch.Frequency / 1000.0);
                    traceTaken++;
                    var sinceMs = (at - audioStartedAt) * 1000.0 / Stopwatch.Frequency;
                    var traceDb = spatialGain <= 1e-5f ? -120f : 20f * MathF.Log10(spatialGain);
                    log($"vlc trace +{sinceMs:0} ms: gain {spatialGain:0.0000} ({traceDb:0.00} dB)"
                        + $", muffle {spatialMuffle:0.000}, preamp {appliedPreampDb:0.00} dB abs"
                        + $" ({appliedPreampDb - EqualizerUnityPreampDb:0.00} rel), +boost {extraBoostDb:0.00} dB"
                        + $", Volume {appliedVolume}, baseline {baseline}"
                        + $", trim {appliedTrimDb:0.00}/{loudnessTrimDb:0.00} dB"
                        + $", eq {(eqInstalled ? "in" : "OUT")}, primed {spatialPrimed}");
                }
            }

            if (!rampArrivalLogged && spatialGain >= targetGain - 0.001f && targetGain > 0.05f)
            {
                rampArrivalLogged = true;
                var ms = (Stopwatch.GetTimestamp() - audioStartedAt) * 1000.0 / Stopwatch.Frequency;
                log($"vlc: audio reached its target gain {spatialGain:0.000} at +{ms:0} ms after Play()"
                    + $"; eq {(eqInstalled ? "in-chain from Start" : "UNAVAILABLE")}"
                    + $", {volumeWrites} volume writes, {spatialTicks} ticks");
            }
        }
        catch
        {

        }
    }

    private static (int Volume, float PreampDb, float ExtraBoostDb) ComputeAudioMix(
        float roomGain, float userGain, float trimDb, bool hasEq)
    {
        var roomDb = roomGain <= 1e-5f ? -120f : 20f * MathF.Log10(roomGain);
        var userDb = userGain <= MuteGain ? -120f : 20f * MathF.Log10(userGain);
        var totalDb = roomDb + userDb + trimDb;

        if (userGain <= MuteGain || roomGain <= 1e-5f || totalDb <= -60f)
            return (0, EqualizerUnityPreampDb, 0f);

        if (totalDb <= 0f)
        {
            var vol = Math.Clamp(
                (int)MathF.Round(BaselineVolume * MathF.Pow(10f, totalDb / 60f)),
                0, BaselineVolume);
            return (vol, EqualizerUnityPreampDb, 0f);
        }

        var preampDb = hasEq
            ? Math.Clamp(EqualizerUnityPreampDb + totalDb, EqualizerUnityPreampDb, 20f)
            : EqualizerUnityPreampDb;
        var carriedBoost = hasEq ? preampDb - EqualizerUnityPreampDb : 0f;
        var extraBoostDb = hasEq ? Math.Clamp(totalDb - carriedBoost, 0f, 18f) : 0f;
        return (BaselineVolume, preampDb, extraBoostDb);
    }

    private static float Approach(float current, float target, float maxStep)
    {
        var delta = target - current;
        if (MathF.Abs(delta) <= maxStep) return target;
        return current + MathF.Sign(delta) * maxStep;
    }

    private void InstallEqualizer(MediaPlayer p)
    {
        try
        {
            eq ??= new Equalizer();
            var count = (int)eq.BandCount;
            bandHz = new float[count];
            appliedAmps = new float[count];
            for (var i = 0; i < count; i++)
            {
                bandHz[i] = eq.BandFrequency((uint)i);
                eq.SetAmp(0f, (uint)i);
            }

            eq.SetPreamp(EqualizerUnityPreampDb);
            appliedPreampDb = EqualizerUnityPreampDb;

            eqInstalled = p.SetEqualizer(eq);
            log($"vlc: equaliser installed before play: {eqInstalled} ({count} bands)");
        }
        catch (Exception ex)
        {

            eqInstalled = false;
            log("vlc: equaliser unavailable, so distance uses volume only: " + ex.Message);
        }
    }

    private void ApplyEqualizer(MediaPlayer p, float preampDb, float extraBoostDb, float muffle, float dull)
    {
        if (!eqInstalled || eq is null || bandHz is null || appliedAmps is null) return;

        var changed = false;

        if (MathF.Abs(preampDb - appliedPreampDb) >= AmpEpsilonDb)
        {
            appliedPreampDb = preampDb;
            eq.SetPreamp(preampDb);
            changed = true;
        }

        for (var i = 0; i < bandHz.Length; i++)
        {
            var want = Math.Clamp(BandCutDb(bandHz[i], muffle, dull) + extraBoostDb, -20f, 20f);
            if (MathF.Abs(want - appliedAmps[i]) < AmpEpsilonDb) continue;
            appliedAmps[i] = want;
            eq.SetAmp(want, (uint)i);
            changed = true;
        }

        if (changed) p.SetEqualizer(eq);
    }

    internal static float BandCutDb(float hz, float muffle, float dull)
    {
        var wall = Weight(hz, MuffleCornerHz, MuffleFullHz) * muffle * MuffleMaxCutDb;
        var air = Weight(hz, DullFromHz, 16000f) * dull * DullMaxCutDb;
        return -MathF.Min(wall + air, 20f);
    }

    private static float Weight(float hz, float from, float to)
    {
        if (hz <= from) return 0f;
        if (hz >= to) return 1f;
        return MathF.Log2(hz / from) / MathF.Log2(to / from);
    }

    public string DescribeSpatial()
    {
        var db = spatialGain <= 0.0001f ? "-inf" : (20f * MathF.Log10(spatialGain)).ToString("0.0", CultureInfo.InvariantCulture);

        var pre = float.IsNaN(appliedPreampDb)
            ? "--"
            : (appliedPreampDb - EqualizerUnityPreampDb).ToString("0.0", CultureInfo.InvariantCulture);
        var muted = player?.Mute == true;
        var liveVol = player?.Volume ?? -1;

        return $"gain {spatialGain:0.000} ({db} dB) = preamp {pre} dB + vol {appliedVolume}"
             + (liveVol != appliedVolume ? $" (vlc {liveVol})" : string.Empty)
             + $"; local {VolumeControl.Percent}%"
             + $"; muffle {spatialMuffle:0.00} dull {spatialDull:0.00}"
             + $" eq {(eqInstalled ? "in-chain" : "pending")}{(muted ? " MUTED" : string.Empty)}";
    }

    public void StopAudio()
    {

        spatialSilenced = true;

        try
        {
            if (player is { } p)
            {
                p.Mute = true;
            }
        }
        catch { }
    }

    public string Describe()
    {
        var state = error is not null ? "failed" : endReached ? "finished"
            : Running ? "playing" : "stopped";

        var position = $"at {PresentedSeconds.ToString("F1", CultureInfo.InvariantCulture)}s of "
                     + $"content in {Elapsed.TotalSeconds.ToString("F0", CultureInfo.InvariantCulture)}s "
                     + "elapsed";

        if (audioOnly) return $"music {state}, {position}"
                            + (error is not null ? $" — {error}" : string.Empty);

        return $"{Width}x{Height} {state}, {FramesShown} frames shown, {position}"
               + (error is not null ? $" — {error}" : string.Empty);
    }

    public void Dispose()
    {

        StopAudio();

        stopping = true;

        var p = player;
        player = null;

        if (p is not null)
        {
            try
            {

                p.Stop();
            }
            catch { }

            try { p.Dispose(); } catch { }
        }

        lock (mediaLock)
        {
            try { media?.Dispose(); } catch { }
            media = null;
        }

        var proxy = streamProxy;
        streamProxy = null;
        try { proxy?.Dispose(); } catch { }

        try { eq?.Dispose(); } catch { }
        eq = null;

        lock (swap)
        {
            disposed = true;

            srv?.Dispose();
            srv = null;
            texture?.Dispose();
            texture = null;
            texWidth = texHeight = 0;

            FreeBuffersLocked();
        }

    }

    private void FreeBuffersLocked()
    {
        if (decodeBuffer != 0) { Marshal.FreeHGlobal(decodeBuffer); decodeBuffer = 0; }
        if (readyBuffer != 0) { Marshal.FreeHGlobal(readyBuffer); readyBuffer = 0; }
        bufferBytes = 0;
        readyWidth = 0;
        readyHeight = 0;
    }

    private static unsafe void Zero(nint buffer, int bytes)
        => new Span<byte>((void*)buffer, bytes).Clear();
}
