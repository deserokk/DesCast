using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Numerics;

namespace DesCast;

internal static class TextPlate
{

    internal const int LongEdge = 768;

    private static readonly Vector3 Glass = new(19f, 23f, 32f);

    private const float GradientLift = 0.35f;

    private const float VignetteDepth = 0.5f;

    private static readonly Vector3 HeadingInk = new(234f, 241f, 250f);

    private static readonly Vector3 BodyInk = new(176f, 189f, 206f);

    private static readonly Vector3 AccentInk = new(116f, 198f, 226f);

    private static readonly Vector3 BezelInk = new(64f, 78f, 96f);

    private static readonly Vector3 GlowTint = new(96f, 170f, 220f);

    private const float GlowStrength = 0.55f;

    private const float BodyRatio = 0.58f;

    private const float MinBodyEmFraction = 0.055f;

    private const float MaxHeadingFraction = 0.42f;

    private const float TextPadFraction = 0.105f;

    private const float BezelInsetFraction = 0.042f;

    private const float HeadingTracking = 0.035f;

    private const float HeadingLineSpacing = 1.12f;
    private const float BodyLineSpacing = 1.38f;

    private const int MaxHeadingLines = 3;

    internal static List<string> SplitLines(string text)
    {
        var lines = new List<string>();
        if (string.IsNullOrEmpty(text)) return lines;

        var normalised = text
            .Replace("\\n", "\n", StringComparison.Ordinal)
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');

        foreach (var raw in normalised.Split('\n'))
            lines.Add(raw.Trim());

        while (lines.Count > 0 && lines[0].Length == 0) lines.RemoveAt(0);
        while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);

