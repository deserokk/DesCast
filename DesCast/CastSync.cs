using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using Newtonsoft.Json.Linq;

namespace DesCast;

public interface ICastRelay
{

    bool Live { get; }

    string Tag { get; }

    long NowMs();

    void Send(string type, JObject payload);
}

public interface ICastPlayer
{

    double PresentedSeconds { get; }

    bool Running { get; }

    bool Finished { get; }

    bool EverPlayed => true;

    bool SeekSeconds(double seconds);
}

public sealed class CastState
{

    public string Seq = string.Empty;

    public string Source = string.Empty;

    public string Target = string.Empty;

    public ulong House;

    public long EpochMs;

    public long? HeldAtMs;

    public long TotalMs;

    public string By = string.Empty;

    public long ReleaseAtMs;

    public long PendingPosMs;

    public CastState Copy() => (CastState)MemberwiseClone();
}

public sealed class CastSync
{

    public const int MinimumLeadMs = 350;

    public const int RosterWindowMs = 2500;

    public const int BarrierMaxMs = 60_000;

    public const int DriftCheckMinMs = 10_000;
    public const int DriftCheckMaxMs = 15_000;

    public const int DriftSeekMs = 2500;

    public const int LateStartSeekMs = 60;

    public const int PositionQuantumMs = 250;

    private const int MaxRoster = 64;

    public const int AdvanceGraceMs = 1200;

    private const int AdvanceFloorMs = 5000;

    public string Cid { get; }

    private readonly ICastRelay relay;
    private readonly Action<string> log;

    private readonly Action<string>? dropContent;

    private readonly Random fuzz = new();

    public CastSync(ICastRelay relay, Action<string> log, Action<string>? dropContent = null)
    {
        this.relay = relay;
        this.log = log;
        this.dropContent = dropContent;
        Queue = new CastQueue(relay, log);
        Cid = NewId();
    }

    public CastQueue Queue { get; }

    public enum Phase
    {

        Idle,

        Loading,

        Waiting,

        Running,

        Paused,

        Failed,

        Away,
    }

    public Phase State { get; private set; } = Phase.Idle;

    private volatile CastState? state;

    private long appliedStampMs;
    private long appliedId;

    private long ReleaseAt => state?.ReleaseAtMs ?? 0;

    private bool answered;

    private ulong hereHouse;

    private double frameMs = 1000.0 / 60.0;
    private long lastTickMs;

    public int Casts { get; private set; }
    public int Releases { get; private set; }
    public int LateReleases { get; private set; }
    public int BarrierTimeouts { get; private set; }
    public int Seeks { get; private set; }

    public int LateStartsRepaired { get; private set; }

    public int RelayRestartsSeen { get; private set; }

    public int StateRepublished { get; private set; }

    public long LastLatenessMs { get; private set; }

    public long LastDriftMs { get; private set; }

    private long seekBiasMs;
    private bool awaitKeyframeSettle;
    private bool pendingLateCatchUp;
    private long parkedPauseStamp;

    public CastState? Current => state;

    public string? PrefetchSource { get; private set; }
    public long RemainingMs { get; private set; } = -1;

    public bool IsLastInQueue
        => state is { } s
           && !Queue.Repeat
           && !Queue.Autoplay
           && Queue.NextAfter(s.Source) is null
           && (Queue.IndexOf(s.Source) >= 0 || Queue.First is null);

    public bool RemotePassed { get; private set; }

    private long remoteStampMs;
    private long remoteId;

    private readonly Dictionary<string, bool> powerStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> powerTimestamps = new(StringComparer.OrdinalIgnoreCase);
    private long powerStampMs;
    private long powerId;
    private readonly Dictionary<string, bool> doorStates = new(StringComparer.OrdinalIgnoreCase);
    private long doorStampMs;
    private long doorId;

    private readonly Dictionary<string, (int Rev, int ClearEpoch, JArray Strokes, JArray Tombstones)> boardStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> recentBoardNonces = new(StringComparer.Ordinal);
    private readonly Queue<string> recentBoardNonceOrder = new();
    private long boardStampMs;
    private long boardId;

    private readonly Dictionary<string, int> drawModes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> drawGrants = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<string, long>> drawRequests = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> lastDrawRequestSentMs = new(StringComparer.OrdinalIgnoreCase);
    private long drawPermStampMs;
    private long drawPermId;

    public static int MaxPublishBytes { get; set; } = 8192;
    public long LastPlaybackActivityMs { get; private set; }
    public long RelayNowMs() => relay.NowMs();

    public string LocalTag => relay.Tag;
    public Action<string, JArray, int, int, bool, JArray?>? OnBoardStateReceived;
    public Action<string>? OnCastSourceChanged;

    public bool BarrierActive => barrierSeq is not null;
    public int BarrierTotalCount => roster.Count;
    public int BarrierReadyCount
    {
        get
        {
            var ready = 0;
            foreach (var answer in roster.Values)
                if (answer != 0) ready++;
            return ready;
        }
    }

    public long PositionMs => state is { } s ? PositionNow(s) : 0;

    public string PausedBy { get; private set; } = string.Empty;

    public bool MatchesSource(string source)
        => state is { } s && SameMedia(source, s.Source);

    public List<string>? SourcesFor(string screenName)
    {
        if (state is not { } s) return null;
        if (s.Target.Length == 0) return null;
        if (s.House != 0 && s.House != hereHouse) return null;
        if (!string.Equals(screenName, s.Target, StringComparison.OrdinalIgnoreCase)) return null;
        return overlay;
    }

    public List<string>? SourcesForChannel(ulong house, string screenName, string screenChannel, bool musicOnly = false)
    {
        if (state is not { } s || overlay is null) return null;
        if (s.House != 0 && s.House != house) return null;
        var chosen = musicOnly ? (overlayMusic ?? overlay) : overlay;
        if (screenChannel.Length > 0) return chosen;
        if (s.Target.Length == 0 || string.Equals(screenName, s.Target, StringComparison.OrdinalIgnoreCase))
            return chosen;
        return null;
    }

    public List<string>? ActiveChannelOverlay(ulong house, bool musicOnly = false)
    {
        if (state is not { } s || overlay is null) return null;
        if (s.House != 0 && s.House != house) return null;
        return musicOnly ? (overlayMusic ?? overlay) : overlay;
    }

    private List<string>? overlay;
    private List<string>? overlayMusic;

    public bool Holds(string source)
    {
        if (state is not { } s) return false;
        if (!SameMedia(source, s.Source)) return false;

        if (State is Phase.Failed or Phase.Away) return false;

        if (s.HeldAtMs is not null) return true;

        if (s.ReleaseAtMs == 0 || s.EpochMs == 0) return true;

        return relay.NowMs() + (long)(frameMs / 2) < s.ReleaseAtMs;
    }

    public double StartOffsetSeconds(string source, double mediaLengthSeconds)
    {
        var s = state;
        if (s is null || !SameMedia(source, s.Source)) return -1;

        var total = s.TotalMs > 0 ? s.TotalMs : (long)(mediaLengthSeconds * 1000.0);

        if (s.HeldAtMs is { } held) return Wrap(held, total) / 1000.0;

        if (s.EpochMs == 0) return Wrap(s.PendingPosMs, total) / 1000.0;

        var now = relay.NowMs();

        if (s.ReleaseAtMs > now) return Wrap(s.ReleaseAtMs - s.EpochMs, total) / 1000.0;

        return Wrap(now - s.EpochMs, total) / 1000.0;
    }

    public void ReportReady(string source) => reports.Enqueue((source, true, null));

    public void ReportLoadFailed(string source, string? why)
        => reports.Enqueue((source, false, why));

    private readonly ConcurrentQueue<(string Source, bool Ok, string? Why)> reports = new();

    public string Cast(string source, string target, ulong house, long totalMs = 0)
    {
        if (!relay.Live) return "The relay is not connected, so nobody else would hear about it.";
        if (source.Length == 0 || target.Length == 0) return "Nothing to cast.";

        Defer(source, target, house, 0, totalMs);
        return string.Empty;
    }

    private int minted;

    public const int MinPrepareIntervalMs = 600;

