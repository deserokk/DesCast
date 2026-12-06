using System;
using System.Collections.Generic;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;

namespace DesCast;

internal sealed unsafe class CompanyBoard
{

    private const string Tag = "screens:";

    private string lastSeenRaw = string.Empty;

    private byte[] lastSeenBytes = Array.Empty<byte>();

    public string Announcement { get; private set; } = string.Empty;

    public int Version { get; private set; }

    public CompanyBoard()
    {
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
        var agent = Agent();
        if (agent is null) return;

        var raw = agent->Board.AsSpan();
        if (raw.IsEmpty || raw.SequenceEqual(lastSeenBytes)) return;

        lastSeenBytes = raw.ToArray();

        Accept(agent->Board.ToString());
    }

    private AgentFreeCompany* Agent()
    {
        try
        {
            return AgentFreeCompany.Instance();
        }
        catch (Exception ex)
        {

            if (!loggedAgentFailure)
            {
                loggedAgentFailure = true;
                Plugin.Log.Error(
                    "[board] The Free Company agent cannot be read, so the board will only be "
                    + $"picked up from the login message: {ex.GetType().Name}: {ex.Message}. "
                    + "⚠ This is a game signature that moved — a Dalamud or FFXIVClientStructs "
                    + "update fixes it. Nothing is wrong with your screens or your company.");
            }

            return null;
        }
    }

    private bool loggedAgentFailure;

    private void Accept(string raw)
    {
        if (string.IsNullOrEmpty(raw) || raw == lastSeenRaw) return;
        lastSeenRaw = raw;

        var readable = Readable(raw);
        if (!string.Equals(readable, Announcement, StringComparison.Ordinal))
        {
            Announcement = readable;
            Version++;
        }

    }

    private static string Readable(string board)
    {
        var text = board.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

        var firstBreak = text.IndexOf('\n');
        var firstLine = firstBreak < 0 ? text : text[..firstBreak];
        var labelAt = firstLine.IndexOf(':');
        if (labelAt >= 0 && labelAt <= 32
            && firstLine[..labelAt].Contains("board", StringComparison.OrdinalIgnoreCase))
            text = text[(labelAt + 1)..];

        var kept = new List<string>();
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.Trim();

            if (trimmed.Contains(Tag, StringComparison.OrdinalIgnoreCase)) continue;

            kept.Add(trimmed);
        }

        return string.Join("\n", kept).Trim();
    }

}
