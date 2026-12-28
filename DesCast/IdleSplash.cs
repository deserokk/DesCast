using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Numerics;

namespace DesCast;

internal static class IdleSplash
{

    private const int LongEdge = 768;

    private static readonly Vector3 Charcoal = new(30f, 32f, 37f);

    private static readonly Vector3 Ink = new(188f, 198f, 210f);

    private const float VignetteDepth = 0.45f;

    internal static byte[] Render(float panelAspect, out int width, out int height)
    {
        (width, height) = PlateDimensions(panelAspect);
        var w = width;
        var h = height;

        var coverage = new float[w * h];

        var unit = MathF.Min(w, h);

        var glyphH = unit * 0.11f;
        var glyphW = glyphH * 1.38f;
        var capH = unit * 0.052f;
        var gap = unit * 0.065f;

        var stroke = MathF.Max(1.5f, unit * 0.008f);

        const string label = "NO SOURCE";
        var textW = MeasureText(label, capH);
        var maxTextW = w * 0.78f;
        var shrink = textW > maxTextW ? maxTextW / textW : 1f;

        glyphH *= shrink;
        glyphW *= shrink;
        capH *= shrink;
        gap *= shrink;
        textW *= shrink;
        stroke *= shrink;

        var blockH = glyphH + gap + capH;
        var top = (h - blockH) * 0.5f;

        DrawGlyph(coverage, w, h, (w - glyphW) * 0.5f, top, glyphW, glyphH, stroke);
        DrawText(coverage, w, h, label, (w - textW) * 0.5f, top + glyphH + gap, capH, stroke);

        return CompositeVignettePlate(coverage, w, h, Ink);
    }

    internal static byte[] RenderLoadingPlate(float panelAspect, string statusText, out int width, out int height)
    {
        (width, height) = PlateDimensions(panelAspect);
        var w = width;
        var h = height;

        using var ink = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(ink);
        g.Clear(Color.Transparent);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.AntiAlias;

        FontFamily family;
        try { family = new FontFamily("Segoe UI"); }
        catch { family = new FontFamily(GenericFontFamilies.SansSerif); }

        using (family)
        {
            var style = family.IsStyleAvailable(FontStyle.Bold) ? FontStyle.Bold : FontStyle.Regular;
            using var fmt = new StringFormat(StringFormat.GenericTypographic)
            {
                FormatFlags = StringFormatFlags.MeasureTrailingSpaces | StringFormatFlags.NoWrap,
                Trimming = StringTrimming.None,
            };

            var label = string.IsNullOrWhiteSpace(statusText) ? "LOADING" : statusText.Trim().ToUpperInvariant();
            var fontSize = MathF.Max(14f, MathF.Min(w, h) * 0.072f);

            using (var probeFont = new Font(family, fontSize, style, GraphicsUnit.Pixel))
            {
                var probe = g.MeasureString(label, probeFont, int.MaxValue, fmt);
                var maxTextW = w * 0.78f;
                if (probe.Width > maxTextW && probe.Width > 0.001f)
                    fontSize = MathF.Max(10f, fontSize * (maxTextW / probe.Width));
            }

            using var font = new Font(family, fontSize, style, GraphicsUnit.Pixel);
            var sz = g.MeasureString(label, font, int.MaxValue, fmt);
            var tx = (w - sz.Width) * 0.5f;
            var ty = h * 0.43f - sz.Height * 0.5f;
            g.DrawString(label, font, Brushes.White, tx, ty, fmt);
        }

        var bgra = ImageDecode.ToBgra(ink, w, h);
        var coverage = new float[w * h];
        for (var i = 0; i < coverage.Length; i++)
            coverage[i] = bgra[i * 4 + 3] / 255f;

        return CompositeVignettePlate(coverage, w, h, new Vector3(212f, 222f, 234f));
    }

    private static (int Width, int Height) PlateDimensions(float panelAspect)
    {
        var aspect = panelAspect > 0.01f && panelAspect < 100f ? panelAspect : 1f;
        return aspect >= 1f
            ? (LongEdge, Math.Max(32, (int)MathF.Round(LongEdge / aspect)))
            : (Math.Max(32, (int)MathF.Round(LongEdge * aspect)), LongEdge);
    }

