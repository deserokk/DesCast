using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures.TextureWraps;
using Newtonsoft.Json.Linq;
using SkiaSharp;

namespace DesCast;

internal sealed class WhiteboardManager : IDisposable
{
    private const int MaxCanvasEdge = 1024;
    private const int MinCanvasEdge = 256;
    private const int MaxStrokesPerBoard = 120;
    private const int MaxTombstonesPerBoard = 96;
    private const int MaxSavedSnapshots = 64;
    private const int MaxImportBytes = 256 * 1024;
    private const string ShareCodePrefix = "DESBOARD1:";
    private const double ReconcileDelayMs = 400.0;
    private const double ReconcileCooldownMs = 1200.0;
    private const float MinAppendStepUv = 0.0035f;
    private const float SimplifyEpsilonUv = 0.0022f;
    private const double LiveDragPublishIntervalMs = 550.0;
    private const double LiveEraserRenderIntervalMs = 110.0;
    private const double LiveTextRenderIntervalMs = 80.0;
    private const int MaxTextLength = 300;
    private const int MaxTextLines = 12;
    private static int warmedUp;
    private static readonly ConcurrentDictionary<(int FontIdx, bool Bold, bool Italic), SKTypeface> typefaceCache = new();

    internal static readonly (string Label, string Family)[] TextFonts =
    {
        ("Sans",   "Segoe UI"),
        ("Marker", "Segoe Print"),
        ("Serif",  "Georgia"),
        ("Mono",   "Consolas"),
    };

    internal static readonly (string Label, float SizeNorm)[] TextSizes =
    {
        ("S",  0.036f),
        ("M",  0.056f),
        ("L",  0.082f),
        ("XL", 0.118f),
    };

    internal static readonly (string Id, string Label)[] Stamps =
    {
        ("check", "Check"),
        ("x",     "X"),
        ("box",   "Box"),
        ("arrow", "Arrow"),
        ("pin",   "Pin"),
        ("skull", "Skull"),
        ("star",  "Star"),
        ("heart", "Heart"),
        ("egg",   "Egg"),
        ("bee",   "Bee"),
    };

    internal static readonly (string Label, float SizeNorm)[] StampSizes =
    {
        ("S",  0.042f),
        ("M",  0.072f),
        ("L",  0.120f),
        ("XL", 0.180f),
    };

    internal static readonly (string Name, uint Argb)[] Palette =
    {
        ("Red",    0xFFFF3B30u),
        ("Orange", 0xFFFF9500u),
        ("Yellow", 0xFFFFD60Au),
        ("Green",  0xFF30D158u),
        ("Cyan",   0xFF00B4FFu),
        ("Purple", 0xFFBF5AF2u),
        ("Ink",    0xFF141418u),
    };

    internal static readonly (string Label, float WidthNorm)[] BrushSizes =
    {
        ("S", 0.005f),
        ("M", 0.010f),
        ("L", 0.020f),
    };

    internal sealed class BoardStroke
    {
        public int Id;
        public string AuthorTag = string.Empty;
        public uint ColorArgb;
        public float WidthNorm;
        public bool IsEraser;
        public bool IsText;
        public string Text = string.Empty;
        public Vector2 TextAnchor;
        public int FontIndex;
        public int TextAlign;
        public bool TextBold;
        public bool TextItalic;
        public bool TextUnderline;
        public bool IsStamp;
        public string StampId = string.Empty;
        public float StampRotationDeg;
        public bool StampFlipX;
        public List<Vector2> Points = new();
    }

    private sealed class BoardBuffer
    {
        public readonly List<BoardStroke> Strokes = new();
        public int NextId = 1;
        public int Revision;
        public int ClearEpoch;
        public readonly HashSet<string> Tombstones = new(StringComparer.Ordinal);
        public readonly Queue<string> TombstoneOrder = new();
        public long ReconcileDueTicks;
        public long LastReconcileTicks;
        public bool Dirty = true;
        public ScreenPlacement.BoardSurface LastSurface = ScreenPlacement.BoardSurface.MatteWhite;
        public ScreenPlacement.BoardInkStyle LastInk = ScreenPlacement.BoardInkStyle.Marker;
        public ScreenPlacement.BoardFrameStyle LastFrame = ScreenPlacement.BoardFrameStyle.Aluminum;
        public bool LastTray = true;
        public int TexW;
        public int TexH;
        public IDalamudTextureWrap? Wrap;
        public long LastRenderTicks;
        public long LastPublishTicks;

        public readonly object RenderLock = new();
        public bool RenderInFlight;
        public bool RenderQueued;
        public bool Disposed;
        public int UploadedRev;
        public byte[]? ReadyBgra;
        public byte[]? ReadyInkBgra;
        public int ReadyW;
        public int ReadyH;
        public int ReadyRev;
        public ScreenPlacement.BoardSurface ReadySurface;
        public ScreenPlacement.BoardInkStyle ReadyInk = ScreenPlacement.BoardInkStyle.Marker;
        public ScreenPlacement.BoardFrameStyle ReadyFrame;
        public bool ReadyTray;
        public byte[]? InkBgra;
        public int InkW;
        public int InkH;
    }

    internal sealed class SavedBoardSnapshot
    {
        public string Name { get; set; } = string.Empty;
        public string SavedUtc { get; set; } = string.Empty;
        public int StrokeCount { get; set; }
        public JArray Strokes { get; set; } = new();
    }

    private readonly Dictionary<string, BoardBuffer> boards = new(StringComparer.OrdinalIgnoreCase);
    private readonly Stopwatch clock = Stopwatch.StartNew();

    private string activeBoardKey = string.Empty;
    private BoardStroke? activeStroke;
    private string bridgeBoardKey = string.Empty;
    private BoardStroke? bridgeStroke;
    private int bridgeRev;
    private string textDraftBoardKey = string.Empty;
    private Vector2 textDraftAnchor;
    private string textDraftContent = string.Empty;
    private bool textDraftJustOpened;
    private bool textCaretDirty = true;
    private int cachedCaretW;
    private int cachedCaretH;
    private Vector2 cachedCaretTopUv;
    private Vector2 cachedCaretBotUv;
    private double textCaretActivitySec;
    private int eyedropperReturnMode;
    private List<SavedBoardSnapshot>? savedSnapshots;
    private volatile bool disposed;

    public void WarmUpAsync()
    {
        if (Interlocked.Exchange(ref warmedUp, 1) != 0) return;
        Task.Run(() =>
        {
            try
            {
                var info = new SKImageInfo(4, 4, SKColorType.Bgra8888, SKAlphaType.Unpremul);
                using var bmp = new SKBitmap(info);
                using var canvas = new SKCanvas(bmp);
                using var shader = SKShader.CreateLinearGradient(
                    new SKPoint(0f, 0f),
                    new SKPoint(0f, 4f),
                    new[] { SKColors.White, SKColors.Black },
                    null,
                    SKShaderTileMode.Clamp);
                using var paint = new SKPaint { Shader = shader, IsAntialias = true };
                using var builder = new SKPathBuilder();
                builder.MoveTo(0f, 0f);
                builder.LineTo(3f, 3f);
                using var path = builder.Detach();
                canvas.DrawRect(0f, 0f, 4f, 4f, paint);
                canvas.DrawPath(path, paint);

                var sans = GetTypeface(0, false, false);
                _ = GetTypeface(1, false, false);
                using var font = new SKFont(sans, 12f);
                canvas.DrawText("A", 0f, 3f, SKTextAlign.Left, font, paint);
                _ = ChalkCoreMask.Value;
                _ = ChalkEdgeMask.Value;
            }
            catch
            {

            }
        });
    }

    public int PaletteIndex { get; set; }
    public bool UseCustomColor { get; set; }
    public Vector3 CustomColor { get; set; } = new(1f, 0.25f, 0.25f);
    public int SizeIndex { get; set; } = 1;
    public bool EraserMode { get; set; }
    public bool TextMode { get; set; }
    public bool StampMode { get; set; }
    public int StampIndex { get; set; }
    public int StampSizeIndex { get; set; } = 1;
    public float StampRotationDeg { get; set; }
    public bool StampFlipX { get; set; }
    public bool EyedropperMode { get; set; }
    public bool PaletteOpen { get; set; }
    public int TextFontIndex { get; set; }
    public int TextSizeIndex { get; set; } = 1;
    public int TextAlign { get; set; }
    public bool TextBold { get; set; }
    public bool TextItalic { get; set; }
    public bool TextUnderline { get; set; }

    public string ActiveStampId() => Stamps[Math.Clamp(StampIndex, 0, Stamps.Length - 1)].Id;
    public float ActiveStampSizeNorm() => StampSizes[Math.Clamp(StampSizeIndex, 0, StampSizes.Length - 1)].SizeNorm;

    public void RotateStampStep(int deltaSteps)
        => StampRotationDeg = ((StampRotationDeg + deltaSteps * 15f) % 360f + 360f) % 360f;

