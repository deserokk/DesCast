using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace DesCast;

internal sealed class CastManager
{
    private const int MaxChannels = 16;

    private readonly ICastRelay relay;
    private readonly Action<string> log;
    private readonly Action<string>? dropContent;
    private readonly object channelsLock = new();
    private readonly Dictionary<string, CastSync> byChannel = new(StringComparer.Ordinal);
    private volatile CastSync[] snapshot;
    private volatile (string Channel, CastSync Sync)[] channelSnapshot;
    private ulong lastHouseHere;

    public CastSync Default { get; }

    public CastManager(ICastRelay relay, Action<string> log, Action<string>? dropContent = null)
    {
        this.relay = relay;
        this.log = log;
        this.dropContent = dropContent;

        Default = new CastSync(relay, log, dropContent);
        byChannel[string.Empty] = Default;
        snapshot = new[] { Default };
        channelSnapshot = new[] { (string.Empty, Default) };
    }

    public CastSync ForChannel(string? channel)
    {
        var norm = ScreenPlacement.NormaliseChannel(channel);
        if (norm.Length == 0) return Default;

        lock (channelsLock)
        {
            if (byChannel.TryGetValue(norm, out var existing)) return existing;
            if (byChannel.Count >= MaxChannels) return Default;

            var created = new CastSync(new ChannelRelayAdapter(relay, norm), log, dropContent);
            created.SetHouse(lastHouseHere);
            byChannel[norm] = created;

            var arr = new CastSync[byChannel.Count];
            var pairArr = new (string Channel, CastSync Sync)[byChannel.Count];
            var idx = 0;
            foreach (var kv in byChannel)
            {
                arr[idx] = kv.Value;
                pairArr[idx] = (kv.Key, kv.Value);
                idx++;
            }
            snapshot = arr;
            channelSnapshot = pairArr;
            return created;
        }
    }

    public IReadOnlyList<CastSync> All => snapshot;

    public CastSync? ChannelForSource(string source)
    {
        var list = snapshot;
        for (var i = 0; i < list.Length; i++)
            if (list[i].MatchesSource(source)) return list[i];
        return null;
    }

    public void Handle(RelayEvent ev)
    {
        if (ev.Type is "power" or "pass" or "door")
        {
            Default.Handle(ev);
            return;
        }

        var ch = ev.Data.Value<string>("ch");
        ForChannel(ch).Handle(ev);
    }

    public void SetHouse(ulong houseHere)
    {
        lastHouseHere = houseHere;
        var list = snapshot;
        for (var i = 0; i < list.Length; i++)
            list[i].SetHouse(houseHere);
    }

    public void Tick(ulong houseHere, Func<string, (string? Target, bool Ducked, bool HasVideo)>? channelContext = null)
    {
        lastHouseHere = houseHere;
        var list = channelSnapshot;
        for (var i = 0; i < list.Length; i++)
        {
            var (ch, sync) = list[i];
            var ctx = channelContext is not null ? channelContext(ch) : default;
            sync.Tick(houseHere, ctx.Target, ctx.Ducked, ctx.HasVideo);
        }
    }

    public void OnRoomChanged()
    {
        var list = snapshot;
        for (var i = 0; i < list.Length; i++)
            list[i].OnRoomChanged();
    }

    public void OnRelayRestarted()
    {
        var list = snapshot;
        for (var i = 0; i < list.Length; i++)
            list[i].OnRelayRestarted();
    }

    public bool Holds(string source)
    {
        var list = snapshot;
        for (var i = 0; i < list.Length; i++)
            if (list[i].MatchesSource(source)) return list[i].Holds(source);
        return false;
    }

    public double StartOffsetSeconds(string source, double mediaLengthSeconds)
    {
        var list = snapshot;
        for (var i = 0; i < list.Length; i++)
        {
            var offset = list[i].StartOffsetSeconds(source, mediaLengthSeconds);
            if (offset >= 0) return offset;
        }
        return -1;
    }

    public void ReportReady(string source)
    {
        var list = snapshot;
        for (var i = 0; i < list.Length; i++)
            if (list[i].MatchesSource(source)) list[i].ReportReady(source);
    }

    public void ReportLoadFailed(string source, string? why)
    {
        var list = snapshot;
        for (var i = 0; i < list.Length; i++)
            if (list[i].MatchesSource(source)) list[i].ReportLoadFailed(source, why);
    }

    public void Observe(string source, ICastPlayer player, bool watched)
    {
        var list = snapshot;
        for (var i = 0; i < list.Length; i++)
            if (list[i].MatchesSource(source)) list[i].Observe(source, player, watched);
    }

    private sealed class ChannelRelayAdapter : ICastRelay
    {
        private readonly ICastRelay inner;
        private readonly string channel;

        public ChannelRelayAdapter(ICastRelay inner, string channel)
        {
            this.inner = inner;
            this.channel = channel;
        }

        public bool Live => inner.Live;
        public string Tag => inner.Tag;
        public long NowMs() => inner.NowMs();

        public void Send(string type, JObject payload)
        {
            if (channel.Length > 0 && payload["ch"] is null)
                payload["ch"] = channel;
            inner.Send(type, payload);
        }
    }
}
