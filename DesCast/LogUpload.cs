using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DesCast;

internal static class LogUpload
{

    internal const int MaxBundleBytes = 256 * 1024;

    private static readonly (string File, int Budget, string What)[] Parts =
    {
        ("dependencies.log", 24 * 1024,
         "which versions of yt-dlp, Deno, ffmpeg and VLC are installed, and whether each one "
         + "answered when it was asked"),
        ("video-probe.log", 56 * 1024,
         "what this machine's graphics card can do, and which media libraries other plugins "
         + "have loaded into the game"),
        ("video.log", 160 * 1024,
         "the most recent playback attempts: what was asked for, what each tool said back, "
         + "and every error"),
    };

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    private static readonly object Gate = new();

    internal const string PreviewFileName = "upload-preview.txt";

    private const int PreviewLines = 120;

    private static string? bundle;

    private static string? previewPath;

    private static string head = string.Empty;

    private static int hiddenLines;

    private static int sending;

    internal static string Message { get; private set; } = string.Empty;

    internal static bool MessageIsError { get; private set; }

    internal static bool Busy => Volatile.Read(ref sending) != 0;

    internal static string? Ready
    {
        get { lock (Gate) return bundle; }
    }

    internal static int ReadyBytes
    {
        get
        {
            lock (Gate) return bundle is null ? 0 : Encoding.UTF8.GetByteCount(bundle);
        }
    }

    internal static string Head
    {
        get { lock (Gate) return head; }
    }

    internal static int HiddenLines
    {
        get { lock (Gate) return hiddenLines; }
    }

    internal static string? PreviewPath
    {
        get { lock (Gate) return previewPath; }
    }

    internal static IEnumerable<string> Describes()
    {
        foreach (var (file, _, what) in Parts) yield return what;
        yield return "the anonymous id this plugin was given by the relay (never your "
                     + "character name, and never your Windows account name)";
    }

    internal static void Forget()
    {
        lock (Gate)
        {
            bundle = null;
            head = string.Empty;
            hiddenLines = 0;

            if (previewPath is { Length: > 0 } p)
            {
                try { if (File.Exists(p)) File.Delete(p); }
                catch {  }
            }
            previewPath = null;
        }
        Message = string.Empty;
        MessageIsError = false;
    }

    internal static int Build(Configuration cfg, string configDirectory)
    {

        LogScrub.Watch(cfg.RelayUrl, cfg.RelayToken);

        var sb = new StringBuilder(64 * 1024);
        sb.Append("DesCast diagnostic log").Append('\n');
        sb.Append("plugin ")
          .Append(typeof(LogUpload).Assembly.GetName().Version?.ToString() ?? "unknown")
          .Append('\n');

        sb.Append("sent ").Append(DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm")).Append("Z\n");

        sb.Append("uid ").Append(cfg.RelayUid.Length > 0 ? cfg.RelayUid : "(none)").Append('\n');

        sb.Append("dormancy ").Append(Dormancy.Awake ? "awake" : "asleep")
          .Append(" in ").Append(Dormancy.PlaceName)
          .Append(" (territory ").Append(Dormancy.Territory).Append(") — ")
          .Append(Dormancy.Why).Append('\n');

        foreach (var (file, budget, _) in Parts)
        {
            sb.Append('\n').Append("===== ").Append(file).Append(' ');
            var (text, note) = Tail(Path.Combine(configDirectory, file), budget);
            sb.Append(note).Append(" =====").Append('\n');
            if (text.Length > 0)
            {

                sb.Append(LogScrub.Clean(text));
                if (!text.EndsWith('\n')) sb.Append('\n');
            }
        }

        var built = sb.ToString();

        while (Encoding.UTF8.GetByteCount(built) > MaxBundleBytes && built.Length > 1024)
            built = built[(built.Length / 8)..];

        var lines = built.Split('\n');
        var shown = Math.Min(lines.Length, PreviewLines);

        lock (Gate)
        {
            bundle = built;
            head = string.Join('\n', lines, 0, shown);
            hiddenLines = lines.Length - shown;
            previewPath = WritePreview(configDirectory, built);
        }

        Message = string.Empty;
        MessageIsError = false;
        return Encoding.UTF8.GetByteCount(built);
    }

    private static string? WritePreview(string configDirectory, string text)
    {
        try
        {
            var path = Path.Combine(configDirectory, PreviewFileName);
            using var writer = new StreamWriter(
                new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read),
                new UTF8Encoding(false))
            { NewLine = "\n" };
            writer.Write(text);
            return path;
        }
        catch
        {

            return null;
        }
    }

