using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DesCast;

public enum RoomVisibility
{

    Private,

    Public,

    Whitelist,
}

public sealed class ServerRoom
{

    public string Id { get; init; } = string.Empty;

    public string HouseId { get; init; } = string.Empty;

    public string Name { get; init; } = string.Empty;

    public RoomVisibility Visibility { get; init; }

    public string UpdatedUtc { get; init; } = string.Empty;

    public bool Mine { get; init; }

    public IReadOnlyList<string> Grants { get; init; } = Array.Empty<string>();

    public IReadOnlyList<ManifestScreen> Screens { get; init; } = Array.Empty<ManifestScreen>();

    public IReadOnlyList<ScreenPlacement> Placements { get; init; } = Array.Empty<ScreenPlacement>();

    public int Unplaceable { get; init; }

    public int Revision { get; init; } = 1;

    public bool CanEdit { get; init; }

    public bool IsLandlord { get; init; }

    public IReadOnlyList<string> Editors { get; init; } = Array.Empty<string>();

    public bool IsEditor(string uid)
    {
        for (var i = 0; i < Editors.Count; i++)
            if (string.Equals(Editors[i], uid, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }
}

public sealed record ChamberSummary(
    string Id,
    string HouseId,
    int RoomNumber,
    string Name,
    RoomVisibility Visibility,
    int ScreenCount,
    bool Mine);

public sealed class RoomService
{

    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(30);

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(20),
    };

    public const int MaxScreensPerRoom = 128;

    public const int MaxScreenBytes = 65536;

    public int ServerMaxScreensPerRoom { get; private set; } = 64;
    public int ServerMaxScreenBytes { get; private set; } = 8192;
    public int ServerMaxPublishBytes { get; private set; } = 8192;

    public const int MaxNameChars = 64;

    private const string NoSuchRoom =
        "There is no room by that name here, or it is not shared with you.";

    private enum IdAction
    {

        Store,

        Adopt,

        ForgetHouse,

        ForgetRoom,
    }

    private sealed record IdChange(IdAction Action, string HouseId = "", string RoomId = "");

    private readonly Configuration cfg;
    private readonly FileInfo cacheFile;

    private readonly ConcurrentQueue<IdChange> idChanges = new();

    private IReadOnlyList<ServerRoom> rooms = Array.Empty<ServerRoom>();

    private DateTimeOffset lastAttempt = DateTimeOffset.MinValue;

    private bool refused;

    private string refusedFor = string.Empty;

    private int gate;

    private readonly ConcurrentDictionary<string, IReadOnlyList<ChamberSummary>> chambersByEstate =
        new(StringComparer.Ordinal);

    private string? suppressedRoomId;

    public string? SuppressedRoomId
    {
        get => suppressedRoomId;
        set
        {
            if (string.Equals(suppressedRoomId, value, StringComparison.Ordinal)) return;
            suppressedRoomId = value;
            Reflatten();
        }
    }

    public IReadOnlyList<ScreenPlacement> Screens { get; private set; } = Array.Empty<ScreenPlacement>();

    public IReadOnlyList<ServerRoom> Rooms => rooms;

    public DateTimeOffset? LoadedAt { get; private set; }

    public bool CanCreateRooms { get; private set; } = true;
    public bool IsServerAdmin { get; private set; }
    public bool InviteOnlyCreate { get; private set; }
    public IReadOnlyList<string> ServerCreators { get; private set; } = Array.Empty<string>();
    public bool ServerCreatorsLoaded { get; private set; }

    private string currentHouseId = "0";
    private string? lastFetchedHouseId;
    private bool houseRefreshPending;

    public bool FromCache { get; private set; }

    public bool Busy => Volatile.Read(ref gate) != 0;

    public string? Progress { get; private set; }

    public string? LastError { get; private set; }

    public string? Message { get; private set; }

    public RoomService(Configuration cfg, DirectoryInfo configDirectory)
    {
        this.cfg = cfg;
        cacheFile = new FileInfo(Path.Combine(configDirectory.FullName, "rooms.json"));

        LoadCache();
    }

    private string? lastTickRawUrl;
    private string lastTickNormUrl = string.Empty;

    private string NormaliseTickUrl(string? raw)
    {
        if (ReferenceEquals(raw, lastTickRawUrl)) return lastTickNormUrl;
        lastTickRawUrl = raw;
        lastTickNormUrl = Normalise(raw);
        return lastTickNormUrl;
    }

    public void Tick(string? currentHouse = null)
    {

        while (idChanges.TryDequeue(out var change)) Apply(change);

        var nextHouse = HouseLooksRight(currentHouse) ? currentHouse! : "0";
        if (!string.Equals(nextHouse, currentHouseId, StringComparison.Ordinal))
        {
            currentHouseId = nextHouse;
            if (nextHouse != "0" && !string.Equals(nextHouse, lastFetchedHouseId, StringComparison.Ordinal))
                houseRefreshPending = true;
        }

        var url = NormaliseTickUrl(cfg.RelayUrl);
        if (url.Length == 0) return;

        var token = cfg.RelayToken;
        if (token.Length == 0) return;

        if (refused && refusedFor == Key(url, token)) return;

        if (Busy) return;

        var since = DateTimeOffset.UtcNow - lastAttempt;
        var enteredUnseenHouse = houseRefreshPending
            || (currentHouseId != "0"
                && !string.Equals(currentHouseId, lastFetchedHouseId, StringComparison.Ordinal)
                && since > RetryInterval);
        var due = enteredUnseenHouse || (LoadedAt is null ? since > RetryInterval : since > RefreshInterval);
        if (!due) return;

        var houseForRequest = currentHouseId;
        houseRefreshPending = false;
        lastAttempt = DateTimeOffset.UtcNow;
        Start(() => RefreshAsync(url, token, houseForRequest));
    }

    public void RefreshNow()
    {
        lastAttempt = DateTimeOffset.MinValue;
        lastFetchedHouseId = null;
    }

    public void RefreshFlattened() => Reflatten();

    public string? MyRoomIdFor(string houseId)
        => cfg.MyServerRooms.TryGetValue(houseId, out var id) && id.Length > 0 ? id : null;

    public ServerRoom? FindRoom(string? roomId)
    {
        if (string.IsNullOrEmpty(roomId)) return null;
        var held = rooms;
        for (var i = 0; i < held.Count; i++)
            if (held[i].Id == roomId) return held[i];
        return null;
    }

    public bool HasOwnedRoomFor(string houseId)
    {
        if (string.IsNullOrEmpty(houseId)) return false;
        var held = rooms;
        for (var i = 0; i < held.Count; i++)
        {
            var r = held[i];
            if (r.HouseId == houseId && r.Mine) return true;
        }
        return false;
    }

    public ServerRoom? EditableRoomFor(string houseId)
    {
        if (string.IsNullOrEmpty(houseId)) return null;
        var held = rooms;
        ServerRoom? ownedPaused = null;
        ServerRoom? editable = null;
        for (var i = 0; i < held.Count; i++)
        {
            var r = held[i];
            if (r.HouseId != houseId) continue;
            if (r.Mine)
            {
                if (!cfg.IsPaused(r.Id)) return r;
                ownedPaused ??= r;
            }
            else if (r.CanEdit && !cfg.IsPaused(r.Id))
            {
                editable ??= r;
            }
        }
        return ownedPaused ?? editable;
    }

    public IReadOnlyList<ChamberSummary>? ChambersFor(string estateRoomId)
        => chambersByEstate.TryGetValue(estateRoomId, out var list) ? list : null;

    public static string? WhyUnpublishable(
        IReadOnlyList<ManifestScreen> screens,
        int maxScreens = MaxScreensPerRoom,
        int maxScreenBytes = MaxScreenBytes)
    {
        if (screens.Count > maxScreens)
            return $"This room has {screens.Count} screens and the server takes at most "
                   + $"{maxScreens}. Nothing was sent.";

        foreach (var screen in screens)
        {
            var size = PayloadBytes(screen);
            if (size <= maxScreenBytes) continue;

            var label = string.IsNullOrWhiteSpace(screen.Name) ? "A screen" : $"\"{screen.Name}\"";
            return $"{label} is {size} bytes and the server takes at most {maxScreenBytes} per "
                   + "screen — usually too many picture links on one screen. Nothing was sent.";
        }

        return null;
    }

    public static int PayloadBytes(ManifestScreen screen)
        => Encoding.UTF8.GetByteCount(JsonConvert.SerializeObject(screen, Formatting.None));

    public void Publish(string houseId, string name, RoomVisibility visibility,
                        IReadOnlyList<ManifestScreen> screens, Action<bool>? onDone = null)
    {
        var label = CleanName(name);
        if (label.Length == 0)
        {
            Fail("Give the room a name first — the server will not take an unnamed one.");
            onDone?.Invoke(false);
            return;
        }

        if (!HouseLooksRight(houseId))
        {

            Fail("That house could not be identified, so there is nowhere to publish to.");
            onDone?.Invoke(false);
            return;
        }

        if (WhyUnpublishable(screens, ServerMaxScreensPerRoom, ServerMaxScreenBytes) is { } problem)
        {
            Fail(problem);
            onDone?.Invoke(false);
            return;
        }

        var existing = MyRoomIdFor(houseId);
        Start(() => PublishAsync(houseId, label, visibility, screens, existing, onDone));
    }

    public void Replace(ServerRoom room, string? name = null, RoomVisibility? visibility = null,
                        IReadOnlyList<ManifestScreen>? screens = null)
    {
        if (!room.Mine)
        {
            Fail("That room belongs to someone else, so it cannot be changed from here.");
            return;
        }

        var label = CleanName(name ?? room.Name);
        if (label.Length == 0)
        {
            Fail("Give the room a name first — the server will not take an unnamed one.");
            return;
        }

        var payload = screens ?? room.Screens;
        if (WhyUnpublishable(payload, ServerMaxScreensPerRoom, ServerMaxScreenBytes) is { } problem)
        {
            Fail(problem);
            return;
        }

        Start(() => PublishAsync(room.HouseId, label, visibility ?? room.Visibility, payload, room.Id));
    }

    public void Grant(string roomId, string uid, bool editor = false)
    {
        var who = CleanUid(uid);
        if (who.Length == 0)
        {
            Fail("That does not look like a DesHome id. It is eight characters — letters and "
                 + "digits, no I, L, O or U.");
            return;
        }

        Start(() => GrantAsync(roomId, who, add: true, editor: editor));
    }

    public void SaveScreens(ServerRoom room, IReadOnlyList<ManifestScreen> screens,
                            Action<bool, bool, int>? onDone = null)
    {
        if (!room.Mine && !room.CanEdit)
        {
            Fail("You do not have edit access on this room.");
            onDone?.Invoke(false, false, 0);
            return;
        }

        if (WhyUnpublishable(screens, ServerMaxScreensPerRoom, ServerMaxScreenBytes) is { } problem)
        {
            Fail(problem);
            onDone?.Invoke(false, false, 0);
            return;
        }

        Start(() => SaveScreensAsync(room.Id, room.Name, room.Revision, screens, onDone));
    }

    public void FetchChambers(string estateRoomId)
        => Start(() => FetchChambersAsync(estateRoomId));

    public void EvictChamber(string estateRoomId, string chamberRoomId)
        => Start(() => EvictChamberAsync(estateRoomId, chamberRoomId));

    public void Revoke(string roomId, string uid)
    {
        var who = CleanUid(uid);
        if (who.Length == 0)
        {

            Message = "Nobody by that id has access to this room.";
            return;
        }

        Start(() => GrantAsync(roomId, who, add: false));
    }

    public void Transfer(string roomId, string uid)
    {
        var who = CleanUid(uid);
        if (who.Length == 0)
        {
            Fail("That does not look like a DesHome id. It is eight characters — letters and "
                 + "digits, no I, L, O or U.");
            return;
        }

        Start(() => TransferAsync(roomId, who));
    }

    public void DeleteDeliberately(string roomId) => Start(() => DeleteAsync(roomId));

    public void ForgetMyRoomId(string houseId)
    {
        Plugin.Log.Warning(
            "[rooms] the user asked to forget a published room's id — its whitelist and "
            + "everyone's access to it are being left behind");
        idChanges.Enqueue(new IdChange(IdAction.ForgetHouse, houseId));
        Message = "Forgotten. Publishing this house again will make a new room, with nobody "
                  + "on its whitelist.";
    }

    public void RefreshCreators() => Start(RefreshCreatorsAsync);

    public void GrantCreator(string uid)
    {
        var who = CleanUid(uid);
        if (who.Length == 0)
        {
            Fail("Enter the 8-character Sharing ID to allow room creation.");
            return;
        }
        Start(() => SetCreatorAsync(who, allow: true));
    }

    public void RevokeCreator(string uid)
    {
        var who = CleanUid(uid);
        if (who.Length == 0) return;
        Start(() => SetCreatorAsync(who, allow: false));
    }

    private async Task RefreshAsync(string url, string token, string houseId)
    {
        Progress = "Syncing rooms…";
        try
        {
            var query = HouseLooksRight(houseId) ? houseId : "0";
            var (status, body) = await SendAsync(
                    HttpMethod.Get, $"{url}/v1/rooms?house_id={query}", token, null)
                .ConfigureAwait(false);

            if (status != HttpStatusCode.OK)
            {
                Refuse(url, token, status, body, "Could not get your room list");
                return;
            }

            var root = JObject.Parse(body);
            CanCreateRooms = root.Value<bool?>("can_create") ?? true;
            IsServerAdmin = root.Value<bool?>("is_admin") ?? false;
            InviteOnlyCreate = root.Value<bool?>("invite_only_create") ?? false;
            if (root["quotas"] is JObject quotas)
            {
                if (quotas.Value<int?>("screens_per_room") is { } sq)
                    ServerMaxScreensPerRoom = Math.Max(16, sq);
                if (quotas.Value<int?>("screen_bytes") is { } sb)
                    ServerMaxScreenBytes = Math.Max(4096, sb);
                if (quotas.Value<int?>("publish_bytes") is { } pb)
                    ServerMaxPublishBytes = Math.Max(4096, pb);
            }
            if (!IsServerAdmin)
            {
                ServerCreators = Array.Empty<string>();
                ServerCreatorsLoaded = false;
            }

            var parsed = root["rooms"] as JArray
                         ?? throw new InvalidOperationException("the answer carried no room list");

            var materialised = Materialise(parsed);
            Adopt(materialised);
            rooms = materialised;
            lastFetchedHouseId = query;
            LoadedAt = DateTimeOffset.UtcNow;
            FromCache = false;
            LastError = null;
            Progress = null;

            WriteCache(parsed);

            Plugin.Log.Debug($"[rooms] {materialised.Count} visible (house={query})");
        }
        catch (Exception ex)
        {

            LastError = rooms.Count > 0
                ? $"Could not reach the server — {Plainly(ex)} Showing your last saved copy."
                : $"Could not reach the server: {Plainly(ex)}";
            Progress = null;
            Plugin.Log.Warning($"[rooms] refresh failed: {ex.GetType().Name}");
        }
        finally
        {
            Reflatten();
        }
    }

    private async Task RefreshCreatorsAsync()
    {
        var url = Normalise(cfg.RelayUrl);
        var token = cfg.RelayToken;
        if (url.Length == 0 || token.Length == 0)
        {
            Fail("There is no server address or identity yet.");
            return;
        }

        Progress = "Loading server creators…";
        try
        {
            var (status, body) = await SendAsync(
                HttpMethod.Get, $"{url}/v1/admin/creators", token, null).ConfigureAwait(false);
            if (status != HttpStatusCode.OK)
            {
                Refuse(url, token, status, body, "Could not load server creators");
                return;
            }

            var root = JObject.Parse(body);
            ServerCreators = ParseCreatorList(root["creators"] as JArray);
            ServerCreatorsLoaded = true;
            LastError = null;
            Progress = null;
        }
        catch (Exception ex)
        {
            Fail($"Could not load server creators: {Plainly(ex)}");
        }
    }

    private async Task SetCreatorAsync(string uid, bool allow)
    {
        var url = Normalise(cfg.RelayUrl);
        var token = cfg.RelayToken;
        if (url.Length == 0 || token.Length == 0)
        {
            Fail("There is no server address or identity yet.");
            return;
        }

        Progress = allow ? $"Allowing {uid} to create rooms…" : $"Removing {uid} from creators…";
        try
        {
            var (status, body) = allow
                ? await SendAsync(HttpMethod.Post, $"{url}/v1/admin/creators", token,
                                  new JObject { ["uid"] = uid }).ConfigureAwait(false)
                : await SendAsync(HttpMethod.Delete, $"{url}/v1/admin/creators/{uid}",
                                  token, null).ConfigureAwait(false);
            if (status != HttpStatusCode.OK)
            {
                Refuse(url, token, status, body,
                       allow ? "Could not allow creator" : "Could not revoke creator");
                return;
            }

            var root = JObject.Parse(body);
            ServerCreators = ParseCreatorList(root["creators"] as JArray);
            ServerCreatorsLoaded = true;
            Message = allow
                ? $"{uid} can now create rooms."
                : $"{uid} removed from room creators.";
            LastError = null;
            Progress = null;
            RefreshNow();
        }
        catch (Exception ex)
        {
            Fail($"Could not update creators: {Plainly(ex)}");
        }
    }

    private static string[] ParseCreatorList(JArray? arr)
    {
        if (arr is null || arr.Count == 0) return Array.Empty<string>();
        var list = new List<string>(arr.Count);
        foreach (var item in arr)
        {
            var s = item.Value<string>();
            if (!string.IsNullOrEmpty(s)) list.Add(s);
        }
        return list.ToArray();
    }

    private async Task PublishAsync(string houseId, string name, RoomVisibility visibility,
                                    IReadOnlyList<ManifestScreen> screens, string? existingId,
                                    Action<bool>? onDone = null)
    {
        var url = Normalise(cfg.RelayUrl);
        var token = cfg.RelayToken;
        if (url.Length == 0 || token.Length == 0)
        {
            Fail("There is no server address or identity yet, so there is nowhere to publish.");
            onDone?.Invoke(false);
            return;
        }

        var replacing = existingId is { Length: > 0 };
        Progress = replacing ? "Updating your room…" : "Publishing room…";

        var body = new JObject
        {
            ["house_id"] = houseId,
            ["name"] = name,
            ["visibility"] = Format(visibility),

            ["screens"] = JArray.FromObject(screens),
        };
        if (replacing && FindRoom(existingId) is { } existingRoom)
            body["if_revision"] = existingRoom.Revision;

        var target = replacing ? $"{url}/v1/rooms/{existingId}" : $"{url}/v1/rooms";
        var method = replacing ? HttpMethod.Put : HttpMethod.Post;

        try
        {
            var (status, answer) = await SendAsync(method, target, token, body).ConfigureAwait(false);

            if (status is not (HttpStatusCode.OK or HttpStatusCode.Created))
            {

                Refuse(url, token, status, answer,
                       replacing ? "Could not update your room" : "Could not make your room");
                if (status == HttpStatusCode.Conflict) RefreshNow();
                onDone?.Invoke(false);
                return;
            }

            var room = JObject.Parse(answer)["room"] as JObject
                       ?? throw new InvalidOperationException("the answer carried no room");

            var id = room.Value<string>("id") ?? string.Empty;
            if (id.Length == 0) throw new InvalidOperationException("the answer named no room id");

            idChanges.Enqueue(new IdChange(IdAction.Store, houseId, id));

            Message = replacing
                ? $"\"{name}\" updated — {screens.Count} device{(screens.Count == 1 ? "" : "s")}."
                : $"\"{name}\" published — {screens.Count} device{(screens.Count == 1 ? "" : "s")}.";
            LastError = null;
            Progress = null;

            RefreshNow();
            onDone?.Invoke(true);
        }
        catch (Exception ex)
        {
            Fail($"Could not publish: {Plainly(ex)}");
            Plugin.Log.Warning($"[rooms] publish failed: {ex.GetType().Name}");
            onDone?.Invoke(false);
        }
    }

    private async Task GrantAsync(string roomId, string uid, bool add, bool editor = false)
    {
        var url = Normalise(cfg.RelayUrl);
        var token = cfg.RelayToken;
        if (url.Length == 0 || token.Length == 0)
        {
            Fail("There is no server address or identity yet.");
            return;
        }

        Progress = add
            ? (editor ? "Granting editor access…" : "Updating room access…")
            : "Removing them from the whitelist…";

        try
        {
            var (status, body) = add
                ? await SendAsync(HttpMethod.Post, $"{url}/v1/rooms/{roomId}/grants", token,
                                  new JObject
                                  {
                                      ["uid"] = uid,
                                      ["role"] = editor ? "editor" : "viewer",
                                  }).ConfigureAwait(false)

                : await SendAsync(HttpMethod.Delete, $"{url}/v1/rooms/{roomId}/grants/{uid}",
                                  token, null).ConfigureAwait(false);

            if (status != HttpStatusCode.OK)
            {
                Refuse(url, token, status, body,
                       add ? "Could not add them" : "Could not remove them");
                return;
            }

            if (add)
            {
                var changed = JObject.Parse(body).Value<bool?>("added") == true;
                Message = editor
                    ? (changed ? $"{uid} is now an editor." : $"{uid} is already an editor.")
                    : (changed ? $"{uid} can now view this room." : $"{uid} already had access.");
            }
            else
            {
                Message = $"{uid} can no longer see this room.";
            }
            LastError = null;
            Progress = null;
            RefreshNow();
        }
        catch (Exception ex)
        {
            Fail($"Could not change the whitelist: {Plainly(ex)}");
        }
    }

    private async Task SaveScreensAsync(string roomId, string roomName, int expectedRevision,
                                        IReadOnlyList<ManifestScreen> screens,
                                        Action<bool, bool, int>? onDone)
    {
        var url = Normalise(cfg.RelayUrl);
        var token = cfg.RelayToken;
        if (url.Length == 0 || token.Length == 0)
        {
            Fail("There is no server address or identity yet.");
            onDone?.Invoke(false, false, 0);
            return;
        }

        Progress = $"Saving \"{roomName}\"…";
        var body = new JObject
        {
            ["if_revision"] = expectedRevision,
            ["screens"] = JArray.FromObject(screens),
        };

        try
        {
            var (status, answer) = await SendAsync(
                HttpMethod.Put, $"{url}/v1/rooms/{roomId}/screens", token, body).ConfigureAwait(false);

            if (status == HttpStatusCode.Conflict)
            {
                var isRevConflict = false;
                try { isRevConflict = JObject.Parse(answer).Value<int?>("revision") is not null; }
                catch { }
                if (isRevConflict)
                {
                    LastError = "Another editor updated this room — refreshed to the latest version.";
                    Progress = null;
                    RefreshNow();
                    onDone?.Invoke(false, true, 0);
                    return;
                }
                Refuse(url, token, status, answer, "Could not save devices");
                onDone?.Invoke(false, false, 0);
                return;
            }

            if (status != HttpStatusCode.OK)
            {
                Refuse(url, token, status, answer, "Could not save devices");
                onDone?.Invoke(false, false, 0);
                return;
            }

            var savedRevision = expectedRevision + 1;
            try
            {
                if ((JObject.Parse(answer)["room"] as JObject)?.Value<int?>("revision") is { } rev)
                    savedRevision = rev;
            }
            catch { }

            Message = $"Saved {Ui.Count(screens.Count, "device")} to \"{roomName}\".";
            LastError = null;
            Progress = null;
            RefreshNow();
            onDone?.Invoke(true, false, savedRevision);
        }
        catch (Exception ex)
        {
            Fail($"Could not save devices: {Plainly(ex)}");
            onDone?.Invoke(false, false, 0);
        }
    }

    private async Task FetchChambersAsync(string estateRoomId)
    {
        var url = Normalise(cfg.RelayUrl);
        var token = cfg.RelayToken;
        if (url.Length == 0 || token.Length == 0)
        {
            Fail("There is no server address or identity yet.");
            return;
        }

        Progress = "Checking registered FC chambers…";
        try
        {
            var (status, body) = await SendAsync(
                HttpMethod.Get, $"{url}/v1/rooms/{estateRoomId}/chambers", token, null).ConfigureAwait(false);

            if (status != HttpStatusCode.OK)
            {
                Refuse(url, token, status, body, "Could not list FC chambers");
                return;
            }

            var list = new List<ChamberSummary>();
            if (JObject.Parse(body)["chambers"] is JArray arr)
            {
                foreach (var item in arr)
                {
                    if (item is not JObject c) continue;
                    var id = c.Value<string>("id") ?? string.Empty;
                    if (id.Length == 0) continue;
                    list.Add(new ChamberSummary(
                        Id: id,
                        HouseId: c.Value<string>("house_id") ?? string.Empty,
                        RoomNumber: c.Value<int?>("room_number") ?? 0,
                        Name: c.Value<string>("name") ?? string.Empty,
                        Visibility: Parse(c.Value<string>("visibility")),
                        ScreenCount: c.Value<int?>("screen_count") ?? 0,
                        Mine: c.Value<bool?>("mine") ?? false));
                }
            }

            chambersByEstate[estateRoomId] = list;
            LastError = null;
            Progress = null;
        }
        catch (Exception ex)
        {
            Fail($"Could not list FC chambers: {Plainly(ex)}");
        }
    }

    private async Task EvictChamberAsync(string estateRoomId, string chamberRoomId)
    {
        var url = Normalise(cfg.RelayUrl);
        var token = cfg.RelayToken;
        if (url.Length == 0 || token.Length == 0)
        {
            Fail("There is no server address or identity yet.");
            return;
        }

        Progress = "Removing FC chamber room…";
        try
        {
            var (status, body) = await SendAsync(
                HttpMethod.Delete, $"{url}/v1/rooms/{estateRoomId}/chambers/{chamberRoomId}",
                token, null).ConfigureAwait(false);

            if (status != HttpStatusCode.OK)
            {
                Refuse(url, token, status, body, "Could not evict chamber room");
                return;
            }

            if (chambersByEstate.TryGetValue(estateRoomId, out var existing))
            {
                var updated = new List<ChamberSummary>(existing.Count);
                for (var i = 0; i < existing.Count; i++)
                    if (existing[i].Id != chamberRoomId) updated.Add(existing[i]);
                chambersByEstate[estateRoomId] = updated;
            }

            Message = "Chamber room evicted and permanently deleted.";
            LastError = null;
            Progress = null;
            RefreshNow();
        }
        catch (Exception ex)
        {
            Fail($"Could not evict chamber room: {Plainly(ex)}");
        }
    }

    private async Task TransferAsync(string roomId, string uid)
    {
        var url = Normalise(cfg.RelayUrl);
        var token = cfg.RelayToken;
        if (url.Length == 0 || token.Length == 0)
        {
            Fail("There is no server address or identity yet.");
            return;
        }

        Progress = "Transferring room…";

        try
        {
            var (status, body) = await SendAsync(
                HttpMethod.Post, $"{url}/v1/rooms/{roomId}/transfer", token,
                new JObject { ["uid"] = uid }).ConfigureAwait(false);

            if (status != HttpStatusCode.OK)
            {
                Refuse(url, token, status, body, "Could not hand the room over");
                return;
            }

            ForgetIdFor(roomId);

            Message = $"The room now belongs to {uid}. You can still see it if they let you.";
            LastError = null;
            Progress = null;
            RefreshNow();
        }
        catch (Exception ex)
        {
            Fail($"Could not hand the room over: {Plainly(ex)}");
        }
    }

    private async Task DeleteAsync(string roomId)
    {
        var url = Normalise(cfg.RelayUrl);
        var token = cfg.RelayToken;
        if (url.Length == 0 || token.Length == 0)
        {
            Fail("There is no server address or identity yet.");
            return;
        }

        Progress = "Deleting the room…";

        try
        {
            var (status, body) = await SendAsync(
                HttpMethod.Delete, $"{url}/v1/rooms/{roomId}", token, null).ConfigureAwait(false);

            if (status != HttpStatusCode.OK)
            {
                Refuse(url, token, status, body, "Could not delete the room");
                return;
            }

            ForgetIdFor(roomId);
            Message = "Shared room deleted. Local devices are untouched.";
            LastError = null;
            Progress = null;
            RefreshNow();
        }
        catch (Exception ex)
        {
            Fail($"Could not delete the room: {Plainly(ex)}");
        }
    }

    private static List<ServerRoom> Materialise(JArray array)
    {
        var out_ = new List<ServerRoom>(array.Count);

        foreach (var token in array)
        {
            if (token is not JObject room) continue;

            var id = room.Value<string>("id");
            if (string.IsNullOrEmpty(id)) continue;

            var screens = new List<ManifestScreen>();
            var placements = new List<ScreenPlacement>();
            var unplaceable = 0;

            if (room["screens"] is JArray list)
            {
                foreach (var entry in list)
                {
                    if (entry is not JObject payload) { unplaceable++; continue; }

                    ManifestScreen? screen;
                    try
                    {
                        screen = payload.ToObject<ManifestScreen>();
                    }
                    catch
                    {

                        unplaceable++;
                        continue;
                    }

                    if (screen is null) { unplaceable++; continue; }

                    screens.Add(screen);

                    var placement = screen.ToPlacement();
                    if (placement is null) { unplaceable++; continue; }
                    placements.Add(placement);
                }
            }

            var grants = new List<string>();
            if (room["grants"] is JArray roster)
                foreach (var who in roster)
                {
                    var uid = who.Value<string>();
                    if (!string.IsNullOrEmpty(uid)) grants.Add(uid);
                }

            var editors = new List<string>();
            if (room["editors"] is JArray editorRoster)
                foreach (var who in editorRoster)
                {
                    var uid = who.Value<string>();
                    if (!string.IsNullOrEmpty(uid)) editors.Add(uid);
                }

            out_.Add(new ServerRoom
            {
                Id = id,
                HouseId = room.Value<string>("house_id") ?? string.Empty,
                Name = room.Value<string>("name") ?? string.Empty,
                Visibility = Parse(room.Value<string>("visibility")),
                UpdatedUtc = room.Value<string>("updated_utc") ?? string.Empty,
                Mine = room.Value<bool?>("mine") ?? false,
                CanEdit = room.Value<bool?>("can_edit") ?? false,
                IsLandlord = room.Value<bool?>("is_landlord") ?? false,
                Revision = room.Value<int?>("revision") ?? 1,
                Grants = grants,
                Editors = editors,
                Screens = screens,
                Placements = placements,
                Unplaceable = unplaceable,
            });
        }

        return out_;
    }

    private void Adopt(List<ServerRoom> fetched)
    {
        foreach (var room in fetched)
        {
            if (!room.Mine || room.HouseId.Length == 0) continue;
            idChanges.Enqueue(new IdChange(IdAction.Adopt, room.HouseId, room.Id));
        }
    }

    private void Reflatten()
    {
        var all = new List<ScreenPlacement>();
        var held = rooms;
        var suppressed = suppressedRoomId;

        var bestTier = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var room in held)
        {
            if (cfg.IsPaused(room.Id)) continue;
            var tier = TierOf(room);
            if (!bestTier.TryGetValue(room.HouseId, out var cur) || tier > cur)
                bestTier[room.HouseId] = tier;
        }

        foreach (var room in held)
        {

            if (cfg.IsPaused(room.Id)) continue;
            if (suppressed is not null && room.Id == suppressed) continue;
            if (TierOf(room) < bestTier[room.HouseId]) continue;
            all.AddRange(room.Placements);
        }

        Screens = all;
    }