    public static bool IsKnownStamp(string id)
    {
        if (string.IsNullOrEmpty(id)) return false;
        for (var i = 0; i < Stamps.Length; i++)
            if (string.Equals(Stamps[i].Id, id, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    public void PlaceStamp(ScreenPlacement s, Vector2 uv, string authorTag, CastSync cast)
    {
        var key = s.BoardStateKey();
        var buf = GetOrCreate(key);
        var stroke = new BoardStroke
        {
            Id = buf.NextId++,
            AuthorTag = authorTag ?? string.Empty,
            ColorArgb = ActiveColorArgb(s),
            WidthNorm = ActiveStampSizeNorm(),
            IsStamp = true,
            StampId = ActiveStampId(),
            TextAnchor = ClampUv(uv),
            StampRotationDeg = ((StampRotationDeg % 360f) + 360f) % 360f,
            StampFlipX = StampFlipX,
        };
        if (buf.Strokes.Count >= MaxStrokesPerBoard)
            buf.Strokes.RemoveAt(0);
        buf.Strokes.Add(stroke);
        buf.Revision++;
        buf.Dirty = true;

        if (ShouldSync(s))
        {
            buf.LastPublishTicks = clock.ElapsedTicks;
            cast.PublishBoardState(key, SerializeBoard(buf, null), buf.Revision, buf.ClearEpoch, SerializeTombstones(buf));
        }
    }

    public void EnterEyedropper()
    {
        if (EyedropperMode)
        {
            CancelEyedropper();
            return;
        }
        eyedropperReturnMode = TextMode ? 1 : StampMode ? 2 : 0;
        EyedropperMode = true;
        EraserMode = false;
        TextMode = false;
        StampMode = false;
    }

    public void CancelEyedropper()
    {
        if (!EyedropperMode) return;
        EyedropperMode = false;
        TextMode = eyedropperReturnMode == 1;
        StampMode = eyedropperReturnMode == 2;
        eyedropperReturnMode = 0;
    }

    public void ApplySampledColor(ScreenPlacement s, Vector3 rgb)
    {
        CustomColor = Vector3.Clamp(rgb, Vector3.Zero, Vector3.One);
        UseCustomColor = true;
        EraserMode = false;
        if (EyedropperMode)
        {
            EyedropperMode = false;
            TextMode = eyedropperReturnMode == 1;
            StampMode = eyedropperReturnMode == 2;
            eyedropperReturnMode = 0;
        }
        MarkTextDraftStyleChanged(s);
    }

    public bool TrySampleInkColor(ScreenPlacement s, float u, float v, out Vector3 rgb)
    {
        rgb = Vector3.Zero;
        if (!boards.TryGetValue(s.BoardStateKey(), out var buf)) return false;
        var pix = buf.InkBgra;
        var w = buf.InkW;
        var h = buf.InkH;
        if (pix is null || w <= 0 || h <= 0 || pix.Length < w * h * 4) return false;

        var cx = Math.Clamp((int)MathF.Round(u * (w - 1)), 0, w - 1);
        var cy = Math.Clamp((int)MathF.Round(v * (h - 1)), 0, h - 1);

        var cIdx = (cy * w + cx) * 4;
        if (pix[cIdx + 3] >= 96)
        {
            rgb = new Vector3(pix[cIdx + 2] / 255f, pix[cIdx + 1] / 255f, pix[cIdx] / 255f);
            return true;
        }

        byte bestA = 0;
        var bestDistSq = int.MaxValue;
        var bestIdx = -1;
        for (var dy = -3; dy <= 3; dy++)
        {
            var py = cy + dy;
            if (py < 0 || py >= h) continue;
            for (var dx = -3; dx <= 3; dx++)
            {
                var px = cx + dx;
                if (px < 0 || px >= w) continue;
                var idx = (py * w + px) * 4;
                var a = pix[idx + 3];
                if (a < 96) continue;
                var dSq = dx * dx + dy * dy;
                if (a > bestA || (a == bestA && dSq < bestDistSq))
                {
                    bestA = a;
                    bestDistSq = dSq;
                    bestIdx = idx;
                }
            }
        }

        if (bestIdx < 0) return false;
        rgb = new Vector3(pix[bestIdx + 2] / 255f, pix[bestIdx + 1] / 255f, pix[bestIdx] / 255f);
        return true;
    }

    public static string GetExportDirectory()
    {
        var pics = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        var dir = !string.IsNullOrWhiteSpace(pics)
            ? Path.Combine(pics, "DesHome")
            : Path.Combine(Plugin.PluginInterface.ConfigDirectory.FullName, "exports");
        if (!Directory.Exists(dir))
            Directory.CreateDirectory(dir);
        return dir;
    }

    private static string SnapshotsFilePath()
        => Path.Combine(Plugin.PluginInterface.ConfigDirectory.FullName, "saved_boards.json");

    public bool ExportBoardPng(ScreenPlacement s, out string savedPath, out string status)
    {
        savedPath = string.Empty;
        try
        {
            var key = s.BoardStateKey();
            var isStandalone = s.Kind == ScreenPlacement.EmitterKind.Whiteboard;
            var snapStrokes = boards.TryGetValue(key, out var buf)
                ? CloneStrokes(buf.Strokes)
                : new List<BoardStroke>();

            GetCanvasDims(s, out var w, out var h);
            using var bmp = RenderBoardToSkBitmap(
                w, h, isStandalone, s.BoardStyle, s.BoardInk, s.BoardFrame, s.BoardTray, snapStrokes, null);
            using var img = SKImage.FromBitmap(bmp);
            using var encoded = img.Encode(SKEncodedImageFormat.Png, 100);
            if (encoded is null)
            {
                status = "Failed to encode PNG.";
                return false;
            }

            var rawName = string.IsNullOrWhiteSpace(s.Name) ? "Whiteboard" : s.Name.Trim();
            var clean = new StringBuilder(rawName.Length);
            var invalid = Path.GetInvalidFileNameChars();
            for (var i = 0; i < rawName.Length; i++)
            {
                var ch = rawName[i];
                clean.Append(Array.IndexOf(invalid, ch) >= 0 || char.IsWhiteSpace(ch) ? '_' : ch);
            }
            var stem = clean.ToString().Trim('_');
            if (stem.Length == 0) stem = "Whiteboard";
            if (stem.Length > 40) stem = stem[..40];

            var dir = GetExportDirectory();
            var fileName = $"{stem}_{DateTime.Now:yyyyMMdd_HHmmss}.png";
            savedPath = Path.Combine(dir, fileName);
            using (var fs = File.Open(savedPath, FileMode.Create, FileAccess.Write, FileShare.None))
                encoded.SaveTo(fs);

            status = $"Saved PNG: {fileName}";
            return true;
        }
        catch (Exception ex)
        {
            status = $"Export failed: {ex.Message}";
            return false;
        }
    }

    public bool TryBuildShareCode(ScreenPlacement s, out string code, out string status)
    {
        code = string.Empty;
        var key = s.BoardStateKey();
        if (!boards.TryGetValue(key, out var buf) || buf.Strokes.Count == 0)
        {
            status = "Board is empty.";
            return false;
        }

        try
        {
            var json = SerializeBoard(buf, null).ToString(Newtonsoft.Json.Formatting.None);
            var rawBytes = Encoding.UTF8.GetBytes(json);
            using var ms = new MemoryStream();
            using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                gz.Write(rawBytes, 0, rawBytes.Length);
            code = ShareCodePrefix + Convert.ToBase64String(ms.ToArray());
            status = $"Copied share code ({buf.Strokes.Count} stroke{(buf.Strokes.Count == 1 ? "" : "s")}).";
            return true;
        }
        catch (Exception ex)
        {
            status = $"Share code failed: {ex.Message}";
            return false;
        }
    }

    public bool TryImportShareCode(ScreenPlacement s, string raw, CastSync cast, out string status)
    {
        var trimmed = (raw ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            status = "Clipboard is empty.";
            return false;
        }

        try
        {
            string json;
            if (trimmed.StartsWith(ShareCodePrefix, StringComparison.OrdinalIgnoreCase))
            {
                var b64 = trimmed[ShareCodePrefix.Length..].Trim();
                var compressed = Convert.FromBase64String(b64);
                using var input = new MemoryStream(compressed);
                using var gz = new GZipStream(input, CompressionMode.Decompress);
                using var output = new MemoryStream();
                var buffer = new byte[4096];
                int read;
                while ((read = gz.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (output.Length + read > MaxImportBytes)
                    {
                        status = "Share code is too large.";
                        return false;
                    }
                    output.Write(buffer, 0, read);
                }
                json = Encoding.UTF8.GetString(output.ToArray());
            }
            else if (trimmed.StartsWith('['))
            {
                if (trimmed.Length > MaxImportBytes)
                {
                    status = "Board data is too large.";
                    return false;
                }
                json = trimmed;
            }
            else
            {
                status = "Clipboard does not contain a DesHome board code.";
                return false;
            }

            var arr = JArray.Parse(json);
            var parsed = DeserializeBoard(arr);
            if (parsed.Count == 0)
            {
                status = "Board code had no valid strokes.";
                return false;
            }

            ReplaceBoardWithStrokes(s, parsed, cast);
            status = $"Imported {parsed.Count} stroke{(parsed.Count == 1 ? "" : "s")}.";
            return true;
        }
        catch
        {
            status = "Could not read board code from clipboard.";
            return false;
        }
    }

    public IReadOnlyList<SavedBoardSnapshot> GetSavedSnapshots()
    {
        EnsureSnapshotsLoaded();
        return savedSnapshots!;
    }

    public bool SaveBoardSnapshot(ScreenPlacement s, string name, out string status)
    {
        var key = s.BoardStateKey();
        if (!boards.TryGetValue(key, out var buf) || buf.Strokes.Count == 0)
        {
            status = "Board is empty.";
            return false;
        }

        EnsureSnapshotsLoaded();
        var cleanName = (name ?? string.Empty).Trim();
        if (cleanName.Length == 0)
        {
            var baseName = string.IsNullOrWhiteSpace(s.Name) ? "Whiteboard" : s.Name.Trim();
            cleanName = $"{baseName} {DateTime.Now:MM-dd HH:mm}";
        }
        if (cleanName.Length > 48) cleanName = cleanName[..48];

        var snap = new SavedBoardSnapshot
        {
            Name = cleanName,
            SavedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            StrokeCount = buf.Strokes.Count,
            Strokes = SerializeBoard(buf, null),
        };

        for (var i = savedSnapshots!.Count - 1; i >= 0; i--)
        {
            if (string.Equals(savedSnapshots[i].Name, cleanName, StringComparison.OrdinalIgnoreCase))
                savedSnapshots.RemoveAt(i);
        }
        savedSnapshots.Insert(0, snap);
        while (savedSnapshots.Count > MaxSavedSnapshots)
            savedSnapshots.RemoveAt(savedSnapshots.Count - 1);

        PersistSnapshots();
        status = $"Saved \"{cleanName}\".";
        return true;
    }

    public bool LoadBoardSnapshot(ScreenPlacement s, int index, CastSync cast, out string status)
    {
        EnsureSnapshotsLoaded();
        if (index < 0 || index >= savedSnapshots!.Count)
        {
            status = "Snapshot not found.";
            return false;
        }

        var snap = savedSnapshots[index];
        var parsed = DeserializeBoard(snap.Strokes);
        if (parsed.Count == 0)
        {
            status = "Saved board had no valid strokes.";
            return false;
        }

        ReplaceBoardWithStrokes(s, parsed, cast);
        status = $"Loaded \"{snap.Name}\".";
        return true;
    }

    public bool DeleteSavedSnapshot(int index)
    {
        EnsureSnapshotsLoaded();
        if (index < 0 || index >= savedSnapshots!.Count) return false;
        savedSnapshots.RemoveAt(index);
        PersistSnapshots();
        return true;
    }

    private void ReplaceBoardWithStrokes(ScreenPlacement s, List<BoardStroke> parsed, CastSync cast)
    {
        var key = s.BoardStateKey();
        if (string.Equals(activeBoardKey, key, StringComparison.OrdinalIgnoreCase))
        {
            activeStroke = null;
            activeBoardKey = string.Empty;
        }
        if (string.Equals(bridgeBoardKey, key, StringComparison.OrdinalIgnoreCase))
        {
            bridgeStroke = null;
            bridgeBoardKey = string.Empty;
            bridgeRev = 0;
        }
        if (IsTextDraftOn(s))
        {
            textDraftBoardKey = string.Empty;
            textDraftContent = string.Empty;
            textDraftJustOpened = false;
            textCaretDirty = true;
        }

        var buf = GetOrCreate(key);
        buf.ClearEpoch++;
        buf.Tombstones.Clear();
        buf.TombstoneOrder.Clear();
        buf.ReconcileDueTicks = 0;
        buf.Strokes.Clear();

        var maxId = 0;
        for (var i = 0; i < parsed.Count && buf.Strokes.Count < MaxStrokesPerBoard; i++)
        {
            var st = parsed[i];
            if (st.Id <= 0) st.Id = i + 1;
            if (st.Id > maxId) maxId = st.Id;
            buf.Strokes.Add(st);
        }

        buf.NextId = Math.Max(buf.NextId, maxId + 1);
        buf.Revision++;
        buf.Dirty = true;

        if (ShouldSync(s))
        {
            buf.LastPublishTicks = clock.ElapsedTicks;
            cast.PublishBoardState(key, SerializeBoard(buf, null), buf.Revision, buf.ClearEpoch, new JArray());
        }
    }

    private void EnsureSnapshotsLoaded()
    {
        if (savedSnapshots is not null) return;
        savedSnapshots = new List<SavedBoardSnapshot>();
        try
        {
            var path = SnapshotsFilePath();
            if (!File.Exists(path)) return;
            var root = JArray.Parse(File.ReadAllText(path, Encoding.UTF8));
            for (var i = 0; i < root.Count && savedSnapshots.Count < MaxSavedSnapshots; i++)
            {
                if (root[i] is not JObject obj) continue;
                var strokes = obj["s"] as JArray;
                if (strokes is null || strokes.Count == 0) continue;
                savedSnapshots.Add(new SavedBoardSnapshot
                {
                    Name = obj.Value<string>("name") ?? "Board",
                    SavedUtc = obj.Value<string>("utc") ?? string.Empty,
                    StrokeCount = strokes.Count,
                    Strokes = (JArray)strokes.DeepClone(),
                });
            }
        }
        catch
        {

        }
    }

    private void PersistSnapshots()
    {
        try
        {
            var dir = Plugin.PluginInterface.ConfigDirectory;
            if (!dir.Exists) dir.Create();
            var arr = new JArray();
            if (savedSnapshots is not null)
            {
                for (var i = 0; i < savedSnapshots.Count; i++)
                {
                    var snap = savedSnapshots[i];
                    arr.Add(new JObject
                    {
                        ["name"] = snap.Name,
                        ["utc"] = snap.SavedUtc,
                        ["s"] = snap.Strokes,
                    });
                }
            }
            var tmp = SnapshotsFilePath() + ".tmp";
            File.WriteAllText(tmp, arr.ToString(Newtonsoft.Json.Formatting.None) + "\n", Encoding.UTF8);
            File.Move(tmp, SnapshotsFilePath(), overwrite: true);
        }
        catch
        {

        }
    }

    public bool HasTextDraft => !string.IsNullOrEmpty(textDraftBoardKey);
    public Vector2 TextDraftAnchor => textDraftAnchor;
    public string TextDraftContent => textDraftContent;

    public bool IsTextDraftOn(ScreenPlacement s)
        => HasTextDraft && string.Equals(textDraftBoardKey, s.BoardStateKey(), StringComparison.OrdinalIgnoreCase);

    public bool ConsumeTextDraftJustOpened()
    {
        if (!textDraftJustOpened) return false;
        textDraftJustOpened = false;
        return true;
    }

    public void BeginOrMoveTextDraft(ScreenPlacement s, Vector2 uv)
    {
        var key = s.BoardStateKey();
        var clamped = ClampUv(uv);
        if (!string.Equals(textDraftBoardKey, key, StringComparison.OrdinalIgnoreCase))
        {
            textDraftBoardKey = key;
            textDraftContent = string.Empty;
            textDraftJustOpened = true;
            textDraftAnchor = clamped;
            textCaretDirty = true;
            textCaretActivitySec = clock.Elapsed.TotalSeconds;
            return;
        }

        if (Vector2.DistanceSquared(textDraftAnchor, clamped) < 1e-7f) return;
        textDraftAnchor = clamped;
        textCaretDirty = true;
        textCaretActivitySec = clock.Elapsed.TotalSeconds;
        if (!string.IsNullOrWhiteSpace(textDraftContent))
            GetOrCreate(key).Dirty = true;
    }

    public void UpdateTextDraft(ScreenPlacement s, string text)
    {
        if (!IsTextDraftOn(s)) return;
        var next = text ?? string.Empty;
        if (next.Length > MaxTextLength)
            next = next[..MaxTextLength];
        if (string.Equals(textDraftContent, next, StringComparison.Ordinal)) return;
        textDraftContent = next;
        textCaretDirty = true;
        textCaretActivitySec = clock.Elapsed.TotalSeconds;
        GetOrCreate(s.BoardStateKey()).Dirty = true;
    }

    public void MarkTextDraftStyleChanged(ScreenPlacement s)
    {
        if (!IsTextDraftOn(s)) return;
        textCaretDirty = true;
        textCaretActivitySec = clock.Elapsed.TotalSeconds;
        if (!string.IsNullOrWhiteSpace(textDraftContent))
            GetOrCreate(s.BoardStateKey()).Dirty = true;
    }

    public bool TryGetTextCaretUv(ScreenPlacement s, out Vector2 topUv, out Vector2 botUv, out bool blinkVisible)
    {
        if (!IsTextDraftOn(s))
        {
            topUv = Vector2.Zero;
            botUv = Vector2.Zero;
            blinkVisible = false;
            return false;
        }

        GetCanvasDims(s, out var w, out var h);
        if (textCaretDirty || cachedCaretW != w || cachedCaretH != h)
        {
            var minDim = MathF.Min(w, h);
            var sizeIdx = Math.Clamp(TextSizeIndex, 0, TextSizes.Length - 1);
            var fontSize = MathF.Max(10f, TextSizes[sizeIdx].SizeNorm * minDim);
            var lineHeight = fontSize * 1.24f;

            var typeface = GetTypeface(TextFontIndex, TextBold, TextItalic);
            using var font = new SKFont(typeface, fontSize)
            {
                Subpixel = true,
                Edging = SKFontEdging.Antialias,
                SkewX = (TextItalic && typeface.FontSlant == SKFontStyleSlant.Upright) ? -0.22f : 0f,
            };
            font.GetFontMetrics(out var metrics);

            var lines = NormalizeText(textDraftContent).Split('\n');
            var lastLineIdx = Math.Clamp(lines.Length - 1, 0, MaxTextLines - 1);
            var lastLine = lines[lastLineIdx];
            var lineW = lastLine.Length > 0 ? font.MeasureText(lastLine) : 0f;

            var anchorX = textDraftAnchor.X * w;
            var gap = lineW > 0f ? 2f : 0f;
            var caretX = Math.Clamp(TextAlign, 0, 2) switch
            {
                1 => anchorX + lineW * 0.5f + gap,
                2 => anchorX + gap,
                _ => anchorX + lineW + gap,
            };

            var firstBaseline = textDraftAnchor.Y * h - metrics.Ascent;
            var lineBaseline = firstBaseline + lastLineIdx * lineHeight;
            var topY = lineBaseline + metrics.Ascent;
            var botY = lineBaseline + metrics.Descent;

            cachedCaretTopUv = new Vector2(caretX / w, topY / h);
            cachedCaretBotUv = new Vector2(caretX / w, botY / h);
            cachedCaretW = w;
            cachedCaretH = h;
            textCaretDirty = false;
        }

        var elapsed = Math.Max(0.0, clock.Elapsed.TotalSeconds - textCaretActivitySec);
        blinkVisible = (elapsed % 1.06) < 0.53;
        topUv = cachedCaretTopUv;
        botUv = cachedCaretBotUv;
        return true;
    }

    public void CommitTextDraft(ScreenPlacement s, string authorTag, CastSync cast)
    {
        if (!IsTextDraftOn(s)) return;
        var key = textDraftBoardKey;
        var normalized = NormalizeText(textDraftContent);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            CancelTextDraft(s);
            return;
        }

        var buf = GetOrCreate(key);
        var stroke = BuildTextDraftStroke(s, buf.NextId++, authorTag ?? string.Empty, normalized);
        if (buf.Strokes.Count >= MaxStrokesPerBoard)
            buf.Strokes.RemoveAt(0);
        buf.Strokes.Add(stroke);

        textDraftBoardKey = string.Empty;
        textDraftContent = string.Empty;
        textDraftJustOpened = false;
        textCaretDirty = true;
        buf.Revision++;
        buf.Dirty = true;

        if (ShouldSync(s))
        {
            buf.LastPublishTicks = clock.ElapsedTicks;
            cast.PublishBoardState(key, SerializeBoard(buf, null), buf.Revision, buf.ClearEpoch, SerializeTombstones(buf));
        }
    }

    public void CancelTextDraft(ScreenPlacement? s = null)
    {
        if (s is not null && !IsTextDraftOn(s)) return;
        if (!HasTextDraft) return;
        if (!string.IsNullOrWhiteSpace(textDraftContent)
            && boards.TryGetValue(textDraftBoardKey, out var buf))
        {
            buf.Dirty = true;
        }
        textDraftBoardKey = string.Empty;
        textDraftContent = string.Empty;
        textDraftJustOpened = false;
        textCaretDirty = true;
    }

    private BoardStroke BuildTextDraftStroke(ScreenPlacement s, int id, string authorTag, string text)
    {
        var sizeIdx = Math.Clamp(TextSizeIndex, 0, TextSizes.Length - 1);
        var fontIdx = Math.Clamp(TextFontIndex, 0, TextFonts.Length - 1);
        return new BoardStroke
        {
            Id = id,
            AuthorTag = authorTag,
            ColorArgb = ActiveColorArgb(s),
            WidthNorm = TextSizes[sizeIdx].SizeNorm,
            IsText = true,
            Text = text,
            TextAnchor = ClampUv(textDraftAnchor),
            FontIndex = fontIdx,
            TextAlign = Math.Clamp(TextAlign, 0, 2),
            TextBold = TextBold,
            TextItalic = TextItalic,
            TextUnderline = TextUnderline,
        };
    }

    private static string NormalizeText(string raw)
    {
        var normalized = (raw ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');
        if (normalized.Length > MaxTextLength)
            normalized = normalized[..MaxTextLength];
        return normalized;
    }

    private static SKTypeface GetTypeface(int fontIdx, bool bold, bool italic)
    {
        var idx = Math.Clamp(fontIdx, 0, TextFonts.Length - 1);
        return typefaceCache.GetOrAdd((idx, bold, italic), static key =>
        {
            var style = (key.Bold, key.Italic) switch
            {
                (true, true) => SKFontStyle.BoldItalic,
                (true, false) => SKFontStyle.Bold,
                (false, true) => SKFontStyle.Italic,
                _ => SKFontStyle.Normal,
            };
            return SKTypeface.FromFamilyName(TextFonts[key.FontIdx].Family, style) ?? SKTypeface.Default;
        });
    }

    public uint ActiveColorArgb(ScreenPlacement s)
    {
        if (UseCustomColor)
        {
            var r = (uint)Math.Clamp((int)MathF.Round(CustomColor.X * 255f), 0, 255);
            var g = (uint)Math.Clamp((int)MathF.Round(CustomColor.Y * 255f), 0, 255);
            var b = (uint)Math.Clamp((int)MathF.Round(CustomColor.Z * 255f), 0, 255);
            return 0xFF000000u | (r << 16) | (g << 8) | b;
        }

        var idx = Math.Clamp(PaletteIndex, 0, Palette.Length - 1);
        if (idx == Palette.Length - 1)
        {
            var isLightBoard = s.Kind == ScreenPlacement.EmitterKind.Whiteboard
                               && s.BoardStyle == ScreenPlacement.BoardSurface.MatteWhite;
            return isLightBoard ? 0xFF141418u : 0xFFF5F5F7u;
        }

        return Palette[idx].Argb;
    }

    public float ActiveWidthNorm()
    {
        var idx = Math.Clamp(SizeIndex, 0, BrushSizes.Length - 1);
        var w = BrushSizes[idx].WidthNorm;
        return EraserMode ? w * 1.8f : w;
    }

    public bool CanDraw(ScreenPlacement s, bool isHostOrEditor, CastSync cast)
    {
        if (!s.Enabled || !s.Powered) return false;
        if (s.Kind is not (ScreenPlacement.EmitterKind.Whiteboard or ScreenPlacement.EmitterKind.Video))
            return false;

        var key = s.BoardStateKey();
        var mode = cast.EffectiveDrawMode(s);
        return mode switch
        {
            ScreenPlacement.DrawPermission.Everyone => true,
            ScreenPlacement.DrawPermission.Editors => isHostOrEditor || cast.HasDrawGrant(key, cast.LocalTag),
            _ => cast.HasDrawGrant(key, cast.LocalTag),
        };
    }

    public bool HasStrokes(ScreenPlacement s)
    {
        var key = s.BoardStateKey();
        if (activeStroke is not null && string.Equals(activeBoardKey, key, StringComparison.OrdinalIgnoreCase))
            return true;
        if (IsTextDraftOn(s) && !string.IsNullOrWhiteSpace(textDraftContent))
            return true;
        return boards.TryGetValue(key, out var buf) && buf.Strokes.Count > 0;
    }

    public BoardStroke? GetLivePreviewStroke(ScreenPlacement s, out bool isActiveDrag)
    {
        var key = s.BoardStateKey();
        if (activeStroke is not null
            && !activeStroke.IsEraser
            && string.Equals(activeBoardKey, key, StringComparison.OrdinalIgnoreCase))
        {
            isActiveDrag = true;
            return activeStroke;
        }

        if (bridgeStroke is not null
            && !bridgeStroke.IsEraser
            && string.Equals(bridgeBoardKey, key, StringComparison.OrdinalIgnoreCase))
        {
            if (boards.TryGetValue(key, out var buf) && buf.UploadedRev >= bridgeRev)
            {
                bridgeStroke = null;
                bridgeBoardKey = string.Empty;
                isActiveDrag = false;
                return null;
            }
            isActiveDrag = false;
            return bridgeStroke;
        }

        isActiveDrag = false;
        return null;
    }

    public static void GetInnerClipUv(ScreenPlacement s, out float padU, out float padV)
    {
        if (s.Kind != ScreenPlacement.EmitterKind.Whiteboard || s.BoardFrame == ScreenPlacement.BoardFrameStyle.None)
        {
            padU = 0f;
            padV = 0f;
            return;
        }

        GetCanvasDims(s, out var w, out var h);
        var minDim = MathF.Min(w, h);
        var border = Math.Clamp(MathF.Round(minDim * 0.036f), 14f, 28f);
        padU = Math.Clamp(border / w, 0f, 0.25f);
        padV = Math.Clamp(border / h, 0f, 0.25f);
    }

    public void BeginStroke(ScreenPlacement s, Vector2 uv, string authorTag)
    {
        var key = s.BoardStateKey();
        var buf = GetOrCreate(key);
        activeBoardKey = key;
        activeStroke = new BoardStroke
        {
            Id = buf.NextId++,
            AuthorTag = authorTag ?? string.Empty,
            ColorArgb = ActiveColorArgb(s),
            WidthNorm = ActiveWidthNorm(),
            IsEraser = EraserMode,
            Points = new List<Vector2>(32) { ClampUv(uv) },
        };
        if (activeStroke.IsEraser)
            buf.Dirty = true;
    }

    public void AppendStrokePoint(ScreenPlacement s, Vector2 uv, CastSync cast)
    {
        if (activeStroke is null) return;
        var key = s.BoardStateKey();
        if (!string.Equals(activeBoardKey, key, StringComparison.OrdinalIgnoreCase)) return;

        var clamped = ClampUv(uv);
        var last = activeStroke.Points[^1];
        if (Vector2.Distance(last, clamped) < MinAppendStepUv) return;

        activeStroke.Points.Add(clamped);
        var buf = GetOrCreate(key);
        if (activeStroke.IsEraser)
            buf.Dirty = true;

        if (ShouldSync(s))
        {
            var elapsedMs = (clock.ElapsedTicks - buf.LastPublishTicks) * 1000.0 / Stopwatch.Frequency;
            if (elapsedMs >= LiveDragPublishIntervalMs)
            {
                buf.LastPublishTicks = clock.ElapsedTicks;
                buf.Revision++;
                var liveSnap = new BoardStroke
                {
                    Id = activeStroke.Id,
                    AuthorTag = activeStroke.AuthorTag,
                    ColorArgb = activeStroke.ColorArgb,
                    WidthNorm = activeStroke.WidthNorm,
                    IsEraser = activeStroke.IsEraser,
                    Points = activeStroke.Points.Count > 2
                        ? SimplifyRdp(activeStroke.Points, SimplifyEpsilonUv)
                        : activeStroke.Points,
                };
                cast.PublishBoardState(key, SerializeBoard(buf, liveSnap), buf.Revision, buf.ClearEpoch, SerializeTombstones(buf));
            }
        }
    }

    public void EndStroke(ScreenPlacement s, CastSync cast)
    {
        if (activeStroke is null) return;
        var key = activeBoardKey;
        var buf = GetOrCreate(key);

        if (activeStroke.Points.Count > 2)
            activeStroke.Points = SimplifyRdp(activeStroke.Points, SimplifyEpsilonUv);

        if (buf.Strokes.Count >= MaxStrokesPerBoard)
            buf.Strokes.RemoveAt(0);
        buf.Strokes.Add(activeStroke);

        buf.Revision++;
        if (!activeStroke.IsEraser)
        {
            bridgeBoardKey = key;
            bridgeStroke = activeStroke;
            bridgeRev = buf.Revision;
        }

        activeStroke = null;
        activeBoardKey = string.Empty;
        buf.Dirty = true;

        if (ShouldSync(s))
        {
            buf.LastPublishTicks = clock.ElapsedTicks;
            cast.PublishBoardState(key, SerializeBoard(buf, null), buf.Revision, buf.ClearEpoch, SerializeTombstones(buf));
        }
    }

    public void UndoLast(ScreenPlacement s, string authorTag, bool canUndoAny, CastSync cast)
    {
        var key = s.BoardStateKey();
        if (!boards.TryGetValue(key, out var buf) || buf.Strokes.Count == 0) return;

        var removeIdx = -1;
        for (var i = buf.Strokes.Count - 1; i >= 0; i--)
        {
            if (string.Equals(buf.Strokes[i].AuthorTag, authorTag, StringComparison.Ordinal))
            {
                removeIdx = i;
                break;
            }
        }

        if (removeIdx < 0 && canUndoAny)
            removeIdx = buf.Strokes.Count - 1;

        if (removeIdx < 0) return;

        var removed = buf.Strokes[removeIdx];
        buf.Strokes.RemoveAt(removeIdx);
        AddTombstone(buf, StrokeKey(removed));
        buf.Revision++;
        buf.Dirty = true;

        if (ShouldSync(s))
        {
            buf.LastPublishTicks = clock.ElapsedTicks;
            cast.PublishBoardState(key, SerializeBoard(buf, null), buf.Revision, buf.ClearEpoch, SerializeTombstones(buf));
        }
    }

    public void ClearBoard(ScreenPlacement s, CastSync cast)
    {
        var key = s.BoardStateKey();
        if (string.Equals(activeBoardKey, key, StringComparison.OrdinalIgnoreCase))
        {
            activeStroke = null;
            activeBoardKey = string.Empty;
        }
        if (string.Equals(bridgeBoardKey, key, StringComparison.OrdinalIgnoreCase))
        {
            bridgeStroke = null;
            bridgeBoardKey = string.Empty;
            bridgeRev = 0;
        }
        if (IsTextDraftOn(s))
        {
            textDraftBoardKey = string.Empty;
            textDraftContent = string.Empty;
            textDraftJustOpened = false;
            textCaretDirty = true;
        }

        var buf = GetOrCreate(key);
        buf.ClearEpoch++;
        buf.Strokes.Clear();
        buf.Tombstones.Clear();
        buf.TombstoneOrder.Clear();
        buf.ReconcileDueTicks = 0;
        buf.Revision++;
        buf.Dirty = true;

        if (s.Kind == ScreenPlacement.EmitterKind.Video)
        {
            buf.Wrap?.Dispose();
            buf.Wrap = null;
        }

        if (ShouldSync(s))
        {
            buf.LastPublishTicks = clock.ElapsedTicks;
            cast.PublishBoardState(key, new JArray(), buf.Revision, buf.ClearEpoch, new JArray());
        }
    }

    private static string StrokeKey(BoardStroke s) => $"{s.AuthorTag}:{s.Id}";

    private static void AddTombstone(BoardBuffer buf, string tKey)
    {
        if (string.IsNullOrEmpty(tKey)) return;
        if (buf.Tombstones.Add(tKey))
        {
            buf.TombstoneOrder.Enqueue(tKey);
            while (buf.TombstoneOrder.Count > MaxTombstonesPerBoard)
                buf.Tombstones.Remove(buf.TombstoneOrder.Dequeue());
        }
        var colon = tKey.LastIndexOf(':');
        if (colon >= 0 && colon + 1 < tKey.Length
            && int.TryParse(tKey[(colon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedId))
        {
            buf.NextId = Math.Max(buf.NextId, parsedId + 1);
        }
    }

    private static JArray SerializeTombstones(BoardBuffer buf)
    {
        var arr = new JArray();
        foreach (var t in buf.Tombstones)
            arr.Add(t);
        return arr;
    }

    public void ApplyRemoteBoard(
        string key,
        JArray strokesJson,
        int rev,
        int clearEpoch,
        bool hasClearEpoch,
        JArray? tombstonesJson,
        string localTag)
    {
        if (string.IsNullOrEmpty(key)) return;
        var buf = GetOrCreate(key);

        if (hasClearEpoch && clearEpoch < buf.ClearEpoch)
            return;

        if (strokesJson.Count == 0)
        {
            buf.ClearEpoch = hasClearEpoch ? Math.Max(buf.ClearEpoch, clearEpoch) : buf.ClearEpoch + 1;
            buf.Strokes.Clear();
            buf.Tombstones.Clear();
            buf.TombstoneOrder.Clear();
            buf.ReconcileDueTicks = 0;
            buf.Revision = Math.Max(buf.Revision, rev) + 1;
            buf.Dirty = true;
            return;
        }

        if (hasClearEpoch && clearEpoch > buf.ClearEpoch)
        {
            buf.ClearEpoch = clearEpoch;
            buf.Strokes.Clear();
            buf.Tombstones.Clear();
            buf.TombstoneOrder.Clear();
            buf.ReconcileDueTicks = 0;
        }

        if (tombstonesJson is not null)
        {
            for (var i = 0; i < tombstonesJson.Count; i++)
            {
                var t = tombstonesJson[i].Value<string>();
                if (!string.IsNullOrEmpty(t))
                    AddTombstone(buf, t);
            }
        }

        var parsed = DeserializeBoard(strokesJson);
        var incomingKeys = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < parsed.Count; i++)
        {
            var sk = StrokeKey(parsed[i]);
            if (!buf.Tombstones.Contains(sk))
                incomingKeys.Add(sk);
        }

        for (var i = buf.Strokes.Count - 1; i >= 0; i--)
        {
            if (buf.Tombstones.Contains(StrokeKey(buf.Strokes[i])))
                buf.Strokes.RemoveAt(i);
        }

        var existingIdx = new Dictionary<string, int>(buf.Strokes.Count, StringComparer.Ordinal);
        for (var i = 0; i < buf.Strokes.Count; i++)
            existingIdx[StrokeKey(buf.Strokes[i])] = i;

        var maxId = 0;
        for (var i = 0; i < parsed.Count; i++)
        {
            var p = parsed[i];
            if (p.Id > maxId) maxId = p.Id;
            var sk = StrokeKey(p);
            if (buf.Tombstones.Contains(sk)) continue;
            if (existingIdx.TryGetValue(sk, out var idx))
            {
                buf.Strokes[idx] = p;
            }
            else
            {
                existingIdx[sk] = buf.Strokes.Count;
                buf.Strokes.Add(p);
            }
        }

        while (buf.Strokes.Count > MaxStrokesPerBoard)
            buf.Strokes.RemoveAt(0);

        buf.NextId = Math.Max(buf.NextId, maxId + 1);
        buf.Revision = Math.Max(buf.Revision, rev) + 1;
        buf.Dirty = true;

        if (!string.IsNullOrEmpty(localTag) && buf.ReconcileDueTicks == 0)
        {
            var sinceLastMs = (clock.ElapsedTicks - buf.LastReconcileTicks) * 1000.0 / Stopwatch.Frequency;
            if (sinceLastMs >= ReconcileCooldownMs)
            {
                for (var i = 0; i < buf.Strokes.Count; i++)
                {
                    var s = buf.Strokes[i];
                    if (string.Equals(s.AuthorTag, localTag, StringComparison.Ordinal)
                        && !incomingKeys.Contains(StrokeKey(s)))
                    {
                        buf.ReconcileDueTicks = clock.ElapsedTicks
                            + (long)(Stopwatch.Frequency * (ReconcileDelayMs / 1000.0));
                        break;
                    }
                }
            }
        }
    }

    public void Tick(IReadOnlyList<ScreenPlacement> screens, CastSync cast)
    {
        if (boards.Count == 0) return;
        var now = clock.ElapsedTicks;
        foreach (var (key, buf) in boards)
        {
            if (buf.ReconcileDueTicks <= 0 || now < buf.ReconcileDueTicks) continue;
            buf.ReconcileDueTicks = 0;

            ScreenPlacement? matched = null;
            for (var i = 0; i < screens.Count; i++)
            {
                if (string.Equals(screens[i].BoardStateKey(), key, StringComparison.OrdinalIgnoreCase))
                {
                    matched = screens[i];
                    break;
                }
            }

            if (matched is not null && ShouldSync(matched))
            {
                buf.LastReconcileTicks = now;
                buf.LastPublishTicks = now;
                buf.Revision++;
                cast.PublishBoardState(key, SerializeBoard(buf, null), buf.Revision, buf.ClearEpoch, SerializeTombstones(buf));
            }
        }
    }

    public void OnTrackChanged(IReadOnlyList<ScreenPlacement> screens, CastSync cast)
    {
        for (var i = 0; i < screens.Count; i++)
        {
            var s = screens[i];
            if (s.Kind != ScreenPlacement.EmitterKind.Video || !s.ClearDrawingOnTrackChange)
                continue;
            if (HasStrokes(s))
                ClearBoard(s, cast);
        }
    }

    private static void GetCanvasDims(ScreenPlacement s, out int targetW, out int targetH)
    {
        var aspect = s.Height > 0.01f ? Math.Clamp(s.Width / s.Height, 0.25f, 4.0f) : (16f / 9f);
        if (aspect >= 1f)
        {
            targetW = MaxCanvasEdge;
            targetH = Math.Clamp((int)MathF.Round(MaxCanvasEdge / aspect), MinCanvasEdge, MaxCanvasEdge);
        }
        else
        {
            targetH = MaxCanvasEdge;
            targetW = Math.Clamp((int)MathF.Round(MaxCanvasEdge * aspect), MinCanvasEdge, MaxCanvasEdge);
        }
        targetW = Math.Max(4, (targetW / 4) * 4);
        targetH = Math.Max(4, (targetH / 4) * 4);
    }

    public nint GetTextureHandle(ScreenPlacement s, bool isStandaloneWhiteboard)
    {
        var key = s.BoardStateKey();
        boards.TryGetValue(key, out var buf);
        var hasActive = activeStroke is not null
                        && string.Equals(activeBoardKey, key, StringComparison.OrdinalIgnoreCase);
        var hasActiveEraser = hasActive && activeStroke!.IsEraser;
        var hasActiveText = IsTextDraftOn(s) && !string.IsNullOrWhiteSpace(textDraftContent);

        if (!isStandaloneWhiteboard && (buf is null || (buf.Strokes.Count == 0 && !hasActive && !hasActiveText)))
        {
            if (buf?.Wrap is not null)
            {
                buf.Wrap.Dispose();
                buf.Wrap = null;
            }
            return 0;
        }

        buf ??= GetOrCreate(key);

        byte[]? readyBgra = null;
        byte[]? readyInkBgra = null;
        int readyW = 0, readyH = 0, readyRev = 0;
        var readySurface = ScreenPlacement.BoardSurface.MatteWhite;
        var readyInk = ScreenPlacement.BoardInkStyle.Marker;
        var readyFrame = ScreenPlacement.BoardFrameStyle.Aluminum;
        var readyTray = true;
        lock (buf.RenderLock)
        {
            if (buf.ReadyBgra is not null)
            {
                readyBgra = buf.ReadyBgra;
                readyInkBgra = buf.ReadyInkBgra;
                readyW = buf.ReadyW;
                readyH = buf.ReadyH;
                readyRev = buf.ReadyRev;
                readySurface = buf.ReadySurface;
                readyInk = buf.ReadyInk;
                readyFrame = buf.ReadyFrame;
                readyTray = buf.ReadyTray;
                buf.ReadyBgra = null;
                buf.ReadyInkBgra = null;
            }
        }
        if (readyBgra is not null)
        {
            var uploaded = ImageDecode.Upload(readyBgra, readyW, readyH, $"DesCast board {key}");
            var old = buf.Wrap;
            buf.Wrap = uploaded;
            old?.Dispose();
            buf.TexW = readyW;
            buf.TexH = readyH;
            buf.InkBgra = readyInkBgra;
            buf.InkW = readyW;
            buf.InkH = readyH;
            buf.LastSurface = readySurface;
            buf.LastInk = readyInk;
            buf.LastFrame = readyFrame;
            buf.LastTray = readyTray;
            buf.UploadedRev = readyRev;
            if (bridgeStroke is not null
                && string.Equals(bridgeBoardKey, key, StringComparison.OrdinalIgnoreCase)
                && buf.UploadedRev >= bridgeRev)
            {
                bridgeStroke = null;
                bridgeBoardKey = string.Empty;
            }
        }

        GetCanvasDims(s, out var targetW, out var targetH);

        var surfaceChanged = isStandaloneWhiteboard
            && (buf.LastSurface != s.BoardStyle
                || buf.LastInk != s.BoardInk
                || buf.LastFrame != s.BoardFrame
                || buf.LastTray != s.BoardTray);
        var sizeChanged = buf.TexW != targetW || buf.TexH != targetH;
        var wantsRender = buf.Wrap is null || buf.Dirty || surfaceChanged || sizeChanged;

        if (wantsRender && (!hasActive || hasActiveEraser || buf.Wrap is null || surfaceChanged || sizeChanged || buf.Dirty))
        {
            var elapsedMs = (clock.ElapsedTicks - buf.LastRenderTicks) * 1000.0 / Stopwatch.Frequency;
            var throttleBlocked = buf.Wrap is not null && !surfaceChanged && !sizeChanged
                                  && ((hasActiveEraser && elapsedMs < LiveEraserRenderIntervalMs)
                                      || (hasActiveText && !hasActiveEraser && elapsedMs < LiveTextRenderIntervalMs));
            if (!throttleBlocked)
            {
                var startWorker = false;
                lock (buf.RenderLock)
                {
                    if (buf.RenderInFlight)
                    {
                        buf.RenderQueued = true;
                    }
                    else
                    {
                        buf.RenderInFlight = true;
                        buf.RenderQueued = false;
                        startWorker = true;
                    }
                }

                if (startWorker)
                {
                    buf.LastRenderTicks = clock.ElapsedTicks;
                    buf.Dirty = false;

                    var snapStrokes = CloneStrokes(buf.Strokes);
                    BoardStroke? snapLive = hasActiveEraser
                        ? CloneStroke(activeStroke!)
                        : hasActiveText
                            ? BuildTextDraftStroke(s, 0, string.Empty, NormalizeText(textDraftContent))
                            : null;
                    var snapW = targetW;
                    var snapH = targetH;
                    var snapStandalone = isStandaloneWhiteboard;
                    var snapSurface = s.BoardStyle;
                    var snapInk = s.BoardInk;
                    var snapFrame = s.BoardFrame;
                    var snapTray = s.BoardTray;
                    var snapRev = buf.Revision;
                    var targetBuf = buf;

                    Task.Run(() =>
                    {
                        byte[]? bgra = null;
                        byte[]? inkBgra = null;
                        try
                        {
                            if (!disposed && !targetBuf.Disposed)
                                (bgra, inkBgra) = RenderBoardBitmaps(snapW, snapH, snapStandalone, snapSurface, snapInk, snapFrame, snapTray, snapStrokes, snapLive);
                        }
                        catch
                        {

                        }
                        finally
                        {
                            lock (targetBuf.RenderLock)
                            {
                                targetBuf.RenderInFlight = false;
                                if (bgra is not null && !disposed && !targetBuf.Disposed)
                                {
                                    targetBuf.ReadyBgra = bgra;
                                    targetBuf.ReadyInkBgra = inkBgra;
                                    targetBuf.ReadyW = snapW;
                                    targetBuf.ReadyH = snapH;
                                    targetBuf.ReadyRev = snapRev;
                                    targetBuf.ReadySurface = snapSurface;
                                    targetBuf.ReadyInk = snapInk;
                                    targetBuf.ReadyFrame = snapFrame;
                                    targetBuf.ReadyTray = snapTray;
                                }
                                if (targetBuf.RenderQueued)
                                {
                                    targetBuf.RenderQueued = false;
                                    if (!disposed && !targetBuf.Disposed)
                                        targetBuf.Dirty = true;
                                }
                            }
                        }
                    });
                }
            }
        }

        return buf.Wrap is not null ? (nint)buf.Wrap.Handle.Handle : 0;
    }

    private static List<BoardStroke> CloneStrokes(List<BoardStroke> src)
    {
        var copy = new List<BoardStroke>(src.Count);
        for (var i = 0; i < src.Count; i++)
            copy.Add(CloneStroke(src[i]));
        return copy;
    }

    private static BoardStroke CloneStroke(BoardStroke s) => new()
    {
        Id = s.Id,
        AuthorTag = s.AuthorTag,
        ColorArgb = s.ColorArgb,
        WidthNorm = s.WidthNorm,
        IsEraser = s.IsEraser,
        IsText = s.IsText,
        Text = s.Text,
        TextAnchor = s.TextAnchor,
        FontIndex = s.FontIndex,
        TextAlign = s.TextAlign,
        TextBold = s.TextBold,
        TextItalic = s.TextItalic,
        TextUnderline = s.TextUnderline,
        IsStamp = s.IsStamp,
        StampId = s.StampId,
        StampRotationDeg = s.StampRotationDeg,
        StampFlipX = s.StampFlipX,
        Points = new List<Vector2>(s.Points),
    };

    private static (byte[] FullBgra, byte[] InkBgra) RenderBoardBitmaps(
        int w,
        int h,
        bool isStandaloneWhiteboard,
        ScreenPlacement.BoardSurface surface,
        ScreenPlacement.BoardInkStyle inkStyle,
        ScreenPlacement.BoardFrameStyle frameStyle,
        bool showTray,
        List<BoardStroke> strokes,
        BoardStroke? liveStroke)
    {
        var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        using var inkBmp = new SKBitmap(info);
        using var inkCanvas = new SKCanvas(inkBmp);
        inkCanvas.Clear(SKColors.Transparent);

        var minDim = MathF.Min(w, h);
        var hasFrame = isStandaloneWhiteboard && frameStyle != ScreenPlacement.BoardFrameStyle.None;
        var border = hasFrame ? Math.Clamp(MathF.Round(minDim * 0.036f), 14f, 28f) : 0f;
        var innerRect = new SKRect(border, border, w - border, h - border);

        using var paint = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round,
            IsAntialias = true,
        };
        using var builder = new SKPathBuilder();

        if (isStandaloneWhiteboard)
        {
            inkCanvas.Save();
            inkCanvas.ClipRect(innerRect);
            for (var i = 0; i < strokes.Count; i++)
                DrawStrokeSkia(inkCanvas, paint, builder, strokes[i], w, h, minDim, isStandaloneWhiteboard: true, inkStyle);
            if (liveStroke is not null)
                DrawStrokeSkia(inkCanvas, paint, builder, liveStroke, w, h, minDim, isStandaloneWhiteboard: true, inkStyle);
            inkCanvas.Restore();

            var inkBgra = ImageDecode.ToBgra(inkBmp);
            using var fullBmp = ComposeStandaloneBitmap(w, h, minDim, border, innerRect, surface, frameStyle, showTray, hasFrame, inkBmp);
            return (ImageDecode.ToBgra(fullBmp), inkBgra);
        }
        else
        {
            for (var i = 0; i < strokes.Count; i++)
                DrawStrokeSkia(inkCanvas, paint, builder, strokes[i], w, h, minDim, isStandaloneWhiteboard: false, ScreenPlacement.BoardInkStyle.None);
            if (liveStroke is not null)
                DrawStrokeSkia(inkCanvas, paint, builder, liveStroke, w, h, minDim, isStandaloneWhiteboard: false, ScreenPlacement.BoardInkStyle.None);

            var inkBgra = ImageDecode.ToBgra(inkBmp);
            return (inkBgra, inkBgra);
        }
    }

    private static SKBitmap RenderBoardToSkBitmap(
        int w,
        int h,
        bool isStandaloneWhiteboard,
        ScreenPlacement.BoardSurface surface,
        ScreenPlacement.BoardInkStyle inkStyle,
        ScreenPlacement.BoardFrameStyle frameStyle,
        bool showTray,
        List<BoardStroke> strokes,
        BoardStroke? liveStroke)
    {
        var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        using var inkBmp = new SKBitmap(info);
        using var inkCanvas = new SKCanvas(inkBmp);
        inkCanvas.Clear(SKColors.Transparent);

        var minDim = MathF.Min(w, h);
        var hasFrame = isStandaloneWhiteboard && frameStyle != ScreenPlacement.BoardFrameStyle.None;
        var border = hasFrame ? Math.Clamp(MathF.Round(minDim * 0.036f), 14f, 28f) : 0f;
        var innerRect = new SKRect(border, border, w - border, h - border);

        using var paint = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round,
            IsAntialias = true,
        };
        using var builder = new SKPathBuilder();

        if (isStandaloneWhiteboard)
        {
            inkCanvas.Save();
            inkCanvas.ClipRect(innerRect);
            for (var i = 0; i < strokes.Count; i++)
                DrawStrokeSkia(inkCanvas, paint, builder, strokes[i], w, h, minDim, isStandaloneWhiteboard: true, inkStyle);
            if (liveStroke is not null)
                DrawStrokeSkia(inkCanvas, paint, builder, liveStroke, w, h, minDim, isStandaloneWhiteboard: true, inkStyle);
            inkCanvas.Restore();

            return ComposeStandaloneBitmap(w, h, minDim, border, innerRect, surface, frameStyle, showTray, hasFrame, inkBmp);
        }

        var outBmp = new SKBitmap(info);
        using var outCanvas = new SKCanvas(outBmp);
        outCanvas.Clear(SKColors.Transparent);
        for (var i = 0; i < strokes.Count; i++)
            DrawStrokeSkia(outCanvas, paint, builder, strokes[i], w, h, minDim, isStandaloneWhiteboard: false, ScreenPlacement.BoardInkStyle.None);
        if (liveStroke is not null)
            DrawStrokeSkia(outCanvas, paint, builder, liveStroke, w, h, minDim, isStandaloneWhiteboard: false, ScreenPlacement.BoardInkStyle.None);
        return outBmp;
    }

    private static SKBitmap ComposeStandaloneBitmap(
        int w,
        int h,
        float minDim,
        float border,
        SKRect innerRect,
        ScreenPlacement.BoardSurface surface,
        ScreenPlacement.BoardFrameStyle frameStyle,
        bool showTray,
        bool hasFrame,
        SKBitmap inkBmp)
    {
        var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        var bmp = new SKBitmap(info);
        using var canvas = new SKCanvas(bmp);

        var (bgTop, bgBot) = surface switch
        {
            ScreenPlacement.BoardSurface.Chalkboard => (new SKColor(0x24, 0x37, 0x2C, 0xFF), new SKColor(0x1B, 0x2B, 0x22, 0xFF)),
            ScreenPlacement.BoardSurface.DarkSlate => (new SKColor(0x1E, 0x24, 0x30, 0xFF), new SKColor(0x14, 0x19, 0x22, 0xFF)),
            _ => (new SKColor(0xF6, 0xF8, 0xFA, 0xFF), new SKColor(0xE9, 0xED, 0xF2, 0xFF)),
        };

        using var bgShader = SKShader.CreateLinearGradient(
            new SKPoint(0f, 0f),
            new SKPoint(0f, h),
            new[] { bgTop, bgBot },
            null,
            SKShaderTileMode.Clamp);
        using var bgPaint = new SKPaint { Shader = bgShader, Style = SKPaintStyle.Fill };
        canvas.DrawRect(0f, 0f, w, h, bgPaint);

        using var inkImg = SKImage.FromBitmap(inkBmp);
        canvas.DrawImage(inkImg, 0f, 0f, SKSamplingOptions.Default);

        if (hasFrame)
            DrawBoardFrameAndTray(canvas, w, h, minDim, border, innerRect, surface, frameStyle, showTray);

        return bmp;
    }

    private static void DrawBoardFrameAndTray(
        SKCanvas canvas,
        int w,
        int h,
        float minDim,
        float border,
        SKRect inner,
        ScreenPlacement.BoardSurface surface,
        ScreenPlacement.BoardFrameStyle frameStyle,
        bool showTray)
    {

        using (var shadowPaint = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = false })
        {
            var sh = MathF.Max(4f, border * 0.30f);
            using var topSh = SKShader.CreateLinearGradient(
                new SKPoint(inner.Left, inner.Top),
                new SKPoint(inner.Left, inner.Top + sh),
                new[] { new SKColor(0x00, 0x00, 0x00, 0x42), SKColors.Transparent },
                null,
                SKShaderTileMode.Clamp);
            shadowPaint.Shader = topSh;
            canvas.DrawRect(inner.Left, inner.Top, inner.Width, sh, shadowPaint);

            using var leftSh = SKShader.CreateLinearGradient(
                new SKPoint(inner.Left, inner.Top),
                new SKPoint(inner.Left + sh, inner.Top),
                new[] { new SKColor(0x00, 0x00, 0x00, 0x34), SKColors.Transparent },
                null,
                SKShaderTileMode.Clamp);
            shadowPaint.Shader = leftSh;
            canvas.DrawRect(inner.Left, inner.Top, sh, inner.Height, shadowPaint);
        }

        var (cLight, cMid, cDark, seamCol, innerHi) = frameStyle switch
        {
            ScreenPlacement.BoardFrameStyle.MatteBlack => (
                new SKColor(0x2C, 0x30, 0x38, 0xFF),
                new SKColor(0x1C, 0x1F, 0x25, 0xFF),
                new SKColor(0x12, 0x14, 0x18, 0xFF),
                new SKColor(0x08, 0x09, 0x0C, 0xFF),
                new SKColor(0x46, 0x4C, 0x56, 0x80)),
            ScreenPlacement.BoardFrameStyle.Wood => (
                new SKColor(0x7D, 0x53, 0x32, 0xFF),
                new SKColor(0x5E, 0x3C, 0x22, 0xFF),
                new SKColor(0x47, 0x2B, 0x17, 0xFF),
                new SKColor(0x2B, 0x18, 0x0B, 0xFF),
                new SKColor(0x9E, 0x70, 0x48, 0x70)),
            _ => (
                new SKColor(0xDC, 0xE1, 0xE8, 0xFF),
                new SKColor(0xB6, 0xBD, 0xC7, 0xFF),
                new SKColor(0x8E, 0x96, 0xA2, 0xFF),
                new SKColor(0x64, 0x6B, 0x76, 0xFF),
                new SKColor(0xF5, 0xF7, 0xFA, 0xB0)),
        };

        using var railBuilder = new SKPathBuilder();
        using var railPaint = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true };

        void DrawRail(SKPoint a, SKPoint b, SKPoint c, SKPoint d, SKPoint grad0, SKPoint grad1, SKColor g0, SKColor g1, SKColor g2)
        {
            railBuilder.Reset();
            railBuilder.MoveTo(a);
            railBuilder.LineTo(b);
            railBuilder.LineTo(c);
            railBuilder.LineTo(d);
            railBuilder.Close();
            using var path = railBuilder.Detach();
            using var shader = SKShader.CreateLinearGradient(
                grad0, grad1, new[] { g0, g1, g2 }, new[] { 0f, 0.55f, 1f }, SKShaderTileMode.Clamp);
            railPaint.Shader = shader;
            canvas.DrawPath(path, railPaint);
        }

        DrawRail(new(0, 0), new(w, 0), new(inner.Right, inner.Top), new(inner.Left, inner.Top),
                 new(0, 0), new(0, border), cDark, cLight, cMid);
        DrawRail(new(0, h), new(w, h), new(inner.Right, inner.Bottom), new(inner.Left, inner.Bottom),
                 new(0, inner.Bottom), new(0, h), cLight, cMid, cDark);
        DrawRail(new(0, 0), new(inner.Left, inner.Top), new(inner.Left, inner.Bottom), new(0, h),
                 new(0, 0), new(border, 0), cDark, cLight, cMid);
        DrawRail(new(w, 0), new(inner.Right, inner.Top), new(inner.Right, inner.Bottom), new(w, h),
                 new(inner.Right, 0), new(w, 0), cLight, cMid, cDark);

        if (frameStyle == ScreenPlacement.BoardFrameStyle.Wood)
        {
            using var grain = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1.2f,
                Color = new SKColor(0x36, 0x1E, 0x0D, 0x45),
                IsAntialias = true,
            };
            for (var gi = 0; gi < 4; gi++)
            {
                var off = border * (0.18f + gi * 0.21f);
                canvas.DrawLine(off, off, w - off, off, grain);
                canvas.DrawLine(off, h - off, w - off, h - off, grain);
                canvas.DrawLine(off, off, off, h - off, grain);
                canvas.DrawLine(w - off, off, w - off, h - off, grain);
            }
        }

        using (var linePaint = new SKPaint { Style = SKPaintStyle.Stroke, StrokeWidth = 1.2f, Color = seamCol, IsAntialias = true })
        {
            canvas.DrawLine(0, 0, inner.Left, inner.Top, linePaint);
            canvas.DrawLine(w, 0, inner.Right, inner.Top, linePaint);
            canvas.DrawLine(0, h, inner.Left, inner.Bottom, linePaint);
            canvas.DrawLine(w, h, inner.Right, inner.Bottom, linePaint);
            canvas.DrawRect(inner, linePaint);
        }
        using (var hiPaint = new SKPaint { Style = SKPaintStyle.Stroke, StrokeWidth = 1f, Color = innerHi, IsAntialias = false })
        {
            canvas.DrawRect(inner.Left - 1.5f, inner.Top - 1.5f, inner.Width + 3f, inner.Height + 3f, hiPaint);
        }
        using (var outerPaint = new SKPaint { Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f, Color = cDark, IsAntialias = false })
        {
            canvas.DrawRect(0.75f, 0.75f, w - 1.5f, h - 1.5f, outerPaint);
        }

        if (!showTray) return;

        var trayW = Math.Clamp(w * 0.36f, 160f, 360f);
        var trayH = Math.Clamp(border * 0.72f, 10f, 20f);
        var trayX = Math.Clamp(w * 0.50f, inner.Left + 24f, inner.Right - trayW - 24f);
        var trayY = inner.Bottom - trayH * 0.22f;
        var trayRect = new SKRect(trayX, trayY, trayX + trayW, trayY + trayH);

        using (var tShadow = new SKPaint { Style = SKPaintStyle.Fill, Color = new SKColor(0x00, 0x00, 0x00, 0x48), IsAntialias = true })
            canvas.DrawRoundRect(new SKRect(trayX + 3f, trayY + 4f, trayX + trayW + 3f, trayY + trayH + 4f), 3f, 3f, tShadow);

        var propBaseY = trayY + 1f;
        if (surface == ScreenPlacement.BoardSurface.Chalkboard)
        {
            DrawChalkStick(canvas, trayX + trayW * 0.14f, propBaseY, trayW * 0.19f, Math.Clamp(border * 0.34f, 6f, 10f), new SKColor(0xF2, 0xF2, 0xEE, 0xFF));
            DrawChalkStick(canvas, trayX + trayW * 0.39f, propBaseY, trayW * 0.16f, Math.Clamp(border * 0.34f, 6f, 10f), new SKColor(0xF4, 0xDC, 0x7A, 0xFF));
            DrawEraserBlock(canvas, trayX + trayW * 0.66f, propBaseY, trayW * 0.22f, Math.Clamp(border * 0.85f, 14f, 24f), isChalkboard: true);
        }
        else
        {
            DrawDryEraseMarker(canvas, trayX + trayW * 0.10f, propBaseY, trayW * 0.24f, Math.Clamp(border * 0.44f, 8f, 12f), new SKColor(0x1D, 0x20, 0x26, 0xFF));
            DrawDryEraseMarker(canvas, trayX + trayW * 0.38f, propBaseY, trayW * 0.24f, Math.Clamp(border * 0.44f, 8f, 12f), new SKColor(0xD9, 0x2E, 0x2E, 0xFF));
            DrawEraserBlock(canvas, trayX + trayW * 0.68f, propBaseY, trayW * 0.22f, Math.Clamp(border * 0.80f, 13f, 22f), isChalkboard: false);
        }

        using (var trayShader = SKShader.CreateLinearGradient(
            new SKPoint(trayX, trayY),
            new SKPoint(trayX, trayY + trayH),
            new[] { cLight, cMid, cDark },
            new[] { 0f, 0.45f, 1f },
            SKShaderTileMode.Clamp))
        using (var trayPaint = new SKPaint { Shader = trayShader, Style = SKPaintStyle.Fill, IsAntialias = true })
        {
            canvas.DrawRoundRect(trayRect, 3f, 3f, trayPaint);
        }
        using (var trayEdge = new SKPaint { Style = SKPaintStyle.Stroke, StrokeWidth = 1f, Color = seamCol, IsAntialias = true })
            canvas.DrawRoundRect(trayRect, 3f, 3f, trayEdge);
    }

