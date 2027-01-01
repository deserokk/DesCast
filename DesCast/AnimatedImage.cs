using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using SkiaSharp;

namespace DesCast;

internal sealed class AnimatedImage : IDisposable
{

    public IDalamudTextureWrap[] Frames { get; private set; } = Array.Empty<IDalamudTextureWrap>();

    private int[] endMs = Array.Empty<int>();

    public int TotalMs { get; private set; }
    public float Aspect { get; private set; }

    public long Bytes { get; private set; }

    public string? Compromise { get; private set; }

    public const long DefaultBudgetBytes = 48L * 1024 * 1024;

    private const int MaxFrames = 300;

    private const int MinEdge = 320;

    private const int MinFrameMs = 50;

    private const float MinScale = 0.35f;

    public static bool IsGif(byte[] b)
        => b.Length >= 6 && b[0] == 'G' && b[1] == 'I' && b[2] == 'F' && b[3] == '8'
           && (b[4] == '7' || b[4] == '9') && b[5] == 'a';

    public static bool IsAnimatedCandidate(byte[] b)
        => IsGif(b) || ImageDecode.IsWebP(b);

    public static AnimatedImage? Decode(byte[] bytes, string name, long budgetBytes, int maxEdge)
    {
        if (ImageDecode.IsWebP(bytes))
            return DecodeWebP(bytes, name, budgetBytes, maxEdge);

        if (!IsGif(bytes)) return null;

        using var ms = new MemoryStream(bytes, writable: false);
        using var image = Image.FromStream(ms, useEmbeddedColorManagement: false, validateImageData: false);

        var dim = FrameDimension.Time;
        var count = image.GetFrameCount(dim);
        if (count <= 1) return null;

        var delays = ReadDelays(image, count);

        var (w0, h0) = (image.Width, image.Height);

        var scale = 1f;
        var longest = Math.Max(w0, h0);
        var gifEdge = maxEdge > 0 ? Math.Max(maxEdge / 2, MinEdge) : 0;
        if (gifEdge > 0 && longest > gifEdge) scale = gifEdge / (float)longest;

        var capped = scale;
        while (scale > MinScale * capped && FrameCost(w0, h0, scale) * count > budgetBytes)
            scale -= 0.05f * capped;

        var w = Math.Max(1, (int)(w0 * scale));
        var h = Math.Max(1, (int)(h0 * scale));
        var perFrame = (long)w * h * 4;

        var merged = MergeToFrameRate(delays);

        var affordable = (int)Math.Max(2, budgetBytes / perFrame);
        var keep = Math.Min(merged.Count, Math.Min(affordable, MaxFrames));

        var result = new AnimatedImage { Aspect = h0 > 0 ? (float)w0 / h0 : 0f };

        var frames = new List<IDalamudTextureWrap>(keep);
        var ends = new List<int>(keep);
        var elapsed = 0;

        try
        {
            using var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            using var g = Graphics.FromImage(bmp);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            g.CompositingMode = CompositingMode.SourceCopy;

            for (var k = 0; k < keep; k++)
            {

                var from = (int)((long)k * merged.Count / keep);
                var to = (int)((long)(k + 1) * merged.Count / keep);
                if (to <= from) to = from + 1;

                var span = 0;
                for (var s = from; s < to && s < merged.Count; s++) span += merged[s].Ms;

                image.SelectActiveFrame(dim, merged[from].Index);
                g.Clear(Color.Transparent);
                g.DrawImage(image, new Rectangle(0, 0, w, h));

                frames.Add(ImageDecode.Upload(bmp, w, h, $"DesCast gif {name} #{k}"));
                if (k > 0) System.Threading.Thread.Sleep(8);

                elapsed += Math.Max(span, 10);
                ends.Add(elapsed);
            }
        }
        catch
        {
            foreach (var f in frames) f.Dispose();
            throw;
        }

        result.Frames = frames.ToArray();
        result.endMs = ends.ToArray();
        result.TotalMs = Math.Max(elapsed, 1);
        result.Bytes = perFrame * frames.Count;

        var squeezed = scale < capped * 0.999f;

        result.Compromise = (squeezed, keep < merged.Count) switch
        {
            (true, true) => $"Shrunk to {scale / capped:P0} and reduced to {keep} of {merged.Count} frames to fit the memory budget.",
            (true, false) => $"Shrunk to {scale / capped:P0} to fit the memory budget.",
            (false, true) => $"Reduced to {keep} of {merged.Count} frames to fit the memory budget.",
            _ => null,
        };

        return result;
    }

