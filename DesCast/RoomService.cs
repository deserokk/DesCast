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
}

public sealed class RoomService
{

    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(30);

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(20),
    };

    public const int MaxScreensPerRoom = 64;

    public const int MaxScreenBytes = 4096;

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

    public IReadOnlyList<ScreenPlacement> Screens { get; private set; } = Array.Empty<ScreenPlacement>();

    public IReadOnlyList<ServerRoom> Rooms => rooms;

    public DateTimeOffset? LoadedAt { get; private set; }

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

    public void Tick()
    {

        while (idChanges.TryDequeue(out var change)) Apply(change);

        var url = NormaliseTickUrl(cfg.RelayUrl);
        if (url.Length == 0) return;

        var token = cfg.RelayToken;
        if (token.Length == 0) return;

        if (refused && refusedFor == Key(url, token)) return;

        if (Busy) return;

        var since = DateTimeOffset.UtcNow - lastAttempt;
        var due = LoadedAt is null ? since > RetryInterval : since > RefreshInterval;
        if (!due) return;

        lastAttempt = DateTimeOffset.UtcNow;
        Start(() => RefreshAsync(url, token));
    }

    public void RefreshNow() => lastAttempt = DateTimeOffset.MinValue;

    public void RefreshFlattened() => Reflatten();

    public string? MyRoomIdFor(string houseId)
        => cfg.MyServerRooms.TryGetValue(houseId, out var id) && id.Length > 0 ? id : null;

    public static string? WhyUnpublishable(IReadOnlyList<ManifestScreen> screens)
    {
        if (screens.Count > MaxScreensPerRoom)
            return $"This room has {screens.Count} screens and the server takes at most "
                   + $"{MaxScreensPerRoom}. Nothing was sent.";

        foreach (var screen in screens)
        {
            var size = PayloadBytes(screen);
            if (size <= MaxScreenBytes) continue;

            var label = string.IsNullOrWhiteSpace(screen.Name) ? "A screen" : $"\"{screen.Name}\"";
            return $"{label} is {size} bytes and the server takes at most {MaxScreenBytes} per "
                   + "screen — usually too many picture links on one screen. Nothing was sent.";
        }

        return null;
    }

    public static int PayloadBytes(ManifestScreen screen)
        => Encoding.UTF8.GetByteCount(JsonConvert.SerializeObject(screen, Formatting.None));

    public void Publish(string houseId, string name, RoomVisibility visibility,
                        IReadOnlyList<ManifestScreen> screens)
    {
        var label = CleanName(name);
        if (label.Length == 0)
        {
            Fail("Give the room a name first — the server will not take an unnamed one.");
            return;
        }

        if (!HouseLooksRight(houseId))
        {

            Fail("That house could not be identified, so there is nowhere to publish to.");
            return;
        }

        if (WhyUnpublishable(screens) is { } problem)
        {
            Fail(problem);
            return;
        }

        var existing = MyRoomIdFor(houseId);
        Start(() => PublishAsync(houseId, label, visibility, screens, existing));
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
        if (WhyUnpublishable(payload) is { } problem)
        {
            Fail(problem);
            return;
        }

        Start(() => PublishAsync(room.HouseId, label, visibility ?? room.Visibility, payload, room.Id));
    }

    public void Grant(string roomId, string uid)
    {
        var who = CleanUid(uid);
        if (who.Length == 0)
        {
            Fail("That does not look like a DesCast id. It is eight characters — letters and "
                 + "digits, no I, L, O or U.");
            return;
        }

        Start(() => GrantAsync(roomId, who, add: true));
    }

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
            Fail("That does not look like a DesCast id. It is eight characters — letters and "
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

    private async Task RefreshAsync(string url, string token)
    {
        Progress = "Asking the server which rooms you can see…";
        try
        {
            var (status, body) = await SendAsync(HttpMethod.Get, $"{url}/v1/rooms", token, null)
                .ConfigureAwait(false);

            if (status != HttpStatusCode.OK)
            {
                Refuse(url, token, status, body, "Could not get your room list");
                return;
            }

            var parsed = JObject.Parse(body)["rooms"] as JArray
                         ?? throw new InvalidOperationException("the answer carried no room list");

            var materialised = Materialise(parsed);
            Adopt(materialised);
            rooms = materialised;
            LoadedAt = DateTimeOffset.UtcNow;
            FromCache = false;
            LastError = null;
            Progress = null;

            WriteCache(parsed);

            Plugin.Log.Debug($"[rooms] {materialised.Count} visible");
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

    private async Task PublishAsync(string houseId, string name, RoomVisibility visibility,
                                    IReadOnlyList<ManifestScreen> screens, string? existingId)
    {
        var url = Normalise(cfg.RelayUrl);
        var token = cfg.RelayToken;
        if (url.Length == 0 || token.Length == 0)
        {
            Fail("There is no server address or identity yet, so there is nowhere to publish.");
            return;
        }

        var replacing = existingId is { Length: > 0 };
        Progress = replacing ? "Updating your room…" : "Making your room…";

        var body = new JObject
        {
            ["house_id"] = houseId,
            ["name"] = name,
            ["visibility"] = Format(visibility),

            ["screens"] = JArray.FromObject(screens),
        };

        var target = replacing ? $"{url}/v1/rooms/{existingId}" : $"{url}/v1/rooms";
        var method = replacing ? HttpMethod.Put : HttpMethod.Post;

        try
        {
            var (status, answer) = await SendAsync(method, target, token, body).ConfigureAwait(false);

            if (status is not (HttpStatusCode.OK or HttpStatusCode.Created))
            {

                Refuse(url, token, status, answer,
                       replacing ? "Could not update your room" : "Could not make your room");
                return;
            }

            var room = JObject.Parse(answer)["room"] as JObject
                       ?? throw new InvalidOperationException("the answer carried no room");

            var id = room.Value<string>("id") ?? string.Empty;
            if (id.Length == 0) throw new InvalidOperationException("the answer named no room id");

            idChanges.Enqueue(new IdChange(IdAction.Store, houseId, id));

            Message = replacing
                ? $"\"{name}\" updated — {screens.Count} screen{(screens.Count == 1 ? "" : "s")}."
                : $"\"{name}\" published — {screens.Count} screen{(screens.Count == 1 ? "" : "s")}.";
            LastError = null;
            Progress = null;

            RefreshNow();
        }
        catch (Exception ex)
        {
            Fail($"Could not publish: {Plainly(ex)}");
            Plugin.Log.Warning($"[rooms] publish failed: {ex.GetType().Name}");
        }
    }

    private async Task GrantAsync(string roomId, string uid, bool add)
    {
        var url = Normalise(cfg.RelayUrl);
        var token = cfg.RelayToken;
        if (url.Length == 0 || token.Length == 0)
        {
            Fail("There is no server address or identity yet.");
            return;
        }

        Progress = add ? "Adding them to the whitelist…" : "Removing them from the whitelist…";

        try
        {
            var (status, body) = add
                ? await SendAsync(HttpMethod.Post, $"{url}/v1/rooms/{roomId}/grants", token,
                                  new JObject { ["uid"] = uid }).ConfigureAwait(false)

                : await SendAsync(HttpMethod.Delete, $"{url}/v1/rooms/{roomId}/grants/{uid}",
                                  token, null).ConfigureAwait(false);

            if (status != HttpStatusCode.OK)
            {
                Refuse(url, token, status, body,
                       add ? "Could not add them" : "Could not remove them");
                return;
            }

            Message = add
                ? (JObject.Parse(body).Value<bool?>("added") == true
                    ? $"{uid} can now see this room."
                    : $"{uid} could already see this room.")
                : $"{uid} can no longer see this room.";
            LastError = null;
            Progress = null;
            RefreshNow();
        }
        catch (Exception ex)
        {
            Fail($"Could not change the whitelist: {Plainly(ex)}");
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

        Progress = "Handing the room over…";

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
            Message = "The room is gone. Your own screens are untouched — only the shared copy "
                      + "was deleted.";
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

            out_.Add(new ServerRoom
            {
                Id = id,
                HouseId = room.Value<string>("house_id") ?? string.Empty,
                Name = room.Value<string>("name") ?? string.Empty,
                Visibility = Parse(room.Value<string>("visibility")),
                UpdatedUtc = room.Value<string>("updated_utc") ?? string.Empty,
                Mine = room.Value<bool?>("mine") ?? false,
                Grants = grants,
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

        foreach (var room in held)
        {

            if (cfg.IsPaused(room.Id)) continue;
            all.AddRange(room.Placements);
        }

        Screens = all;
    }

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