    private static void DrawDryEraseMarker(SKCanvas canvas, float x, float baseY, float len, float diam, SKColor capCol)
    {
        var top = baseY - diam;
        var capW = len * 0.30f;

        using (var sh = new SKPaint { Style = SKPaintStyle.Fill, Color = new SKColor(0x00, 0x00, 0x00, 0x35), IsAntialias = true })
            canvas.DrawRoundRect(new SKRect(x + 2f, top + 2f, x + len + 2f, baseY + 2f), diam * 0.35f, diam * 0.35f, sh);

        using (var bodyShader = SKShader.CreateLinearGradient(
            new SKPoint(x, top),
            new SKPoint(x, baseY),
            new[] { new SKColor(0xF8, 0xFA, 0xFC, 0xFF), new SKColor(0xDC, 0xE0, 0xE6, 0xFF), new SKColor(0xB8, 0xBE, 0xC6, 0xFF) },
            new[] { 0f, 0.45f, 1f },
            SKShaderTileMode.Clamp))
        using (var bodyPaint = new SKPaint { Shader = bodyShader, Style = SKPaintStyle.Fill, IsAntialias = true })
            canvas.DrawRoundRect(new SKRect(x + capW - 2f, top + diam * 0.08f, x + len, baseY - diam * 0.04f), diam * 0.25f, diam * 0.25f, bodyPaint);

        using (var plugPaint = new SKPaint { Color = capCol, Style = SKPaintStyle.Fill, IsAntialias = true })
            canvas.DrawRoundRect(new SKRect(x + len - len * 0.09f, top + diam * 0.12f, x + len, baseY - diam * 0.06f), 2f, 2f, plugPaint);

        var capR = new SKRect(x, top, x + capW, baseY);
        using (var capPaint = new SKPaint { Color = capCol, Style = SKPaintStyle.Fill, IsAntialias = true })
            canvas.DrawRoundRect(capR, diam * 0.22f, diam * 0.22f, capPaint);

        using (var hi = new SKPaint { Color = new SKColor(0xFF, 0xFF, 0xFF, 0x60), Style = SKPaintStyle.Fill, IsAntialias = true })
            canvas.DrawRoundRect(new SKRect(x + 2f, top + diam * 0.16f, x + len - 3f, top + diam * 0.34f), 1.5f, 1.5f, hi);
    }