    private static byte[] CompositeVignettePlate(float[] coverage, int w, int h, Vector3 inkColor)
    {
        var px = new byte[w * h * 4];
        var halfW = w * 0.5f;
        var halfH = h * 0.5f;

        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            var dx = (x + 0.5f - halfW) / halfW;
            var dy = (y + 0.5f - halfH) / halfH;

            var r = MathF.Min(1f, MathF.Sqrt(dx * dx + dy * dy) * 0.78f);
            var vignette = 1f - VignetteDepth * (r * r);

            var colour = Charcoal * vignette;

            var cov = Math.Clamp(coverage[y * w + x], 0f, 1f);
            if (cov > 0f) colour += (inkColor - colour) * cov;

            var i = (y * w + x) * 4;
            px[i] = (byte)Math.Clamp(colour.Z, 0f, 255f);
            px[i + 1] = (byte)Math.Clamp(colour.Y, 0f, 255f);
            px[i + 2] = (byte)Math.Clamp(colour.X, 0f, 255f);

            px[i + 3] = 255;
        }

        return px;
    }

    private static readonly Vector3[] DvdColors =
    {
        new(0.05f, 0.85f, 1.00f),
        new(1.00f, 0.22f, 0.72f),
        new(0.38f, 0.96f, 0.28f),
        new(1.00f, 0.78f, 0.12f),
        new(1.00f, 0.30f, 0.25f),
        new(0.70f, 0.42f, 1.00f),
        new(0.25f, 0.58f, 1.00f),
    };

    internal static byte[] RenderDvdLogo(out int width, out int height)
    {
        const int w = 256;
        const int h = 128;
        width = w;
        height = h;
        var cov = new float[w * h];

        const float y0 = 7f;
        const float gh = 64f;
        const float slant = 14f;
        const float stroke = 11.5f;

        void StrokeItalic(Vector2[] path, float x0, float gw)
        {
            var sheared = new Vector2[path.Length];
            for (var i = 0; i < path.Length; i++)
            {
                var p = path[i];
                sheared[i] = new Vector2(
                    (x0 + p.X * gw + (1f - p.Y) * slant) / w,
                    (y0 + p.Y * gh) / h);
            }
            StrokePath(cov, w, h, sheared, 0f, 0f, w, h, stroke);
        }

        var dOuter = Ellipse(0.46f, 0.50f, 0.44f, 0.45f, 90f, -90f, 18);
        var dStroke = new Vector2[dOuter.Length + 3];
        dStroke[0] = new Vector2(0.06f, 0.95f);
        dStroke[1] = new Vector2(0.06f, 0.05f);
        Array.Copy(dOuter, 0, dStroke, 2, dOuter.Length);
        dStroke[^1] = new Vector2(0.06f, 0.95f);

        StrokeItalic(dStroke, 10f, 64f);
        StrokeItalic(new[] { new Vector2(0.06f, 0.05f), new Vector2(0.48f, 0.95f), new Vector2(0.92f, 0.05f) }, 88f, 68f);
        StrokeItalic(dStroke, 166f, 64f);

        FillEllipseMask(cov, w, h, 128f, 104f, 122f, 19f, subtract: false);
        FillEllipseMask(cov, w, h, 128f, 104f, 26f, 6f, subtract: true);

        var px = new byte[w * h * 4];
        for (var i = 0; i < cov.Length; i++)
        {
            var a = (byte)MathF.Round(Math.Clamp(cov[i], 0f, 1f) * 255f);
            var o = i * 4;
            px[o] = 255;
            px[o + 1] = 255;
            px[o + 2] = 255;
            px[o + 3] = a;
        }
        return px;
    }

    internal static (Vector2 UvScale, Vector2 UvOffset, Vector3 Color) ComputeDvdBounce(
        DateTimeOffset now, float panelAspect)
    {
        const float logoAspect = 2.0f;
        var aspect = panelAspect > 0.05f && panelAspect < 50f ? panelAspect : 16f / 9f;

        var logoH = MathF.Min(0.22f, 0.65f * aspect / logoAspect);
        var logoW = logoH * logoAspect / aspect;
        var hw = logoW * 0.5f;
        var hh = logoH * 0.5f;

        var spanX = MathF.Max(0.001f, 1f - logoW);
        var spanY = MathF.Max(0.001f, 1f - logoH);

        const double speed = 0.20;
        var naturalRatio = (double)spanX * aspect / spanY;
        SnapBounceRatio(naturalRatio, out var p, out var q);

        var tyRate = speed / spanY;
        var txRate = tyRate * q / p;
        var cycleSec = p / tyRate;

        var t = now.ToUnixTimeMilliseconds() / 1000.0;
        var cycles = (long)Math.Floor(t / cycleSec);
        var localT = t - cycles * cycleSec;

        var txLocal = localT * txRate;
        var tyLocal = localT * tyRate;

        var bxLocal = Math.Min(q - 1L, Math.Max(0L, (long)Math.Floor(txLocal)));
        var byLocal = Math.Min(p - 1L, Math.Max(0L, (long)Math.Floor(tyLocal)));
        var bx = cycles * q + bxLocal;
        var by = cycles * p + byLocal;

        var fx = Math.Clamp((float)(txLocal - bxLocal), 0f, 1f);
        var fy = Math.Clamp((float)(tyLocal - byLocal), 0f, 1f);

        var cx = hw + spanX * ((bx & 1) == 0 ? fx : 1f - fx);
        var cy = hh + spanY * ((by & 1) == 0 ? fy : 1f - fy);

        var idx = (int)((bx + by) % DvdColors.Length);
        if (idx < 0) idx += DvdColors.Length;

        return (new Vector2(1f / logoW, 1f / logoH), new Vector2(cx - 0.5f, cy - 0.5f), DvdColors[idx]);
    }

    private static int Gcd(int a, int b)
    {
        while (b != 0)
        {
            var r = a % b;
            a = b;
            b = r;
        }
        return a;
    }

    private static void SnapBounceRatio(double naturalRatio, out int bestP, out int bestQ)
    {
        bestP = 19;
        bestQ = 11;
        var bestErr = double.PositiveInfinity;

        for (var p = 1; p <= 25; p++)
        for (var q = 1; q <= 25; q++)
        {
            var m = Math.Max(p, q);
            if (m < 15 || m > 25) continue;
            if (Gcd(p, q) != 1) continue;

            var err = Math.Abs((double)p / q - naturalRatio);
            if (err < bestErr)
            {
                bestErr = err;
                bestP = p;
                bestQ = q;
            }
        }
    }

    private static void FillEllipseMask(
        float[] cov, int w, int h, float cx, float cy, float rx, float ry, bool subtract)
    {
        var pad = Feather + 2f;
        var minX = Math.Max(0, (int)MathF.Floor(cx - rx - pad));
        var maxX = Math.Min(w - 1, (int)MathF.Ceiling(cx + rx + pad));
        var minY = Math.Max(0, (int)MathF.Floor(cy - ry - pad));
        var maxY = Math.Min(h - 1, (int)MathF.Ceiling(cy + ry + pad));

        for (var py = minY; py <= maxY; py++)
        for (var px = minX; px <= maxX; px++)
        {
            var nx = (px + 0.5f - cx) / rx;
            var ny = (py + 0.5f - cy) / ry;
            var d = MathF.Sqrt(nx * nx + ny * ny);
            var grad = MathF.Sqrt((nx / rx) * (nx / rx) + (ny / ry) * (ny / ry));
            var sd = grad < 1e-6f ? -MathF.Min(rx, ry) : d * (d - 1f) / grad;
            var alpha = Math.Clamp((Feather * 0.5f - sd) / Feather, 0f, 1f);
            if (alpha <= 0f) continue;

            var idx = py * w + px;
            cov[idx] = subtract ? MathF.Min(cov[idx], 1f - alpha) : MathF.Max(cov[idx], alpha);
        }
    }

    private static void DrawGlyph(
        float[] cov, int w, int h, float x, float y, float gw, float gh, float stroke)
    {
        var radius = MathF.Min(gw, gh) * 0.16f;
        StrokeRoundedRect(cov, w, h, x, y, gw, gh, radius, stroke);

        var side = MathF.Min(gw, gh) * 0.3f;
        FillRect(cov, w, h,
            x + (gw - side) * 0.5f, y + (gh - side) * 0.5f, side, side);
    }

    private const float LetterWidth = 0.68f;

    private const float Tracking = 0.42f;

    private const float WordSpace = 0.5f;

    private static float MeasureText(string text, float capH)
    {
        var total = 0f;
        for (var i = 0; i < text.Length; i++)
        {
            total += text[i] == ' ' ? WordSpace * capH : LetterWidth * capH;
            if (i < text.Length - 1) total += Tracking * capH;
        }

        return total;
    }

    private static void DrawText(
        float[] cov, int w, int h, string text, float x, float y, float capH, float stroke)
    {
        foreach (var ch in text)
        {
            if (ch == ' ')
            {
                x += (WordSpace + Tracking) * capH;
                continue;
            }

            var lw = LetterWidth * capH;
            foreach (var path in Letter(ch))
                StrokePath(cov, w, h, path, x, y, lw, capH, stroke);

            x += (LetterWidth + Tracking) * capH;
        }
    }

    private static IEnumerable<Vector2[]> Letter(char ch)
    {
        switch (char.ToUpperInvariant(ch))
        {
            case 'N':
                yield return new[] { new Vector2(0f, 1f), new Vector2(0f, 0f) };
                yield return new[] { new Vector2(0f, 0f), new Vector2(1f, 1f) };
                yield return new[] { new Vector2(1f, 1f), new Vector2(1f, 0f) };
                break;

            case 'O':
                yield return Ellipse(0.5f, 0.5f, 0.5f, 0.5f, 0f, 360f, 32);
                break;

            case 'S':

                yield return Ellipse(0.5f, 0.26f, 0.5f, 0.26f, -25f, 270f, 24);
                yield return Ellipse(0.5f, 0.74f, 0.5f, 0.26f, 90f, -155f, 24);
                break;

            case 'U':
                yield return new[] { new Vector2(0f, 0f), new Vector2(0f, 0.58f) };
                yield return Ellipse(0.5f, 0.58f, 0.5f, 0.42f, 180f, 360f, 18);
                yield return new[] { new Vector2(1f, 0.58f), new Vector2(1f, 0f) };
                break;

            case 'R':
                yield return new[] { new Vector2(0f, 0f), new Vector2(0f, 1f) };
                yield return new[] { new Vector2(0f, 0f), new Vector2(0.48f, 0f) };
                yield return Ellipse(0.48f, 0.26f, 0.5f, 0.26f, 90f, -90f, 14);
                yield return new[] { new Vector2(0.48f, 0.52f), new Vector2(0f, 0.52f) };
                yield return new[] { new Vector2(0.4f, 0.52f), new Vector2(1f, 1f) };
                break;

            case 'C':
                yield return Ellipse(0.5f, 0.5f, 0.5f, 0.5f, 42f, 318f, 26);
                break;

            case 'E':
                yield return new[] { new Vector2(0f, 0f), new Vector2(0f, 1f) };
                yield return new[] { new Vector2(0f, 0f), new Vector2(0.92f, 0f) };
                yield return new[] { new Vector2(0f, 0.5f), new Vector2(0.76f, 0.5f) };
                yield return new[] { new Vector2(0f, 1f), new Vector2(0.92f, 1f) };
                break;
        }
    }

    private static Vector2[] Ellipse(
        float cx, float cy, float rx, float ry, float fromDeg, float toDeg, int steps)
    {
        var pts = new Vector2[steps + 1];
        for (var i = 0; i <= steps; i++)
        {
            var t = fromDeg + (toDeg - fromDeg) * (i / (float)steps);
            var a = t * MathF.PI / 180f;

            pts[i] = new Vector2(cx + rx * MathF.Cos(a), cy - ry * MathF.Sin(a));
        }

        return pts;
    }

    private const float Feather = 1.25f;

    private static void StrokePath(
        float[] cov, int w, int h, Vector2[] path,
        float ox, float oy, float sx, float sy, float stroke)
    {
        for (var i = 0; i < path.Length - 1; i++)
        {
            var a = new Vector2(ox + path[i].X * sx, oy + path[i].Y * sy);
            var b = new Vector2(ox + path[i + 1].X * sx, oy + path[i + 1].Y * sy);
            StrokeSegment(cov, w, h, a, b, stroke);
        }
    }

    private static void StrokeRoundedRect(
        float[] cov, int w, int h, float x, float y, float rw, float rh, float r, float stroke)
    {
        var x1 = x + rw;
        var y1 = y + rh;

        StrokeSegment(cov, w, h, new Vector2(x + r, y), new Vector2(x1 - r, y), stroke);
        StrokeSegment(cov, w, h, new Vector2(x + r, y1), new Vector2(x1 - r, y1), stroke);
        StrokeSegment(cov, w, h, new Vector2(x, y + r), new Vector2(x, y1 - r), stroke);
        StrokeSegment(cov, w, h, new Vector2(x1, y + r), new Vector2(x1, y1 - r), stroke);

        Corner(x + r, y + r, 90f, 180f);
        Corner(x1 - r, y + r, 0f, 90f);
        Corner(x1 - r, y1 - r, 270f, 360f);
        Corner(x + r, y1 - r, 180f, 270f);

        void Corner(float ccx, float ccy, float from, float to)
        {
            const int steps = 6;
            var prev = Vector2.Zero;
            for (var i = 0; i <= steps; i++)
            {
                var a = (from + (to - from) * (i / (float)steps)) * MathF.PI / 180f;
                var p = new Vector2(ccx + r * MathF.Cos(a), ccy - r * MathF.Sin(a));
                if (i > 0) StrokeSegment(cov, w, h, prev, p, stroke);
                prev = p;
            }
        }
    }

    private static void StrokeSegment(
        float[] cov, int w, int h, Vector2 a, Vector2 b, float stroke)
    {
        var radius = stroke * 0.5f;
        var pad = radius + Feather;

        var minX = Math.Max(0, (int)MathF.Floor(MathF.Min(a.X, b.X) - pad));
        var maxX = Math.Min(w - 1, (int)MathF.Ceiling(MathF.Max(a.X, b.X) + pad));
        var minY = Math.Max(0, (int)MathF.Floor(MathF.Min(a.Y, b.Y) - pad));
        var maxY = Math.Min(h - 1, (int)MathF.Ceiling(MathF.Max(a.Y, b.Y) + pad));

        var ab = b - a;
        var lenSq = ab.LengthSquared();

        for (var y = minY; y <= maxY; y++)
        for (var x = minX; x <= maxX; x++)
        {
            var p = new Vector2(x + 0.5f, y + 0.5f);

            var t = lenSq < 1e-6f ? 0f : Math.Clamp(Vector2.Dot(p - a, ab) / lenSq, 0f, 1f);
            var d = Vector2.Distance(p, a + ab * t);

            var alpha = Math.Clamp((radius + Feather * 0.5f - d) / Feather, 0f, 1f);
            if (alpha <= 0f) continue;

            var i = y * w + x;
            if (alpha > cov[i]) cov[i] = alpha;
        }
    }

    private static void FillRect(float[] cov, int w, int h, float x, float y, float rw, float rh)
    {
        var minX = Math.Max(0, (int)MathF.Floor(x));
        var maxX = Math.Min(w - 1, (int)MathF.Ceiling(x + rw));
        var minY = Math.Max(0, (int)MathF.Floor(y));
        var maxY = Math.Min(h - 1, (int)MathF.Ceiling(y + rh));

        for (var py = minY; py <= maxY; py++)
        for (var px = minX; px <= maxX; px++)
        {

            var ox = MathF.Min(px + 1f, x + rw) - MathF.Max(px, x);
            var oy = MathF.Min(py + 1f, y + rh) - MathF.Max(py, y);
            if (ox <= 0f || oy <= 0f) continue;

            var alpha = Math.Clamp(ox, 0f, 1f) * Math.Clamp(oy, 0f, 1f);
            var i = py * w + px;
            if (alpha > cov[i]) cov[i] = alpha;
        }
    }
}