    private long lastPrepareMs;
    private bool coalescing;

    private sealed record PendingPrepare(
        string Source, string Target, ulong House, long Pos, long Total);

    private volatile PendingPrepare? queued;

    private void Defer(string source, string target, ulong house, long posMs, long totalMs)
        => queued = new PendingPrepare(source, target, house, posMs, totalMs);

    private void SendPrepare(string source, string target, ulong house, long posMs, long totalMs)
    {
        lastPrepareMs = relay.NowMs();
        queued = null;

        var seq = Cid + "-" + (++minted).ToString(CultureInfo.InvariantCulture);
        OpenBarrier(seq, source, target, house, posMs, totalMs);

        relay.Send("prepare", new JObject
        {
            ["n"] = Nonce(),
            ["by"] = relay.Tag,
            ["seq"] = seq,
            ["src"] = source,
            ["tgt"] = target,
            ["house"] = house.ToString(CultureInfo.InvariantCulture),
            ["pos"] = posMs,
            ["total"] = totalMs,
        });

        Casts++;
        Expect(Want.Prepare, seq, lastPrepareMs);
        log($"cast: prepare {seq} pos={posMs}ms total={totalMs}ms src={Fingerprint(source)}");
    }

    public string PauseCast()
    {
        if (state is not { } s) return "Nothing is being cast.";
        if (!relay.Live) return "The relay is not connected.";
        if (s.HeldAtMs is not null) return "It is already paused.";

        var pos = PositionNow(s);
        relay.Send("pause", new JObject
        {
            ["n"] = Nonce(),
            ["by"] = relay.Tag,
            ["seq"] = s.Seq,
            ["src"] = s.Source,
            ["tgt"] = s.Target,
            ["house"] = s.House.ToString(CultureInfo.InvariantCulture),
            ["pos"] = pos,
            ["total"] = s.TotalMs,
        });
        log($"cast: pause at {pos}ms");
        return string.Empty;
    }

    public string ResumeCast() => SeekCast(state?.HeldAtMs ?? -1);

    public string SeekCast(long posMs)
    {
        if (state is not { } s) return "Nothing is being cast.";
        if (!relay.Live) return "The relay is not connected.";
        if (posMs < 0) posMs = PositionNow(s);

        Defer(s.Source, s.Target, s.House, posMs, s.TotalMs);
        return string.Empty;
    }

    private long PositionNow(CastState s)
        => s.HeldAtMs
           ?? (s.EpochMs == 0
                   ? Wrap(s.PendingPosMs, s.TotalMs)
                   : Wrap(relay.NowMs() - s.EpochMs, s.TotalMs));

    public string StopCast()
    {
        if (state is null) return "Nothing is being cast.";
        if (!relay.Live) return "The relay is not connected.";

        relay.Send("stop", new JObject { ["n"] = Nonce(), ["by"] = relay.Tag, ["seq"] = state.Seq });
        log("cast: stop");
        return string.Empty;
    }

    private string? barrierSeq;
    private long barrierOpenedMs;
    private long barrierPosMs;
    private long barrierTotalMs;
    private string barrierSource = string.Empty;
    private string barrierTarget = string.Empty;
    private ulong barrierHouse;

    private readonly Dictionary<string, int> roster = new(StringComparer.Ordinal);

    private void OpenBarrier(string seq, string source, string target, ulong house,
                             long posMs, long totalMs)
    {
        barrierSeq = seq;
        barrierOpenedMs = relay.NowMs();
        barrierSource = source;
        barrierTarget = target;
        barrierHouse = house;
        barrierPosMs = posMs;
        barrierTotalMs = totalMs;
        roster.Clear();
    }

    private void RunBarrier(long now)
    {
        if (barrierSeq is not { } seq) return;

        var waited = now - barrierOpenedMs;

        if (waited < RosterWindowMs) return;

        var timedOut = waited >= BarrierMaxMs;
        if (!timedOut)
        {
            foreach (var answer in roster.Values)
                if (answer == 0) return;

            if (roster.Count == 0) return;
        }
        else
        {
            BarrierTimeouts++;
            var waiting = 0;
            foreach (var answer in roster.Values) if (answer == 0) waiting++;
            log($"cast: barrier gave up after {waited}ms with {waiting} of {roster.Count} "
                + "still loading; releasing without them - they will free-run in");
        }

        SendRelease(seq, now, waited);
        barrierSeq = null;
        roster.Clear();
    }

    private void SendRelease(string seq, long now, long waited)
    {
        var t = now + MinimumLeadMs;
        relay.Send("release", new JObject
        {
            ["n"] = Nonce(),
            ["by"] = relay.Tag,
            ["seq"] = seq,
            ["src"] = barrierSource,
            ["tgt"] = barrierTarget,
            ["house"] = barrierHouse.ToString(CultureInfo.InvariantCulture),
            ["t"] = t,
            ["epoch"] = t - barrierPosMs,
            ["total"] = barrierTotalMs,
        });

        var setCount = 0;
        var skipCount = 0;
        foreach (var answer in roster.Values)
        {
            if (answer == 1) setCount++;
            else if (answer == 2) skipCount++;
        }

        Expect(Want.Release, seq, now);
        log($"cast: release {seq} at {t} (lead {MinimumLeadMs}ms, waited {waited}ms, "
            + $"roster {roster.Count} [set={setCount}, skip={skipCount}])");
    }

    private const int ConfirmAfterMs = 3000;

    private const int ConfirmAttempts = 2;

    private enum Want { None, Prepare, Release }

    private Want want;
    private string wantSeq = string.Empty;
    private long wantSentMs;
    private int wantAttempts;

    public int LostPublishesRepaired { get; private set; }

    private void Expect(Want what, string seq, long now)
    {

        LastSendProblem = null;

        want = what;
        wantSeq = seq;
        wantSentMs = now;
        wantAttempts = 0;
    }

    private bool Arrived() => want switch
    {
        Want.Prepare => state is { } s && s.Seq == wantSeq,
        Want.Release => state is { } s && s.Seq == wantSeq && s.ReleaseAtMs > 0 && s.EpochMs > 0,
        _ => true,
    };

    private void Confirm(long now)
    {
        if (want == Want.None) return;

        if (Arrived())
        {
            want = Want.None;
            return;
        }

        if (now - wantSentMs < ConfirmAfterMs) return;

        if (wantAttempts >= ConfirmAttempts)
        {
            want = Want.None;
            LastSendProblem =
                "The relay took what was sent and nothing came back. Nobody has started - "
                + "try again, and check the connection panel.";
            log($"cast: gave up re-sending {wantSeq}; it never came back from the relay");
            return;
        }

        wantAttempts++;
        wantSentMs = now;
        LostPublishesRepaired++;
        log($"cast: the {want} for {wantSeq} never came back from the relay after "
            + $"{ConfirmAfterMs}ms; sending it again (attempt {wantAttempts + 1})");

        switch (want)
        {
            case Want.Prepare:

                relay.Send("prepare", new JObject
                {
                    ["n"] = Nonce(),
                    ["by"] = relay.Tag,
                    ["seq"] = wantSeq,
                    ["src"] = barrierSource,
                    ["tgt"] = barrierTarget,
                    ["house"] = barrierHouse.ToString(CultureInfo.InvariantCulture),
                    ["pos"] = barrierPosMs,
                    ["total"] = barrierTotalMs,
                });
                break;

            case Want.Release:

                SendRelease(wantSeq, now, 0);
                break;

        }
    }

    public string? LastSendProblem { get; private set; }

    public void Handle(RelayEvent ev)
    {
        switch (ev.Type)
        {
            case "ready":
                OnReady(ev);
                return;

            case "queue":
                Queue.Handle(ev);
                return;

            case "prepare":
                if (!Supersedes(ev)) return;
                OnPrepare(ev);
                return;

            case "release":
                if (!Supersedes(ev)) return;
                OnRelease(ev);
                return;

            case "pause":
                if (!Supersedes(ev)) return;
                OnPause(ev);
                return;

            case "stop":
                if (!Supersedes(ev)) return;
                Accept(ev);
                LastPlaybackActivityMs = ev.Data.Value<long?>("pst") ?? ev.RelayStampMs;
                Clear("the holder stopped it");
                return;

            case "remote":
                OnRemote(ev);
                return;

            case "power":
                OnPower(ev);
                return;

            case "door":
                OnDoor(ev);
                return;

            case "board":
                OnBoard(ev);
                return;

            case "draw_perm":
                OnDrawPerm(ev);
                return;

            case "draw_req":
                OnDrawReq(ev);
                return;
        }
    }