    private static void DrawChalkStick(SKCanvas canvas, float x, float baseY, float len, float diam, SKColor col)
    {
        var top = baseY - diam;
        using (var sh = new SKPaint { Style = SKPaintStyle.Fill, Color = new SKColor(0x00, 0x00, 0x00, 0x38), IsAntialias = true })
            canvas.DrawRoundRect(new SKRect(x + 2f, top + 2f, x + len + 2f, baseY + 2f), 2f, 2f, sh);
        using (var p = new SKPaint { Color = col, Style = SKPaintStyle.Fill, IsAntialias = true })
            canvas.DrawRoundRect(new SKRect(x, top, x + len, baseY), 2f, 2f, p);
        using (var hi = new SKPaint { Color = new SKColor(0xFF, 0xFF, 0xFF, 0x45), Style = SKPaintStyle.Fill, IsAntialias = true })
            canvas.DrawRect(x + 2f, top + 1f, len - 4f, MathF.Max(1.5f, diam * 0.25f), hi);
    }

    private static void DrawEraserBlock(SKCanvas canvas, float x, float baseY, float len, float height, bool isChalkboard)
    {
        var top = baseY - height;
        var feltH = MathF.Max(4f, height * 0.32f);

        using (var sh = new SKPaint { Style = SKPaintStyle.Fill, Color = new SKColor(0x00, 0x00, 0x00, 0x40), IsAntialias = true })
            canvas.DrawRoundRect(new SKRect(x + 3f, top + 3f, x + len + 3f, baseY + 2f), 3f, 3f, sh);

        var bodyTop = isChalkboard ? new SKColor(0x9C, 0x6E, 0x44, 0xFF) : new SKColor(0x4A, 0x50, 0x5C, 0xFF);
        var bodyBot = isChalkboard ? new SKColor(0x6E, 0x47, 0x26, 0xFF) : new SKColor(0x2B, 0x2F, 0x38, 0xFF);
        using (var grad = SKShader.CreateLinearGradient(
            new SKPoint(x, top),
            new SKPoint(x, baseY - feltH),
            new[] { bodyTop, bodyBot },
            null,
            SKShaderTileMode.Clamp))
        using (var p = new SKPaint { Shader = grad, Style = SKPaintStyle.Fill, IsAntialias = true })
            canvas.DrawRoundRect(new SKRect(x, top, x + len, baseY - feltH + 2f), 3f, 3f, p);

        using (var felt = new SKPaint { Color = new SKColor(0x1C, 0x1E, 0x22, 0xFF), Style = SKPaintStyle.Fill, IsAntialias = true })
            canvas.DrawRect(x + 1f, baseY - feltH, len - 2f, feltH, felt);
    }

