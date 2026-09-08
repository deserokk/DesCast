using System;
using System.Collections.Generic;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;

namespace DesCast;

internal sealed unsafe class CompanyBoard
{

    private const string Tag = "screens:";

    private readonly Configuration config;
    private string lastSeenRaw = string.Empty;

    public CompanyBoard(Configuration config)
    {
        this.config = config;
        Plugin.Chat.ChatMessage += this.OnChatMessage;
    }

    public void Dispose() => Plugin.Chat.ChatMessage -= this.OnChatMessage;

    private void OnChatMessage(Dalamud.Game.Chat.IHandleableChatMessage chat)
    {
        try
        {
            if (chat.Sender.TextValue.Length != 0) return;

            var text = chat.Message.TextValue;
            if (text.IndexOf("company board", StringComparison.OrdinalIgnoreCase) < 0) return;

            Plugin.Log.Information($"Company board seen in chat (kind {chat.LogKind}).");
            Accept(text);
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning($"Company board chat read failed: {ex.Message}");
        }
    }

    public void Tick()
    {
        var agent = AgentFreeCompany.Instance();
        if (agent is null) return;

        var raw = agent->Board.ToString();
        if (string.IsNullOrEmpty(raw) || raw == lastSeenRaw) return;

        Accept(raw);
    }

    private void Accept(string raw)
    {
        if (string.IsNullOrEmpty(raw) || raw == lastSeenRaw) return;
        lastSeenRaw = raw;

        var found = Parse(raw);

        var seenChanged = config.CompanyBoardSeenAt is null;
        config.CompanyBoardSeenAt = DateTimeOffset.UtcNow;

        if (SameAsStored(found))
        {
            if (seenChanged) config.Save();
            return;
        }

        var removed = config.CompanyBoardUrls.Count > 0 && found.Count == 0;

        config.CompanyBoardUrls = found;
        config.Save();

        Plugin.Log.Information(removed
            ? "Company board: the screen link was removed; company screens cleared."
            : $"Company board: picked up {found.Count} screen link(s).");
    }

    internal static List<string> Parse(string board)
    {
        var result = new List<string>();

        var at = board.IndexOf(Tag, StringComparison.OrdinalIgnoreCase);
        if (at < 0) return result;

        var rest = board[(at + Tag.Length)..];
        foreach (var token in rest.Split(
                     new[] { ' ', '\t', '\r', '\n', ',', ';' },
                     StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.EndsWith(':')) break;
            result.Add(token);
        }

        return result;
    }

    private bool SameAsStored(List<string> found)
    {
        var stored = config.CompanyBoardUrls;
        if (stored.Count != found.Count) return false;
        for (var i = 0; i < found.Count; i++)
            if (!string.Equals(stored[i], found[i], StringComparison.Ordinal)) return false;
        return true;
    }
}