    public string SetRemotePassed(bool open)
    {
        if (!relay.Live) return "The relay is not connected.";

        relay.Send("remote", new JObject
        {
            ["n"] = Nonce(),
            ["by"] = relay.Tag,
            ["open"] = open,
        });
        RemotePassed = open;
        log($"cast: remote {(open ? "passed to room" : "reclaimed")}");
        return string.Empty;
    }

    private void OnRemote(RelayEvent ev)
    {
        if (!AcceptStamp(ev, ref remoteStampMs, ref remoteId)) return;
        RemotePassed = ev.Data.Value<bool?>("open") ?? false;
    }

    public bool? PowerOverrideFor(string screenName)
    {
        if (powerStates.Count == 0 || screenName.Length == 0) return null;
        return powerStates.TryGetValue(screenName, out var on) ? on : null;
    }

    public long? PowerUpdatedAt(string screenName)
    {
        if (powerTimestamps.Count == 0 || screenName.Length == 0) return null;
        return powerTimestamps.TryGetValue(screenName, out var ts) ? ts : null;
    }

    public void SetScreenPower(string screenName, bool on)
    {
        if (screenName.Length == 0) return;
        powerStates[screenName] = on;
        powerTimestamps[screenName] = relay.NowMs();
        if (!relay.Live) return;

        PublishPowerStates();
        log($"cast: screen \"{screenName}\" switched {(on ? "on" : "off")}");
    }

    private void PublishPowerStates()
    {
        var states = new JObject();
        var times = new JObject();
        foreach (var (k, v) in powerStates)
        {
            states[k] = v;
            if (powerTimestamps.TryGetValue(k, out var ts) && ts > 0)
                times[k] = ts;
        }

        relay.Send("power", new JObject
        {
            ["n"] = Nonce(),
            ["by"] = relay.Tag,
            ["persist"] = true,
            ["states"] = states,
            ["at"] = times,
        });
    }

    private void OnPower(RelayEvent ev)
    {
        if (!AcceptStamp(ev, ref powerStampMs, ref powerId)) return;

        if (ev.Data["states"] is JObject states)
        {
            var fallbackTs = ev.Data.Value<long?>("pst") ?? ev.RelayStampMs;
            var times = ev.Data["at"] as JObject;
            powerStates.Clear();
            powerTimestamps.Clear();
            foreach (var prop in states.Properties())
            {
                if (prop.Name.Length == 0) continue;
                powerStates[prop.Name] = prop.Value.Value<bool>();
                var ts = times?.Value<long?>(prop.Name) ?? fallbackTs;
                if (ts > 0) powerTimestamps[prop.Name] = ts;
                if (powerStates.Count >= 128) break;
            }
            log("cast: synced screen power state from room");
        }
    }

    public bool? DoorStateFor(string key)
    {
        if (doorStates.Count == 0 || key.Length == 0) return null;
        return doorStates.TryGetValue(key, out var open) ? open : null;
    }

    public void SetDoorState(string key, bool open)
    {
        if (key.Length == 0) return;
        doorStates[key] = open;
        if (!relay.Live) return;

        PublishDoorStates();
        log($"cast: door \"{key}\" {(open ? "opened" : "closed")}");
    }

    private void PublishDoorStates()
    {
        var states = new JObject();
        foreach (var (k, v) in doorStates) states[k] = v;

        relay.Send("door", new JObject
        {
            ["n"] = Nonce(),
            ["by"] = relay.Tag,
            ["persist"] = true,
            ["states"] = states,
        });
    }

    private void OnDoor(RelayEvent ev)
    {
        if (!AcceptStamp(ev, ref doorStampMs, ref doorId)) return;

        if (ev.Data["states"] is JObject states)
        {
            doorStates.Clear();
            foreach (var prop in states.Properties())
            {
                if (prop.Name.Length == 0) continue;
                doorStates[prop.Name] = prop.Value.Value<bool>();
                if (doorStates.Count >= 128) break;
            }
            log("cast: synced door state from room");
        }
    }

    public bool TryGetBoardState(string key, out JArray strokes, out int rev)
    {
        if (key.Length > 0 && boardStates.TryGetValue(key, out var entry))
        {
            strokes = (JArray)entry.Strokes.DeepClone();
            rev = entry.Rev;
            return true;
        }
        strokes = new JArray();
        rev = 0;
        return false;
    }

    public void PublishBoardState(string key, JArray strokes, int rev, int clearEpoch = 0, JArray? tombstones = null)
    {
        if (key.Length == 0) return;

        var copy = (JArray)strokes.DeepClone();
        TrimBoardToBudget(copy);
        var rmCopy = tombstones is not null ? (JArray)tombstones.DeepClone() : new JArray();
        boardStates[key] = (rev, clearEpoch, copy, rmCopy);

        if (!relay.Live) return;
        PublishAllBoards(key);
    }

    private void PublishAllBoards(string priorityKey)
    {

        var maxPayloadBytes = Math.Max(7000, MaxPublishBytes - 4096);

        var nonce = Nonce();
        if (recentBoardNonces.Add(nonce))
        {
            recentBoardNonceOrder.Enqueue(nonce);
            while (recentBoardNonceOrder.Count > 64)
                recentBoardNonces.Remove(recentBoardNonceOrder.Dequeue());
        }

        JObject BuildPayload()
        {
            var map = new JObject();
            var hasAnyStrokes = false;
            foreach (var (k, v) in boardStates)
            {
                if (v.Strokes.Count > 0) hasAnyStrokes = true;
                var boardObj = new JObject
                {
                    ["r"] = v.Rev,
                    ["s"] = v.Strokes,
                };
                if (v.ClearEpoch > 0) boardObj["ce"] = v.ClearEpoch;
                if (v.Tombstones.Count > 0) boardObj["rm"] = v.Tombstones;
                map[k] = boardObj;
            }
            return new JObject
            {
                ["n"] = nonce,
                ["by"] = relay.Tag,
                ["persist"] = hasAnyStrokes,
                ["b"] = map,
            };
        }

        var payload = BuildPayload();
        var guard = 0;
        while (guard++ < 1600
               && System.Text.Encoding.UTF8.GetByteCount(payload.ToString(Newtonsoft.Json.Formatting.None)) > maxPayloadBytes)
        {
            var trimmed = false;
            foreach (var (k, v) in boardStates)
            {
                if (string.Equals(k, priorityKey, StringComparison.OrdinalIgnoreCase)) continue;
                if (v.Strokes.Count > 0)
                {
                    v.Strokes.RemoveAt(0);
                    trimmed = true;
                    break;
                }
            }

            if (!trimmed && boardStates.TryGetValue(priorityKey, out var prio) && prio.Strokes.Count > 0)
            {
                prio.Strokes.RemoveAt(0);
                trimmed = true;
            }

            if (!trimmed) break;
            payload = BuildPayload();
        }

        relay.Send("board", payload);
    }

    private static void TrimBoardToBudget(JArray strokes)
    {
        while (strokes.Count > 400)
            strokes.RemoveAt(0);
    }

    private void OnBoard(RelayEvent ev)
    {
        if (!AcceptStamp(ev, ref boardStampMs, ref boardId)) return;

        var nonce = ev.Data.Value<string>("n");
        if (!string.IsNullOrEmpty(nonce) && recentBoardNonces.Remove(nonce)) return;

        if (ev.Data["b"] is not JObject map) return;
        foreach (var prop in map.Properties())
        {
            if (prop.Name.Length == 0 || prop.Value is not JObject entry) continue;
            var rev = entry.Value<int?>("r") ?? 0;
            var hasCe = entry["ce"] is not null;
            var ce = entry.Value<int?>("ce") ?? 0;
            var rm = entry["rm"] as JArray;
            var strokes = entry["s"] as JArray ?? new JArray();
            boardStates[prop.Name] = (rev, ce, (JArray)strokes.DeepClone(), rm is not null ? (JArray)rm.DeepClone() : new JArray());
            OnBoardStateReceived?.Invoke(prop.Name, strokes, rev, ce, hasCe, rm);
            if (boardStates.Count >= 64) break;
        }
    }

