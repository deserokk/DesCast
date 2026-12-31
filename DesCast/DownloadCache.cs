using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace DesCast;

internal sealed class DownloadCache
{
    private readonly DirectoryInfo root;

    private const long MaxBytes = 2L * 1024 * 1024 * 1024;

    private static readonly TimeSpan Freshness = TimeSpan.FromHours(24);

    private readonly ConcurrentDictionary<string, byte> revalidating = new(StringComparer.Ordinal);

    private sealed class Meta
    {

        public string Url = string.Empty;
        public string? ETag;
        public string? LastModified;
        public DateTimeOffset CheckedAt;
    }

    public DownloadCache(DirectoryInfo configDirectory)
    {
        root = new DirectoryInfo(Path.Combine(configDirectory.FullName, "cache"));
    }

    private static string KeyFor(string url)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(url));
        var sb = new StringBuilder(64);
        foreach (var b in hash) sb.Append(b.ToString("x2"));
        return sb.ToString();
    }

    private string BodyPath(string key) => Path.Combine(root.FullName, key + ".bin");
    private string MetaPath(string key) => Path.Combine(root.FullName, key + ".json");

    public bool IsFresh(string url)
    {
        try
        {
            var key = KeyFor(url);
            var meta = ReadMeta(key);
            if (meta == null) return false;
            if (DateTimeOffset.UtcNow - meta.CheckedAt >= Freshness) return false;
            return File.Exists(BodyPath(key));
        }
        catch
        {
            return false;
        }
    }

    public async Task<byte[]> GetAsync(
        string url,
        Func<string?, string?, Task<(byte[]? Body, string? ETag, string? LastModified)>> fetch)
    {
        var key = KeyFor(url);
        var body = BodyPath(key);
        var meta = ReadMeta(key);

        byte[]? cached = null;
        if (meta != null && File.Exists(body))
        {
            try
            {
                cached = await File.ReadAllBytesAsync(body).ConfigureAwait(false);
            }
            catch
            {

                cached = null;
            }
        }

        if (cached != null && meta != null)
        {
            Touch(body);

            if (DateTimeOffset.UtcNow - meta.CheckedAt >= Freshness && revalidating.TryAdd(key, 0))
            {
                var capturedMeta = meta;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var (bgFresh, bgEtag, bgLastModified) = await fetch(
                            capturedMeta.ETag,
                            capturedMeta.LastModified).ConfigureAwait(false);
                        if (bgFresh == null)
                        {
                            capturedMeta.CheckedAt = DateTimeOffset.UtcNow;
                            WriteMeta(key, capturedMeta);
                        }
                        else
                        {
                            Store(key, url, bgFresh, bgEtag, bgLastModified);
                        }
                    }
                    catch
                    {
                    }
                    finally
                    {
                        revalidating.TryRemove(key, out _);
                    }
                });
            }

            return cached;
        }

        var (fresh, etag, lastModified) = await fetch(null, null).ConfigureAwait(false);

        if (fresh == null)
            throw new InvalidOperationException(
                "The server reported no change, but nothing was cached to show.");

        Store(key, url, fresh, etag, lastModified);
        return fresh;
    }

    private void Store(string key, string url, byte[] bytes, string? etag, string? lastModified)
    {
        string? tmpBody = null;
        try
        {
            if (!root.Exists) root.Create();

            var bodyPath = BodyPath(key);
            tmpBody = bodyPath + ".tmp." + Guid.NewGuid().ToString("N");
            File.WriteAllBytes(tmpBody, bytes);
            File.Move(tmpBody, bodyPath, overwrite: true);
            tmpBody = null;

            WriteMeta(key, new Meta
            {
                Url = MediaResolver.Redact(url),
                ETag = etag,
                LastModified = lastModified,
                CheckedAt = DateTimeOffset.UtcNow,
            });

            Trim();
        }
        catch (Exception ex)
        {
            if (tmpBody != null) { try { File.Delete(tmpBody); } catch { } }

            Plugin.Log.Warning(
                LogScrub.Clean($"Could not cache '{url}': {ex.Message}"));
        }
    }

    private Meta? ReadMeta(string key)
    {
        try
        {
            var path = MetaPath(key);
            if (!File.Exists(path)) return null;
            return Newtonsoft.Json.JsonConvert.DeserializeObject<Meta>(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }

    private void WriteMeta(string key, Meta meta)
    {
        string? tmpMeta = null;
        try
        {
            if (!root.Exists) root.Create();
            var metaPath = MetaPath(key);
            tmpMeta = metaPath + ".tmp." + Guid.NewGuid().ToString("N");
            File.WriteAllText(tmpMeta, Newtonsoft.Json.JsonConvert.SerializeObject(meta));
            File.Move(tmpMeta, metaPath, overwrite: true);
            tmpMeta = null;
        }
        catch (Exception ex)
        {
            if (tmpMeta != null) { try { File.Delete(tmpMeta); } catch { } }
            Plugin.Log.Warning($"Could not write cache metadata: {ex.Message}");
        }
    }

    private static void Touch(string path)
    {
        try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); } catch { }
    }

    private void Trim()
    {
        try
        {
            if (!root.Exists) return;

            var files = new List<FileInfo>(root.GetFiles("*.bin"));
            long total = 0;
            foreach (var f in files) total += f.Length;
            if (total <= MaxBytes) return;

            files.Sort((a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));

            foreach (var f in files)
            {
                if (total <= MaxBytes) break;
                total -= f.Length;

                var key = Path.GetFileNameWithoutExtension(f.Name);
                try { f.Delete(); } catch { }
                try { File.Delete(MetaPath(key)); } catch { }
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning($"Could not trim the download cache: {ex.Message}");
        }
    }

    public (long Bytes, int Files) Size()
    {
        try
        {
            if (!root.Exists) return (0, 0);

            long total = 0;
            var files = root.GetFiles("*.bin");
            foreach (var f in files) total += f.Length;
            return (total, files.Length);
        }
        catch
        {
            return (0, 0);
        }
    }

    public void Clear()
    {
        try
        {
            if (root.Exists) root.Delete(recursive: true);
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning($"Could not clear the download cache: {ex.Message}");
        }
    }
}
