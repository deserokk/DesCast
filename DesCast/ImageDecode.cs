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
}