    private static AnimatedImage? DecodeWebP(byte[] bytes, string name, long budgetBytes, int maxEdge)
    {
        using var ms = new MemoryStream(bytes, writable: false);
        using var codec = SKCodec.Create(ms);
        if (codec is null) return null;

        var count = codec.FrameCount;
        if (count <= 1) return null;

        var frameInfos = codec.FrameInfo;
        var delays = new int[count];
        for (var i = 0; i < count; i++)
        {
            var d = frameInfos[i].Duration;
            delays[i] = d <= 10 ? 100 : d;
        }

        var (w0, h0) = (codec.Info.Width, codec.Info.Height);
        if (w0 <= 0 || h0 <= 0) return null;

        var scale = 1f;
        var longest = Math.Max(w0, h0);
        var gifEdge = maxEdge > 0 ? Math.Max(maxEdge / 2, MinEdge) : 0;
        if (gifEdge > 0 && longest > gifEdge) scale = gifEdge / (float)longest;

        var capped = scale;
        while (scale > MinScale * capped && FrameCost(w0, h0, scale) * count > budgetBytes)
            scale -= 0.05f * capped;

        var w = Math.Max(1, (int)(w0 * scale));
        var h = Math.Max(1, (int)(h0 * scale));
        var perFrame = (long)w * h * 4;

        var merged = MergeToFrameRate(delays);
        var affordable = (int)Math.Max(2, budgetBytes / perFrame);
        var keep = Math.Min(merged.Count, Math.Min(affordable, MaxFrames));

        var keptSourceIdx = new int[keep];
        var keptSpans = new int[keep];
        for (var k = 0; k < keep; k++)
        {
            var from = (int)((long)k * merged.Count / keep);
            var to = (int)((long)(k + 1) * merged.Count / keep);
            if (to <= from) to = from + 1;

            var span = 0;
            for (var s = from; s < to && s < merged.Count; s++) span += merged[s].Ms;

            keptSourceIdx[k] = merged[from].Index;
            keptSpans[k] = span;
        }

        var lastNeededBy = new int[count];
        Array.Fill(lastNeededBy, -1);
        for (var i = 0; i < count; i++)
        {
            var req = frameInfos[i].RequiredFrame;
            if (req >= 0 && req < i)
                lastNeededBy[req] = i;
        }

        var result = new AnimatedImage { Aspect = h0 > 0 ? (float)w0 / h0 : 0f };
        var frames = new List<IDalamudTextureWrap>(keep);
        var ends = new List<int>(keep);
        var elapsed = 0;
        var decoded = new SKBitmap?[count];
        var fullInfo = new SKImageInfo(w0, h0, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        var dstInfo = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        var sampling = new SKSamplingOptions(SKCubicResampler.CatmullRom);
        var copyScratch = new byte[h0 * w0 * 4];
        var nextKeep = 0;

        try
        {
            for (var i = 0; i < count && nextKeep < keep; i++)
            {
                var cur = new SKBitmap(fullInfo);
                var req = frameInfos[i].RequiredFrame;
                if (req >= 0 && req < i && decoded[req] is { } prior)
                {
                    var rowBytes = w0 * 4;
                    var srcPtr = prior.GetPixels();
                    var dstPtr = cur.GetPixels();
                    var srcStride = prior.RowBytes;
                    var dstStride = cur.RowBytes;
                    if (srcStride == rowBytes && dstStride == rowBytes)
                    {
                        Marshal.Copy(srcPtr, copyScratch, 0, copyScratch.Length);
                        Marshal.Copy(copyScratch, 0, dstPtr, copyScratch.Length);
                    }
                    else
                    {
                        for (var y = 0; y < h0; y++)
                        {
                            Marshal.Copy(srcPtr + (y * srcStride), copyScratch, 0, rowBytes);
                            Marshal.Copy(copyScratch, 0, dstPtr + (y * dstStride), rowBytes);
                        }
                    }

                    codec.GetPixels(fullInfo, cur.GetPixels(), new SKCodecOptions(i, req));
                }
                else
                {
                    cur.Erase(SKColors.Transparent);
                    codec.GetPixels(fullInfo, cur.GetPixels(), new SKCodecOptions(i));
                }

                while (nextKeep < keep && i == keptSourceIdx[nextKeep])
                {
                    byte[] bgra;
                    if (w != w0 || h != h0)
                    {
                        using var resized = cur.Resize(dstInfo, sampling);
                        bgra = ImageDecode.ToBgra(resized ?? cur);
                    }
                    else
                    {
                        bgra = ImageDecode.ToBgra(cur);
                    }

                    frames.Add(ImageDecode.Upload(bgra, w, h, $"DesCast webp {name} #{nextKeep}"));
                    if (nextKeep > 0) System.Threading.Thread.Sleep(8);

                    elapsed += Math.Max(keptSpans[nextKeep], 10);
                    ends.Add(elapsed);
                    nextKeep++;
                }

                if (lastNeededBy[i] > i)
                    decoded[i] = cur;
                else
                    cur.Dispose();

                for (var j = 0; j < i; j++)
                {
                    if (decoded[j] is not null && lastNeededBy[j] <= i)
                    {
                        decoded[j]!.Dispose();
                        decoded[j] = null;
                    }
                }
            }
        }
        catch
        {
            foreach (var f in frames) f.Dispose();
            throw;
        }
        finally
        {
            for (var i = 0; i < decoded.Length; i++)
            {
                decoded[i]?.Dispose();
                decoded[i] = null;
            }
        }

        result.Frames = frames.ToArray();
        result.endMs = ends.ToArray();
        result.TotalMs = Math.Max(elapsed, 1);
        result.Bytes = perFrame * frames.Count;

        var squeezed = scale < capped * 0.999f;
        result.Compromise = (squeezed, keep < merged.Count) switch
        {
            (true, true) => $"Shrunk to {scale / capped:P0} and reduced to {keep} of {merged.Count} frames to fit the memory budget.",
            (true, false) => $"Shrunk to {scale / capped:P0} to fit the memory budget.",
            (false, true) => $"Reduced to {keep} of {merged.Count} frames to fit the memory budget.",
            _ => null,
        };

        return result;
    }

    private readonly record struct Kept(int Index, int Ms);

    private static List<Kept> MergeToFrameRate(int[] delays)
    {
        var kept = new List<Kept>(delays.Length);

        var start = 0;
        var accumulated = 0;

        for (var i = 0; i < delays.Length; i++)
        {
            accumulated += delays[i];
            if (accumulated < MinFrameMs && i < delays.Length - 1) continue;

            kept.Add(new Kept(start, accumulated));
            start = i + 1;
            accumulated = 0;
        }

        if (kept.Count == 0) kept.Add(new Kept(0, 100));

        return kept;
    }

    private static long FrameCost(int w, int h, float scale)
        => (long)Math.Max(1, (int)(w * scale)) * Math.Max(1, (int)(h * scale)) * 4;

    private static int[] ReadDelays(Image image, int count)
    {
        var delays = new int[count];
        byte[]? raw = null;

        try
        {

            raw = image.GetPropertyItem(0x5100)?.Value;
        }
        catch
        {

        }

        for (var i = 0; i < count; i++)
        {
            var off = i * 4;
            var hundredths = raw != null && off + 4 <= raw.Length
                ? BitConverter.ToInt32(raw, off)
                : 10;

            if (hundredths <= 1) hundredths = 10;
            delays[i] = hundredths * 10;
        }

        return delays;
    }

    public int FrameAt(DateTimeOffset now)
    {
        if (Frames.Length <= 1 || TotalMs <= 0) return 0;

        var t = (int)(((now.ToUnixTimeMilliseconds() % TotalMs) + TotalMs) % TotalMs);

        for (var i = 0; i < endMs.Length; i++)
            if (t < endMs[i]) return i;

        return Frames.Length - 1;
    }

    public nint HandleAt(DateTimeOffset now)
        => Frames.Length == 0 ? 0 : (nint)Frames[FrameAt(now)].Handle.Handle;

    public void Dispose()
    {
        foreach (var f in Frames) f.Dispose();
        Frames = Array.Empty<IDalamudTextureWrap>();
        endMs = Array.Empty<int>();
        Bytes = 0;
    }
}
