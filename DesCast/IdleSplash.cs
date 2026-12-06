using System;
using System.Collections.Generic;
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
        var aspect = panelAspect > 0.01f && panelAspect < 100f ? panelAspect : 1f;

        if (aspect >= 1f)
        {
            width = LongEdge;
            height = Math.Max(32, (int)MathF.Round(LongEdge / aspect));
        }
        else
        {
            height = LongEdge;
            width = Math.Max(32, (int)MathF.Round(LongEdge * aspect));
        }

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
            if (cov > 0f) colour += (Ink - colour) * cov;

            var i = (y * w + x) * 4;
            px[i] = (byte)Math.Clamp(colour.Z, 0f, 255f);
            px[i + 1] = (byte)Math.Clamp(colour.Y, 0f, 255f);
            px[i + 2] = (byte)Math.Clamp(colour.X, 0f, 255f);

            px[i + 3] = 255;
        }

        return px;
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