    public ScreenPlacement.DrawPermission EffectiveDrawMode(ScreenPlacement s)
    {
        var key = s.BoardStateKey();
        if (key.Length > 0 && drawModes.TryGetValue(key, out var raw))
            return (ScreenPlacement.DrawPermission)Math.Clamp(raw, 0, 2);
        return s.DrawMode;
    }

    public bool HasDrawGrant(string key, string tag)
    {
        if (key.Length == 0 || string.IsNullOrEmpty(tag)) return false;
        return drawGrants.TryGetValue(key, out var set) && set.Contains(tag);
    }

    public void SetDrawMode(string key, ScreenPlacement.DrawPermission mode)
    {
        if (key.Length == 0) return;
        drawModes[key] = (int)mode;
        if (mode == ScreenPlacement.DrawPermission.Off)
        {
            drawGrants.Remove(key);
            drawRequests.Remove(key);
        }
        if (relay.Live) PublishDrawPerms();
    }

    public void GrantDrawAccess(string key, string tag)
    {
        if (key.Length == 0 || string.IsNullOrEmpty(tag)) return;
        if (!drawGrants.TryGetValue(key, out var set))
        {
            set = new HashSet<string>(StringComparer.Ordinal);
            drawGrants[key] = set;
        }
        set.Add(tag);
        if (drawRequests.TryGetValue(key, out var reqs))
            reqs.Remove(tag);
        if (relay.Live) PublishDrawPerms();
    }

    public void DenyDrawAccess(string key, string tag)
    {
        if (key.Length == 0 || string.IsNullOrEmpty(tag)) return;
        if (drawRequests.TryGetValue(key, out var reqs))
            reqs.Remove(tag);
        if (drawGrants.TryGetValue(key, out var set) && set.Remove(tag) && relay.Live)
            PublishDrawPerms();
    }

    public bool RequestDrawAccess(string key)
    {
        if (key.Length == 0 || !relay.Live) return false;
        var now = relay.NowMs();
        if (lastDrawRequestSentMs.TryGetValue(key, out var prev) && now - prev < 10_000)
            return false;
        lastDrawRequestSentMs[key] = now;

        relay.Send("draw_req", new JObject
        {
            ["n"] = Nonce(),
            ["by"] = relay.Tag,
            ["transient"] = true,
            ["k"] = key,
        });
        return true;
    }

    public IReadOnlyList<string> PendingDrawRequests(string key)
    {
        if (key.Length == 0 || !drawRequests.TryGetValue(key, out var reqs) || reqs.Count == 0)
            return Array.Empty<string>();

        var now = relay.NowMs();
        List<string>? expired = null;
        List<string>? active = null;
        foreach (var (tag, ts) in reqs)
        {
            if (now - ts > 90_000)
            {
                expired ??= new List<string>();
                expired.Add(tag);
            }
            else
            {
                active ??= new List<string>();
                active.Add(tag);
            }
        }
        if (expired is not null)
            foreach (var t in expired) reqs.Remove(t);

        return active is not null ? active : Array.Empty<string>();
    }

    private void PublishDrawPerms()
    {
        var modesObj = new JObject();
        foreach (var (k, v) in drawModes) modesObj[k] = v;

        var grantsObj = new JObject();
        foreach (var (k, set) in drawGrants)
        {
            if (set.Count == 0) continue;
            var arr = new JArray();
            foreach (var t in set) arr.Add(t);
            grantsObj[k] = arr;
        }

        relay.Send("draw_perm", new JObject
        {
            ["n"] = Nonce(),
            ["by"] = relay.Tag,
            ["m"] = modesObj,
            ["g"] = grantsObj,
        });
    }

