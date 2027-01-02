using System;
using System.Collections.Generic;
using System.Numerics;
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

    public Dictionary<string, string> RoomNames { get; set; } = new();

    public Dictionary<string, bool> RoomPaused { get; set; } = new();

    public string NameFor(string id)
        => RoomNames.TryGetValue(id, out var n) && !string.IsNullOrWhiteSpace(n) ? n : string.Empty;

    public bool IsPaused(string id)
        => RoomPaused.TryGetValue(id, out var p) && p;

    public bool DisableOcclusion { get; set; } = false;

    public bool AvoidGameUi { get; set; } = true;

    public bool DvdIdleScreen { get; set; } = false;

    public bool EnableDynamicLights { get; set; } = true;

    public bool AllowFlashingLights { get; set; } = true;

    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public List<LightingPreset> LightingPresets { get; set; } = new();

    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public Dictionary<string, Vector2> WindowSizes { get; set; } = new();

    public bool PrefetchYardImages { get; set; } = true;

    public int MaxImageEdge { get; set; } = ImageDecode.DefaultMaxEdge;

    public int VolumePercent { get; set; } = 25;

    public enum UnfocusedAudioMode
    {
        FollowGame = 0,
        AlwaysMute = 1,
        KeepPlaying = 2,
    }

    public int MasterVolumePercent { get; set; } = 100;

    public UnfocusedAudioMode UnfocusedAudio { get; set; } = UnfocusedAudioMode.FollowGame;

    public int VolumeCurveVersion { get; set; }

    public Dictionary<string, int> ScreenVolume { get; set; } = new();

    public Keybind VolumeUpKey { get; set; } = new();

    public Keybind VolumeDownKey { get; set; } = new();

    public bool ScreenHint { get; set; } = true;

    public Keybind RemoteKey { get; set; } = new() { RepeatMs = 1000 };

    public bool HintLocked { get; set; } = true;

    public float RemoteButtonFx { get; set; } = -1f;

    public float RemoteButtonFy { get; set; } = -1f;

    public float NoteButtonFx { get; set; } = -1f;

    public float NoteButtonFy { get; set; } = -1f;

    public uint UiAccentRgb { get; set; } = 0x00B4FF;

    public float UiScale { get; set; } = 1f;

    public bool RelayEnabled { get; set; } = true;

    public const string DefaultRelayUrl = "https://sbj.ryr.mybluehost.me";

    public string RelayUrl { get; set; } = DefaultRelayUrl;

    public string RelayToken { get; set; } = string.Empty;

    public string RelayUid { get; set; } = string.Empty;

    public Dictionary<string, string> MyServerRooms { get; set; } = new();

    public bool RelaySecretAcknowledged { get; set; }

    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public List<SavedMedia> FavoriteVideos { get; set; } = new();

    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public List<SavedCollection> SavedQueues { get; set; } = new();

    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public List<SavedMedia> FavoriteMusic { get; set; } = new();

    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public List<SavedCollection> SavedPlaylists { get; set; } = new();

    public YouTubeCookieMode YouTubeAuthMode { get; set; } = YouTubeCookieMode.Off;

    public string YouTubeCookiesPath { get; set; } = string.Empty;

    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public List<uint> WhiteboardPalette { get; set; } = new();

    [NonSerialized] private IDalamudPluginInterface? pluginInterface;

    public void Initialise(IDalamudPluginInterface pi)
    {
        pluginInterface = pi;
        LogScrub.Watch(RelayUrl, RelayToken);
    }

    public void Save()
    {
        LogScrub.Watch(RelayUrl, RelayToken);
        pluginInterface!.SavePluginConfig(this);
    }
}

public enum YouTubeCookieMode
{
    Off = 0,
    Firefox = 1,
    Chrome = 2,
    Edge = 3,
    Brave = 4,
    CookiesFile = 5,
}

[Serializable]
public sealed class SavedMedia
{
    public string Source { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public int DurationSeconds { get; set; }
}

[Serializable]
public sealed class SavedCollection
{
    public string Name { get; set; } = string.Empty;

    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public List<SavedMedia> Items { get; set; } = new();
}

[Serializable]
public sealed class LightingPreset
{
    public string Name { get; set; } = string.Empty;

    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public List<LightingPresetEntry> Entries { get; set; } = new();
}

[Serializable]
public sealed class LightingPresetEntry
{

    public string Target { get; set; } = string.Empty;
    public bool IsGroup { get; set; }
    public Vector3 Color { get; set; } = new(1.0f, 0.88f, 0.72f);
    public float Intensity { get; set; } = 1.6f;
    public float Range { get; set; } = 8.0f;
    public float Angle { get; set; } = 75f;
    public float Falloff { get; set; } = 1.5f;
    public bool Volumetric { get; set; }
    public float BeamDensity { get; set; } = 0.45f;
    public ScreenPlacement.HouseLightEffect Effect { get; set; } = ScreenPlacement.HouseLightEffect.None;
    public float EffectSpeed { get; set; } = 120f;
    public float SweepAngle { get; set; } = 35f;
    public bool Powered { get; set; } = true;
}