    private static (string Text, string Note) Tail(string path, int budget)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                                              FileShare.ReadWrite | FileShare.Delete);
            var length = stream.Length;
            if (length == 0) return (string.Empty, "(empty)");

            var take = (int)Math.Min(length, budget);
            stream.Seek(length - take, SeekOrigin.Begin);
            var buffer = new byte[take];
            var got = stream.Read(buffer, 0, take);

            var text = new UTF8Encoding(false, false).GetString(buffer, 0, got);
            if (take < length)
            {
                var nl = text.IndexOf('\n');
                text = nl >= 0 && nl + 1 < text.Length ? text[(nl + 1)..] : text;
                return (text, $"last {take / 1024} KB of {length / 1024} KB");
            }

            return (text, $"all {Math.Max(1, length / 1024)} KB");
        }
        catch (FileNotFoundException)
        {
            return (string.Empty, "(not written yet)");
        }
        catch (DirectoryNotFoundException)
        {
            return (string.Empty, "(not written yet)");
        }
        catch (Exception ex)
        {

            return (string.Empty, $"(could not be read: {ex.GetType().Name})");
        }
    }

    internal static void Send(Configuration cfg)
    {
        string? text;
        lock (Gate) text = bundle;

        if (text is null)
        {
            Say("Nothing has been prepared to send yet.", true);
            return;
        }
        if (cfg.RelayUrl.Trim().Length == 0 || cfg.RelayToken.Trim().Length == 0)
        {
            Say("There is no relay set up, so there is nowhere to send it.", true);
            return;
        }
        if (Interlocked.CompareExchange(ref sending, 1, 0) != 0) return;

        Say("Sending...", false);
        _ = Task.Run(() => SendAsync(cfg.RelayUrl.Trim().TrimEnd('/'), cfg.RelayToken.Trim(), text!));
    }

    private static async Task SendAsync(string url, string token, string text)
    {
        try
        {
            using var content = new StringContent(text, Encoding.UTF8, "text/plain");
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{url}/v1/logs")
            {
                Content = content,
            };
            request.Headers.Add("Authorization", "Bearer " + token);

            using var resp = await Http.SendAsync(request).ConfigureAwait(false);

            Say(Describe(resp.StatusCode), !resp.IsSuccessStatusCode);
        }
        catch (Exception ex)
        {

            Say($"Could not reach the relay ({ex.GetType().Name}).", true);
        }
        finally
        {
            Volatile.Write(ref sending, 0);
        }
    }

    private static string Describe(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Accepted or HttpStatusCode.Created or HttpStatusCode.OK
            => "Sent. Thank you — there is nothing else to do.",
        HttpStatusCode.ServiceUnavailable
            => "The relay is not collecting logs at the moment. Nothing was sent. Ask Chris "
               + "to switch collection on, then press this again.",
        HttpStatusCode.Unauthorized
            => "The relay did not recognise this installation's identity. Nothing was sent.",
        HttpStatusCode.RequestEntityTooLarge
            => "The relay said that was too big. Nothing was sent.",
        HttpStatusCode.UnsupportedMediaType
            => "The relay would not accept the file. Nothing was sent.",
        _ => $"The relay answered {(int)status} and did not take it.",
    };

    private static void Say(string message, bool isError)
    {
        Message = message;
        MessageIsError = isError;
    }
}