    internal static int TierOf(ServerRoom room)
        => (room.Mine || room.CanEdit) ? 3
         : room.Visibility == RoomVisibility.Whitelist ? 2
         : 1;

    private void WriteCache(JArray roomArray)
    {
        try
        {
            var dir = cacheFile.Directory;
            if (dir is { Exists: false }) dir.Create();

            var document = new JObject
            {
                ["version"] = 1,
                ["savedUtc"] = DateTimeOffset.UtcNow.ToString("o"),
                ["rooms"] = roomArray,
            };

            var temporary = cacheFile.FullName + ".tmp";
            File.WriteAllText(temporary, document.ToString(Formatting.None), new UTF8Encoding(false));
            File.Move(temporary, cacheFile.FullName, overwrite: true);
        }
        catch (Exception ex)
        {

            Plugin.Log.Warning($"[rooms] could not save the room cache: {ex.Message}");
        }
    }

    private void LoadCache()
    {
        try
        {
            if (!cacheFile.Exists) return;

            var document = JObject.Parse(File.ReadAllText(cacheFile.FullName));
            if (document["rooms"] is not JArray array) return;

            rooms = Materialise(array);
            FromCache = true;

            var saved = document.Value<string>("savedUtc");
            if (DateTimeOffset.TryParse(saved, out var when)) CachedAt = when;

            Reflatten();
            Plugin.Log.Debug($"[rooms] {rooms.Count} loaded from the cache");
        }
        catch (Exception ex)
        {

            Plugin.Log.Warning($"[rooms] could not read the room cache: {ex.Message}");
        }
    }