    private void OnDrawPerm(RelayEvent ev)
    {
        if (!AcceptStamp(ev, ref drawPermStampMs, ref drawPermId)) return;

        if (ev.Data["m"] is JObject modesObj)
        {
            drawModes.Clear();
            foreach (var prop in modesObj.Properties())
            {
                if (prop.Name.Length == 0) continue;
                drawModes[prop.Name] = Math.Clamp(prop.Value.Value<int>(), 0, 2);
                if (drawModes.Count >= 32) break;
            }
        }

        if (ev.Data["g"] is JObject grantsObj)
        {
            drawGrants.Clear();
            foreach (var prop in grantsObj.Properties())
            {
                if (prop.Name.Length == 0 || prop.Value is not JArray arr) continue;
                var set = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in arr)
                {
                    var t = item.Value<string>();
                    if (!string.IsNullOrEmpty(t)) set.Add(t);
                }
                if (set.Count > 0) drawGrants[prop.Name] = set;
                if (drawGrants.Count >= 32) break;
            }
        }
    }

    private void OnDrawReq(RelayEvent ev)
    {
        var key = ev.Data.Value<string>("k") ?? string.Empty;
        var by = ev.Data.Value<string>("by") ?? string.Empty;
        if (key.Length == 0 || by.Length == 0) return;

        if (!drawRequests.TryGetValue(key, out var reqs))
        {
            reqs = new Dictionary<string, long>(StringComparer.Ordinal);
            drawRequests[key] = reqs;
        }
        reqs[by] = relay.NowMs();
    }

    private static bool AcceptStamp(RelayEvent ev, ref long lastStampMs, ref long lastId)
    {
        if (ev.RelayStampMs <= 0 || lastStampMs <= 0)
        {
            if (ev.Id <= lastId) return false;
        }
        else if (ev.RelayStampMs != lastStampMs)
        {
            if (ev.RelayStampMs < lastStampMs) return false;
        }
        else if (ev.Id <= lastId)
        {
            return false;
        }

        lastStampMs = ev.RelayStampMs;
        lastId = ev.Id;
        return true;
    }

    private bool Supersedes(RelayEvent ev)
    {

        var nonce = ev.Data.Value<string>("n");
        if (nonce is { Length: > 0 })
        {
            Forget(relay.NowMs());
            if (!seen.Add(nonce)) return false;

            seenOrder.Enqueue((nonce, relay.NowMs()));
        }

        if (ev.RelayStampMs <= 0 || appliedStampMs <= 0) return ev.Id > appliedId;
        if (ev.RelayStampMs != appliedStampMs) return ev.RelayStampMs > appliedStampMs;
        return ev.Id > appliedId;
    }

    private const int NonceMemoryMs = 30_000;

    private const int MaxSeenNonces = 256;

    private readonly HashSet<string> seen = new(StringComparer.Ordinal);
    private readonly Queue<(string Nonce, long At)> seenOrder = new();

    private void Forget(long now)
    {
        while (seenOrder.Count > 0
               && (seenOrder.Count > MaxSeenNonces || now - seenOrder.Peek().At > NonceMemoryMs))
        {
            seen.Remove(seenOrder.Dequeue().Nonce);
        }
    }

    private static string Nonce() => NewId() + NewId();

    private void Accept(RelayEvent ev)
    {
        appliedStampMs = ev.RelayStampMs;
        appliedId = ev.Id;
    }

    private void OnPrepare(RelayEvent ev)
    {
        var seq = ev.Data.Value<string>("seq") ?? string.Empty;
        var src = ev.Data.Value<string>("src") ?? string.Empty;
        if (seq.Length == 0 || src.Length == 0) return;

        Accept(ev);
        LastPlaybackActivityMs = ev.RelayStampMs;

        var next = new CastState
        {
            Seq = seq,
            Source = src,
            Target = ev.Data.Value<string>("tgt") ?? string.Empty,
            House = ParseHouse(ev.Data.Value<string>("house")),
            TotalMs = ev.Data.Value<long?>("total") ?? 0,

            HeldAtMs = null,
            EpochMs = 0,

            ReleaseAtMs = 0,
            PendingPosMs = ev.Data.Value<long?>("pos") ?? 0,
            By = ev.Data.Value<string>("by") ?? string.Empty,
        };

        answered = false;

        var moved = state is null || !SameSource(state.Source, src);
        var previous = state?.Source;
        if (moved) { seekBiasMs = 0; awaitKeyframeSettle = false; }
        pendingLateCatchUp = false;
        parkedPauseStamp = 0;
        PrefetchSource = null;
        RemainingMs = -1;
        autoplayDueAtMs = 0;
        lastAutoplayTriggerMs = 0;
        wasPriorityDucked = false;
        Adopt(next);
        State = Phase.Loading;

        if (moved && previous is { Length: > 0 })
        {
            dropContent?.Invoke(previous);
            OnCastSourceChanged?.Invoke(src);
        }
        else if (!moved && heldPlayer is { Finished: true })
        {
            dropContent?.Invoke(src);
            heldPlayer = null;
        }

        relay.Send("ready", new JObject
        {
            ["n"] = Nonce(),
            ["by"] = relay.Tag,
            ["seq"] = seq,
            ["cid"] = Cid,
            ["phase"] = "load",
        });

        if (next.House != 0 && next.House != hereHouse)
        {
            State = Phase.Away;
            Answer(seq, "away");
            log($"cast: prepare {seq} is for another house; not waiting on us");
            return;
        }

        if (!moved && heldPlayer is { Running: true } p)
        {
            var targetSec = Wrap(next.PendingPosMs, next.TotalMs) / 1000.0;
            if (Math.Abs(p.PresentedSeconds - targetSec) >= 0.75)
            {
                if (p.SeekSeconds(targetSec)) Seeks++;
                log($"cast: already holding this link; seeked to {next.PendingPosMs}ms, reported set");
            }
            else
            {
                log($"cast: already holding this link at {next.PendingPosMs}ms, reported set (no seek needed)");
            }

            State = Phase.Waiting;
            Answer(seq, "set");
        }
    }

    private void OnRelease(RelayEvent ev)
    {
        var seq = ev.Data.Value<string>("seq") ?? string.Empty;
        var src = ev.Data.Value<string>("src") ?? string.Empty;
        var t = ev.Data.Value<long?>("t") ?? 0;
        var epoch = ev.Data.Value<long?>("epoch") ?? 0;
        if (seq.Length == 0 || src.Length == 0 || t <= 0) return;

        Accept(ev);
        var relNow = relay.NowMs();
        var relTotal = ev.Data.Value<long?>("total") ?? 0;
        LastPlaybackActivityMs = relTotal > 0 && relNow >= epoch + relTotal
            ? epoch + relTotal
            : relNow;

        var next = new CastState
        {
            Seq = seq,
            Source = src,
            Target = ev.Data.Value<string>("tgt") ?? string.Empty,
            House = ParseHouse(ev.Data.Value<string>("house")),
            EpochMs = epoch,
            HeldAtMs = null,
            TotalMs = relTotal,
            ReleaseAtMs = t,
            By = ev.Data.Value<string>("by") ?? string.Empty,
        };

        next.PendingPosMs = Wrap(t - epoch, next.TotalMs);

        var moved = state is null || !SameSource(state.Source, src);
        var previous = state?.Source;
        if (moved) { seekBiasMs = 0; awaitKeyframeSettle = false; }
        pendingLateCatchUp = false;
        parkedPauseStamp = 0;
        PrefetchSource = null;
        RemainingMs = -1;
        autoplayDueAtMs = 0;
        lastAutoplayTriggerMs = 0;
        wasPriorityDucked = false;
        Adopt(next);
        if (moved && previous is { Length: > 0 })
        {
            dropContent?.Invoke(previous);
            OnCastSourceChanged?.Invoke(src);
        }
        else if (!moved && heldPlayer is { Finished: true })
        {
            dropContent?.Invoke(src);
            heldPlayer = null;
        }

        var now = relay.NowMs();
        PausedBy = string.Empty;
        Releases++;

        if (next.House != 0 && next.House != hereHouse)
        {
            State = Phase.Away;
            return;
        }

        if (t <= now)
        {

            LastLatenessMs = now - t;
            LateReleases++;
            pendingLateCatchUp = true;
            awaitKeyframeSettle = false;
            State = Phase.Running;
            log($"cast: release {seq} arrived {now - t}ms after its instant; "
                + $"free-running in at {Wrap(now - epoch, next.TotalMs)}ms");

            RepairLateStart(now, LastLatenessMs);
        }
        else
        {
            pendingLateCatchUp = false;
            State = moved || heldPlayer is null ? Phase.Loading : Phase.Waiting;
            LastLatenessMs = 0;
            log($"cast: release {seq} in {t - now}ms; holding at {Wrap(t - epoch, next.TotalMs)}ms");
            if (next.PendingPosMs > 0)
            {
                seekBiasMs = 0;
                awaitKeyframeSettle = true;
            }
            else
            {
                seekBiasMs = 0;
                awaitKeyframeSettle = false;
            }
        }

        ScheduleDriftCheck(now);
    }

    private void OnPause(RelayEvent ev)
    {
        var src = ev.Data.Value<string>("src") ?? string.Empty;
        var pos = ev.Data.Value<long?>("pos") ?? 0;
        if (src.Length == 0) return;

        Accept(ev);
        LastPlaybackActivityMs = ev.Data.Value<long?>("pst") ?? ev.RelayStampMs;

        var next = new CastState
        {
            Seq = ev.Data.Value<string>("seq") ?? state?.Seq ?? string.Empty,
            Source = src,
            Target = ev.Data.Value<string>("tgt") ?? state?.Target ?? string.Empty,
            House = ParseHouse(ev.Data.Value<string>("house")),
            TotalMs = ev.Data.Value<long?>("total") ?? state?.TotalMs ?? 0,
            HeldAtMs = pos,
            EpochMs = 0,
            ReleaseAtMs = 0,
            PendingPosMs = pos,

            By = state?.By ?? string.Empty,
        };

        var pauser = ev.Data.Value<string>("by") ?? string.Empty;
        pendingLateCatchUp = false;
        PrefetchSource = null;
        RemainingMs = -1;
        autoplayDueAtMs = 0;
        lastAutoplayTriggerMs = 0;
        wasPriorityDucked = false;
        var prevSource = state?.Source;
        Adopt(next);
        PausedBy = pauser;
        State = next.House != 0 && next.House != hereHouse ? Phase.Away : Phase.Paused;
        if (heldPlayer is { Running: true, Finished: false } p
            && prevSource is not null && SameSource(prevSource, src))
        {
            parkedPauseStamp = appliedStampMs;
            if (Math.Abs(p.PresentedSeconds * 1000.0 - pos) > 350)
            {
                p.SeekSeconds(pos / 1000.0);
                Seeks++;
            }
        }
        log($"cast: paused at {pos}ms"
            + (pauser.Length > 0 && pauser != relay.Tag ? " by somebody else in the room" : ""));
    }

    private void OnReady(RelayEvent ev)
    {
        if (barrierSeq is not { } seq) return;
        if ((ev.Data.Value<string>("seq") ?? string.Empty) != seq) return;

        var cid = ev.Data.Value<string>("cid") ?? string.Empty;
        if (cid.Length == 0) return;

        var phase = ev.Data.Value<string>("phase") ?? string.Empty;
        var answer = phase switch
        {
            "set" => 1,
            "fail" => 2,
            "away" => 2,
            _ => 0,
        };

        if (!roster.ContainsKey(cid))
        {
            if (roster.Count >= MaxRoster) return;
            roster[cid] = answer;
            return;
        }

        if (answer != 0) roster[cid] = answer;
    }

    private void Adopt(CastState next)
    {
        state = next;
        if (next.Source.Length > 0)
        {
            overlay = new List<string> { next.Source };
            overlayMusic = next.Source.StartsWith("video:", StringComparison.OrdinalIgnoreCase)
                ? new List<string> { "music:" + next.Source[6..] }
                : overlay;
        }
        else
        {
            overlay = null;
            overlayMusic = null;
        }
    }

    private void Clear(string why)
    {
        var previous = state?.Source;
        state = null;
        overlay = null;
        overlayMusic = null;
        State = Phase.Idle;
        heldPlayer = null;
        barrierSeq = null;
        seekBiasMs = 0;
        awaitKeyframeSettle = false;
        pendingLateCatchUp = false;
        parkedPauseStamp = 0;
        PrefetchSource = null;
        RemainingMs = -1;
        autoplayDueAtMs = 0;
        lastAutoplayTriggerMs = 0;
        wasPriorityDucked = false;
        roster.Clear();

        queued = null;
        want = Want.None;
        PausedBy = string.Empty;

        if (previous is { Length: > 0 }) dropContent?.Invoke(previous);
        log($"cast: cleared - {why}");
    }

    private void Answer(string seq, string phase)
    {
        if (answered) return;
        answered = true;
        relay.Send("ready", new JObject
        {
            ["n"] = Nonce(),
            ["by"] = relay.Tag,
            ["seq"] = seq,
            ["cid"] = Cid,
            ["phase"] = phase,
        });
    }

    private bool hasVideoOnChannel;

    public void SetHouse(ulong houseHere) => hereHouse = houseHere;

    public void Tick(ulong houseHere, string? autoplayTarget = null, bool priorityDucked = false, bool hasVideoOnChannel = false)
    {
        hereHouse = houseHere;
        this.hasVideoOnChannel = hasVideoOnChannel;

        var now = relay.NowMs();
        if (lastTickMs > 0)
        {

            var dt = now - lastTickMs;
            if (dt > 0) frameMs = Math.Clamp(dt, 4.0, 50.0);
        }

        lastTickMs = now;

        DrainReports();

        Queue.Tick(frameMs / 1000.0);

        if (queued is { } q && relay.Live)
        {
            if (now - lastPrepareMs >= MinPrepareIntervalMs)
                SendPrepare(q.Source, q.Target, q.House, q.Pos, q.Total);
            else if (!coalescing)
            {
                coalescing = true;
                log($"cast: asked again inside {MinPrepareIntervalMs}ms; holding the newest "
                    + "request rather than outrunning the relay's rate limit");
            }
        }
        else
        {
            coalescing = false;
        }

        if (barrierSeq is not null) RunBarrier(now);
        Confirm(now);

        if (State == Phase.Away && state is { } away && (away.House == 0 || away.House == hereHouse))
        {
            State = away.HeldAtMs is not null ? Phase.Paused
                  : ReleaseAt > now ? Phase.Waiting
                  : Phase.Running;
            log($"cast: arrived in the house mid-cast; picking it up as {State}");
        }

        if (State is Phase.Waiting or Phase.Loading && ReleaseAt > 0
            && now + (long)(frameMs / 2) >= ReleaseAt)
        {

            LastLatenessMs = now - ReleaseAt;
            State = Phase.Running;
            log($"cast: released, {LastLatenessMs:+#;-#;0}ms against the instant");

            RepairLateStart(now, LastLatenessMs);
        }

        RunAdvance(now);

        if (wasPriorityDucked && !priorityDucked && Queue.Autoplay
            && houseHere != 0 && relay.Live && Queue.Items.Count > 0 && autoplayTarget is { Length: > 0 })
        {
            if (Queue.ResolveUtcPointer(now) is { } pick)
            {
                if (state is { } cur && SameMedia(cur.Source, pick.Item.Source))
                {
                    if (heldPlayer is { Running: true } hp
                        && Math.Abs(hp.PresentedSeconds * 1000.0 - pick.OffsetMs) > 1000)
                        hp.SeekSeconds(pick.OffsetMs / 1000.0);

                    if (IsHolder(cur) && Math.Abs(PositionNow(cur) - pick.OffsetMs) > 1500)
                        SeekCast(pick.OffsetMs);
                }
                else
                {
                    lastAutoplayTriggerMs = now;
                    Defer(pick.Item.Source, autoplayTarget, houseHere, pick.OffsetMs, 0);
                }
            }
        }
        wasPriorityDucked = priorityDucked;

        var staleAutoplay = false;
        if (Queue.Autoplay && state is { HeldAtMs: null } curState && curState.EpochMs > 0)
        {
            long knownDurMs = 0;
            var qIdx = Queue.IndexOf(curState.Source);
            if (qIdx >= 0 && Queue.Items[qIdx].DurationSeconds > 0)
                knownDurMs = Queue.Items[qIdx].DurationSeconds * 1000L;
            else if (curState.TotalMs > 0)
                knownDurMs = curState.TotalMs;
            else if (heldPlayer is VlcVideo vv && vv.LengthSeconds > 0)
                knownDurMs = (long)(vv.LengthSeconds * 1000.0);

            if (knownDurMs > 0 && now - curState.EpochMs > knownDurMs + 5000)
                staleAutoplay = true;
        }

        if (Queue.Autoplay && (state is null || staleAutoplay) && !priorityDucked
            && houseHere != 0 && relay.Live && Queue.Items.Count > 0 && autoplayTarget is { Length: > 0 })
        {
            if (autoplayDueAtMs == 0)
            {
                autoplayDueAtMs = now + 1500 + (long)(CastQueue.SlotSeconds(relay.Tag) * 1000.0);
            }
            else if (now >= autoplayDueAtMs && now - lastAutoplayTriggerMs >= 3000)
            {
                autoplayDueAtMs = 0;
                lastAutoplayTriggerMs = now;
                if (Queue.ResolveUtcPointer(now) is { } pick)
                {
                    log($"cast: autoplay UTC pointer -> {Fingerprint(pick.Item.Source)} at {pick.OffsetMs}ms");
                    Defer(pick.Item.Source, autoplayTarget, houseHere, pick.OffsetMs, 0);
                }
            }
        }
        else
        {
            autoplayDueAtMs = 0;
        }

        if (heldPlayer is { Running: false }) heldPlayer = null;
    }

    private long autoplayDueAtMs;
    private long lastAutoplayTriggerMs;
    private bool wasPriorityDucked;

    private string endedSeq = string.Empty;

    private long endedAtMs;

    private long lastAdvanceMs;

    private long advanceCheckedRev = -1;

    public int Advances { get; private set; }

    private void RunAdvance(long now)
    {
        if (state is not { } s || s.EpochMs == 0 || s.HeldAtMs is not null) return;

        if (endedSeq == s.Seq && endedAtMs == 0 && Queue.Revision != advanceCheckedRev)
            endedSeq = string.Empty;

        if (State != Phase.Running) return;

        if (endedSeq != s.Seq && heldPlayer is { Finished: true, EverPlayed: true })
        {
            endedSeq = s.Seq;
            endedAtMs = now;
            log("cast: the current item reached its end; the room's list decides what follows "
                + (IsHolder(s) ? "and we are holding, so we go first" : "and we are not holding, so we wait our turn"));
        }

        if (endedSeq != s.Seq || endedAtMs == 0) return;
        if (!relay.Live || now - lastAdvanceMs < AdvanceFloorMs) return;

        var wait = IsHolder(s)
            ? 0
            : AdvanceGraceMs + (long)(CastQueue.SlotSeconds(relay.Tag) * 1000.0);

        if (now - endedAtMs < wait) return;

        endedAtMs = 0;

        var next = Queue.NextAfter(s.Source)
                   ?? (Queue.IndexOf(s.Source) < 0 ? Queue.First : null);
        if (next is null)
        {
            advanceCheckedRev = Queue.Revision;

            if (Queue.Repeat || Queue.Autoplay)
            {
                var repeatSource = Queue.IndexOf(s.Source) >= 0 ? (Queue.First?.Source ?? s.Source) : s.Source;
                lastAdvanceMs = now;
                Advances++;
                log($"cast: repeat/autoplay is on; restarting {Fingerprint(repeatSource)}");
                Defer(repeatSource, s.Target, s.House, 0, 0);
                return;
            }

            lastAdvanceMs = now;
            log("cast: finished the last item — clearing queue and stopping playback (repeat is off)");
            Queue.Clear();
            StopCast();
            return;
        }

        lastAdvanceMs = now;
        Advances++;
        log($"cast: moving the room on to {Fingerprint(next.Source)}"
            + (wait > 0 ? $", having waited {wait}ms for whoever is holding to do it" : string.Empty));

        Defer(next.Source, s.Target, s.House, 0, 0);
    }

    private bool IsHolder(CastState s) => s.By.Length == 0 || s.By == relay.Tag;

    public string PlayQueue(string target, ulong house)
    {
        if (!relay.Live) return "The relay is not connected, so nobody else would hear about it.";
        if (Queue.First is not { } first) return "There is nothing in the list yet.";
        if (target.Length == 0) return "Nothing to cast to.";

        endedSeq = string.Empty;
        endedAtMs = 0;
        pendingLateCatchUp = false;
        parkedPauseStamp = 0;
        PrefetchSource = null;
        RemainingMs = -1;
        autoplayDueAtMs = 0;
        lastAutoplayTriggerMs = 0;
        wasPriorityDucked = false;
        Defer(first.Source, target, house, 0, 0);
        return string.Empty;
    }

    public string NextInQueue()
    {
        if (state is not { } s) return "Nothing is being cast.";
        if (!relay.Live) return "The relay is not connected.";

        var next = Queue.NextAfter(s.Source)
                   ?? (Queue.IndexOf(s.Source) < 0 ? Queue.First : null);

        if (next is null) return "There is nothing after this in the list.";

        endedSeq = string.Empty;
        endedAtMs = 0;
        pendingLateCatchUp = false;
        parkedPauseStamp = 0;
        PrefetchSource = null;
        RemainingMs = -1;
        autoplayDueAtMs = 0;
        lastAutoplayTriggerMs = 0;
        wasPriorityDucked = false;
        lastAdvanceMs = relay.NowMs();
        Defer(next.Source, s.Target, s.House, 0, 0);
        return string.Empty;
    }

    private void DrainReports()
    {
        while (reports.TryDequeue(out var r))
        {
            if (state is not { } s || !MatchesPrimaryMedia(r.Source, s.Source)) continue;

            if (r.Ok)
            {
                if (State is Phase.Loading or Phase.Failed)
                    State = ReleasePassed() ? Phase.Running : Phase.Waiting;
                Answer(s.Seq, "set");
                continue;
            }

            State = Phase.Failed;
            Answer(s.Seq, "fail");

            log("cast: this client could not load it, so it drops out of the barrier "
                + $"(the link is NOT reported broken): {r.Why}");
        }
    }

    private ICastPlayer? heldPlayer;
    private long nextDriftCheckMs;
    private bool wasWatched;

    public void Observe(string source, ICastPlayer player, bool watched)
    {
        if (state is not { } s || !MatchesPrimaryMedia(source, s.Source)) return;
        heldPlayer = player;
        if (player.Finished) return;

        if (State is Phase.Loading or Phase.Failed && player.Running)
            State = ReleasePassed() ? Phase.Running : Phase.Waiting;

        var actual = (long)(player.PresentedSeconds * 1000.0);

        if (!watched)
        {
            wasWatched = false;
        }
        else if (actual > 0)
        {
            var cameBack = !wasWatched;
            wasWatched = true;
            if (cameBack) OnResumed(s, player);
        }

        if (s.HeldAtMs is { } heldMs)
        {
            RemainingMs = -1;
            PrefetchSource = null;
            if (actual > 0 && parkedPauseStamp != appliedStampMs)
            {
                parkedPauseStamp = appliedStampMs;
                if (Math.Abs(ScheduleError(actual, heldMs, s.TotalMs)) > 350 && player.SeekSeconds(heldMs / 1000.0))
                {
                    Seeks++;
                    log($"cast: parked paused player at {heldMs}ms");
                }
            }
            return;
        }

        if (!watched || State != Phase.Running)
        {
            RemainingMs = -1;
            PrefetchSource = null;
            return;
        }
        if (actual <= 0) return;

        var now = relay.NowMs();

        if (pendingLateCatchUp)
        {
            pendingLateCatchUp = false;
            var catchExpected = Wrap(now - s.EpochMs, s.TotalMs);
            var catchErr = ScheduleError(actual, catchExpected, s.TotalMs);
            if (Math.Abs(catchErr) > 450 && player.SeekSeconds(catchExpected / 1000.0))
            {
                Seeks++;
                seekBiasMs = 0;
                awaitKeyframeSettle = true;
                log($"cast: late-join catch-up seek ({catchErr:+#;-#;0}ms -> {catchExpected}ms)");
                return;
            }
        }

        var totalMs = s.TotalMs > 0
            ? s.TotalMs
            : (player is VlcVideo vv && vv.LengthSeconds > 0 ? (long)(vv.LengthSeconds * 1000.0) : 0);
        if (totalMs > 0)
        {
            RemainingMs = Math.Max(0, totalMs - actual);
            var upcoming = Queue.NextAfter(s.Source)
                           ?? (Queue.IndexOf(s.Source) < 0 ? Queue.First : null)
                           ?? (Queue.Repeat ? (Queue.First ?? (s.Source.Length > 0 ? new QueueItem { Source = s.Source } : null)) : null);
            PrefetchSource = upcoming is not null && !SameSource(upcoming.Source, s.Source)
                             && (RemainingMs <= 25_000 || (totalMs <= 25_000 && actual >= 1000))
                ? upcoming.Source
                : null;
        }
        else
        {
            RemainingMs = -1;
            PrefetchSource = null;
        }

        if (now < nextDriftCheckMs) return;
        ScheduleDriftCheck(now);

        var expected = Wrap(now - s.EpochMs, s.TotalMs);

        if (awaitKeyframeSettle)
        {
            awaitKeyframeSettle = false;
            var rawErr = ScheduleError(actual, expected, s.TotalMs);
            if (rawErr < -500 && rawErr >= -4_000)
            {
                seekBiasMs = rawErr;
                LastDriftMs = 0;
                log($"cast: absorbed {seekBiasMs}ms keyframe snap after seek (at {actual}ms vs clock {expected}ms)");
                return;
            }
        }

        var target = Wrap(expected + seekBiasMs, s.TotalMs);
        var err = ScheduleError(actual, target, s.TotalMs);
        LastDriftMs = err;

        log($"cast: drift check expected={target}ms reported={actual}ms err={err:+#;-#;0}ms "
            + $"(reporting quantum is {PositionQuantumMs}ms, so anything under that is noise)");

        if (Math.Abs(err) < DriftSeekMs) return;

        if (player.SeekSeconds(target / 1000.0))
        {
            Seeks++;
            awaitKeyframeSettle = true;
            log($"cast: {err:+#;-#;0}ms out, which is past {DriftSeekMs}ms - seeked to "
                + $"{target}ms. A seek is visible; being this far out is more so");
        }
    }

    private void OnResumed(CastState s, ICastPlayer player)
    {
        if (player.Finished || s.HeldAtMs is not null || State != Phase.Running) return;

        var target = Wrap(Wrap(relay.NowMs() - s.EpochMs, s.TotalMs) + seekBiasMs, s.TotalMs);
        var actual = (long)(player.PresentedSeconds * 1000.0);
        if (actual <= 0) return;
        var err = ScheduleError(actual, target, s.TotalMs);
        if (Math.Abs(err) < DriftSeekMs) return;

        if (player.SeekSeconds(target / 1000.0))
        {
            Seeks++;
            awaitKeyframeSettle = true;
            log($"cast: back in the room {err:+#;-#;0}ms out of step with the schedule; "
                + $"seeked to {target}ms");
        }
    }

    private static long ScheduleError(long actualMs, long expectedMs, long totalMs)
    {
        var err = actualMs - expectedMs;
        if (totalMs <= 0) return err;

        err = ((err % totalMs) + totalMs) % totalMs;
        return err > totalMs / 2 ? err - totalMs : err;
    }

    private bool ReleasePassed() => ReleaseAt > 0 && ReleaseAt <= relay.NowMs();

    private void RepairLateStart(long now, long latenessMs)
    {
        if (latenessMs <= LateStartSeekMs) return;
        if (state is not { } s || s.EpochMs == 0) return;
        if (heldPlayer is not { Running: true } player) return;

        var landing = Wrap(now - s.EpochMs, s.TotalMs) / 1000.0;
        if (!player.SeekSeconds(landing)) return;

        Seeks++;
        LateStartsRepaired++;
        log($"cast: started {latenessMs}ms late, which would have stayed late for ever; "
            + $"seeked to {landing:F3}s while nobody has seen a frame yet");
    }

    private void ScheduleDriftCheck(long now)
        => nextDriftCheckMs = now + fuzz.Next(DriftCheckMinMs, DriftCheckMaxMs);

    public void OnRelayRestarted()
    {
        RelayRestartsSeen++;

        Queue.OnRelayRestarted();

        if (powerStates.Count > 0 && relay.Live)
            PublishPowerStates();
        if (doorStates.Count > 0 && relay.Live)
            PublishDoorStates();
        if (boardStates.Count > 0 && relay.Live)
            PublishAllBoards(string.Empty);
        if ((drawModes.Count > 0 || drawGrants.Count > 0) && relay.Live)
            PublishDrawPerms();

        if (state is not { } s) return;
        if (!s.Seq.StartsWith(Cid, StringComparison.Ordinal)) return;
        if (!relay.Live) return;

        StateRepublished++;

        if (s.HeldAtMs is { } held)
        {
            relay.Send("pause", new JObject
            {
                ["n"] = Nonce(),
                ["by"] = relay.Tag,
                ["seq"] = s.Seq,
                ["src"] = s.Source,
                ["tgt"] = s.Target,
                ["house"] = s.House.ToString(CultureInfo.InvariantCulture),
                ["pos"] = held,
                ["total"] = s.TotalMs,
            });
            log("cast: the relay restarted; re-published the paused state for joiners");
            return;
        }

        relay.Send("release", new JObject
        {
            ["n"] = Nonce(),
            ["by"] = relay.Tag,
            ["seq"] = s.Seq,
            ["src"] = s.Source,
            ["tgt"] = s.Target,
            ["house"] = s.House.ToString(CultureInfo.InvariantCulture),
            ["t"] = relay.NowMs(),
            ["epoch"] = s.EpochMs,
            ["total"] = s.TotalMs,
        });
        log("cast: the relay restarted; re-published the running state for joiners "
            + "(nobody watching notices - the epoch is unchanged)");
    }

    public void OnRoomChanged()
    {
        appliedStampMs = 0;
        appliedId = 0;
        seen.Clear();
        seenOrder.Clear();

        queued = null;
        want = Want.None;
        barrierSeq = null;
        roster.Clear();
        endedSeq = string.Empty;
        endedAtMs = 0;
        pendingLateCatchUp = false;
        parkedPauseStamp = 0;
        PrefetchSource = null;
        RemainingMs = -1;
        autoplayDueAtMs = 0;
        lastAutoplayTriggerMs = 0;
        wasPriorityDucked = false;

        Queue.OnRoomChanged();

        RemotePassed = false;
        remoteStampMs = 0;
        remoteId = 0;

        powerStates.Clear();
        powerTimestamps.Clear();
        powerStampMs = 0;
        powerId = 0;

        doorStates.Clear();
        doorStampMs = 0;
        doorId = 0;

        boardStates.Clear();
        recentBoardNonces.Clear();
        recentBoardNonceOrder.Clear();
        boardStampMs = 0;
        boardId = 0;

        drawModes.Clear();
        drawGrants.Clear();
        drawRequests.Clear();
        lastDrawRequestSentMs.Clear();
        drawPermStampMs = 0;
        drawPermId = 0;
        LastPlaybackActivityMs = 0;

        if (state is not null) Clear("the room changed");
    }

    public IEnumerable<string> Describe()
    {
        yield return $"DesHome cast: {State}, barrier id {Cid} (ephemeral, not your relay uid)";

        if (state is not { } s)
        {
            yield return "  nothing is being cast.";
        }
        else
        {
            var now = relay.NowMs();
            yield return $"  link {Fingerprint(s.Source)} on screen \"{s.Target}\", house "
                         + s.House.ToString(CultureInfo.InvariantCulture);
            yield return s.HeldAtMs is { } held
                ? $"  the clock is STOPPED at {held}ms"
                  + (PausedBy.Length == 0 ? string.Empty
                     : PausedBy == relay.Tag ? " (by you)" : $" (by {PausedBy})")
                : $"  epoch {s.EpochMs}, so the position right now is "
                  + $"{PositionNow(s)}ms of {s.TotalMs}ms";
            if (s.By.Length > 0)
                yield return $"  cast by {(s.By == relay.Tag ? "you" : s.By)} "
                             + "(an opaque per-room tag, not a uid and not a name)";
            if (s.ReleaseAtMs > 0)
                yield return $"  rendezvous {s.ReleaseAtMs} "
                             + $"({s.ReleaseAtMs - now:+#;-#;0}ms from now)";
        }

        if (barrierSeq is not null)
        {
            var set = 0;
            var waiting = 0;
            foreach (var a in roster.Values) { if (a == 0) waiting++; else set++; }
            yield return $"  barrier open {relay.NowMs() - barrierOpenedMs}ms: {set} answered, "
                         + $"{waiting} still loading (cap {BarrierMaxMs}ms)";
        }

        yield return $"  casts {Casts}, releases {Releases} ({LateReleases} already past their "
                     + $"instant), barrier timeouts {BarrierTimeouts}, seeks {Seeks}, "
                     + $"relay restarts seen {RelayRestartsSeen} (re-published {StateRepublished})";
        yield return $"  last release landed {LastLatenessMs:+#;-#;0}ms against its instant; "
                     + $"last drift reading {LastDriftMs:+#;-#;0}ms";
        yield return $"  late starts repaired {LateStartsRepaired}, lost sends repaired "
                     + $"{LostPublishesRepaired}";
        if (Queue.Items.Count > 0 || Queue.Bucket)
        {
            var at = state is { } cur ? Queue.IndexOf(cur.Source) : -1;

            yield return $"  list: {Queue.Items.Count} item(s), revision "
                         + Queue.Revision.ToString(CultureInfo.InvariantCulture)
                         + (at >= 0 ? $", playing number {at + 1}"
                                    : ", and what is playing is not one of them")
                         + (Queue.Bucket ? ", anyone may add" : string.Empty);
            yield return $"  advances made by this client: {Advances}"
                         + (endedAtMs > 0 ? " (one is pending)" : string.Empty);
        }

        if (queued is not null)
            yield return "  a request is waiting for the rate floor to expire";
        if (want != Want.None)
            yield return $"  waiting to see our own {want} come back from the relay";
        if (LastSendProblem is { } problem) yield return "  " + problem;
    }

    public static long Wrap(long posMs, long totalMs)
    {
        if (totalMs <= 0) return Math.Max(0, posMs);
        return ((posMs % totalMs) + totalMs) % totalMs;
    }

    private static bool SameSource(string a, string b)
        => string.Equals(a.Trim(), b.Trim(), StringComparison.Ordinal);

    private bool MatchesPrimaryMedia(string source, string castSource)
    {
        if (hasVideoOnChannel && castSource.TrimStart().StartsWith("video:", StringComparison.OrdinalIgnoreCase))
            return SameSource(source, castSource);
        return SameMedia(source, castSource);
    }

    internal static bool SameMedia(string a, string b)
    {
        var ta = a.Trim();
        var tb = b.Trim();
        if (string.Equals(ta, tb, StringComparison.Ordinal)) return true;
        var pa = StripMediaPrefix(ta);
        var pb = StripMediaPrefix(tb);
        return pa.Length > 0 && string.Equals(pa, pb, StringComparison.Ordinal);
    }

    private static string StripMediaPrefix(string s)
    {
        if (s.StartsWith("video:", StringComparison.OrdinalIgnoreCase)) return s[6..];
        if (s.StartsWith("music:", StringComparison.OrdinalIgnoreCase)) return s[6..];
        return string.Empty;
    }

    private static ulong ParseHouse(string? raw)
        => ulong.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;

    public static string Fingerprint(string s)
    {
        var bytes = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(s.Trim()));
        return Convert.ToHexString(bytes, 0, 4).ToLowerInvariant();
    }

    private static string NewId()
    {
        var b = new byte[4];
        RandomNumberGenerator.Fill(b);
        return Convert.ToHexString(b).ToLowerInvariant();
    }
}