    private static readonly object ChalkMaskLock = new();
    private static readonly Lazy<SKImage> ChalkCoreMask = new(() => BuildChalkMaskImage(edgeFringe: false));
    private static readonly Lazy<SKImage> ChalkEdgeMask = new(() => BuildChalkMaskImage(edgeFringe: true));

    private static SKShader CreateChalkMaskShader(bool edgeFringe)
    {
        lock (ChalkMaskLock)
        {
            var img = edgeFringe ? ChalkEdgeMask.Value : ChalkCoreMask.Value;
            return img.ToShader(
                SKShaderTileMode.Repeat,
                SKShaderTileMode.Repeat,
                new SKSamplingOptions(SKFilterMode.Linear));
        }
    }

    private static SKImage BuildChalkMaskImage(bool edgeFringe)
    {
        const int size = 128;
        var info = new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        using var bmp = new SKBitmap(info);

        static float Hash2(int x, int y, uint seed)
        {
            var h = unchecked((uint)(x * 374761393 + y * 668265263) ^ seed);
            h = unchecked((h ^ (h >> 13)) * 1274126177u);
            h ^= h >> 16;
            return (h & 0x00FFFFFFu) / (float)0x01000000u;
        }

        static float TileNoise(int px, int py, int period, uint seed)
        {
            var fx = px * period / (float)size;
            var fy = py * period / (float)size;
            var x0 = (int)MathF.Floor(fx);
            var y0 = (int)MathF.Floor(fy);
            var tx = fx - x0;
            var ty = fy - y0;
            var sx = tx * tx * (3f - 2f * tx);
            var sy = ty * ty * (3f - 2f * ty);

            var ix0 = ((x0 % period) + period) % period;
            var iy0 = ((y0 % period) + period) % period;
            var ix1 = (ix0 + 1) % period;
            var iy1 = (iy0 + 1) % period;

            var n00 = Hash2(ix0, iy0, seed);
            var n10 = Hash2(ix1, iy0, seed);
            var n01 = Hash2(ix0, iy1, seed);
            var n11 = Hash2(ix1, iy1, seed);
            var nx0 = n00 + (n10 - n00) * sx;
            var nx1 = n01 + (n11 - n01) * sx;
            return nx0 + (nx1 - nx0) * sy;
        }

        var seedBase = edgeFringe ? 0x9E3779B9u : 0x51F2C3D1u;
        var ptr = bmp.GetPixels();
        var bytes = new byte[size * size * 4];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var n = TileNoise(x, y, 16, seedBase) * 0.28f
                        + TileNoise(x, y, 32, seedBase ^ 0x13579BDFu) * 0.30f
                        + TileNoise(x, y, 64, seedBase ^ 0x2468ACE1u) * 0.24f
                        + Hash2(x, y, seedBase ^ 0x7F4A7C15u) * 0.18f;

                byte alpha;
                if (edgeFringe)
                {
                    var t = Math.Clamp((n - 0.36f) / 0.64f, 0f, 1f);
                    alpha = (byte)Math.Clamp((int)MathF.Round(t * t * 145f), 0, 145);
                }
                else
                {
                    alpha = (byte)Math.Clamp((int)MathF.Round(152f + n * 103f), 132, 255);
                }

                var idx = (y * size + x) * 4;
                bytes[idx] = 255;
                bytes[idx + 1] = 255;
                bytes[idx + 2] = 255;
                bytes[idx + 3] = alpha;
            }
        }
        System.Runtime.InteropServices.Marshal.Copy(bytes, 0, ptr, bytes.Length);
        return SKImage.FromBitmap(bmp);
    }

    private static void DrawStrokeSkia(
        SKCanvas canvas,
        SKPaint paint,
        SKPathBuilder builder,
        BoardStroke stroke,
        int w,
        int h,
        float minDim,
        bool isStandaloneWhiteboard,
        ScreenPlacement.BoardInkStyle inkStyle)
    {
        if (stroke.IsText)
        {
            DrawTextSkia(canvas, stroke, w, h, minDim, isStandaloneWhiteboard);
            return;
        }

        if (stroke.IsStamp)
        {
            DrawStampSkia(canvas, stroke, w, h, minDim, isStandaloneWhiteboard);
            return;
        }

        if (stroke.Points.Count == 0) return;

        var strokePx = MathF.Max(2f, stroke.WidthNorm * minDim);
        if (stroke.IsEraser)
        {
            paint.BlendMode = SKBlendMode.Clear;
            paint.Color = SKColors.Transparent;
        }
        else
        {
            paint.BlendMode = SKBlendMode.SrcOver;
            paint.Color = new SKColor(stroke.ColorArgb);
        }

        paint.StrokeWidth = strokePx;
        var finish = stroke.IsEraser ? ScreenPlacement.BoardInkStyle.None : inkStyle;

        if (stroke.Points.Count == 1)
        {
            var pt = stroke.Points[0];
            var cx = pt.X * w;
            var cy = pt.Y * h;
            paint.Style = SKPaintStyle.Fill;

            if (finish == ScreenPlacement.BoardInkStyle.Chalk)
            {
                var col = new SKColor(stroke.ColorArgb);
                using var colorShader = SKShader.CreateColor(col);
                using var edgeMask = CreateChalkMaskShader(edgeFringe: true);
                using var coreMask = CreateChalkMaskShader(edgeFringe: false);
                using var edgeShader = SKShader.CreateCompose(colorShader, edgeMask, SKBlendMode.Modulate);
                using var coreShader = SKShader.CreateCompose(colorShader, coreMask, SKBlendMode.Modulate);
                try
                {
                    paint.Shader = edgeShader;
                    canvas.DrawCircle(cx, cy, strokePx * 0.62f, paint);
                    paint.Shader = coreShader;
                    canvas.DrawCircle(cx, cy, strokePx * 0.50f, paint);
                }
                finally
                {
                    paint.Shader = null;
                    paint.PathEffect = null;
                    paint.Style = SKPaintStyle.Stroke;
                }
                return;
            }

            if (finish == ScreenPlacement.BoardInkStyle.Marker)
            {
                BuildMarkerColors(stroke.ColorArgb, out var rimCol, out var coreCol, out var glintCol);
                paint.Color = rimCol;
                canvas.DrawCircle(cx, cy, strokePx * 0.50f, paint);
                paint.Color = coreCol;
                canvas.DrawCircle(cx, cy, strokePx * 0.40f, paint);
                if (strokePx >= 5.5f)
                {
                    paint.Color = glintCol;
                    canvas.DrawCircle(cx - strokePx * 0.14f, cy - strokePx * 0.15f, MathF.Max(1.0f, strokePx * 0.11f), paint);
                }
                paint.Style = SKPaintStyle.Stroke;
                return;
            }

            canvas.DrawCircle(cx, cy, strokePx * 0.5f, paint);
            paint.Style = SKPaintStyle.Stroke;
            return;
        }

        builder.Reset();
        var p0 = stroke.Points[0];
        builder.MoveTo(p0.X * w, p0.Y * h);

        if (stroke.Points.Count == 2)
        {
            var p1 = stroke.Points[1];
            builder.LineTo(p1.X * w, p1.Y * h);
        }
        else
        {
            for (var i = 1; i < stroke.Points.Count - 1; i++)
            {
                var cur = stroke.Points[i];
                var next = stroke.Points[i + 1];
                var midX = (cur.X + next.X) * 0.5f * w;
                var midY = (cur.Y + next.Y) * 0.5f * h;
                builder.QuadTo(cur.X * w, cur.Y * h, midX, midY);
            }
            var last = stroke.Points[^1];
            builder.LineTo(last.X * w, last.Y * h);
        }

        using var built = builder.Detach();

        if (finish == ScreenPlacement.BoardInkStyle.Chalk)
        {
            var col = new SKColor(stroke.ColorArgb);
            var seed = unchecked((uint)(stroke.Id * 2654435761u + 17u));
            var segLen = Math.Clamp(strokePx * 0.55f, 3.0f, 7.0f);
            var dev = Math.Clamp(strokePx * 0.11f, 0.45f, 1.45f);
            using var discrete = SKPathEffect.CreateDiscrete(segLen, dev, seed);
            using var colorShader = SKShader.CreateColor(col);
            using var edgeMask = CreateChalkMaskShader(edgeFringe: true);
            using var coreMask = CreateChalkMaskShader(edgeFringe: false);
            using var edgeShader = SKShader.CreateCompose(colorShader, edgeMask, SKBlendMode.Modulate);
            using var coreShader = SKShader.CreateCompose(colorShader, coreMask, SKBlendMode.Modulate);
            try
            {
                paint.PathEffect = discrete;
                paint.StrokeWidth = strokePx * 1.24f;
                paint.Shader = edgeShader;
                canvas.DrawPath(built, paint);

                paint.StrokeWidth = strokePx * 0.96f;
                paint.Shader = coreShader;
                canvas.DrawPath(built, paint);
            }
            finally
            {
                paint.Shader = null;
                paint.PathEffect = null;
                paint.Style = SKPaintStyle.Stroke;
            }
            return;
        }

        if (finish == ScreenPlacement.BoardInkStyle.Marker)
        {
            BuildMarkerColors(stroke.ColorArgb, out var rimCol, out var coreCol, out var glintCol);
            paint.Color = rimCol;
            paint.StrokeWidth = strokePx;
            canvas.DrawPath(built, paint);

            paint.Color = coreCol;
            paint.StrokeWidth = MathF.Max(1.2f, strokePx * 0.78f);
            canvas.DrawPath(built, paint);

            if (strokePx >= 5.5f)
            {
                canvas.Save();
                canvas.Translate(-strokePx * 0.14f, -strokePx * 0.16f);
                paint.Color = glintCol;
                paint.StrokeWidth = MathF.Max(1.2f, strokePx * 0.18f);
                canvas.DrawPath(built, paint);
                canvas.Restore();
            }
            return;
        }

        canvas.DrawPath(built, paint);
    }

    private static void BuildMarkerColors(uint colorArgb, out SKColor rimCol, out SKColor coreCol, out SKColor glintCol)
    {
        var r = (byte)((colorArgb >> 16) & 0xFF);
        var g = (byte)((colorArgb >> 8) & 0xFF);
        var b = (byte)(colorArgb & 0xFF);
        rimCol = new SKColor(
            (byte)Math.Clamp((int)MathF.Round(r * 0.84f), 0, 255),
            (byte)Math.Clamp((int)MathF.Round(g * 0.84f), 0, 255),
            (byte)Math.Clamp((int)MathF.Round(b * 0.84f), 0, 255),
            0xD8);
        coreCol = new SKColor(r, g, b, 0xEA);
        var luma = 0.2126f * r + 0.7152f * g + 0.0722f * b;
        var glintAlpha = (byte)Math.Clamp((int)MathF.Round(66f - (luma / 255f) * 32f), 28, 66);
        glintCol = new SKColor(0xFF, 0xFF, 0xFF, glintAlpha);
    }

    private static void DrawTextSkia(
        SKCanvas canvas,
        BoardStroke stroke,
        int w,
        int h,
        float minDim,
        bool isStandaloneWhiteboard)
    {
        if (string.IsNullOrEmpty(stroke.Text)) return;

        var lines = stroke.Text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var lineCount = Math.Min(lines.Length, MaxTextLines);
        var fontSize = MathF.Max(10f, stroke.WidthNorm * minDim);
        var lineHeight = fontSize * 1.24f;

        var typeface = GetTypeface(stroke.FontIndex, stroke.TextBold, stroke.TextItalic);
        using var font = new SKFont(typeface, fontSize)
        {
            Subpixel = true,
            Edging = SKFontEdging.Antialias,
            SkewX = (stroke.TextItalic && typeface.FontSlant == SKFontStyleSlant.Upright) ? -0.22f : 0f,
        };
        font.GetFontMetrics(out var metrics);

        var skAlign = stroke.TextAlign switch
        {
            1 => SKTextAlign.Center,
            2 => SKTextAlign.Right,
            _ => SKTextAlign.Left,
        };

        var x = stroke.TextAnchor.X * w;
        var firstBaseline = stroke.TextAnchor.Y * h - metrics.Ascent;

        using var fillPaint = new SKPaint
        {
            Color = new SKColor(stroke.ColorArgb),
            IsAntialias = true,
            Style = SKPaintStyle.Fill,
            BlendMode = SKBlendMode.SrcOver,
        };

        SKPaint? shadowPaint = null;
        var shadowOff = 0f;
        if (!isStandaloneWhiteboard)
        {
            shadowOff = MathF.Max(1.5f, fontSize * 0.055f);
            var r = (stroke.ColorArgb >> 16) & 0xFF;
            var g = (stroke.ColorArgb >> 8) & 0xFF;
            var b = stroke.ColorArgb & 0xFF;
            var luma = 0.2126f * r + 0.7152f * g + 0.0722f * b;
            shadowPaint = new SKPaint
            {
                Color = luma < 40f
                    ? new SKColor(0xFF, 0xFF, 0xFF, 0x70)
                    : new SKColor(0x00, 0x00, 0x00, 0x99),
                IsAntialias = true,
                Style = SKPaintStyle.Fill,
                BlendMode = SKBlendMode.SrcOver,
            };
        }

        using var ulPaint = stroke.TextUnderline
            ? new SKPaint
            {
                Color = new SKColor(stroke.ColorArgb),
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = MathF.Max(1.5f, fontSize * (stroke.TextBold ? 0.095f : 0.07f)),
                StrokeCap = SKStrokeCap.Butt,
                BlendMode = SKBlendMode.SrcOver,
            }
            : null;
        using var ulShadowPaint = (stroke.TextUnderline && shadowPaint is not null)
            ? new SKPaint
            {
                Color = shadowPaint.Color,
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = ulPaint!.StrokeWidth,
                StrokeCap = SKStrokeCap.Butt,
                BlendMode = SKBlendMode.SrcOver,
            }
            : null;

        try
        {
            for (var i = 0; i < lineCount; i++)
            {
                var line = lines[i];
                if (line.Length == 0) continue;
                var lineY = firstBaseline + i * lineHeight;

                if (shadowPaint is not null)
                    canvas.DrawText(line, x + shadowOff, lineY + shadowOff, skAlign, font, shadowPaint);
                canvas.DrawText(line, x, lineY, skAlign, font, fillPaint);

                if (ulPaint is not null)
                {
                    var lineW = font.MeasureText(line);
                    if (lineW > 0.5f)
                    {
                        var (x0, x1) = stroke.TextAlign switch
                        {
                            1 => (x - lineW * 0.5f, x + lineW * 0.5f),
                            2 => (x - lineW, x),
                            _ => (x, x + lineW),
                        };
                        var ulY = lineY + MathF.Max(2f, fontSize * 0.14f);
                        if (ulShadowPaint is not null)
                            canvas.DrawLine(x0 + shadowOff, ulY + shadowOff, x1 + shadowOff, ulY + shadowOff, ulShadowPaint);
                        canvas.DrawLine(x0, ulY, x1, ulY, ulPaint);
                    }
                }
            }
        }
        finally
        {
            shadowPaint?.Dispose();
        }
    }

    private enum StampPrimKind { FillPoly, FillEllipse, StrokeLine, StrokeEllipse, StrokeRoundRect }

    private sealed class StampPrim
    {
        public StampPrimKind Kind;
        public Vector2[] Pts = Array.Empty<Vector2>();
        public Vector2 Center;
        public float Rx;
        public float Ry;
        public float StrokeW;
    }

    private sealed class StampShape
    {
        public readonly List<StampPrim> Solids = new();
        public readonly List<StampPrim> Cutouts = new();
    }

    private static readonly Dictionary<string, StampShape> StampShapes = BuildStampShapes();

    private static StampPrim Poly(params float[] xy)
    {
        var pts = new Vector2[xy.Length / 2];
        for (var i = 0; i < pts.Length; i++)
            pts[i] = new Vector2(xy[i * 2], xy[i * 2 + 1]);
        return new StampPrim { Kind = StampPrimKind.FillPoly, Pts = pts };
    }

    private static StampPrim Line(float strokeW, params float[] xy)
    {
        var pts = new Vector2[xy.Length / 2];
        for (var i = 0; i < pts.Length; i++)
            pts[i] = new Vector2(xy[i * 2], xy[i * 2 + 1]);
        return new StampPrim { Kind = StampPrimKind.StrokeLine, Pts = pts, StrokeW = strokeW };
    }

    private static StampPrim EllipseFill(float cx, float cy, float rx, float ry)
        => new() { Kind = StampPrimKind.FillEllipse, Center = new Vector2(cx, cy), Rx = rx, Ry = ry };

    private static StampPrim EllipseStroke(float cx, float cy, float rx, float ry, float strokeW)
        => new() { Kind = StampPrimKind.StrokeEllipse, Center = new Vector2(cx, cy), Rx = rx, Ry = ry, StrokeW = strokeW };

    private static StampPrim RoundRectStroke(float cx, float cy, float rx, float ry, float strokeW)
        => new() { Kind = StampPrimKind.StrokeRoundRect, Center = new Vector2(cx, cy), Rx = rx, Ry = ry, StrokeW = strokeW };

    private static Dictionary<string, StampShape> BuildStampShapes()
    {
        var map = new Dictionary<string, StampShape>(StringComparer.OrdinalIgnoreCase);

        var check = new StampShape();
        check.Solids.Add(Line(0.28f, -0.78f, 0.04f, -0.22f, 0.60f, 0.82f, -0.58f));
        map["check"] = check;

        var x = new StampShape();
        x.Solids.Add(Line(0.26f, -0.66f, -0.66f, 0.66f, 0.66f));
        x.Solids.Add(Line(0.26f, 0.66f, -0.66f, -0.66f, 0.66f));
        map["x"] = x;

        var box = new StampShape();
        box.Solids.Add(RoundRectStroke(0f, 0f, 0.72f, 0.72f, 0.18f));
        map["box"] = box;

        var arrow = new StampShape();
        arrow.Solids.Add(Line(0.22f, -0.84f, 0f, 0.44f, 0f));
        arrow.Solids.Add(Poly(0.88f, 0f, 0.18f, -0.52f, 0.34f, 0f, 0.18f, 0.52f));
        map["arrow"] = arrow;

        var pin = new StampShape();
        pin.Solids.Add(Line(0.22f, -0.46f, -0.78f, 0.46f, -0.78f));
        pin.Solids.Add(Poly(-0.24f, -0.68f, 0.24f, -0.68f, 0.44f, -0.10f, -0.44f, -0.10f));
        pin.Solids.Add(Line(0.18f, -0.62f, -0.06f, 0.62f, -0.06f));
        pin.Solids.Add(Line(0.14f, 0f, -0.02f, 0f, 0.88f));
        map["pin"] = pin;

        var skull = new StampShape();
        skull.Solids.Add(EllipseFill(0f, -0.18f, 0.70f, 0.60f));
        skull.Solids.Add(Poly(-0.38f, 0.26f, 0.38f, 0.26f, 0.34f, 0.76f, -0.34f, 0.76f));
        skull.Cutouts.Add(EllipseFill(-0.26f, -0.08f, 0.17f, 0.17f));
        skull.Cutouts.Add(EllipseFill(0.26f, -0.08f, 0.17f, 0.17f));
        skull.Cutouts.Add(Poly(0f, 0.12f, -0.09f, 0.30f, 0.09f, 0.30f));
        skull.Cutouts.Add(Line(0.10f, -0.13f, 0.52f, -0.13f, 0.82f));
        skull.Cutouts.Add(Line(0.10f, 0.13f, 0.52f, 0.13f, 0.82f));
        map["skull"] = skull;

        var star = new StampShape();
        var starPts = new float[20];
        for (var i = 0; i < 10; i++)
        {
            var ang = -MathF.PI * 0.5f + i * MathF.PI / 5f;
            var r = (i % 2 == 0) ? 0.88f : 0.38f;
            starPts[i * 2] = MathF.Cos(ang) * r;
            starPts[i * 2 + 1] = MathF.Sin(ang) * r;
        }
        star.Solids.Add(Poly(starPts));
        map["star"] = star;

        var heart = new StampShape();
        const int hCount = 28;
        var hPts = new float[hCount * 2];
        for (var i = 0; i < hCount; i++)
        {
            var t = (i / (float)hCount) * MathF.PI * 2f;
            var hx = 16f * MathF.Pow(MathF.Sin(t), 3f);
            var hy = -(13f * MathF.Cos(t) - 5f * MathF.Cos(2f * t) - 2f * MathF.Cos(3f * t) - MathF.Cos(4f * t));
            hPts[i * 2] = hx / 18.5f;
            hPts[i * 2 + 1] = (hy - 1.5f) / 18.5f;
        }
        heart.Solids.Add(Poly(hPts));
        map["heart"] = heart;

        var egg = new StampShape();
        const int eCount = 28;
        var ePts = new float[eCount * 2];
        for (var i = 0; i < eCount; i++)
        {
            var t = (i / (float)eCount) * MathF.PI * 2f;
            var sy = MathF.Sin(t);
            var widthScale = 0.62f + 0.14f * MathF.Max(0f, sy) - 0.10f * MathF.Max(0f, -sy);
            ePts[i * 2] = MathF.Cos(t) * widthScale;
            ePts[i * 2 + 1] = sy * 0.84f;
        }
        egg.Solids.Add(Poly(ePts));
        egg.Cutouts.Add(Line(0.10f, -0.34f, -0.22f, -0.28f, -0.44f, -0.14f, -0.56f));
        map["egg"] = egg;

        var bee = new StampShape();
        bee.Solids.Add(EllipseStroke(-0.20f, -0.56f, 0.22f, 0.28f, 0.12f));
        bee.Solids.Add(EllipseStroke(0.12f, -0.52f, 0.20f, 0.24f, 0.12f));
        bee.Solids.Add(Poly(-0.66f, -0.05f, -0.94f, 0.08f, -0.66f, 0.21f));
        bee.Solids.Add(Line(0.09f, 0.44f, -0.28f, 0.68f, -0.58f));
        bee.Solids.Add(Line(0.09f, 0.56f, -0.18f, 0.84f, -0.40f));
        bee.Solids.Add(EllipseFill(0.70f, -0.60f, 0.07f, 0.07f));
        bee.Solids.Add(EllipseFill(0.86f, -0.42f, 0.07f, 0.07f));
        bee.Solids.Add(EllipseFill(0.0f, 0.08f, 0.68f, 0.46f));
        bee.Cutouts.Add(Line(0.15f, -0.28f, -0.42f, -0.28f, 0.58f));
        bee.Cutouts.Add(Line(0.15f, 0.02f, -0.42f, 0.02f, 0.58f));
        bee.Cutouts.Add(EllipseFill(0.42f, -0.02f, 0.08f, 0.08f));
        bee.Cutouts.Add(Line(0.07f, 0.40f, 0.20f, 0.50f, 0.23f, 0.58f, 0.16f));
        map["bee"] = bee;

        return map;
    }

    private static void DrawStampSkia(
        SKCanvas canvas,
        BoardStroke stroke,
        int w,
        int h,
        float minDim,
        bool isStandaloneWhiteboard)
    {
        if (!StampShapes.TryGetValue(stroke.StampId, out var shape)) return;

        var cx = stroke.TextAnchor.X * w;
        var cy = stroke.TextAnchor.Y * h;
        var radius = MathF.Max(6f, stroke.WidthNorm * minDim * 0.5f);

        if (!isStandaloneWhiteboard)
        {
            var shadowOff = MathF.Max(2f, radius * 0.06f);
            var r = (stroke.ColorArgb >> 16) & 0xFF;
            var g = (stroke.ColorArgb >> 8) & 0xFF;
            var b = stroke.ColorArgb & 0xFF;
            var luma = 0.2126f * r + 0.7152f * g + 0.0722f * b;
            var shadowCol = luma < 40f
                ? new SKColor(0xFF, 0xFF, 0xFF, 0x70)
                : new SKColor(0x00, 0x00, 0x00, 0x99);
            DrawStampLayerSkia(canvas, shape, cx + shadowOff, cy + shadowOff, radius, stroke.StampRotationDeg, stroke.StampFlipX, shadowCol);
        }

        DrawStampLayerSkia(canvas, shape, cx, cy, radius, stroke.StampRotationDeg, stroke.StampFlipX, new SKColor(stroke.ColorArgb));
    }

    private static void DrawStampLayerSkia(
        SKCanvas canvas,
        StampShape shape,
        float cx,
        float cy,
        float radius,
        float rotationDeg,
        bool flipX,
        SKColor color)
    {
        var pad = radius * 1.25f;
        var bounds = new SKRect(cx - pad, cy - pad, cx + pad, cy + pad);
        canvas.SaveLayer(bounds, null);
        canvas.Translate(cx, cy);
        if (MathF.Abs(rotationDeg) > 0.01f)
            canvas.RotateDegrees(rotationDeg);
        if (flipX)
            canvas.Scale(-1f, 1f);

        using var fillPaint = new SKPaint
        {
            Color = color,
            Style = SKPaintStyle.Fill,
            IsAntialias = true,
            BlendMode = SKBlendMode.SrcOver,
        };
        using var strokePaint = new SKPaint
        {
            Color = color,
            Style = SKPaintStyle.Stroke,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round,
            IsAntialias = true,
            BlendMode = SKBlendMode.SrcOver,
        };
        using var builder = new SKPathBuilder();

        void RenderPrims(List<StampPrim> prims, SKBlendMode mode)
        {
            fillPaint.BlendMode = mode;
            strokePaint.BlendMode = mode;
            for (var i = 0; i < prims.Count; i++)
            {
                var p = prims[i];
                switch (p.Kind)
                {
                    case StampPrimKind.FillPoly:
                        if (p.Pts.Length < 3) break;
                        builder.Reset();
                        builder.MoveTo(p.Pts[0].X * radius, p.Pts[0].Y * radius);
                        for (var k = 1; k < p.Pts.Length; k++)
                            builder.LineTo(p.Pts[k].X * radius, p.Pts[k].Y * radius);
                        builder.Close();
                        using (var path = builder.Detach())
                            canvas.DrawPath(path, fillPaint);
                        break;
                    case StampPrimKind.FillEllipse:
                        canvas.DrawOval(p.Center.X * radius, p.Center.Y * radius, p.Rx * radius, p.Ry * radius, fillPaint);
                        break;
                    case StampPrimKind.StrokeLine:
                        if (p.Pts.Length < 2) break;
                        strokePaint.StrokeWidth = MathF.Max(1.5f, p.StrokeW * radius);
                        builder.Reset();
                        builder.MoveTo(p.Pts[0].X * radius, p.Pts[0].Y * radius);
                        for (var k = 1; k < p.Pts.Length; k++)
                            builder.LineTo(p.Pts[k].X * radius, p.Pts[k].Y * radius);
                        using (var path = builder.Detach())
                            canvas.DrawPath(path, strokePaint);
                        break;
                    case StampPrimKind.StrokeEllipse:
                        strokePaint.StrokeWidth = MathF.Max(1.5f, p.StrokeW * radius);
                        canvas.DrawOval(p.Center.X * radius, p.Center.Y * radius, p.Rx * radius, p.Ry * radius, strokePaint);
                        break;
                    case StampPrimKind.StrokeRoundRect:
                        strokePaint.StrokeWidth = MathF.Max(1.5f, p.StrokeW * radius);
                        var rr = new SKRect(
                            (p.Center.X - p.Rx) * radius,
                            (p.Center.Y - p.Ry) * radius,
                            (p.Center.X + p.Rx) * radius,
                            (p.Center.Y + p.Ry) * radius);
                        canvas.DrawRoundRect(rr, radius * 0.20f, radius * 0.20f, strokePaint);
                        break;
                }
            }
        }

        RenderPrims(shape.Solids, SKBlendMode.SrcOver);
        if (shape.Cutouts.Count > 0)
            RenderPrims(shape.Cutouts, SKBlendMode.DstOut);

        canvas.Restore();
    }

    internal static void DrawStampImGui(
        ImDrawListPtr dl,
        Vector2 center,
        float radius,
        string stampId,
        float rotationDeg,
        bool flipX,
        uint colorU32,
        uint cutoutU32)
    {
        if (!StampShapes.TryGetValue(stampId, out var shape)) return;
        var rad = rotationDeg * (MathF.PI / 180f);
        var cos = MathF.Cos(rad);
        var sin = MathF.Sin(rad);
        var sx = flipX ? -1f : 1f;

        Vector2 Xform(Vector2 v)
        {
            var vx = v.X * sx;
            return new(
                center.X + (vx * cos - v.Y * sin) * radius,
                center.Y + (vx * sin + v.Y * cos) * radius);
        }

        void RenderImGuiPrims(List<StampPrim> prims, uint col)
        {
            for (var i = 0; i < prims.Count; i++)
            {
                var p = prims[i];
                switch (p.Kind)
                {
                    case StampPrimKind.FillPoly:
                        if (p.Pts.Length < 3) break;

                        var origin = Xform(Vector2.Zero);
                        var first = Xform(p.Pts[0]);
                        var prev = first;
                        for (var k = 1; k < p.Pts.Length; k++)
                        {
                            var cur = Xform(p.Pts[k]);
                            dl.AddTriangleFilled(origin, prev, cur, col);
                            prev = cur;
                        }
                        dl.AddTriangleFilled(origin, prev, first, col);
                        break;
                    case StampPrimKind.FillEllipse:
                        {
                            const int seg = 20;
                            var eOrigin = Xform(p.Center);
                            var eFirst = Xform(new Vector2(p.Center.X + p.Rx, p.Center.Y));
                            var ePrev = eFirst;
                            for (var s = 1; s < seg; s++)
                            {
                                var a = (s / (float)seg) * MathF.PI * 2f;
                                var cur = Xform(new Vector2(p.Center.X + MathF.Cos(a) * p.Rx, p.Center.Y + MathF.Sin(a) * p.Ry));
                                dl.AddTriangleFilled(eOrigin, ePrev, cur, col);
                                ePrev = cur;
                            }
                            dl.AddTriangleFilled(eOrigin, ePrev, eFirst, col);
                            break;
                        }
                    case StampPrimKind.StrokeLine:
                        if (p.Pts.Length < 2) break;
                        var lw = MathF.Max(1.2f, p.StrokeW * radius);
                        for (var k = 0; k < p.Pts.Length - 1; k++)
                        {
                            var a = Xform(p.Pts[k]);
                            var b = Xform(p.Pts[k + 1]);
                            dl.AddLine(a, b, col, lw);
                            dl.AddCircleFilled(a, lw * 0.5f, col, 8);
                        }
                        dl.AddCircleFilled(Xform(p.Pts[^1]), lw * 0.5f, col, 8);
                        break;
                    case StampPrimKind.StrokeEllipse:
                        {
                            const int seg = 24;
                            var elw = MathF.Max(1.2f, p.StrokeW * radius);
                            var eFirst = Xform(new Vector2(p.Center.X + p.Rx, p.Center.Y));
                            var ePrev = eFirst;
                            for (var s = 1; s < seg; s++)
                            {
                                var a = (s / (float)seg) * MathF.PI * 2f;
                                var cur = Xform(new Vector2(p.Center.X + MathF.Cos(a) * p.Rx, p.Center.Y + MathF.Sin(a) * p.Ry));
                                dl.AddLine(ePrev, cur, col, elw);
                                ePrev = cur;
                            }
                            dl.AddLine(ePrev, eFirst, col, elw);
                            break;
                        }
                    case StampPrimKind.StrokeRoundRect:
                        {
                            var rlw = MathF.Max(1.2f, p.StrokeW * radius);
                            var c0 = Xform(new Vector2(p.Center.X - p.Rx, p.Center.Y - p.Ry));
                            var c1 = Xform(new Vector2(p.Center.X + p.Rx, p.Center.Y - p.Ry));
                            var c2 = Xform(new Vector2(p.Center.X + p.Rx, p.Center.Y + p.Ry));
                            var c3 = Xform(new Vector2(p.Center.X - p.Rx, p.Center.Y + p.Ry));
                            dl.AddLine(c0, c1, col, rlw);
                            dl.AddLine(c1, c2, col, rlw);
                            dl.AddLine(c2, c3, col, rlw);
                            dl.AddLine(c3, c0, col, rlw);
                            dl.AddCircleFilled(c0, rlw * 0.5f, col, 8);
                            dl.AddCircleFilled(c1, rlw * 0.5f, col, 8);
                            dl.AddCircleFilled(c2, rlw * 0.5f, col, 8);
                            dl.AddCircleFilled(c3, rlw * 0.5f, col, 8);
                            break;
                        }
                }
            }
        }

        RenderImGuiPrims(shape.Solids, colorU32);
        if (cutoutU32 != 0 && shape.Cutouts.Count > 0)
            RenderImGuiPrims(shape.Cutouts, cutoutU32);
    }

    private BoardBuffer GetOrCreate(string key)
    {
        if (!boards.TryGetValue(key, out var buf))
        {
            buf = new BoardBuffer();
            boards[key] = buf;
        }
        return buf;
    }

    private static bool ShouldSync(ScreenPlacement s)
        => s.Kind != ScreenPlacement.EmitterKind.Whiteboard || s.BoardShared;

    private static Vector2 ClampUv(Vector2 uv)
        => new(Math.Clamp(uv.X, 0f, 1f), Math.Clamp(uv.Y, 0f, 1f));

    private static JArray SerializeBoard(BoardBuffer buf, BoardStroke? liveStroke)
    {
        var arr = new JArray();
        for (var i = 0; i < buf.Strokes.Count; i++)
            arr.Add(SerializeStroke(buf.Strokes[i]));
        if (liveStroke is not null)
            arr.Add(SerializeStroke(liveStroke));
        return arr;
    }

    private static JObject SerializeStroke(BoardStroke s)
    {
        if (s.IsText)
        {
            var obj = new JObject
            {
                ["i"] = s.Id,
                ["u"] = s.AuthorTag,
                ["c"] = (s.ColorArgb & 0x00FFFFFFu).ToString("X6", CultureInfo.InvariantCulture),
                ["w"] = Math.Clamp((int)MathF.Round(s.WidthNorm * 1000f), 10, 250),
                ["t"] = NormalizeText(s.Text),
                ["x"] = Math.Clamp((int)MathF.Round(s.TextAnchor.X * 1000f), 0, 1000),
                ["y"] = Math.Clamp((int)MathF.Round(s.TextAnchor.Y * 1000f), 0, 1000),
            };
            if (s.FontIndex != 0) obj["f"] = Math.Clamp(s.FontIndex, 0, TextFonts.Length - 1);
            if (s.TextAlign != 0) obj["al"] = Math.Clamp(s.TextAlign, 0, 2);
            if (s.TextBold) obj["b"] = 1;
            if (s.TextItalic) obj["it"] = 1;
            if (s.TextUnderline) obj["ul"] = 1;
            return obj;
        }

        if (s.IsStamp)
        {
            var obj = new JObject
            {
                ["i"] = s.Id,
                ["u"] = s.AuthorTag,
                ["c"] = (s.ColorArgb & 0x00FFFFFFu).ToString("X6", CultureInfo.InvariantCulture),
                ["w"] = Math.Clamp((int)MathF.Round(s.WidthNorm * 1000f), 15, 350),
                ["st"] = s.StampId,
                ["x"] = Math.Clamp((int)MathF.Round(s.TextAnchor.X * 1000f), 0, 1000),
                ["y"] = Math.Clamp((int)MathF.Round(s.TextAnchor.Y * 1000f), 0, 1000),
            };
            var rot = ((int)MathF.Round(s.StampRotationDeg) % 360 + 360) % 360;
            if (rot != 0) obj["rot"] = rot;
            if (s.StampFlipX) obj["fx"] = 1;
            return obj;
        }

        var sb = new StringBuilder(s.Points.Count * 8);
        for (var i = 0; i < s.Points.Count; i++)
        {
            if (i > 0) sb.Append(',');
            var ix = Math.Clamp((int)MathF.Round(s.Points[i].X * 1000f), 0, 1000);
            var iy = Math.Clamp((int)MathF.Round(s.Points[i].Y * 1000f), 0, 1000);
            sb.Append(ix.ToString(CultureInfo.InvariantCulture));
            sb.Append(',');
            sb.Append(iy.ToString(CultureInfo.InvariantCulture));
        }

        var strokeObj = new JObject
        {
            ["i"] = s.Id,
            ["u"] = s.AuthorTag,
            ["c"] = (s.ColorArgb & 0x00FFFFFFu).ToString("X6", CultureInfo.InvariantCulture),
            ["w"] = Math.Clamp((int)MathF.Round(s.WidthNorm * 1000f), 1, 80),
            ["p"] = sb.ToString(),
        };
        if (s.IsEraser)
            strokeObj["e"] = 1;
        return strokeObj;
    }

    private static List<BoardStroke> DeserializeBoard(JArray arr)
    {
        var list = new List<BoardStroke>(Math.Min(arr.Count, MaxStrokesPerBoard));
        for (var i = 0; i < arr.Count && list.Count < MaxStrokesPerBoard; i++)
        {
            if (arr[i] is not JObject obj) continue;

            var hex = obj.Value<string>("c") ?? "FF3B30";
            uint rgb = 0xFF3B30u;
            uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out rgb);
            var textRaw = obj.Value<string>("t");
            if (textRaw is not null)
            {
                var text = NormalizeText(textRaw);
                if (string.IsNullOrEmpty(text)) continue;

                var twInt = Math.Clamp(obj.Value<int?>("w") ?? 56, 10, 250);
                var txInt = Math.Clamp(obj.Value<int?>("x") ?? 500, 0, 1000);
                var tyInt = Math.Clamp(obj.Value<int?>("y") ?? 500, 0, 1000);
                var fontIdx = Math.Clamp(obj.Value<int?>("f") ?? 0, 0, TextFonts.Length - 1);
                var align = Math.Clamp(obj.Value<int?>("al") ?? 0, 0, 2);

                list.Add(new BoardStroke
                {
                    Id = obj.Value<int?>("i") ?? (i + 1),
                    AuthorTag = obj.Value<string>("u") ?? string.Empty,
                    ColorArgb = 0xFF000000u | (rgb & 0x00FFFFFFu),
                    WidthNorm = twInt / 1000f,
                    IsText = true,
                    Text = text,
                    TextAnchor = new Vector2(txInt / 1000f, tyInt / 1000f),
                    FontIndex = fontIdx,
                    TextAlign = align,
                    TextBold = (obj.Value<int?>("b") ?? 0) != 0,
                    TextItalic = (obj.Value<int?>("it") ?? 0) != 0,
                    TextUnderline = (obj.Value<int?>("ul") ?? 0) != 0,
                });
                continue;
            }

            var stampRaw = obj.Value<string>("st");
            if (!string.IsNullOrEmpty(stampRaw) && IsKnownStamp(stampRaw))
            {
                var swInt = Math.Clamp(obj.Value<int?>("w") ?? 72, 15, 350);
                var sxInt = Math.Clamp(obj.Value<int?>("x") ?? 500, 0, 1000);
                var syInt = Math.Clamp(obj.Value<int?>("y") ?? 500, 0, 1000);
                var rotInt = ((obj.Value<int?>("rot") ?? 0) % 360 + 360) % 360;
                list.Add(new BoardStroke
                {
                    Id = obj.Value<int?>("i") ?? (i + 1),
                    AuthorTag = obj.Value<string>("u") ?? string.Empty,
                    ColorArgb = 0xFF000000u | (rgb & 0x00FFFFFFu),
                    WidthNorm = swInt / 1000f,
                    IsStamp = true,
                    StampId = stampRaw.ToLowerInvariant(),
                    TextAnchor = new Vector2(sxInt / 1000f, syInt / 1000f),
                    StampRotationDeg = rotInt,
                    StampFlipX = (obj.Value<int?>("fx") ?? 0) != 0,
                });
                continue;
            }

            var ptsRaw = obj.Value<string>("p");
            if (string.IsNullOrEmpty(ptsRaw)) continue;

            var parts = ptsRaw.Split(',');
            if (parts.Length < 2) continue;

            var pts = new List<Vector2>(parts.Length / 2);
            for (var p = 0; p + 1 < parts.Length; p += 2)
            {
                if (!int.TryParse(parts[p], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ix)) continue;
                if (!int.TryParse(parts[p + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var iy)) continue;
                pts.Add(new Vector2(Math.Clamp(ix / 1000f, 0f, 1f), Math.Clamp(iy / 1000f, 0f, 1f)));
            }
            if (pts.Count == 0) continue;

            var wInt = obj.Value<int?>("w") ?? 10;

            list.Add(new BoardStroke
            {
                Id = obj.Value<int?>("i") ?? (i + 1),
                AuthorTag = obj.Value<string>("u") ?? string.Empty,
                ColorArgb = 0xFF000000u | (rgb & 0x00FFFFFFu),
                WidthNorm = Math.Clamp(wInt / 1000f, 0.002f, 0.08f),
                IsEraser = (obj.Value<int?>("e") ?? 0) != 0,
                Points = pts,
            });
        }
        return list;
    }

    private static List<Vector2> SimplifyRdp(List<Vector2> pts, float epsilon)
    {
        if (pts.Count <= 2) return pts;

        var keep = new bool[pts.Count];
        keep[0] = true;
        keep[^1] = true;
        var epsSq = epsilon * epsilon;
        SimplifyRdpRange(pts, 0, pts.Count - 1, epsSq, keep);

        var outPts = new List<Vector2>(pts.Count);
        for (var i = 0; i < pts.Count; i++)
            if (keep[i]) outPts.Add(pts[i]);
        return outPts;
    }

    private static void SimplifyRdpRange(List<Vector2> pts, int first, int last, float epsSq, bool[] keep)
    {
        if (last - first <= 1) return;

        var a = pts[first];
        var b = pts[last];
        var ab = b - a;
        var abLenSq = ab.LengthSquared();

        var maxDistSq = -1f;
        var index = first;
        for (var i = first + 1; i < last; i++)
        {
            var p = pts[i];
            float distSq;
            if (abLenSq < 1e-10f)
            {
                distSq = Vector2.DistanceSquared(p, a);
            }
            else
            {
                var t = Math.Clamp(Vector2.Dot(p - a, ab) / abLenSq, 0f, 1f);
                var proj = a + ab * t;
                distSq = Vector2.DistanceSquared(p, proj);
            }

            if (distSq > maxDistSq)
            {
                maxDistSq = distSq;
                index = i;
            }
        }

        if (maxDistSq > epsSq)
        {
            keep[index] = true;
            SimplifyRdpRange(pts, first, index, epsSq, keep);
            SimplifyRdpRange(pts, index, last, epsSq, keep);
        }
    }

    public void ReleaseTextures()
    {
        activeStroke = null;
        activeBoardKey = string.Empty;
        bridgeStroke = null;
        bridgeBoardKey = string.Empty;
        bridgeRev = 0;
        textDraftBoardKey = string.Empty;
        textDraftContent = string.Empty;
        textDraftJustOpened = false;
        textCaretDirty = true;
        foreach (var buf in boards.Values)
        {
            lock (buf.RenderLock)
            {
                buf.ReadyBgra = null;
                buf.ReadyInkBgra = null;
                buf.RenderQueued = false;
            }
            buf.InkBgra = null;
            buf.InkW = 0;
            buf.InkH = 0;
            buf.Wrap?.Dispose();
            buf.Wrap = null;
            buf.Dirty = true;
        }
    }

    public void ClearHouse()
    {
        activeStroke = null;
        activeBoardKey = string.Empty;
        bridgeStroke = null;
        bridgeBoardKey = string.Empty;
        bridgeRev = 0;
        textDraftBoardKey = string.Empty;
        textDraftContent = string.Empty;
        textDraftJustOpened = false;
        textCaretDirty = true;
        foreach (var buf in boards.Values)
        {
            lock (buf.RenderLock)
            {
                buf.Disposed = true;
                buf.ReadyBgra = null;
                buf.ReadyInkBgra = null;
            }
            buf.InkBgra = null;
            buf.InkW = 0;
            buf.InkH = 0;
            buf.Wrap?.Dispose();
            buf.Wrap = null;
        }
        boards.Clear();
    }

    public void Dispose()
    {
        disposed = true;
        ClearHouse();
    }
}
