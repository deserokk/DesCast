using System;
using System.Text.RegularExpressions;

namespace DesCast;

internal static class LogScrub
{

    internal const string UserPlaceholder = "<user>";

    private static readonly Regex ProfilePath = new(
        @"(?<head>[A-Za-z]:[\\/]Users[\\/])(?<who>[^\\/""'<>|*?\p{Cc}]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AnyUrl = new(
        @"https?://[^\s""'<>]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly char[] UrlTail = { '.', ',', ';', ':', ')', ']', '}', '!', '?' };

    private static volatile (string Literal, string With)[] secrets = Array.Empty<(string, string)>();

    internal static void Watch(string? relayUrl, string? relayToken)
    {
        var list = new System.Collections.Generic.List<(string, string)>(3);

        if (relayToken is { Length: > 0 } && relayToken.Trim().Length >= 8)
            list.Add((relayToken.Trim(), "<token>"));

        var url = (relayUrl ?? string.Empty).Trim().TrimEnd('/');
        if (url.Length > 0)
        {
            list.Add((url, "<relay>"));

            try
            {
                var host = new Uri(url).Host;
                if (host.Length >= 4) list.Add((host, "<relay>"));
            }
            catch {  }
        }

        secrets = list.ToArray();
    }

    internal static string Clean(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? string.Empty;

        var s = text;

        if (s.Contains("://", StringComparison.Ordinal))
            s = AnyUrl.Replace(s, RedactMatch);

        if (s.Contains(":\\Users", StringComparison.OrdinalIgnoreCase)
            || s.Contains(":/Users", StringComparison.OrdinalIgnoreCase))
            s = ProfilePath.Replace(s, m => m.Groups["head"].Value + UserPlaceholder);

        s = ReplaceNames(s);

        foreach (var (literal, with) in secrets)
            if (literal.Length > 0)
                s = s.Replace(literal, with, StringComparison.OrdinalIgnoreCase);

        return s;
    }

    private static string RedactMatch(Match m)
    {
        var raw = m.Value.TrimEnd(UrlTail);
        var tail = m.Value[raw.Length..];
        return MediaResolver.Redact(raw) + tail;
    }

    private static readonly (string Word, string With)[] Names =
    {
        (SafeName(() => Environment.UserName), UserPlaceholder),
        (SafeName(() => Environment.MachineName), "<machine>"),
        (SafeName(() => Environment.UserDomainName), "<domain>"),
    };

    private static string ReplaceNames(string s)
    {
        foreach (var (word, with) in Names) s = ReplaceWord(s, word, with);
        return s;
    }

    private static string SafeName(Func<string> read)
    {
        try
        {
            var value = read();
            return value.Length >= 4 ? value : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string ReplaceWord(string s, string word, string with)
        => word.Length == 0 || !s.Contains(word, StringComparison.OrdinalIgnoreCase)
            ? s
            : s.Replace(word, with, StringComparison.OrdinalIgnoreCase);
}
