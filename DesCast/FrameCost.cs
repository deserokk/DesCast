using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace DesCast;

internal static class FrameCost
{

    internal enum Slot
    {

        DrawTotal,

        Probe,

        Volume,

        Windows,

        Sweep,

        Silence,

        Layout,

        Board,

        Relay,

        Location,

        BuildPanels,

        Render,

        UpdateTotal,

        Keys,

        Spatial,

        Harness,
    }

    private const int SlotCount = (int)Slot.Harness + 1;

    internal const int DefaultWindowSeconds = 60;

    private const int MaxRows = 24;

    private enum Place
    {

        Outside,

        HouseNoScreens,

        HouseWithScreens,
    }

    private sealed class Row
    {
        public ushort Territory;
        public Place Where;
        public string Name = string.Empty;
        public long Frames;
        public long Updates;
        public readonly long[] Ticks = new long[SlotCount];
        public readonly long[] Worst = new long[SlotCount];
        public readonly long[] Bytes = new long[SlotCount];
        public readonly long[] Hits = new long[SlotCount];
    }

    private static volatile bool armed;

    private static long stopAt;

    private static Row? current;

    private static readonly Dictionary<int, Row> rows = new();

    [ThreadStatic] private static long cursor;

    [ThreadStatic] private static long cursorBytes;

    internal static bool Armed => armed;

    internal static double Remaining
        => armed ? Math.Max(0, (stopAt - Stopwatch.GetTimestamp()) / (double)Stopwatch.Frequency) : 0;

    internal static void Arm(int seconds)
    {
        lock (rows)
        {
            rows.Clear();
            current = null;
        }

        stopAt = Stopwatch.GetTimestamp() + (long)(Math.Clamp(seconds, 5, 900) * (double)Stopwatch.Frequency);
        armed = true;
    }

    internal static string Disarm()
    {
        armed = false;
        current = null;
        lock (rows) return Format();
    }

    internal static void BeginDraw(ushort territory, bool inHouse, bool screensHere, string name)
    {
        if (!armed) return;

        var started = Stopwatch.GetTimestamp();

        if (started >= stopAt) { Finish(); return; }

        var place = !inHouse ? Place.Outside
                  : screensHere ? Place.HouseWithScreens
                  : Place.HouseNoScreens;

        var key = (territory << 2) | (int)place;

        Row? row;
        lock (rows)
        {
            if (!rows.TryGetValue(key, out row))
            {

                if (rows.Count >= MaxRows) { row = null; }
                else rows[key] = row = new Row { Territory = territory, Where = place, Name = name };
            }
        }

        current = row;

        var spent = Stopwatch.GetTimestamp() - started;
        if (row is not null)
        {
            row.Frames++;
            row.Ticks[(int)Slot.Harness] += spent;
            row.Hits[(int)Slot.Harness]++;
            if (spent > row.Worst[(int)Slot.Harness]) row.Worst[(int)Slot.Harness] = spent;
        }

        Reset();
    }

    internal static void BeginUpdate()
    {
        if (!armed) return;
        if (current is { } row) row.Updates++;
        Reset();
    }

    internal static void Reset()
    {
        if (!armed) return;
        cursorBytes = GC.GetAllocatedBytesForCurrentThread();
        cursor = Stopwatch.GetTimestamp();
    }

    internal static void Mark(Slot slot)
    {
        if (!armed) return;

        var now = Stopwatch.GetTimestamp();
        var bytes = GC.GetAllocatedBytesForCurrentThread();

        if (current is { } row)
        {
            var i = (int)slot;
            var spent = now - cursor;
            row.Ticks[i] += spent;
            row.Bytes[i] += bytes - cursorBytes;
            row.Hits[i]++;
            if (spent > row.Worst[i]) row.Worst[i] = spent;
        }

        cursor = now;
        cursorBytes = bytes;
    }

    internal static void Span(Slot slot, long startedTicks, long startedBytes)
    {
        if (!armed) return;
        if (current is not { } row) return;

        var i = (int)slot;
        var spent = Stopwatch.GetTimestamp() - startedTicks;
        row.Ticks[i] += spent;
        row.Bytes[i] += GC.GetAllocatedBytesForCurrentThread() - startedBytes;
        row.Hits[i]++;
        if (spent > row.Worst[i]) row.Worst[i] = spent;
    }

    internal static (long Ticks, long Bytes) Open()
        => armed ? (Stopwatch.GetTimestamp(), GC.GetAllocatedBytesForCurrentThread()) : (0, 0);

    private static void Finish()
    {
        var text = Disarm();

        System.Threading.Tasks.Task.Run(() =>
        {
            var (ok, where) = Write(text);
            Plugin.Chat.Print(ok
                ? $"DesCast: frame costs written to {where}"
                : $"DesCast: could not write the frame costs: {where}");
        });
    }

    internal static (bool Ok, string Where) Write(string text)
    {
        try
        {
            var dir = Plugin.PluginInterface.ConfigDirectory;
            if (!dir.Exists) dir.Create();
            var path = System.IO.Path.Combine(dir.FullName, "cost.log");
            System.IO.File.AppendAllText(path, LogScrub.Clean(text) + Environment.NewLine);
            return (true, path);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static string Format()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine();
        sb.AppendLine($"=== DesCast frame cost, {DateTimeOffset.UtcNow:u} ===");
        sb.AppendLine($"    timer frequency {Stopwatch.Frequency} Hz; "
                      + $"{(Stopwatch.IsHighResolution ? "high resolution" : "LOW RESOLUTION - treat as a bound")}");

        if (rows.Count == 0)
        {
            sb.AppendLine("    no frames measured.");
            return sb.ToString();
        }

        foreach (var row in rows.Values)
        {
            var place = row.Where switch
            {
                Place.HouseWithScreens => "in a house, screens in this room",
                Place.HouseNoScreens   => "in a house, no screens in this room",
                _                      => "not in a house",
            };

            sb.AppendLine();
            sb.AppendLine($"  territory {row.Territory} ({row.Name}) - {place}");
            sb.AppendLine($"    {row.Frames} draw frames, {row.Updates} framework updates");
            sb.AppendLine("    section          calls      mean us     worst us    bytes/frame");

            for (var i = 0; i < SlotCount; i++)
            {
                if (row.Hits[i] == 0) continue;

                var name = ((Slot)i).ToString();
                var mean = row.Ticks[i] * 1_000_000.0 / Stopwatch.Frequency / row.Hits[i];
                var worst = row.Worst[i] * 1_000_000.0 / (double)Stopwatch.Frequency;

                var per = Math.Max(1, row.Hits[i]);
                var bytes = row.Bytes[i] / (double)per;

                sb.AppendLine($"    {name,-15} {row.Hits[i],8} {mean,12:0.00} {worst,12:0.00} {bytes,14:0.0}");
            }
        }

        sb.AppendLine();
        sb.AppendLine("    Harness is this instrument's own cost; subtract it from DrawTotal.");
        return sb.ToString();
    }
}