        return lines;
    }

    internal static byte[]? Render(
        string text, float panelAspect, out int width, out int height, out bool truncated)
    {
        truncated = false;
        width = height = 0;

        var lines = SplitLines(text);
        if (lines.Count == 0) return null;

        var aspect = panelAspect > 0.01f && panelAspect < 100f ? panelAspect : 1f;
        if (aspect >= 1f)
        {
            width = LongEdge;
            height = Math.Max(48, (int)MathF.Round(LongEdge / aspect));
        }
        else
        {
            height = LongEdge;
            width = Math.Max(48, (int)MathF.Round(LongEdge * aspect));
        }

        var w = width;
        var h = height;

        using var ink = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        var bands = Compose(ink, lines, w, h, out truncated);

        var mask = AlphaMask(ink, w, h);
        var unit = MathF.Min(w, h);
        var glow = Blur(mask, w, h, Math.Max(1, (int)MathF.Round(unit * 0.013f)));

        return Composite(mask, glow, bands, w, h);
    }

    private readonly record struct Bands(int HeadingBottom, int RuleTop, int RuleBottom);

    private static Bands Compose(Bitmap ink, List<string> lines, int w, int h, out bool truncated)
    {
        truncated = false;

        using var g = Graphics.FromImage(ink);
        g.Clear(Color.Transparent);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;

        g.TextRenderingHint = TextRenderingHint.AntiAlias;

        var unit = MathF.Min(w, h);
        var pad = unit * TextPadFraction;
        var boxX = pad;
        var boxW = w - pad * 2f;
        var boxY = pad;
        var boxH = h - pad * 2f;

        using var family = PickFamily();
        var headingStyle = family.IsStyleAvailable(FontStyle.Bold) ? FontStyle.Bold : FontStyle.Regular;
        var bodyStyle = family.IsStyleAvailable(FontStyle.Regular) ? FontStyle.Regular : headingStyle;

        using var fmt = new StringFormat(StringFormat.GenericTypographic)
        {

            FormatFlags = StringFormatFlags.MeasureTrailingSpaces | StringFormatFlags.NoWrap,
            Trimming = StringTrimming.None,
        };

        var heading = lines[0];
        var body = lines.GetRange(1, lines.Count - 1);

        const float refEm = 100f;
        using var refHeadingFont = new Font(family, refEm, headingStyle, GraphicsUnit.Pixel);
        using var refBodyFont = new Font(family, refEm, bodyStyle, GraphicsUnit.Pixel);

        var headingMeasure = Memoise(g, refHeadingFont, fmt);
        var bodyMeasure = Memoise(g, refBodyFont, fmt);

        var minBodyEm = unit * MinBodyEmFraction;
        var minHeadingEm = minBodyEm / BodyRatio;
        var maxHeadingEm = MathF.Max(minHeadingEm, boxH * MaxHeadingFraction);

        var headingEm = minHeadingEm;
        for (var allowed = 1; allowed <= MaxHeadingLines; allowed++)
        {
            var found = 0f;
            var lo = minHeadingEm;
            var hi = maxHeadingEm;
            for (var i = 0; i < 20; i++)
            {
                var mid = (lo + hi) * 0.5f;
                if (Fits(mid, allowed)) { found = mid; lo = mid; }
                else hi = mid;
            }

            if (found >= minHeadingEm) { headingEm = found; break; }
        }

        var bodyEm = headingEm * BodyRatio;

        bool Fits(float hEm, int allowed)
        {
            var hLines = HeadingLineCount(hEm);
            if (hLines > allowed) return false;
            return BlockHeight(hEm, hEm * BodyRatio, hLines, BodyLineCount(hEm * BodyRatio)) <= boxH;
        }

        int HeadingLineCount(float hEm)
            => Wrap(heading, headingMeasure, refEm, hEm, boxW, HeadingTracking).Count;

        int BodyLineCount(float bEm)
        {
            var n = 0;
            foreach (var line in body)
                n += line.Length == 0 ? 1 : Wrap(line, bodyMeasure, refEm, bEm, boxW, 0f).Count;
            return n;
        }

        using var headingFont = new Font(family, headingEm, headingStyle, GraphicsUnit.Pixel);
        using var bodyFont = new Font(family, bodyEm, bodyStyle, GraphicsUnit.Pixel);

        var headingLines = Wrap(heading, headingMeasure, refEm, headingEm, boxW, HeadingTracking);

        var headingH = headingLines.Count * headingEm * HeadingLineSpacing;
        var ruleGap = headingEm * 0.30f;
        var ruleH = MathF.Max(2f, headingEm * 0.075f);
        var bodyGap = body.Count > 0 ? headingEm * 0.40f : 0f;

        var available = boxH - headingH - ruleGap - ruleH - bodyGap;
        var bodyLineH = bodyEm * BodyLineSpacing;
        var maxBodyLines = bodyLineH > 0.5f ? Math.Max(0, (int)MathF.Floor(available / bodyLineH)) : 0;

        var bodyLines = new List<string>();
        foreach (var line in body)
        {
            if (line.Length == 0) { bodyLines.Add(string.Empty); continue; }
            bodyLines.AddRange(Wrap(line, bodyMeasure, refEm, bodyEm, boxW, 0f));
        }

        if (bodyLines.Count > maxBodyLines)
        {
            truncated = true;
            bodyLines.RemoveRange(maxBodyLines, bodyLines.Count - maxBodyLines);

            if (bodyLines.Count > 0)
                bodyLines[^1] = Ellipsise(g, bodyFont, fmt, bodyLines[^1], boxW);
            else if (headingLines.Count > 0)
                headingLines[^1] = headingLines[^1] + "…";
        }

        var blockH = BlockHeight(headingEm, bodyEm, headingLines.Count, bodyLines.Count);

        var ascentRatio = family.GetCellAscent(headingStyle) / (float)family.GetEmHeight(headingStyle);
        var capOffset = MathF.Max(0f, (ascentRatio - 0.70f) * headingEm);

        var tailSlack = bodyLines.Count > 0 ? MathF.Max(0f, BodyLineSpacing - 1.15f) * bodyEm : 0f;

        var inkH = MathF.Max(1f, blockH - capOffset - tailSlack);

        var y = boxY + MathF.Max(0f, (boxH - inkH) * 0.5f) - capOffset;

        using var white = new SolidBrush(Color.White);

        var headingTop = (int)MathF.Floor(y);
        foreach (var line in headingLines)
        {
            DrawTracked(g, line, headingFont, white, fmt, boxX, boxW, y, HeadingTracking * headingEm);
            y += headingEm * HeadingLineSpacing;
        }

        y += ruleGap;

        var ruleW = MathF.Min(boxW * 0.34f, MathF.Max(boxW * 0.12f, headingEm * 2.6f));
        var ruleTop = (int)MathF.Floor(y);
        g.FillRectangle(white, boxX + (boxW - ruleW) * 0.5f, y, ruleW, ruleH);
        var ruleBottom = (int)MathF.Ceiling(y + ruleH);

        y += ruleH + bodyGap;

        foreach (var line in bodyLines)
        {
            if (line.Length > 0)
            {
                var lw = g.MeasureString(line, bodyFont, new SizeF(10000f, 10000f), fmt).Width;
                g.DrawString(line, bodyFont, white, boxX + (boxW - lw) * 0.5f, y, fmt);
            }

            y += bodyLineH;
        }

        return new Bands(Math.Max(headingTop, ruleTop - 1), ruleTop, ruleBottom);

        float BlockHeight(float hEm, float bEm, int hLines, int bLines)
            => hLines * hEm * HeadingLineSpacing
               + hEm * 0.30f
               + MathF.Max(2f, hEm * 0.075f)
               + (bLines > 0 ? hEm * 0.40f + bLines * bEm * BodyLineSpacing : 0f);
    }

    private static FontFamily PickFamily()
    {
        foreach (var name in new[] { "Segoe UI", "Tahoma", "Verdana", "Arial" })
        {
            try { return new FontFamily(name); }
            catch {  }
        }

        return FontFamily.GenericSansSerif;
    }

    private static Func<string, float> Memoise(Graphics g, Font font, StringFormat fmt)
    {
        var cache = new Dictionary<string, float>(StringComparer.Ordinal);
        var area = new SizeF(10000f, 10000f);

        return text =>
        {
            if (text.Length == 0) return 0f;
            if (cache.TryGetValue(text, out var cached)) return cached;

            var measured = g.MeasureString(text, font, area, fmt).Width;
            cache[text] = measured;
            return measured;
        };
    }

    private static List<string> Wrap(
        string line, Func<string, float> measureRef,
        float refEm, float em, float boxW, float trackingEm)
    {
        var result = new List<string>();
        if (line.Length == 0) { result.Add(string.Empty); return result; }

        var scale = em / refEm;
        var track = trackingEm * em;

        float Width(string s) => measureRef(s) * scale + track * s.Length;

        var current = string.Empty;

        foreach (var word in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = current.Length == 0 ? word : current + " " + word;
            if (Width(candidate) <= boxW) { current = candidate; continue; }

            if (current.Length > 0)
            {
                result.Add(current);
                current = string.Empty;
            }

            var rest = word;
            while (rest.Length > 1 && Width(rest) > boxW)
            {
                var take = LongestPrefix(rest, Width, boxW);
                result.Add(rest[..take]);
                rest = rest[take..];
            }

            current = rest;
        }

        if (current.Length > 0) result.Add(current);
        if (result.Count == 0) result.Add(string.Empty);
        return result;
    }

    private static int LongestPrefix(string s, Func<string, float> width, float boxW)
    {
        var lo = 1;
        var hi = s.Length - 1;
        var best = 1;

        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            if (width(s[..mid]) <= boxW) { best = mid; lo = mid + 1; }
            else hi = mid - 1;
        }

        return best;
    }

    private static string Ellipsise(Graphics g, Font font, StringFormat fmt, string line, float boxW)
    {
        const string dots = "…";
        var area = new SizeF(10000f, 10000f);

        var text = line.TrimEnd().TrimEnd('.', ',', ';', ':', '-', '…').TrimEnd();

        while (text.Length > 0 &&
               g.MeasureString(text + dots, font, area, fmt).Width > boxW)
            text = text[..^1].TrimEnd();

        return text + dots;
    }

    private static void DrawTracked(
        Graphics g, string line, Font font, Brush brush, StringFormat fmt,
        float boxX, float boxW, float y, float track)
    {
        if (line.Length == 0) return;

        var area = new SizeF(10000f, 10000f);
        var advances = new float[line.Length];
        var total = 0f;
        for (var i = 0; i < line.Length; i++)
        {
            advances[i] = g.MeasureString(line[i].ToString(), font, area, fmt).Width;
            total += advances[i] + track;
        }

        total -= track;

        var x = boxX + (boxW - total) * 0.5f;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] != ' ') g.DrawString(line[i].ToString(), font, brush, x, y, fmt);
            x += advances[i] + track;
        }
    }

    private static float[] AlphaMask(Bitmap ink, int w, int h)
    {
        var bgra = ImageDecode.ToBgra(ink, w, h);
        var mask = new float[w * h];
        for (var i = 0; i < mask.Length; i++) mask[i] = bgra[i * 4 + 3] / 255f;
        return mask;
    }

    private static float[] Blur(float[] src, int w, int h, int radius)
    {
        var a = (float[])src.Clone();
        var b = new float[src.Length];

        for (var pass = 0; pass < 2; pass++)
        {
            BoxH(a, b, w, h, radius);
            BoxV(b, a, w, h, radius);
        }

        return a;
    }

    private static void BoxH(float[] src, float[] dst, int w, int h, int r)
    {
        var norm = 1f / (r * 2 + 1);
        for (var y = 0; y < h; y++)
        {
            var row = y * w;

            var sum = src[row] * (r + 1);
            for (var x = 1; x <= r; x++) sum += src[row + Math.Min(x, w - 1)];

            for (var x = 0; x < w; x++)
            {
                dst[row + x] = sum * norm;
                sum += src[row + Math.Min(x + r + 1, w - 1)] - src[row + Math.Max(x - r, 0)];
            }
        }
    }

    private static void BoxV(float[] src, float[] dst, int w, int h, int r)
    {
        var norm = 1f / (r * 2 + 1);
        for (var x = 0; x < w; x++)
        {
            var sum = src[x] * (r + 1);
            for (var y = 1; y <= r; y++) sum += src[Math.Min(y, h - 1) * w + x];

            for (var y = 0; y < h; y++)
            {
                dst[y * w + x] = sum * norm;
                sum += src[Math.Min(y + r + 1, h - 1) * w + x] - src[Math.Max(y - r, 0) * w + x];
            }
        }
    }

    private static byte[] Composite(float[] mask, float[] glow, Bands bands, int w, int h)
    {
        var px = new byte[w * h * 4];
        var halfW = w * 0.5f;
        var halfH = h * 0.5f;

        var unit = MathF.Min(w, h);
        var inset = (int)MathF.Round(unit * BezelInsetFraction);
        var hair = Math.Max(1, (int)MathF.Round(unit * 0.0045f));

        for (var y = 0; y < h; y++)
        {

            var onHRail = (y >= inset && y < inset + hair) ||
                          (y >= h - inset - hair && y < h - inset);
            var inVRail = y >= inset && y < h - inset;

            var rowInk = y < bands.HeadingBottom ? HeadingInk
                       : y >= bands.RuleTop && y < bands.RuleBottom ? AccentInk
                       : BodyInk;

            for (var x = 0; x < w; x++)
            {
                var dx = (x + 0.5f - halfW) / halfW;
                var dy = (y + 0.5f - halfH) / halfH;

                var r = MathF.Min(1f, MathF.Sqrt(dx * dx + dy * dy) * 0.78f);
                var vignette = 1f - VignetteDepth * (r * r);

                var lift = 1f + GradientLift * (0.5f - y / (float)h);

                var colour = Glass * (vignette * lift);

                var bezel = (onHRail && x >= inset && x < w - inset) ||
                            (inVRail && ((x >= inset && x < inset + hair) ||
                                         (x >= w - inset - hair && x < w - inset)));
                if (bezel) colour = BezelInk * vignette;

                var i = y * w + x;

                var gl = glow[i] * GlowStrength;
                if (gl > 0.002f) colour += GlowTint * gl;

                var cov = Math.Clamp(mask[i], 0f, 1f);
                if (cov > 0f) colour += (rowInk - colour) * cov;

                var o = i * 4;
                px[o] = (byte)Math.Clamp(colour.Z, 0f, 255f);
                px[o + 1] = (byte)Math.Clamp(colour.Y, 0f, 255f);
                px[o + 2] = (byte)Math.Clamp(colour.X, 0f, 255f);

                px[o + 3] = 255;
            }
        }

        return px;
    }
}
