using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json.Linq;

namespace DesCast;

public sealed class QueueItem
{
    public string Source = string.Empty;

    public string By = string.Empty;

    public string Title = string.Empty;

    public int DurationSeconds;

    public string Label = string.Empty;
}

public sealed class CastQueue
{

    private const string Type = "queue";

    internal const int MaxBodyBytes = 7 * 1024;

    public const int MaxItems = 60;

    internal const int MaxTitleChars = 52;

    private const double SettleSeconds = 0.70;

    private const int MaxMergeRounds = 3;

    private readonly ICastRelay relay;
    private readonly Action<string> log;

    public CastQueue(ICastRelay relay, Action<string> log)
    {
        this.relay = relay;
        this.log = log;
    }

    private readonly List<QueueItem> items = new();

    public IReadOnlyList<QueueItem> Items => items;

    public long Revision { get; private set; }

    public bool Bucket { get; private set; }

    public bool Repeat { get; private set; }

    public bool Autoplay { get; private set; }

    public string? Problem { get; private set; }

    public int Publishes { get; private set; }

    public int Trimmed { get; private set; }

    public int IndexOf(string? source)
    {
        if (source is not { Length: > 0 }) return -1;
        for (var i = 0; i < items.Count; i++)
            if (string.Equals(items[i].Source.Trim(), source.Trim(), StringComparison.Ordinal))
                return i;

        return -1;
    }

    public QueueItem? NextAfter(string? source)
    {
        var at = IndexOf(source);
        if (at < 0) return null;
        return at + 1 < items.Count ? items[at + 1] : null;
    }

    public QueueItem? First => items.Count > 0 ? items[0] : null;

    private readonly List<QueueItem> pending = new();
    private int mergeRounds;

    public int Add(IReadOnlyList<QueueItem> incoming)
    {
        var added = 0;
        foreach (var item in incoming)
        {
            if (items.Count >= MaxItems) break;
            if (item.Source.Length == 0) continue;

            item.By = relay.Tag;
            item.Title = Trim(item.Title);
            items.Add(item);

            pending.Add(item);
            added++;
        }

        if (added > 0)
        {
            mergeRounds = 0;
            Relabel();
            Touch();
        }

        return added;
    }

    public void InsertFirst(QueueItem item)
    {
        if (item.Source.Length == 0) return;

        while (items.Count >= MaxItems)
        {
            pending.Remove(items[^1]);
            items.RemoveAt(items.Count - 1);
        }

        item.By = relay.Tag;
        item.Title = Trim(item.Title);
        items.Insert(0, item);
        pending.Add(item);
        mergeRounds = 0;
        Relabel();
        Touch();
    }

    public void Replace(IReadOnlyList<QueueItem> incoming)
    {
        items.Clear();
        pending.Clear();
        Add(incoming);
        Touch();
    }

    public void Clear()
    {
        if (items.Count == 0) return;
        items.Clear();
        pending.Clear();
        Touch();
    }

    public void RemoveAt(int index)
    {
        if (index < 0 || index >= items.Count) return;
        pending.Remove(items[index]);
        items.RemoveAt(index);
        Relabel();
        Touch();
    }

    public void Move(int index, int by)
    {
        var to = index + by;
        if (index < 0 || index >= items.Count || to < 0 || to >= items.Count) return;

        var item = items[index];
        items.RemoveAt(index);
        items.Insert(to, item);
        Relabel();
        Touch();
    }

    public bool Shuffle(string? currentSource = null)
    {
        var count = items.Count;
        if (count < 2) return false;

        var before = items.ToArray();
        var playing = IndexOf(currentSource);
        if (playing > 0)
        {
            var cur = items[playing];
            items.RemoveAt(playing);
            items.Insert(0, cur);
        }

        var startIdx = playing >= 0 ? 1 : 0;
        var tailCount = count - startIdx;
        if (tailCount >= 2)
        {
            for (var i = count - 1; i > startIdx; i--)
            {
                var j = Random.Shared.Next(startIdx, i + 1);
                (items[i], items[j]) = (items[j], items[i]);
            }

            var identical = true;
            for (var i = 0; i < count; i++)
            {
                if (!ReferenceEquals(items[i], before[i]))
                {
                    identical = false;
                    break;
                }
            }
            if (identical)
            {
                var j = Random.Shared.Next(startIdx + 1, count);
                (items[startIdx], items[j]) = (items[j], items[startIdx]);
            }
        }
        else if (playing <= 0)
        {
            return false;
        }

        Relabel();
        Touch();
        return true;
    }

