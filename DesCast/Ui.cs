using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace DesCast;

internal static class Ui
{

    public static void ErrorText(string text, float indent = 0f)
    {
        if (indent > 0f) ImGui.Indent(indent);
        ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(1f, 0.5f, 0.45f, 1f));
        ImGui.TextWrapped(text);
        ImGui.PopStyleColor();
        if (indent > 0f) ImGui.Unindent(indent);
    }

    public static string Count(int n, string noun)
        => n == 1 ? $"1 {noun}" : $"{n} {noun}s";

    public static string Shorten(string url)
        => url.Length <= 46 ? url : url[..28] + "..." + url[^12..];

    public static void OpenLink(string url)
    {
        try
        {
            System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning($"Could not open {url}: {ex.Message}");
        }
    }
}
