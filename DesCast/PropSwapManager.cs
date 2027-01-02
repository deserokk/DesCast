using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Sound;
using FFXIVClientStructs.FFXIV.Client.System.Resource;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using Lumina.Misc;

namespace DesCast;

internal sealed unsafe class PropSwapManager : IDisposable
{
    private const int UpdateFurnitureVFunc = 37;

    internal readonly record struct PropSwapRule(string FromPath, string ToPath);

    internal readonly record struct PropSwapPreset(
        string Id,
        string Label,
        string ShortLabel,
        string Description,
        uint[] FurnitureBaseIds,
        PropSwapRule[] Rules);

    internal const string DefaultPresetId = "everkeep_bell";
    private const string EverkeepBellSound = "bgcommon/sound/spot_evt/spot_evt_on_bell_02.scd";

    internal static readonly PropSwapPreset[] Presets =
    {
        new(
            Id: DefaultPresetId,
            Label: "Everkeep Summoning Bell",
            ShortLabel: "Everkeep Bell",
            Description: "Replaces your indoor Summoning Bell with the vanilla Solution Nine kiosk and chime. Applies house-wide for everyone with DesCast.",
            FurnitureBaseIds: new[] { 196630u },
            Rules: new[]
            {
                new PropSwapRule(
                    "bgcommon/hou/indoor/general/0022/bgparts/fun_b0_m0022.mdl",
                    "bgcommon/world/sys/018/bgparts/w_sys_018_01a.mdl"),
                new PropSwapRule(
                    "bgcommon/sound/hou/hou_spot_bell.scd",
                    "bgcommon/sound/spot_evt/spot_evt_on_bell_02.scd"),
                new PropSwapRule(
                    "bgcommon/sound/fst/placednpc_bell.scd",
                    "bgcommon/sound/spot_evt/spot_evt_on_bell_02.scd"),
            }),
    };

    [StructLayout(LayoutKind.Explicit)]
    private struct GetResourceParameters
    {
        [FieldOffset(16)] public uint SegmentOffset;
        [FieldOffset(20)] public uint SegmentLength;
        public bool IsPartialRead => SegmentLength != 0;
    }

    private sealed class CompiledRule
    {
        public string PresetId { get; init; } = string.Empty;
        public string FromPath { get; init; } = string.Empty;
        public string ToPath { get; init; } = string.Empty;
        public byte[] FromPathBytes { get; init; } = Array.Empty<byte>();
        public nint ToPathPtr { get; init; }
        public uint FromCrcStd { get; init; }
        public uint FromCrcInv { get; init; }
        public uint ToCrcStd { get; init; }
        public uint ToCrcInv { get; init; }
        public bool TargetExists { get; init; }
        public bool IsModel { get; init; }
    }

    private sealed class CompiledPreset
    {
        public PropSwapPreset Preset { get; init; }
        public CompiledRule[] Rules { get; init; } = Array.Empty<CompiledRule>();
        public bool PrimaryTargetExists { get; init; }
        public bool AllTargetsExist { get; init; }
    }

    private static ReadOnlySpan<byte> FastPrefix => "bgcommon/"u8;
    private static ReadOnlySpan<byte> SoundPrefix => "sound/"u8;
    private static ReadOnlySpan<byte> BgSoundPrefix => "bgcommon/sound/"u8;
    private static ReadOnlySpan<byte> WatchPrefixBell => "bgcommon/hou/indoor/general/0022/"u8;
    private static ReadOnlySpan<byte> WatchPrefixS9 => "bgcommon/world/sys/018/"u8;
    private static ReadOnlySpan<byte> WatchPrefixBellSndFrom => "bgcommon/sound/hou/hou_spot_bell"u8;
    private static ReadOnlySpan<byte> WatchPrefixBellSndTo => "bgcommon/sound/spot_evt/spot_evt_on_bell_02"u8;
    private static ReadOnlySpan<byte> KeywordBell => "bell"u8;
    private static ReadOnlySpan<byte> KeywordRetainer => "retainer"u8;

    private static readonly IReadOnlyDictionary<ulong, CompiledRule[]> EmptyHouseMap =
        new Dictionary<ulong, CompiledRule[]>();

    private delegate ResourceHandle* GetResourceSyncDelegate(
        ResourceManager* self,
        ResourceCategory* category,
        uint* type,
        uint* hash,
        byte* path,
        void* unknown,
        void* unkDebugPtr,
        uint unkDebugInt);

    private delegate ResourceHandle* GetResourceAsyncDelegate(
        ResourceManager* self,
        ResourceCategory* category,
        uint* type,
        uint* hash,
        byte* path,
        void* unknown,
        byte isUnknown,
        void* unkDebugPtr,
        uint unkDebugInt);

    private delegate SoundData* PlaySoundDelegate(
        SoundManager* self,
        byte* path,
        float volume,
        uint fadeInDuration,
        float posX,
        float posY,
        float posZ,
        float speed,
        int a9,
        uint soundNumber,
        byte autoRelease,
        SoundVolumeCategory volumeCategory,
        byte a13,
        int midiNote,
        byte a15,
        byte defaultFadeOut,
        byte isPositional,
        byte a18);

    private delegate SoundData* PlayClipSoundDelegate(
        SoundManager* self,
        byte* path,
        float volume,
        uint fadeInDuration,
        float posX,
        float posY,
        float posZ,
        float playbackSpeed,
        int a9,
        uint soundNumber,
        byte autoRelease,
        byte a12);

    private delegate SoundData* PlayLayoutSoundDelegate(
        SoundManager* self,
        SoundResourceHandle* resourceHandle,
        SoundLayoutOptions* options,
        ushort size);

    private delegate SoundData* PlaySystemSoundDelegate(
        SoundManager* self,
        byte* path,
        float volume,
        uint soundNumber,
        uint fadeInDuration,
        byte autoRelease,
        SoundVolumeCategory volumeCategory);