    public DateTimeOffset? CachedAt { get; private set; }

    private static async Task<(HttpStatusCode Status, string Body)> SendAsync(
        HttpMethod method, string url, string token, JObject? body)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var request = new HttpRequestMessage(method, url);

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        if (body is not null)
            request.Content = new StringContent(
                body.ToString(Formatting.None), Encoding.UTF8, "application/json");

        using var response = await Http.SendAsync(request, timeout.Token).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
        return (response.StatusCode, text);
    }

    private void Refuse(string url, string token, HttpStatusCode status, string body, string what)
    {
        Progress = null;

        switch (status)
        {
            case HttpStatusCode.Unauthorized:

                refused = true;
                refusedFor = Key(url, token);
                LastError = "The server would not accept your identity. Nothing has been "
                            + "changed — your saved identity is still here.";
                Plugin.Log.Warning(
                    "[rooms] refused with 401; stopping. ⚠ No identity will be minted to work "
                    + "around this — see RelayIdentity.");
                return;

            case HttpStatusCode.Forbidden:
                LastError = $"{what}: {ServerSaid(body) ?? "you do not have permission for that on this server."}";
                return;

            case HttpStatusCode.NotFound:
                LastError = $"{what}. {NoSuchRoom}";
                return;

            case HttpStatusCode.Conflict:
                LastError = $"{what}: {ServerSaid(body) ?? "the server is at a limit."}";
                return;

            case HttpStatusCode.TooManyRequests:
                LastError = $"{what} — the server asked us to slow down. It will try again.";
                return;

            case HttpStatusCode.ServiceUnavailable:
                LastError = $"{what} — the server is full or busy right now.";
                return;

            default:
                LastError = $"{what} — the server answered {(int)status}.";
                return;
        }
    }

    private static string? ServerSaid(string body)
    {
        try
        {
            var message = JObject.Parse(body).Value<string>("error");
            return string.IsNullOrWhiteSpace(message) ? null : message;
        }
        catch
        {
            return null;
        }
    }

    private void Start(Func<Task> work)
    {
        if (Interlocked.CompareExchange(ref gate, 1, 0) != 0)
        {

            return;
        }

        _ = Task.Run(work).ContinueWith(_ => Volatile.Write(ref gate, 0), TaskScheduler.Default);
    }

    private void Apply(IdChange change)
    {
        switch (change.Action)
        {
            case IdAction.Store:
                if (cfg.MyServerRooms.TryGetValue(change.HouseId, out var held)
                    && held == change.RoomId) return;
                cfg.MyServerRooms[change.HouseId] = change.RoomId;
                break;

            case IdAction.Adopt:

                if (cfg.MyServerRooms.ContainsKey(change.HouseId)) return;
                cfg.MyServerRooms[change.HouseId] = change.RoomId;
                Plugin.Log.Information(
                    "[rooms] adopting a room the server says is ours that we had no id for");
                break;

            case IdAction.ForgetHouse:
                if (!cfg.MyServerRooms.Remove(change.HouseId)) return;
                break;

            case IdAction.ForgetRoom:
                var house = string.Empty;
                foreach (var (key, value) in cfg.MyServerRooms)
                    if (value == change.RoomId) { house = key; break; }
                if (house.Length == 0 || !cfg.MyServerRooms.Remove(house)) return;
                break;

            default:
                return;
        }

        cfg.Save();
    }

    private void ForgetIdFor(string roomId)
        => idChanges.Enqueue(new IdChange(IdAction.ForgetRoom, RoomId: roomId));

    private void Fail(string message)
    {
        LastError = message;
        Progress = null;
    }

    private static string Key(string url, string token)
        => url + "\u0000" + token.GetHashCode().ToString("x8");

    private static string Normalise(string? url) => (url ?? string.Empty).Trim().TrimEnd('/');

    private static string CleanName(string? name)
    {
        var text = (name ?? string.Empty).Trim();
        var sb = new StringBuilder(Math.Min(text.Length, MaxNameChars));
        foreach (var c in text)
        {
            if (char.IsControl(c)) continue;
            if (sb.Length == MaxNameChars) break;
            sb.Append(c);
        }

        return sb.ToString().Trim();
    }

    private static string CleanUid(string? uid)
    {
        var sb = new StringBuilder(8);
        foreach (var c in (uid ?? string.Empty).Trim())
        {
            if (char.IsWhiteSpace(c)) continue;
            var upper = char.ToUpperInvariant(c);
            if ("0123456789ABCDEFGHJKMNPQRSTVWXYZ".IndexOf(upper) < 0) return string.Empty;
            if (sb.Length == 8) return string.Empty;
            sb.Append(upper);
        }

        return sb.Length == 8 ? sb.ToString() : string.Empty;
    }

    private static bool HouseLooksRight(string? houseId)
        => ulong.TryParse(houseId, out var id) && id != 0;

    private static string Format(RoomVisibility v) => v switch
    {
        RoomVisibility.Public => "public",
        RoomVisibility.Whitelist => "whitelist",
        _ => "private",
    };

    private static RoomVisibility Parse(string? v) => v switch
    {
        "public" => RoomVisibility.Public,
        "whitelist" => RoomVisibility.Whitelist,
        _ => RoomVisibility.Private,
    };

    private static string Plainly(Exception ex) => ex switch
    {
        TaskCanceledException => "it did not answer in time.",
        HttpRequestException { InnerException: System.Net.Sockets.SocketException s }
            => s.SocketErrorCode switch
            {
                System.Net.Sockets.SocketError.ConnectionRefused
                    => "nothing is listening at that address.",
                System.Net.Sockets.SocketError.HostNotFound
                    => "that address does not resolve.",
                System.Net.Sockets.SocketError.TimedOut
                    => "it did not answer — the port may not be open.",
                _ => $"{s.SocketErrorCode}.",
            },
        JsonException => "it answered with something that is not a room list.",
        IOException => "the connection dropped.",
        _ => $"{ex.GetType().Name}.",
    };
}
