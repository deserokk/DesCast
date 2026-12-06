using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace DesCast;

internal sealed class ProbeReport
{

    private const int Wrap = 88;

    private const int LabelWidth = 38;

    private readonly StringBuilder sb = new();

    private int failures;
    private int skips;

    public void Title(string pluginVersion, DateTimeOffset when)
    {
        Raw("DesCast video playback probe");
        Raw("============================");
        Raw($"plugin {pluginVersion}, run {when.ToLocalTime():yyyy-MM-dd HH:mm:ss} local "
            + $"({when.ToUniversalTime():yyyy-MM-dd HH:mm:ss}Z)");
        Blank();
        Prose("This file is a measurement, not a feature. It answers four questions that "
            + "decide how video could be played on a DesCast screen, and it had to be taken "
            + "inside the running game because nothing outside the game can answer them.");
        Blank();
        Prose("Each section ends in a line beginning ANSWER, in plain words. Everything "
            + "above an ANSWER line is the raw reading it came from. A line beginning "
            + "FAILED or SKIPPED means that reading could not be taken, and says why — the "
            + "sections are independent, so one failing does not invalidate the others.");
        Blank();
    }

    public void Question(int number, string text)
    {
        Blank();
        var heading = $"Q{number}. {text}";
        Raw(heading);
        Raw(new string('-', Math.Min(heading.Length, Wrap)));
    }

    public void Fact(string label, string value)
        => Raw("  " + label.PadRight(LabelWidth) + value);

    public void Pointer(string label, nint value)
        => Fact(label, value == 0 ? "null" : "0x" + ((ulong)value).ToString("X16"));

    public void Fact(string label, bool value) => Fact(label, value ? "yes" : "no");

    public void Failed(string what, string why)
    {
        failures++;
        Raw("  FAILED  " + what);
        foreach (var line in WrapText(why, Wrap - 10)) Raw("          " + line);
    }

    public void Skipped(string what, string why)
    {
        skips++;
        Raw("  SKIPPED " + what);
        foreach (var line in WrapText(why, Wrap - 10)) Raw("          " + line);
    }

    public void Answer(string text)
    {
        Blank();
        var wrapped = WrapText(text, Wrap - 10);
        var first = true;
        foreach (var line in wrapped)
        {
            Raw(first ? "  ANSWER  " + line : "          " + line);
            first = false;
        }
    }

    public void Note(string text)
    {
        foreach (var line in WrapText(text, Wrap - 2)) Raw("  " + line);
    }

    public void Hresult(string label, int hr, string? name = null)
    {
        var code = "0x" + ((uint)hr).ToString("X8");
        var verdict = hr >= 0 ? "ok" : "FAILED";
        Fact(label, name is null ? $"{code}  {verdict}" : $"{code}  {verdict}  {name}");
        if (hr < 0) failures++;
    }

    public void Timing(string label, IReadOnlyList<double> samplesMs, long bytesMoved)
    {
        if (samplesMs.Count == 0)
        {
            Fact(label, "no samples");
            return;
        }

        var sorted = new double[samplesMs.Count];
        for (var i = 0; i < samplesMs.Count; i++) sorted[i] = samplesMs[i];
        Array.Sort(sorted);

        var min = sorted[0];
        var max = sorted[^1];
        var median = sorted.Length % 2 == 1
            ? sorted[sorted.Length / 2]
            : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) * 0.5;

        var p95 = sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(0.95 * sorted.Length) - 1)];

        Fact(label, $"n={samplesMs.Count}  "
            + $"min {Ms(min)}  median {Ms(median)}  p95 {Ms(p95)}  max {Ms(max)}"
            + $"  first {Ms(samplesMs[0])}");

        if (bytesMoved > 0 && median > 0)
        {
            var gbps = bytesMoved / (median / 1000.0) / (1024.0 * 1024.0 * 1024.0);
            Fact(string.Empty, $"at the median that is {gbps.ToString("F2", CultureInfo.InvariantCulture)} GiB/s "
                + $"for {bytesMoved / (1024.0 * 1024.0):F2} MiB");
        }
    }

    private static string Ms(double v) => v.ToString("F3", CultureInfo.InvariantCulture) + "ms";

    public void Blank() => sb.Append(Environment.NewLine);

    public int Mark() => sb.Length;

    public void RewindTo(int mark)
    {
        if (mark >= 0 && mark <= sb.Length) sb.Length = mark;
    }

    public void Raw(string line) => sb.Append(line).Append(Environment.NewLine);

    private void Prose(string text)
    {
        foreach (var line in WrapText(text, Wrap)) Raw(line);
    }

    public void Close()
    {
        Blank();
        Raw(new string('=', Wrap));
        Raw(failures == 0 && skips == 0
            ? "Every reading was taken. Nothing failed and nothing was skipped."
            : $"{failures} reading(s) failed, {skips} deliberately skipped. "
              + "Search this file for FAILED and SKIPPED.");
        Prose("Nothing in this run changed how the game renders, and nothing it created is "
            + "still resident.");
    }

    public string ToText() => sb.ToString();

    public bool TryWrite(string path, out string error)
    {
        error = string.Empty;
        try
        {
            var dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !System.IO.Directory.Exists(dir))
                System.IO.Directory.CreateDirectory(dir);

            System.IO.File.WriteAllText(path, LogScrub.Clean(sb.ToString()),
                                        new UTF8Encoding(true));
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static List<string> WrapText(string text, int width)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(text)) { result.Add(string.Empty); return result; }
        if (width < 16) width = 16;

        var line = new StringBuilder();
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.Length > 0 && line.Length + 1 + word.Length > width)
            {
                result.Add(line.ToString());
                line.Clear();
            }
            if (line.Length > 0) line.Append(' ');
            line.Append(word);
        }
        if (line.Length > 0) result.Add(line.ToString());
        return result;
    }
}
