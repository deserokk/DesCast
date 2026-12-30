using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;

namespace DesCast;

internal static class ImageDecode
{

    public const int DefaultMaxEdge = 1536;

    public const float GlowPadFraction = 0.22f;

    public static byte[]? TryBuildGlowMap(byte[] imageBytes, out int width, out int height)
    {
        width = height = 0;
        if (imageBytes.Length == 0) return null;

        try
        {
            using var ms = new MemoryStream(imageBytes, writable: false);
            using var image = Image.FromStream(ms, useEmbeddedColorManagement: false, validateImageData: false);

            var srcW = image.Width;
            var srcH = image.Height;
            var longest = Math.Max(srcW, srcH);
            if (srcW <= 0 || srcH <= 0 || longest <= 0) return null;

            var scale = longest > 224 ? 224f / longest : 1f;
            var innerW = Math.Max(1, (int)MathF.Round(srcW * scale));
            var innerH = Math.Max(1, (int)MathF.Round(srcH * scale));
            var padX = Math.Max(6, (int)MathF.Round(innerW * GlowPadFraction));
            var padY = Math.Max(6, (int)MathF.Round(innerH * GlowPadFraction));

            width = innerW + 2 * padX;
            height = innerH + 2 * padY;

            byte[] bgra;
            using (var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.Clear(Color.Transparent);
                    g.DrawImage(image, new Rectangle(padX, padY, innerW, innerH));
                }

                bgra = ToBgra(bmp, width, height);
            }

            var count = width * height;
            var srcR = new float[count];
            var srcG = new float[count];
            var srcB = new float[count];

            for (var p = 0; p < count; p++)
            {
                var idx = p * 4;
                var a = bgra[idx + 3] / 255f;
                if (a <= 0.002f) continue;

                var b = bgra[idx] / 255f;
                var g = bgra[idx + 1] / 255f;
                var r = bgra[idx + 2] / 255f;
                var mx = MathF.Max(r, MathF.Max(g, b));
                var wEmit = a * MathF.Pow(mx, 0.75f);
                srcR[p] = r * wEmit;
                srcG[p] = g * wEmit;
                srcB[p] = b * wEmit;
            }

            var innerMax = Math.Max(innerW, innerH);
            var sigmaInner = MathF.Max(1.6f, innerMax * 0.018f);
            var sigmaOuter = MathF.Max(4.5f, innerMax * 0.072f);

            GaussianBlur(srcR, srcG, srcB, width, height, sigmaInner, out var inR, out var inG, out var inB);
            GaussianBlur(srcR, srcG, srcB, width, height, sigmaOuter, out var outR, out var outG, out var outB);

            var outBgra = new byte[count * 4];
            for (var p = 0; p < count; p++)
            {
                var rr = inR[p] * 2.2f + outR[p] * 3.4f;
                var gg = inG[p] * 2.2f + outG[p] * 3.4f;
                var bb = inB[p] * 2.2f + outB[p] * 3.4f;
                var rawPeak = MathF.Max(rr, MathF.Max(gg, bb));
                var mapped = rawPeak > 0f ? Math.Clamp(rawPeak / (1f + 0.65f * rawPeak), 0f, 1f) : 0f;
                var scaleCol = rawPeak > 1e-6f ? mapped / rawPeak : 0f;
                var gr = Math.Clamp(rr * scaleCol, 0f, 1f);
                var gg2 = Math.Clamp(gg * scaleCol, 0f, 1f);
                var gb = Math.Clamp(bb * scaleCol, 0f, 1f);
                var idx = p * 4;
                outBgra[idx] = (byte)MathF.Round(gb * 255f);
                outBgra[idx + 1] = (byte)MathF.Round(gg2 * 255f);
                outBgra[idx + 2] = (byte)MathF.Round(gr * 255f);
                outBgra[idx + 3] = (byte)MathF.Round(mapped * 255f);
            }

            return outBgra;
        }
        catch
        {
            width = height = 0;
            return null;
        }
    }

    private static void GaussianBlur(
        float[] sr, float[] sg, float[] sb, int w, int h, float sigma,
        out float[] dr, out float[] dg, out float[] db)
    {
        var radius = Math.Clamp((int)MathF.Ceiling(sigma * 2.6f), 1, 48);
        var kLen = radius * 2 + 1;
        var kernel = new float[kLen];
        var invTwoSig2 = 1f / (2f * sigma * sigma);
        var kSum = 0f;
        for (var i = -radius; i <= radius; i++)
        {
            var val = MathF.Exp(-(i * i) * invTwoSig2);
            kernel[i + radius] = val;
            kSum += val;
        }
        for (var i = 0; i < kLen; i++) kernel[i] /= kSum;

        var count = w * h;
        var tr = new float[count];
        var tg = new float[count];
        var tb = new float[count];

        for (var y = 0; y < h; y++)
        {
            var row = y * w;
            for (var x = 0; x < w; x++)
            {
                var ar = 0f;
                var ag = 0f;
                var ab = 0f;
                for (var k = -radius; k <= radius; k++)
                {
                    var sx = x + k;
                    if ((uint)sx >= (uint)w) continue;
                    var kw = kernel[k + radius];
                    var sIdx = row + sx;
                    ar += sr[sIdx] * kw;
                    ag += sg[sIdx] * kw;
                    ab += sb[sIdx] * kw;
                }
                var dIdx = row + x;
                tr[dIdx] = ar;
                tg[dIdx] = ag;
                tb[dIdx] = ab;
            }
        }

        dr = new float[count];
        dg = new float[count];
        db = new float[count];

        for (var y = 0; y < h; y++)
        {
            var row = y * w;
            for (var x = 0; x < w; x++)
            {
                var ar = 0f;
                var ag = 0f;
                var ab = 0f;
                for (var k = -radius; k <= radius; k++)
                {
                    var sy = y + k;
                    if ((uint)sy >= (uint)h) continue;
                    var kw = kernel[k + radius];
                    var sIdx = sy * w + x;
                    ar += tr[sIdx] * kw;
                    ag += tg[sIdx] * kw;
                    ab += tb[sIdx] * kw;
                }
                var dIdx = row + x;
                dr[dIdx] = ar;
                dg[dIdx] = ag;
                db[dIdx] = ab;
            }
        }
    }

    public static byte[]? TryDownscale(byte[] bytes, int maxEdge, out int width, out int height,
                                       out int sourceWidth, out int sourceHeight)
    {
        width = height = sourceWidth = sourceHeight = 0;
        if (maxEdge <= 0) return null;

        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            using var image = Image.FromStream(ms, useEmbeddedColorManagement: false, validateImageData: false);

            sourceWidth = image.Width;
            sourceHeight = image.Height;

            var longest = Math.Max(sourceWidth, sourceHeight);
            if (longest <= maxEdge || longest == 0) return null;

            var scale = maxEdge / (float)longest;
            width = Math.Max(1, (int)MathF.Round(sourceWidth * scale));
            height = Math.Max(1, (int)MathF.Round(sourceHeight * scale));

            using var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            using var g = Graphics.FromImage(bmp);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.CompositingMode = CompositingMode.SourceCopy;
            g.Clear(Color.Transparent);
            g.DrawImage(image, new Rectangle(0, 0, width, height));

            return ToBgra(bmp, width, height);
        }
        catch
        {

            width = height = 0;
            return null;
        }
    }

    public static byte[] ToBgra(Bitmap bmp, int w, int h)
    {
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var buffer = new byte[w * h * 4];

            for (var y = 0; y < h; y++)
                Marshal.Copy(data.Scan0 + (y * data.Stride), buffer, y * w * 4, w * 4);

            return buffer;
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    public static IDalamudTextureWrap Upload(byte[] bgra, int w, int h, string name)
        => Plugin.Textures.CreateFromRaw(RawImageSpecification.Bgra32(w, h), bgra, name);

    public static IDalamudTextureWrap Upload(Bitmap bmp, int w, int h, string name)
        => Upload(ToBgra(bmp, w, h), w, h, name);

    public static Vector3 SampleBgraAmbientRgb(byte[] bgra, int width, int height)
    {
        if (width <= 0 || height <= 0 || bgra.Length < width * height * 4)
            return new Vector3(0.85f, 0.90f, 0.96f);

        var x0 = Math.Clamp((int)(width * 0.15f), 0, width - 1);
        var x1 = Math.Clamp((int)(width * 0.85f), x0 + 1, width);
        var y0 = Math.Clamp((int)(height * 0.15f), 0, height - 1);
        var y1 = Math.Clamp((int)(height * 0.85f), y0 + 1, height);

        var stepX = Math.Max(1, (x1 - x0) / 16);
        var stepY = Math.Max(1, (y1 - y0) / 16);

        double sumR = 0, sumG = 0, sumB = 0;
        var count = 0;
        for (var y = y0; y < y1; y += stepY)
        {
            var rowBase = y * width * 4;
            for (var x = x0; x < x1; x += stepX)
            {
                var idx = rowBase + x * 4;
                var a = bgra[idx + 3];
                if (a < 16) continue;
                sumB += bgra[idx] / 255.0;
                sumG += bgra[idx + 1] / 255.0;
                sumR += bgra[idx + 2] / 255.0;
                count++;
            }
        }

        if (count == 0) return new Vector3(0.85f, 0.90f, 0.96f);
        return new Vector3((float)(sumR / count), (float)(sumG / count), (float)(sumB / count));
    }

    public static Vector3? TrySampleAmbientRgb(byte[] bytes)
    {
        if (bytes.Length == 0) return null;
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            using var image = Image.FromStream(ms, useEmbeddedColorManagement: false, validateImageData: false);
            var w = image.Width;
            var h = image.Height;
            if (w <= 0 || h <= 0) return null;

            var sx = (int)(w * 0.15f);
            var sy = (int)(h * 0.15f);
            var sw = Math.Max(1, (int)(w * 0.70f));
            var sh = Math.Max(1, (int)(h * 0.70f));

            const int grid = 16;
            using var bmp = new Bitmap(grid, grid, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.InterpolationMode = InterpolationMode.Bilinear;
                g.CompositingMode = CompositingMode.SourceCopy;
                g.Clear(Color.Transparent);
                g.DrawImage(image, new Rectangle(0, 0, grid, grid), new Rectangle(sx, sy, sw, sh), GraphicsUnit.Pixel);
            }

            var bgra = ToBgra(bmp, grid, grid);
            return SampleBgraAmbientRgb(bgra, grid, grid);
        }
        catch
        {
            return null;
        }
    }

    public static Vector4 SampleBgraOpaqueBounds(byte[] bgra, int w, int h)
    {
        if (w <= 0 || h <= 0 || bgra.Length < w * h * 4)
            return new Vector4(0f, 0f, 1f, 1f);

        int minX = w, maxX = -1, minY = h, maxY = -1;
        for (var y = 0; y < h; y++)
        {
            var rowOff = y * w * 4;
            for (var x = 0; x < w; x++)
            {
                if (bgra[rowOff + x * 4 + 3] < 205) continue;
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
            }
        }

        if (maxX < minX || maxY < minY)
            return new Vector4(0f, 0f, 1f, 1f);

        var minU = Math.Clamp((float)minX / w, 0f, 1f);
        var minV = Math.Clamp((float)minY / h, 0f, 1f);
        var maxU = Math.Clamp((float)(maxX + 1) / w, 0f, 1f);
        var maxV = Math.Clamp((float)(maxY + 1) / h, 0f, 1f);
        if (maxU - minU < 0.02f || maxV - minV < 0.02f)
            return new Vector4(0f, 0f, 1f, 1f);

        return new Vector4(minU, minV, maxU, maxV);
    }

    public static Vector4 TrySampleOpaqueBounds(byte[] bytes)
    {
        if (bytes.Length == 0) return new Vector4(0f, 0f, 1f, 1f);
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            using var image = Image.FromStream(ms, useEmbeddedColorManagement: false, validateImageData: false);
            if (image.Width <= 0 || image.Height <= 0) return new Vector4(0f, 0f, 1f, 1f);

            const int grid = 96;
            using var bmp = new Bitmap(grid, grid, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.InterpolationMode = InterpolationMode.Bilinear;
                g.CompositingMode = CompositingMode.SourceCopy;
                g.Clear(Color.Transparent);
                g.DrawImage(image, new Rectangle(0, 0, grid, grid), new Rectangle(0, 0, image.Width, image.Height), GraphicsUnit.Pixel);
            }

            var bgra = ToBgra(bmp, grid, grid);
            return SampleBgraOpaqueBounds(bgra, grid, grid);
        }
        catch
        {
            return new Vector4(0f, 0f, 1f, 1f);
        }
    }
}
