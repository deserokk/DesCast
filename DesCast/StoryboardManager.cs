using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.Http;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Interface.Textures.TextureWraps;
using SkiaSharp;

namespace DesCast;

internal sealed class StoryboardManager : IDisposable
{
    private const int MaxCachedSheets = 24;

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(10),
    };

    private sealed class SheetKey : IEquatable<SheetKey>
    {
        public string SourceKey { get; }
        public int SheetIndex { get; }

        public SheetKey(string sourceKey, int sheetIndex)
        {
            SourceKey = sourceKey;
            SheetIndex = sheetIndex;
        }

        public bool Equals(SheetKey? other)
            => other is not null
               && SheetIndex == other.SheetIndex
               && string.Equals(SourceKey, other.SourceKey, StringComparison.OrdinalIgnoreCase);

        public override bool Equals(object? obj) => obj is SheetKey other && Equals(other);

        public override int GetHashCode()
            => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(SourceKey), SheetIndex);
    }

    private readonly object specsLock = new();
    private readonly Dictionary<string, StoryboardSpec> specs = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<SheetKey, byte> inFlight = new();
    private readonly ConcurrentDictionary<SheetKey, byte> failedSheets = new();
    private readonly ConcurrentQueue<(SheetKey Key, byte[] Bgra, int Width, int Height)> readyUploads = new();

    private readonly Dictionary<SheetKey, IDalamudTextureWrap> sheetTextures = new();
    private readonly LinkedList<SheetKey> lru = new();
    private readonly Dictionary<SheetKey, LinkedListNode<SheetKey>> lruNodes = new();
    private readonly CancellationTokenSource cts = new();
    private volatile bool disposed;

    private static string NormaliseKey(string sourceKey) => (sourceKey ?? string.Empty).Trim();

    public void Register(string sourceKey, StoryboardSpec? spec)
    {
        if (disposed) return;
        var key = NormaliseKey(sourceKey);
        if (key.Length == 0) return;

        lock (specsLock)
        {
            if (spec is null || spec.Sheets.Count == 0)
                specs.Remove(key);
            else
                specs[key] = spec;
        }
    }

    public bool HasStoryboard(string sourceKey)
    {
        var key = NormaliseKey(sourceKey);
        if (key.Length == 0) return false;
        lock (specsLock)
            return specs.TryGetValue(key, out var spec) && spec.Sheets.Count > 0;
    }

    public void DrainUploads()
    {
        if (disposed) return;

        while (readyUploads.TryDequeue(out var item))
        {
            bool stillKnown;
            lock (specsLock)
                stillKnown = specs.ContainsKey(item.Key.SourceKey);

            if (!stillKnown || disposed)
                continue;

            IDalamudTextureWrap wrap;
            try
            {
                wrap = ImageDecode.Upload(item.Bgra, item.Width, item.Height, $"DesCast sb {item.Key.SheetIndex}");
            }
            catch
            {
                failedSheets.TryAdd(item.Key, 1);
                continue;
            }

            if (sheetTextures.TryGetValue(item.Key, out var existing))
            {
                existing.Dispose();
                sheetTextures[item.Key] = wrap;
                TouchLru(item.Key);
            }
            else
            {
                sheetTextures[item.Key] = wrap;
                lruNodes[item.Key] = lru.AddFirst(item.Key);
            }

            while (sheetTextures.Count > MaxCachedSheets && lru.Last is { } oldest)
            {
                var evictKey = oldest.Value;
                lru.RemoveLast();
                lruNodes.Remove(evictKey);
                if (sheetTextures.Remove(evictKey, out var oldWrap))
                {
                    try { oldWrap.Dispose(); } catch { }
                }
            }
        }
    }

    public bool TryGetPreview(
        string sourceKey,
        double seconds,
        out IDalamudTextureWrap? wrap,
        out Vector2 uv0,
        out Vector2 uv1,
        out float aspect,
        out bool loading)
    {
        wrap = null;
        uv0 = Vector2.Zero;
        uv1 = Vector2.One;
        aspect = 16f / 9f;
        loading = false;

        if (disposed) return false;
        var key = NormaliseKey(sourceKey);
        if (key.Length == 0) return false;

        StoryboardSpec? spec;
        lock (specsLock)
            specs.TryGetValue(key, out spec);

        if (spec is null || spec.Sheets.Count == 0)
            return false;

        aspect = spec.CellWidth / (float)Math.Max(1, spec.CellHeight);

        var clampedSec = Math.Max(0.0, seconds);
        var sheetIdx = FindSheetIndex(spec, clampedSec);
        var sheet = spec.Sheets[sheetIdx];
        var sheetKey = new SheetKey(key, sheetIdx);

        if (sheetTextures.TryGetValue(sheetKey, out var tex))
        {
            TouchLru(sheetKey);
            var localSec = Math.Max(0.0, clampedSec - sheet.StartSec);
            var cells = Math.Max(1, spec.Rows * spec.Columns);
            var interval = Math.Max(0.01, spec.CellIntervalSeconds);
            var cellIdx = Math.Clamp((int)Math.Floor(localSec / interval), 0, cells - 1);

            var actualCols = Math.Clamp((int)MathF.Round((float)tex.Width / Math.Max(1, spec.CellWidth)), 1, spec.Columns);
            var actualRows = Math.Clamp((int)MathF.Round((float)tex.Height / Math.Max(1, spec.CellHeight)), 1, spec.Rows);
            var row = Math.Clamp(cellIdx / actualCols, 0, actualRows - 1);
            var col = Math.Clamp(cellIdx % actualCols, 0, actualCols - 1);

            uv0 = new Vector2((col * spec.CellWidth) / (float)tex.Width, (row * spec.CellHeight) / (float)tex.Height);
            uv1 = new Vector2(
                Math.Min(1f, ((col + 1) * spec.CellWidth) / (float)tex.Width),
                Math.Min(1f, ((row + 1) * spec.CellHeight) / (float)tex.Height));
            wrap = tex;
            return true;
        }

        if (failedSheets.ContainsKey(sheetKey))
            return false;

        loading = true;
        if (inFlight.TryAdd(sheetKey, 1))
        {
            var url = sheet.Url;
            var headers = spec.Headers;
            var token = cts.Token;
            _ = Task.Run(() => FetchSheetAsync(sheetKey, url, headers, token), CancellationToken.None);
        }

        return false;
    }

    private async Task FetchSheetAsync(
        SheetKey sheetKey,
        string url,
        IReadOnlyDictionary<string, string> headers,
        CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (headers.TryGetValue("User-Agent", out var ua) && !string.IsNullOrEmpty(ua))
                req.Headers.TryAddWithoutValidation("User-Agent", ua);

            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                failedSheets.TryAdd(sheetKey, 1);
                return;
            }

            var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (bytes.Length < 64)
            {
                failedSheets.TryAdd(sheetKey, 1);
                return;
            }

            using var bmp = SKBitmap.Decode(bytes);
            if (bmp is null || bmp.Width <= 0 || bmp.Height <= 0)
            {
                failedSheets.TryAdd(sheetKey, 1);
                return;
            }

            var bgra = ImageDecode.ToBgra(bmp);
            if (!disposed)
                readyUploads.Enqueue((sheetKey, bgra, bmp.Width, bmp.Height));
        }
        catch
        {
            if (!disposed)
                failedSheets.TryAdd(sheetKey, 1);
        }
        finally
        {
            inFlight.TryRemove(sheetKey, out _);
        }
    }

    private static int FindSheetIndex(StoryboardSpec spec, double seconds)
    {
        var lo = 0;
        var hi = spec.Sheets.Count - 1;
        while (lo <= hi)
        {
            var mid = (lo + hi) >> 1;
            var s = spec.Sheets[mid];
            if (seconds < s.StartSec)
                hi = mid - 1;
            else if (seconds >= s.StartSec + s.DurationSec && mid < spec.Sheets.Count - 1)
                lo = mid + 1;
            else
                return mid;
        }
        return Math.Clamp(lo, 0, spec.Sheets.Count - 1);
    }

    private void TouchLru(SheetKey key)
    {
        if (lruNodes.TryGetValue(key, out var node) && node != lru.First)
        {
            lru.Remove(node);
            lru.AddFirst(node);
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { cts.Cancel(); } catch { }

        foreach (var tex in sheetTextures.Values)
        {
            try { tex.Dispose(); } catch { }
        }
        sheetTextures.Clear();
        lru.Clear();
        lruNodes.Clear();
        lock (specsLock) specs.Clear();
        while (readyUploads.TryDequeue(out _)) { }
        try { cts.Dispose(); } catch { }
    }
}
