using System;
using System.Collections.Generic;
using Dalamud.Configuration;
using Dalamud.Plugin;
using Newtonsoft.Json;

namespace DesCast;

[Serializable]
public class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public List<ScreenPlacement> Screens { get; set; } = new();

    public bool Enabled { get; set; } = true;

    public string ManifestUrl { get; set; } = string.Empty;

    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public List<string> ManifestUrls { get; set; } = new();

    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public List<string> BuilderEntries { get; set; } = new();

    public Dictionary<string, string> RoomNames { get; set; } = new();

    public List<OwnRoom> MyRooms { get; set; } = new();

    public Dictionary<string, bool> RoomPaused { get; set; } = new();

    public string NameFor(string code)
        => RoomNames.TryGetValue(code, out var n) && !string.IsNullOrWhiteSpace(n) ? n : string.Empty;

    public bool IsPaused(string code)
        => RoomPaused.TryGetValue(code, out var p) && p;

    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public List<string> CompanyBoardUrls { get; set; } = new();

    public DateTimeOffset? CompanyBoardSeenAt { get; set; }

    public bool MigrateManifestUrls()
    {
        if (ManifestUrls.Count > 0 || string.IsNullOrWhiteSpace(ManifestUrl)) return false;
        ManifestUrls.Add(ManifestUrl.Trim());
        ManifestUrl = string.Empty;
        return true;
    }

    public bool DisableOcclusion { get; set; } = false;

    public bool AvoidGameUi { get; set; } = true;

    public bool AdminMode { get; set; } = false;

    public int MaxImageEdge { get; set; } = ImageDecode.DefaultMaxEdge;

    [NonSerialized] private IDalamudPluginInterface? pluginInterface;

    public void Initialise(IDalamudPluginInterface pi) => pluginInterface = pi;

    public void Save() => pluginInterface!.SavePluginConfig(this);
}

public sealed class OwnRoom
{

    public int Kind { get; set; }

    public string Code { get; set; } = string.Empty;

    public static readonly string[] Kinds =
    {
        "My home",
        "My private chambers",
        "My apartment",
        "My venue",
    };

    public string Label => Kind >= 0 && Kind < Kinds.Length ? Kinds[Kind] : Kinds[0];
}