    public void SetBucket(bool on)
    {
        if (Bucket == on) return;
        Bucket = on;
        Touch();
    }

    public void SetRepeat(bool on)
    {
        if (Repeat == on) return;
        Repeat = on;
        Touch();
    }

    public void SetAutoplay(bool on)
    {
        if (Autoplay == on) return;
        Autoplay = on;
        Touch();
    }

    public (QueueItem Item, long OffsetMs, long TotalMs)? ResolveUtcPointer(long utcNowMs)
    {
        if (items.Count == 0) return null;
        long totalMs = 0;
        for (var i = 0; i < items.Count; i++)
            if (items[i].DurationSeconds > 0) totalMs += items[i].DurationSeconds * 1000L;
        if (totalMs <= 0) return (items[0], 0, 0);

        var slot = ((utcNowMs % totalMs) + totalMs) % totalMs;
        long acc = 0;
        for (var i = 0; i < items.Count; i++)
        {
            var durMs = items[i].DurationSeconds * 1000L;
            if (durMs <= 0) continue;
            if (slot < acc + durMs)
                return (items[i], slot - acc, durMs);
            acc += durMs;
        }
        return (items[0], 0, items[0].DurationSeconds * 1000L);
    }

    private void Touch() => settleLeft = SettleSeconds;

    private double settleLeft;

    internal void Tick(double frameSeconds)
    {
        if (settleLeft <= 0.0) return;

        settleLeft -= Math.Clamp(frameSeconds, 0.0, 0.25);
        if (settleLeft > 0.0) return;

        settleLeft = 0.0;
        Publish();
    }

    private void Publish()
    {
        if (!relay.Live)
        {
            Problem = "The relay is not connected, so nobody else has this list.";
            return;
        }

        Revision++;

        var array = new JArray();
        var body = new JObject
        {
            ["n"] = Nonce(),
            ["by"] = relay.Tag,
            ["rev"] = Revision,
            ["bucket"] = Bucket,
            ["repeat"] = Repeat,
            ["autoplay"] = Autoplay,
            ["i"] = array,
        };

        foreach (var item in items)
        {
            var obj = new JObject
            {
                ["s"] = item.Source,
                ["b"] = item.By,
                ["t"] = item.Title,
            };
            if (item.DurationSeconds > 0) obj["d"] = item.DurationSeconds;
            array.Add(obj);
        }

        var untitled = 0;
        for (var i = array.Count - 1; i >= 0 && Oversize(body); i--)
        {
            if (array[i]["t"] is not { } t || t.Value<string>() is not { Length: > 0 }) continue;

            array[i]["t"] = string.Empty;
            untitled++;
        }

        var dropped = 0;
        while (array.Count > 0 && Oversize(body))
        {
            array.RemoveAt(array.Count - 1);
            dropped++;
        }

        Trimmed = dropped;
        Problem = dropped > 0
            ? $"The room's list holds {array.Count} of these — the rest did not fit in one "
              + "message. Take something out and they will go in."
            : null;

        LastBodyBytes = Encoding.UTF8.GetByteCount(
            body.ToString(Newtonsoft.Json.Formatting.None));

        relay.Send(Type, body);
        Publishes++;
        log($"queue: published rev {Revision}, {array.Count} item(s), {LastBodyBytes} bytes"
            + (untitled > 0 ? $", {untitled} sent without their titles to fit" : string.Empty)
            + (dropped > 0 ? $", {dropped} dropped to fit" : string.Empty)
            + (Bucket ? ", anyone may add" : string.Empty)
            + (Repeat ? ", repeat on" : string.Empty)
            + (Autoplay ? ", autoplay on" : string.Empty));
    }