    private readonly IDataManager data;
    private readonly Hook<GetResourceSyncDelegate>? syncHook;
    private readonly Hook<GetResourceAsyncDelegate>? asyncHook;
    private readonly Hook<PlaySoundDelegate>? playSoundHook;
    private readonly Hook<PlayClipSoundDelegate>? playClipSoundHook;
    private readonly Hook<PlayLayoutSoundDelegate>? playLayoutSoundHook;
    private readonly Hook<PlaySystemSoundDelegate>? playSystemSoundHook;
    private readonly object hookLock = new();

    private readonly CompiledPreset[] compiledPresets;
    private readonly CompiledRule[] allKnownRules;
    private readonly List<nint> allocatedPathPtrs = new();
    private volatile CompiledRule[] activeRules = Array.Empty<CompiledRule>();
    private volatile IReadOnlyDictionary<ulong, CompiledRule[]> houseRulesMap = EmptyHouseMap;
    private readonly Dictionary<ulong, uint> lastHouseMasks = new();

    private readonly ConcurrentQueue<string> logQueue = new();
    private readonly Stopwatch clock = Stopwatch.StartNew();

    private long syncedHouseIdLong;
    private uint syncedPresetMask;
    private long lastModelSwappedHouseId;
    private long yardHintHouseId;
    private long yardHintUntilMs;
    private uint yardHintMask;
    private volatile CompiledRule[] yardHintRules = Array.Empty<CompiledRule>();
    private ulong pendingRedrawHouseId;
    private uint pendingRedrawMask;
    private long pendingRedrawDeadlineMs;
    private long nextRedrawAttemptMs;
    private bool wasOccupiedBell;
    private volatile bool probeLogging;
    private volatile bool probeSwapEnabled;
    private volatile bool soundProbeEnabled;
    private volatile bool soundHooksEnabled;
    private volatile bool hooksEnabled;
    private volatile bool lastBetweenAreas;
    private long lastFrameworkHouseId;
    private long statHits;
    private long statSwaps;
    private string probeLogPath = string.Empty;
    private bool disposed;

    internal string? Error { get; private set; }
    internal bool Available => syncHook is not null && asyncHook is not null;

    internal static PropSwapPreset? FindPreset(string? id)
    {
        var idx = PresetIndexOf(id);
        return idx >= 0 ? Presets[idx] : null;
    }