    private static bool Oversize(JObject body)
        => Encoding.UTF8.GetByteCount(body.ToString(Newtonsoft.Json.Formatting.None))
           > MaxBodyBytes;

    public int LastBodyBytes { get; private set; }

    internal bool Handle(RelayEvent ev)
    {
        if (!string.Equals(ev.Type, Type, StringComparison.Ordinal)) return false;

        var rev = ev.Data.Value<long?>("rev") ?? 0;
        if (rev < Revision) return true;

        Revision = rev;
        Bucket = ev.Data.Value<bool?>("bucket") ?? false;
        Repeat = ev.Data.Value<bool?>("repeat") ?? false;
        Autoplay = ev.Data.Value<bool?>("autoplay") ?? false;

        items.Clear();
        if (ev.Data["i"] is JArray array)
        {
            foreach (var raw in array)
            {
                if (raw is not JObject o) continue;

                var source = o.Value<string>("s") ?? string.Empty;
                if (source.Length == 0 || items.Count >= MaxItems) continue;

                items.Add(new QueueItem
                {
                    Source = source,
                    By = o.Value<string>("b") ?? string.Empty,
                    Title = Trim(o.Value<string>("t") ?? string.Empty),
                    DurationSeconds = Math.Max(0, o.Value<int?>("d") ?? 0),
                });
            }
        }

        Relabel();

        if (pending.Count > 0)
        {
            for (var i = pending.Count - 1; i >= 0; i--)
                if (IndexOf(pending[i].Source) >= 0) pending.RemoveAt(i);

            if (pending.Count > 0 && mergeRounds < MaxMergeRounds)
            {
                mergeRounds++;
                foreach (var mine in pending)
                    if (items.Count < MaxItems) items.Add(mine);

                Relabel();

                settleLeft = SettleSeconds + SlotSeconds(relay.Tag);
                log($"queue: {pending.Count} of our own addition(s) were not in rev {rev}; "
                    + $"putting them back (round {mergeRounds} of {MaxMergeRounds})");
            }
            else if (pending.Count > 0)
            {
                pending.Clear();
                Problem = "Something you added kept being written over by somebody else "
                          + "adding at the same time. Try that link again.";
            }
        }

        return true;
    }

    internal void OnRelayRestarted()
    {
        if (items.Count == 0) return;
        settleLeft = SettleSeconds + SlotSeconds(relay.Tag);
        log($"queue: the relay restarted, so the room's copy of the list is gone; "
            + $"republishing {items.Count} item(s) in {settleLeft:F1}s unless somebody beats us");
    }

    internal void OnRoomChanged()
    {
        items.Clear();
        pending.Clear();
        Revision = 0;
        Bucket = false;
        Repeat = false;
        Autoplay = false;
        settleLeft = 0.0;
        mergeRounds = 0;
        Problem = null;
    }

    internal static double SlotSeconds(string tag)
    {
        if (tag.Length == 0) return 0.0;

        var h = 0u;
        foreach (var c in tag) h = (h * 31u) + c;
        return (h % 4u) * 0.6;
    }

    private static string Trim(string title)
    {
        var clean = title.Replace('\n', ' ').Replace('\r', ' ').Trim();
        return clean.Length <= MaxTitleChars ? clean : clean[..MaxTitleChars].TrimEnd() + "…";
    }

    private void Relabel()
    {
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var what = item.Title.Length > 0 ? item.Title : Shorten(PageOf(item.Source));
            item.Label = (i + 1).ToString(CultureInfo.InvariantCulture) + ". " + what;
        }
    }

    private static string PageOf(string source)
    {
        const string video = "video:";
        const string music = "music:";

        if (source.StartsWith(video, StringComparison.OrdinalIgnoreCase))
            return source[video.Length..].Trim();
        if (source.StartsWith(music, StringComparison.OrdinalIgnoreCase))
            return source[music.Length..].Trim();

        return source.Trim();
    }

    private static string Shorten(string url)
        => url.Length <= 46 ? url : url[..28] + "..." + url[^12..];

    private static string Nonce()
    {
        var b = new byte[8];
        RandomNumberGenerator.Fill(b);
        return Convert.ToHexString(b).ToLowerInvariant();
    }
}