    internal static int PresetIndexOf(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return -1;
        var norm = id.Trim();
        for (var i = 0; i < Presets.Length; i++)
        {
            if (string.Equals(Presets[i].Id, norm, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    internal bool IsPresetAvailable(string? presetId)
    {
        if (!Available) return false;
        var idx = PresetIndexOf(string.IsNullOrWhiteSpace(presetId) ? DefaultPresetId : presetId);
        if (idx < 0) return false;
        return compiledPresets[idx].PrimaryTargetExists;
    }

    internal bool AreAllPresetAssetsAvailable(string? presetId)
    {
        if (!Available) return false;
        var idx = PresetIndexOf(string.IsNullOrWhiteSpace(presetId) ? DefaultPresetId : presetId);
        if (idx < 0) return false;
        return compiledPresets[idx].AllTargetsExist;
    }

    public PropSwapManager(IGameInteropProvider gameInterop, IDataManager data)
    {
        this.data = data;
        compiledPresets = CompilePresets(data, allocatedPathPtrs);
        var flat = new List<CompiledRule>();
        for (var i = 0; i < compiledPresets.Length; i++)
        {
            var rules = compiledPresets[i].Rules;
            for (var r = 0; r < rules.Length; r++)
            {
                if (rules[r].TargetExists)
                    flat.Add(rules[r]);
            }
        }
        allKnownRules = flat.Count == 0 ? Array.Empty<CompiledRule>() : flat.ToArray();

        try
        {
            var syncAddr = ResourceManager.Addresses.GetResourceSync.Value;
            var asyncAddr = ResourceManager.Addresses.GetResourceAsync.Value;
            if (syncAddr == 0 || asyncAddr == 0)
            {
                Error = $"address missing (sync={syncAddr:X}, async={asyncAddr:X})";
                return;
            }

            syncHook = gameInterop.HookFromAddress<GetResourceSyncDelegate>(syncAddr, DetourGetResourceSync);
            asyncHook = gameInterop.HookFromAddress<GetResourceAsyncDelegate>(asyncAddr, DetourGetResourceAsync);
            syncHook.Enable();
            asyncHook.Enable();
            hooksEnabled = true;
        }
        catch (Exception ex)
        {
            Error = $"{ex.GetType().Name}: {ex.Message}";
            DisposeHooks();
        }

        try
        {
            var playAddr = SoundManager.Addresses.PlaySound.Value;
            if (playAddr != 0)
                playSoundHook = gameInterop.HookFromAddress<PlaySoundDelegate>(playAddr, DetourPlaySound);
        }
        catch { }

        try
        {
            var clipAddr = SoundManager.Addresses.PlayClipSound.Value;
            if (clipAddr != 0)
                playClipSoundHook = gameInterop.HookFromAddress<PlayClipSoundDelegate>(clipAddr, DetourPlayClipSound);
        }
        catch { }

        try
        {
            var layoutAddr = SoundManager.Addresses.PlayLayoutSound.Value;
            if (layoutAddr != 0)
                playLayoutSoundHook = gameInterop.HookFromAddress<PlayLayoutSoundDelegate>(layoutAddr, DetourPlayLayoutSound);
        }
        catch { }

        try
        {
            var sysAddr = SoundManager.Addresses.PlaySystemSound.Value;
            if (sysAddr != 0)
                playSystemSoundHook = gameInterop.HookFromAddress<PlaySystemSoundDelegate>(sysAddr, DetourPlaySystemSound);
        }
        catch { }
    }

    private static CompiledPreset[] CompilePresets(IDataManager data, List<nint> ptrs)
    {
        var result = new CompiledPreset[Presets.Length];
        for (var i = 0; i < Presets.Length; i++)
        {
            var p = Presets[i];
            var rules = new CompiledRule[p.Rules.Length];
            var allOk = true;
            for (var r = 0; r < p.Rules.Length; r++)
            {
                var fromLower = p.Rules[r].FromPath.ToLowerInvariant();
                var toLower = p.Rules[r].ToPath.ToLowerInvariant();
                var fromBytes = Encoding.ASCII.GetBytes(fromLower);
                var toBytes = Encoding.UTF8.GetBytes(toLower);
                var toPtr = Marshal.AllocHGlobal(toBytes.Length + 1);
                Marshal.Copy(toBytes, 0, toPtr, toBytes.Length);
                Marshal.WriteByte(toPtr, toBytes.Length, 0);
                ptrs.Add(toPtr);

                var fromStd = Crc32.Get(fromLower);
                var toStd = Crc32.Get(toLower);
                bool exists;
                try { exists = data.FileExists(toLower); }
                catch { exists = false; }

                if (!exists) allOk = false;

                rules[r] = new CompiledRule
                {
                    PresetId = p.Id,
                    FromPath = fromLower,
                    ToPath = toLower,
                    FromPathBytes = fromBytes,
                    ToPathPtr = toPtr,
                    FromCrcStd = fromStd,
                    FromCrcInv = ~fromStd,
                    ToCrcStd = toStd,
                    ToCrcInv = ~toStd,
                    TargetExists = exists,
                    IsModel = fromLower.EndsWith(".mdl", StringComparison.Ordinal),
                };
            }

            result[i] = new CompiledPreset
            {
                Preset = p,
                Rules = rules,
                PrimaryTargetExists = rules.Length > 0 && rules[0].TargetExists,
                AllTargetsExist = rules.Length > 0 && allOk,
            };
        }

        return result;
    }

    internal void UpdateKnownHouseSwaps(Dictionary<ulong, uint> houseMasks)
    {
        if (disposed || !Available) return;

        if (houseMasks.Count == lastHouseMasks.Count)
        {
            var same = true;
            foreach (var kv in houseMasks)
            {
                if (!lastHouseMasks.TryGetValue(kv.Key, out var prev) || prev != kv.Value)
                {
                    same = false;
                    break;
                }
            }
            if (same) return;
        }

        lastHouseMasks.Clear();
        if (houseMasks.Count == 0)
        {
            houseRulesMap = EmptyHouseMap;
            return;
        }

        var next = new Dictionary<ulong, CompiledRule[]>(houseMasks.Count);
        foreach (var kv in houseMasks)
        {
            if (kv.Key == 0 || kv.Value == 0) continue;
            lastHouseMasks[kv.Key] = kv.Value;
            var compiled = BuildRulesForMask(kv.Value);
            if (compiled.Length > 0)
                next[kv.Key] = compiled;
        }
        houseRulesMap = next.Count == 0 ? EmptyHouseMap : next;
    }

    internal void SetYardHint(ulong houseId, uint mask)
    {
        if (houseId == 0 || mask == 0)
        {
            Interlocked.Exchange(ref yardHintHouseId, 0L);
            Interlocked.Exchange(ref yardHintUntilMs, 0L);
            if (yardHintMask != 0)
            {
                yardHintMask = 0;
                yardHintRules = Array.Empty<CompiledRule>();
            }
            return;
        }

        if (mask != yardHintMask || yardHintRules.Length == 0)
        {
            yardHintRules = BuildRulesForMask(mask);
            yardHintMask = mask;
        }
        Interlocked.Exchange(ref yardHintHouseId, unchecked((long)houseId));
        Interlocked.Exchange(ref yardHintUntilMs, clock.ElapsedMilliseconds + 15000);
    }

    internal void SyncHouseSwaps(ulong currentHouseId, IReadOnlyList<string> activePresetIds, bool keepHooksArmed)
    {
        if (disposed || !Available) return;
        if (currentHouseId != 0)
        {
            Interlocked.Exchange(ref yardHintHouseId, 0L);
            Interlocked.Exchange(ref yardHintUntilMs, 0L);
        }

        uint mask = 0;
        for (var i = 0; i < activePresetIds.Count; i++)
        {
            var id = activePresetIds[i];
            var idx = PresetIndexOf(string.IsNullOrWhiteSpace(id) ? DefaultPresetId : id);
            if (idx >= 0 && idx < 32)
                mask |= 1u << idx;
        }

        var wantHooks = probeLogging || probeSwapEnabled || soundProbeEnabled || keepHooksArmed || mask != 0;
        UpdateHookState(wantHooks);

        var prevHouseId = unchecked((ulong)Interlocked.Read(ref syncedHouseIdLong));
        if (currentHouseId == prevHouseId && mask == syncedPresetMask)
            return;

        if (prevHouseId != 0 && currentHouseId != prevHouseId)
        {
            Interlocked.CompareExchange(ref lastModelSwappedHouseId, 0L, unchecked((long)prevHouseId));
            pendingRedrawMask = 0;
        }

        var sameHouse = currentHouseId != 0 && currentHouseId == prevHouseId;
        var enteredWithSwaps = currentHouseId != 0 && currentHouseId != prevHouseId && mask != 0;
        var changedMask = mask ^ syncedPresetMask;

        RebuildActiveRules(mask);
        Interlocked.Exchange(ref syncedHouseIdLong, unchecked((long)currentHouseId));
        syncedPresetMask = mask;

        if (sameHouse && changedMask != 0)
        {
            var refreshed = RedrawPresetsByMask(changedMask);
            if (probeLogging)
                EnqueueLog($"live sync house={currentHouseId} mask=0x{mask:X} changed=0x{changedMask:X} refreshed={refreshed}");
        }
        else if (enteredWithSwaps && unchecked((ulong)Interlocked.Read(ref lastModelSwappedHouseId)) != currentHouseId)
        {
            ArmPendingRedraw(currentHouseId, mask);
        }
    }

    private void ArmPendingRedraw(ulong houseId, uint mask)
    {
        if (houseId == 0 || mask == 0) return;
        pendingRedrawHouseId = houseId;
        pendingRedrawMask = mask;
        pendingRedrawDeadlineMs = clock.ElapsedMilliseconds + 4000;
        nextRedrawAttemptMs = 0;
    }

    private CompiledRule[] BuildRulesForMask(uint effectiveMask)
    {
        if (effectiveMask == 0)
            return Array.Empty<CompiledRule>();

        var list = new List<CompiledRule>(4);
        for (var i = 0; i < compiledPresets.Length && i < 32; i++)
        {
            if ((effectiveMask & (1u << i)) == 0) continue;
            var rules = compiledPresets[i].Rules;
            for (var r = 0; r < rules.Length; r++)
            {
                if (rules[r].TargetExists)
                    list.Add(rules[r]);
            }
        }

        return list.Count == 0 ? Array.Empty<CompiledRule>() : list.ToArray();
    }

    private void RebuildActiveRules(uint houseMask)
    {
        var effectiveMask = houseMask;
        if (probeSwapEnabled)
        {
            var defIdx = PresetIndexOf(DefaultPresetId);
            if (defIdx >= 0 && defIdx < 32)
                effectiveMask |= 1u << defIdx;
        }

        activeRules = BuildRulesForMask(effectiveMask);
    }

    private void UpdateHookState(bool wantHooks)
    {
        if (!wantHooks || hooksEnabled) return;
        lock (hookLock)
        {
            if (!hooksEnabled && syncHook != null && asyncHook != null)
            {
                syncHook.Enable();
                asyncHook.Enable();
                hooksEnabled = true;
            }
        }
    }

    internal int RedrawPresets(params string[] presetIds)
    {
        uint mask = 0;
        for (var i = 0; i < presetIds.Length; i++)
        {
            var idx = PresetIndexOf(string.IsNullOrWhiteSpace(presetIds[i]) ? DefaultPresetId : presetIds[i]);
            if (idx >= 0 && idx < 32)
                mask |= 1u << idx;
        }
        return RedrawPresetsByMask(mask);
    }

    internal int RedrawPresetsByMask(uint mask, List<string>? details = null)
    {
        if (mask == 0) return 0;

        var refreshed = 0;
        try
        {
            var hm = HousingManager.Instance();
            if (hm == null || !hm->IsInside())
            {
                details?.Add("  not inside a house");
                return 0;
            }

            var indoor = (IndoorTerritory*)hm->CurrentTerritory;
            if (indoor == null || indoor->GetTerritoryType() != HousingTerritoryType.Indoor)
            {
                details?.Add("  current territory is not Indoor");
                return 0;
            }

            var furniture = indoor->FurnitureManager.FurnitureMemory;
            var objects = indoor->FurnitureManager.ObjectManager.ObjectArray.Objects;

            for (var i = 0; i < furniture.Length; i++)
            {
                ref var f = ref furniture[i];
                if (f.Index < 0 || f.Index >= objects.Length) continue;
                var go = objects[f.Index].Value;
                if (go == null || *(nint*)go == 0) continue;

                var baseId = go->BaseId;
                if (!MatchesBaseIdMask(baseId, mask)) continue;

                details?.Add($"  match furnIdx={i} objIdx={f.Index} furnId={f.Id} baseId={baseId} entity=0x{go->EntityId:X8}");
                try
                {
                    go->DisableDraw();
                    ((delegate* unmanaged<void*, void>**)go)[0][UpdateFurnitureVFunc](go);
                    refreshed++;
                    details?.Add($"  -> DisableDraw + UpdateFurniture(vfunc {UpdateFurnitureVFunc}) called");
                }
                catch (Exception ex)
                {
                    details?.Add($"  -> redraw failed: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            details?.Add($"  redraw error: {ex.GetType().Name}: {ex.Message}");
        }

        return refreshed;
    }

    private bool MatchesBaseIdMask(uint baseId, uint mask)
    {
        for (var i = 0; i < compiledPresets.Length && i < 32; i++)
        {
            if ((mask & (1u << i)) == 0) continue;
            var ids = compiledPresets[i].Preset.FurnitureBaseIds;
            for (var j = 0; j < ids.Length; j++)
            {
                if (ids[j] == baseId) return true;
            }
        }
        return false;
    }

    internal string SetProbe(bool logging, bool swap, string logPath)
    {
        if (disposed) return "prop swap disposed";
        if (!Available) return $"hooks unavailable ({Error ?? "unknown"})";

        if (!string.IsNullOrEmpty(logPath))
            probeLogPath = logPath;

        var defOk = IsPresetAvailable(DefaultPresetId);
        probeLogging = logging;
        probeSwapEnabled = swap && defOk;
        if (!logging && !swap)
            SetSoundProbeLocked(false);

        RebuildActiveRules(syncedPresetMask);
        UpdateHookState(probeLogging || probeSwapEnabled || soundProbeEnabled || syncedPresetMask != 0);

        var header =
            $"=== bellprobe {DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ} " +
            $"logging={probeLogging} swap={probeSwapEnabled} sndProbe={soundProbeEnabled} hooks={hooksEnabled} " +
            $"targetExists={defOk} allAssets={AreAllPresetAssetsAvailable(DefaultPresetId)} " +
            $"activeRules={activeRules.Length} ===";

        if (!string.IsNullOrEmpty(probeLogPath))
            WriteLines(probeLogPath, new[] { header });
        Plugin.Log.Information("[bellprobe] " + header);

        if (swap && !defOk)
            return $"primary target missing on disk; logging={probeLogging} swap=False";

        return $"logging={probeLogging} swap={probeSwapEnabled} sndProbe={soundProbeEnabled} hooks={hooksEnabled} targetExists={defOk} rules={activeRules.Length}";
    }

    internal string SetSoundProbe(bool enable, string logPath)
    {
        if (disposed) return "prop swap disposed";
        if (!string.IsNullOrEmpty(logPath))
            probeLogPath = logPath;

        var resolved = (playSoundHook is not null ? 1 : 0)
            + (playClipSoundHook is not null ? 1 : 0)
            + (playLayoutSoundHook is not null ? 1 : 0)
            + (playSystemSoundHook is not null ? 1 : 0);

        SetSoundProbeLocked(enable);
        UpdateHookState(probeLogging || probeSwapEnabled || soundProbeEnabled || syncedPresetMask != 0);

        var header =
            $"=== soundprobe {DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ} " +
            $"sndProbe={soundProbeEnabled} sndHooks={resolved}/4 enabled={soundHooksEnabled} resHooks={hooksEnabled} ===";
        if (!string.IsNullOrEmpty(probeLogPath))
            WriteLines(probeLogPath, new[] { header });
        Plugin.Log.Information("[bellprobe] " + header);

        return $"sndProbe={soundProbeEnabled} sndHooks={resolved}/4 resHooks={hooksEnabled}";
    }

    private void SetSoundProbeLocked(bool enable)
    {
        soundProbeEnabled = enable;
        lock (hookLock)
        {
            if (enable && !soundHooksEnabled)
            {
                try { playSoundHook?.Enable(); } catch { }
                try { playClipSoundHook?.Enable(); } catch { }
                try { playLayoutSoundHook?.Enable(); } catch { }
                try { playSystemSoundHook?.Enable(); } catch { }
                soundHooksEnabled = true;
            }
            else if (!enable && soundHooksEnabled)
            {
                try { playSoundHook?.Disable(); } catch { }
                try { playClipSoundHook?.Disable(); } catch { }
                try { playLayoutSoundHook?.Disable(); } catch { }
                try { playSystemSoundHook?.Disable(); } catch { }
                soundHooksEnabled = false;
            }
        }
    }

    internal string GetStatus()
    {
        return $"avail={Available} err={Error ?? "none"} targetExists={IsPresetAvailable(DefaultPresetId)} " +
               $"allAssets={AreAllPresetAssetsAvailable(DefaultPresetId)} " +
               $"logging={probeLogging} swap={probeSwapEnabled} hooks={hooksEnabled} " +
               $"houseMask=0x{syncedPresetMask:X} activeRules={activeRules.Length} " +
               $"hits={Interlocked.Read(ref statHits)} swaps={Interlocked.Read(ref statSwaps)}";
    }

    internal void Tick(GameView game, bool betweenAreas, bool occupiedSummoningBell)
    {
        var prevBetweenAreas = lastBetweenAreas;
        lastBetweenAreas = betweenAreas;
        ulong fwId = 0;
        if (game.GetLocation() is { } loc)
            fwId = loc.Id;
        Interlocked.Exchange(ref lastFrameworkHouseId, unchecked((long)fwId));

        var curSyncedHouseId = unchecked((ulong)Interlocked.Read(ref syncedHouseIdLong));

        if (betweenAreas && !prevBetweenAreas)
        {
            Interlocked.Exchange(ref lastModelSwappedHouseId, 0L);
            pendingRedrawMask = 0;
        }
        else if (!betweenAreas && prevBetweenAreas
            && curSyncedHouseId != 0
            && syncedPresetMask != 0
            && unchecked((ulong)Interlocked.Read(ref lastModelSwappedHouseId)) != curSyncedHouseId)
        {
            ArmPendingRedraw(curSyncedHouseId, syncedPresetMask);
        }

        var justOpenedBell = occupiedSummoningBell && !wasOccupiedBell;
        wasOccupiedBell = occupiedSummoningBell;
        if (justOpenedBell && curSyncedHouseId != 0)
        {
            var defIdx = PresetIndexOf(DefaultPresetId);
            var everkeepActive = defIdx >= 0 && defIdx < 32
                && ((syncedPresetMask & (1u << defIdx)) != 0 || probeSwapEnabled);
            if (everkeepActive && AreAllPresetAssetsAvailable(DefaultPresetId))
                PlayEverkeepBellClickChime();
        }

        if (pendingRedrawMask != 0 && !betweenAreas)
        {
            if (curSyncedHouseId != pendingRedrawHouseId || (syncedPresetMask & pendingRedrawMask) == 0)
            {
                pendingRedrawMask = 0;
            }
            else if (unchecked((ulong)Interlocked.Read(ref lastModelSwappedHouseId)) == pendingRedrawHouseId)
            {
                pendingRedrawMask = 0;
            }
            else if (clock.ElapsedMilliseconds >= nextRedrawAttemptMs)
            {
                var refreshed = RedrawPresetsByMask(pendingRedrawMask);
                if (probeLogging)
                    EnqueueLog($"entry sync redraw house={pendingRedrawHouseId} mask=0x{pendingRedrawMask:X} refreshed={refreshed}");
                if (refreshed > 0 || clock.ElapsedMilliseconds >= pendingRedrawDeadlineMs)
                    pendingRedrawMask = 0;
                else
                    nextRedrawAttemptMs = clock.ElapsedMilliseconds + 150;
            }
        }

        FlushLogQueue();
    }

    private void PlayEverkeepBellClickChime()
    {
        try
        {
            var sm = SoundManager.Instance();
            if (sm != null)
            {
                sm->PlaySystemSound(EverkeepBellSound, 1.0f, 0u, 0u, true, SoundVolumeCategory.Player);
                if (probeLogging || soundProbeEnabled)
                    EnqueueLog($"t={clock.ElapsedMilliseconds}ms SND click chime PlaySystemSound path={EverkeepBellSound}");
            }
        }
        catch (Exception ex)
        {
            if (probeLogging || soundProbeEnabled)
                EnqueueLog($"t={clock.ElapsedMilliseconds}ms SND click chime err={ex.GetType().Name}: {ex.Message}");
        }
    }

    internal string TriggerBellRedraw(string logPath)
    {
        if (!string.IsNullOrEmpty(logPath))
            probeLogPath = logPath;

        var defIdx = PresetIndexOf(DefaultPresetId);
        var mask = defIdx >= 0 && defIdx < 32 ? (1u << defIdx) : 0u;
        var fwId = unchecked((ulong)Interlocked.Read(ref lastFrameworkHouseId));
        var lines = new List<string>
        {
            $"--- bellprobe redraw t={clock.ElapsedMilliseconds}ms fwHouseId={fwId} betweenAreas={lastBetweenAreas} swap={probeSwapEnabled} hooks={hooksEnabled} rules={activeRules.Length} ---"
        };

        var refreshed = RedrawPresetsByMask(mask, lines);
        if (refreshed == 0 && lines.Count == 1)
            lines.Add("  (no matching indoor Summoning Bell found in FurnitureMemory)");

        if (!string.IsNullOrEmpty(probeLogPath))
            WriteLines(probeLogPath, lines);
        foreach (var line in lines)
            Plugin.Log.Information("[bellprobe] " + line);

        return $"refreshed={refreshed}";
    }

    private ResourceHandle* DetourGetResourceSync(
        ResourceManager* self,
        ResourceCategory* category,
        uint* type,
        uint* hash,
        byte* path,
        void* unknown,
        void* unkDebugPtr,
        uint unkDebugInt)
    {
        var rules = activeRules;
        var map = houseRulesMap;
        var logProbe = probeLogging;
        var sndProbe = soundProbeEnabled;
        var isScdForProbe = sndProbe && type != null && *type == 0x00736364u;
        if (path != null && (rules.Length > 0 || map.Count > 0 || yardHintRules.Length > 0 || logProbe || isScdForProbe)
            && (isScdForProbe || StartsWithAsciiIgnoreCase(path, FastPrefix) || (logProbe && StartsWithAsciiIgnoreCase(path, SoundPrefix))))
        {
            if (TryHandleResource(
                isAsync: false,
                rules,
                map,
                logProbe,
                isScdForProbe,
                category,
                type,
                hash,
                path,
                unknown,
                out var newHash,
                out var newPathPtr))
            {
                return syncHook!.Original(self, category, type, &newHash, (byte*)newPathPtr, unknown, unkDebugPtr, unkDebugInt);
            }
        }

        return syncHook!.Original(self, category, type, hash, path, unknown, unkDebugPtr, unkDebugInt);
    }

    private ResourceHandle* DetourGetResourceAsync(
        ResourceManager* self,
        ResourceCategory* category,
        uint* type,
        uint* hash,
        byte* path,
        void* unknown,
        byte isUnknown,
        void* unkDebugPtr,
        uint unkDebugInt)
    {
        var rules = activeRules;
        var map = houseRulesMap;
        var logProbe = probeLogging;
        var sndProbe = soundProbeEnabled;
        var isScdForProbe = sndProbe && type != null && *type == 0x00736364u;
        if (path != null && (rules.Length > 0 || map.Count > 0 || yardHintRules.Length > 0 || logProbe || isScdForProbe)
            && (isScdForProbe || StartsWithAsciiIgnoreCase(path, FastPrefix) || (logProbe && StartsWithAsciiIgnoreCase(path, SoundPrefix))))
        {
            if (TryHandleResource(
                isAsync: true,
                rules,
                map,
                logProbe,
                isScdForProbe,
                category,
                type,
                hash,
                path,
                unknown,
                out var newHash,
                out var newPathPtr))
            {
                return asyncHook!.Original(self, category, type, &newHash, (byte*)newPathPtr, unknown, isUnknown, unkDebugPtr, unkDebugInt);
            }
        }

        return asyncHook!.Original(self, category, type, hash, path, unknown, isUnknown, unkDebugPtr, unkDebugInt);
    }

    private SoundData* DetourPlaySound(
        SoundManager* self,
        byte* path,
        float volume,
        uint fadeInDuration,
        float posX,
        float posY,
        float posZ,
        float speed,
        int a9,
        uint soundNumber,
        byte autoRelease,
        SoundVolumeCategory volumeCategory,
        byte a13,
        int midiNote,
        byte a15,
        byte defaultFadeOut,
        byte isPositional,
        byte a18)
    {
        if (soundProbeEnabled)
        {
            var p = ReadUtf8OrEmpty(path);
            EnqueueLog($"t={clock.ElapsedMilliseconds}ms SND PlaySound num={soundNumber} cat={volumeCategory} path={p}");
        }

        return playSoundHook!.Original(self, path, volume, fadeInDuration, posX, posY, posZ, speed, a9, soundNumber, autoRelease, volumeCategory, a13, midiNote, a15, defaultFadeOut, isPositional, a18);
    }

    private SoundData* DetourPlayClipSound(
        SoundManager* self,
        byte* path,
        float volume,
        uint fadeInDuration,
        float posX,
        float posY,
        float posZ,
        float playbackSpeed,
        int a9,
        uint soundNumber,
        byte autoRelease,
        byte a12)
    {
        if (soundProbeEnabled)
        {
            var p = ReadUtf8OrEmpty(path);
            EnqueueLog($"t={clock.ElapsedMilliseconds}ms SND PlayClipSound num={soundNumber} path={p}");
        }

        return playClipSoundHook!.Original(self, path, volume, fadeInDuration, posX, posY, posZ, playbackSpeed, a9, soundNumber, autoRelease, a12);
    }

    private SoundData* DetourPlayLayoutSound(
        SoundManager* self,
        SoundResourceHandle* resourceHandle,
        SoundLayoutOptions* options,
        ushort size)
    {
        if (soundProbeEnabled)
        {
            var id = 0u;
            var fileName = "<null>";
            if (resourceHandle != null)
            {
                try
                {
                    id = resourceHandle->Id;
                    fileName = resourceHandle->FileName.ToString();
                }
                catch
                {
                    fileName = "<err>";
                }
            }
            EnqueueLog($"t={clock.ElapsedMilliseconds}ms SND PlayLayoutSound id=0x{id:X8} path={fileName}");
        }

        return playLayoutSoundHook!.Original(self, resourceHandle, options, size);
    }

    private SoundData* DetourPlaySystemSound(
        SoundManager* self,
        byte* path,
        float volume,
        uint soundNumber,
        uint fadeInDuration,
        byte autoRelease,
        SoundVolumeCategory volumeCategory)
    {
        if (soundProbeEnabled)
        {
            var p = ReadUtf8OrEmpty(path);
            EnqueueLog($"t={clock.ElapsedMilliseconds}ms SND PlaySystemSound num={soundNumber} cat={volumeCategory} path={p}");
        }

        return playSystemSoundHook!.Original(self, path, volume, soundNumber, fadeInDuration, autoRelease, volumeCategory);
    }

    private static string ReadUtf8OrEmpty(byte* ptr)
    {
        if (ptr == null) return "<null>";
        try
        {
            return Encoding.UTF8.GetString(MemoryMarshal.CreateReadOnlySpanFromNullTerminated(ptr));
        }
        catch
        {
            return "<err>";
        }
    }

    private bool TryHandleResource(
        bool isAsync,
        CompiledRule[] rules,
        IReadOnlyDictionary<ulong, CompiledRule[]> map,
        bool logProbe,
        bool forceLogScd,
        ResourceCategory* category,
        uint* type,
        uint* hash,
        byte* path,
        void* unknown,
        out uint newHash,
        out nint newPathPtr)
    {
        newHash = 0;
        newPathPtr = 0;

        CompiledRule? matched = null;
        ulong matchedHouseId = 0;

        if ((rules.Length > 0 || map.Count > 0 || yardHintRules.Length > 0) && MatchesAnyKnownRule(path))
        {
            var liveId = ReadLiveHouseId();
            var curSyncedId = unchecked((ulong)Interlocked.Read(ref syncedHouseIdLong));
            CompiledRule[]? candidateRules = null;
            ulong candidateHouseId = 0;

            if (liveId != 0)
            {
                if (liveId == curSyncedId && rules.Length > 0)
                {
                    candidateRules = rules;
                    candidateHouseId = liveId;
                }
                else if (map.TryGetValue(liveId, out var liveRules))
                {
                    candidateRules = liveRules;
                    candidateHouseId = liveId;
                }
                else if (probeSwapEnabled && rules.Length > 0)
                {
                    candidateRules = rules;
                    candidateHouseId = liveId;
                }
            }
            else
            {
                var yhId = unchecked((ulong)Interlocked.Read(ref yardHintHouseId));
                var yhUntil = Interlocked.Read(ref yardHintUntilMs);
                var yhRules = yardHintRules;
                if (yhId != 0 && yhRules.Length > 0 && clock.ElapsedMilliseconds <= yhUntil)
                {
                    candidateRules = yhRules;
                    candidateHouseId = yhId;
                }
                else if (probeSwapEnabled && rules.Length > 0)
                {
                    candidateRules = rules;
                    candidateHouseId = curSyncedId;
                }
            }

            if (candidateRules is not null)
            {
                for (var i = 0; i < candidateRules.Length; i++)
                {
                    var r = candidateRules[i];
                    if (r.TargetExists && EqualsAsciiIgnoreCase(path, r.FromPathBytes))
                    {
                        matched = r;
                        matchedHouseId = candidateHouseId;
                        break;
                    }
                }
            }
        }

        var watchedForProbe = forceLogScd || (logProbe && IsWatchedProbePath(path));
        if (matched is null && !watchedForProbe)
            return false;

        var hashVal = hash != null ? *hash : 0u;
        var partNote = string.Empty;
        GetResourceParameters* resParams = null;
        if (unknown != null)
        {
            var p = (GetResourceParameters*)unknown;
            if (p->IsPartialRead)
            {
                resParams = p;
                partNote = $" part={p->SegmentOffset:x}/{p->SegmentLength:x}";
            }
        }

        var doSwap = false;
        var swapNote = string.Empty;

        if (matched is not null)
        {
            Interlocked.Increment(ref statHits);
            if (hashVal == matched.FromCrcInv)
            {
                newHash = matched.ToCrcInv;
                newPathPtr = matched.ToPathPtr;
                doSwap = true;
                swapNote = $" SWAP->0x{newHash:X8}(inv) {matched.ToPath}";
            }
            else if (hashVal == matched.FromCrcStd)
            {
                newHash = matched.ToCrcStd;
                newPathPtr = matched.ToPathPtr;
                doSwap = true;
                swapNote = $" SWAP->0x{newHash:X8}(std) {matched.ToPath}";
            }
            else if (resParams != null)
            {
                var offHex = resParams->SegmentOffset.ToString("x");
                var lenHex = resParams->SegmentLength.ToString("x");
                var fromPartStd = Crc32.Get($"{matched.FromPath}.{offHex}.{lenHex}");
                var fromPartInv = ~fromPartStd;
                if (hashVal == fromPartInv)
                {
                    newHash = ~Crc32.Get($"{matched.ToPath}.{offHex}.{lenHex}");
                    newPathPtr = matched.ToPathPtr;
                    doSwap = true;
                    swapNote = $" SWAP_PART->0x{newHash:X8}(inv) {matched.ToPath}";
                }
                else if (hashVal == fromPartStd)
                {
                    newHash = Crc32.Get($"{matched.ToPath}.{offHex}.{lenHex}");
                    newPathPtr = matched.ToPathPtr;
                    doSwap = true;
                    swapNote = $" SWAP_PART->0x{newHash:X8}(std) {matched.ToPath}";
                }
                else
                {
                    swapNote = " SWAP_ABORTED(unexpected_partial_hash)";
                }
            }
            else
            {
                swapNote = " SWAP_ABORTED(unexpected_hash)";
            }

            if (doSwap)
            {
                Interlocked.Increment(ref statSwaps);
                if (matched.IsModel && matchedHouseId != 0)
                    Interlocked.Exchange(ref lastModelSwappedHouseId, unchecked((long)matchedHouseId));
            }
        }

        if (watchedForProbe)
        {
            if (matched is null)
                Interlocked.Increment(ref statHits);

            var rawPath = Encoding.UTF8.GetString(MemoryMarshal.CreateReadOnlySpanFromNullTerminated(path));
            var lowerPath = rawPath.ToLowerInvariant();
            var catVal = category != null ? (int)*category : -1;
            var typeVal = type != null ? *type : 0u;
            var crcStd = Crc32.Get(lowerPath);
            var crcInv = ~crcStd;
            var hashMatch = hashVal == crcStd ? "std" : (hashVal == crcInv ? "inv" : "other");
            if (hashMatch == "other" && resParams != null)
            {
                var pStd = Crc32.Get($"{lowerPath}.{resParams->SegmentOffset:x}.{resParams->SegmentLength:x}");
                hashMatch = hashVal == pStd ? "pstd" : (hashVal == ~pStd ? "pinv" : "other");
            }
            var fwId = unchecked((ulong)Interlocked.Read(ref lastFrameworkHouseId));
            var liveInfo = ReadLiveHouseInfo();
            EnqueueLog(
                $"t={clock.ElapsedMilliseconds}ms {(isAsync ? "async" : "sync")} " +
                $"cat={catVal} type=0x{typeVal:X8} hash=0x{hashVal:X8}({hashMatch}){partNote} " +
                $"fwHouseId={fwId} {liveInfo} betweenAreas={lastBetweenAreas} " +
                $"path={rawPath}{swapNote}");
        }

        return doSwap;
    }

    private bool MatchesAnyKnownRule(byte* path)
    {
        for (var i = 0; i < allKnownRules.Length; i++)
        {
            if (EqualsAsciiIgnoreCase(path, allKnownRules[i].FromPathBytes))
                return true;
        }
        return false;
    }

    private static ulong ReadLiveHouseId()
    {
        try
        {
            var hm = HousingManager.Instance();
            if (hm == null || !hm->IsInside()) return 0UL;
            return hm->GetCurrentIndoorHouseId().Id;
        }
        catch
        {
            return 0UL;
        }
    }

    private static string ReadLiveHouseInfo()
    {
        try
        {
            var hm = HousingManager.Instance();
            if (hm == null) return "liveInside=null";
            var inside = hm->IsInside();
            var id = inside ? hm->GetCurrentIndoorHouseId().Id : 0UL;
            return $"liveInside={inside} liveHouseId={id}";
        }
        catch (Exception ex)
        {
            return $"liveInside=err({ex.GetType().Name})";
        }
    }

    private static bool IsWatchedProbePath(byte* path)
    {
        if (StartsWithAsciiIgnoreCase(path, WatchPrefixBell)
            || StartsWithAsciiIgnoreCase(path, WatchPrefixS9)
            || StartsWithAsciiIgnoreCase(path, WatchPrefixBellSndFrom)
            || StartsWithAsciiIgnoreCase(path, WatchPrefixBellSndTo))
            return true;

        if (StartsWithAsciiIgnoreCase(path, SoundPrefix) || StartsWithAsciiIgnoreCase(path, BgSoundPrefix))
            return ContainsAsciiIgnoreCase(path, KeywordBell) || ContainsAsciiIgnoreCase(path, KeywordRetainer);

        return false;
    }

    private static bool ContainsAsciiIgnoreCase(byte* path, ReadOnlySpan<byte> needle)
    {
        if (needle.Length == 0) return true;
        for (var i = 0; path[i] != 0; i++)
        {
            var matched = true;
            for (var j = 0; j < needle.Length; j++)
            {
                var b = path[i + j];
                if (b == 0) return false;
                if (b >= (byte)'A' && b <= (byte)'Z')
                    b = (byte)(b + 32);
                if (b != needle[j])
                {
                    matched = false;
                    break;
                }
            }
            if (matched) return true;
        }
        return false;
    }

    private static bool StartsWithAsciiIgnoreCase(byte* path, ReadOnlySpan<byte> prefix)
    {
        for (var i = 0; i < prefix.Length; i++)
        {
            var b = path[i];
            if (b == 0) return false;
            if (b >= (byte)'A' && b <= (byte)'Z')
                b = (byte)(b + 32);
            if (b != prefix[i]) return false;
        }
        return true;
    }

    private static bool EqualsAsciiIgnoreCase(byte* path, byte[] expectedLower)
    {
        for (var i = 0; i < expectedLower.Length; i++)
        {
            var b = path[i];
            if (b == 0) return false;
            if (b >= (byte)'A' && b <= (byte)'Z')
                b = (byte)(b + 32);
            if (b != expectedLower[i]) return false;
        }
        return path[expectedLower.Length] == 0;
    }

    private void EnqueueLog(string line)
    {
        if (logQueue.Count < 512)
            logQueue.Enqueue(line);
    }

    private void FlushLogQueue()
    {
        if (logQueue.IsEmpty) return;

        var batch = new List<string>();
        while (batch.Count < 128 && logQueue.TryDequeue(out var line))
            batch.Add(line);

        if (batch.Count == 0) return;

        if (!string.IsNullOrEmpty(probeLogPath))
            WriteLines(probeLogPath, batch);
        foreach (var line in batch)
            Plugin.Log.Information("[bellprobe] " + line);
    }

    private static void WriteLines(string path, IReadOnlyList<string> lines)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            var sb = new StringBuilder();
            for (var i = 0; i < lines.Count; i++)
                sb.AppendLine(LogScrub.Clean(lines[i]));
            File.AppendAllText(path, sb.ToString());
        }
        catch
        {

        }
    }

    private void DisposeHooks()
    {
        lock (hookLock)
        {
            hooksEnabled = false;
            soundHooksEnabled = false;
            try { syncHook?.Disable(); } catch { }
            try { asyncHook?.Disable(); } catch { }
            try { playSoundHook?.Disable(); } catch { }
            try { playClipSoundHook?.Disable(); } catch { }
            try { playLayoutSoundHook?.Disable(); } catch { }
            try { playSystemSoundHook?.Disable(); } catch { }
            try { syncHook?.Dispose(); } catch { }
            try { asyncHook?.Dispose(); } catch { }
            try { playSoundHook?.Dispose(); } catch { }
            try { playClipSoundHook?.Dispose(); } catch { }
            try { playLayoutSoundHook?.Dispose(); } catch { }
            try { playSystemSoundHook?.Dispose(); } catch { }
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        probeLogging = false;
        probeSwapEnabled = false;
        soundProbeEnabled = false;
        activeRules = Array.Empty<CompiledRule>();
        houseRulesMap = EmptyHouseMap;
        FlushLogQueue();
        DisposeHooks();
        for (var i = 0; i < allocatedPathPtrs.Count; i++)
        {
            if (allocatedPathPtrs[i] != 0)
                Marshal.FreeHGlobal(allocatedPathPtrs[i]);
        }
        allocatedPathPtrs.Clear();
    }
}
