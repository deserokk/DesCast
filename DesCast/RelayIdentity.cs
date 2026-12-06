using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace DesCast;

public sealed class RelayIdentity
{
    public enum Step
    {
        Idle,

        Registering,

        Checking,
    }

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(20),
    };

    private static readonly TimeSpan MintRetryAfter = TimeSpan.FromSeconds(60);

    private readonly Configuration cfg;
    private readonly object gate = new();

    private Outcome? pending;

    private DateTime lastMintAttemptUtc = DateTime.MinValue;

    public RelayIdentity(Configuration cfg) => this.cfg = cfg;

    public bool Have => cfg.RelayToken.Length > 0;

    public string Uid => cfg.RelayUid;

    public string Token => cfg.RelayToken;

    public Step Work { get; private set; } = Step.Idle;

    public bool Busy => Work != Step.Idle;

    public string? Message { get; private set; }

    public bool MessageIsError { get; private set; }

    public string? FreshToken { get; private set; }

    public void MintIfMissing(string relayUrl)
    {
        if (Have) return;
        if (Busy) return;

        var url = Normalise(relayUrl);
        if (url.Length == 0) return;

        if (DateTime.UtcNow - lastMintAttemptUtc < MintRetryAfter) return;

        Begin(url);
    }

    public void RetryNow(string relayUrl)
    {
        lastMintAttemptUtc = DateTime.MinValue;
        MintIfMissing(relayUrl);
    }

    public void StartOverDeliberately(string relayUrl)
    {
        if (Busy) return;

        var url = Normalise(relayUrl);
        if (url.Length == 0)
        {
            Say("Type the relay address first.", true);
            return;
        }

        Plugin.Log.Warning(
            "[relay] the user asked for a new identity over a rejected one — the old uid, "
            + "its rooms and every permission granted to it are being left behind");

        cfg.RelayToken = string.Empty;
        cfg.RelayUid = string.Empty;
        cfg.RelaySecretAcknowledged = false;
        cfg.Save();

        Begin(url);
    }

    private void Begin(string url)
    {
        lastMintAttemptUtc = DateTime.UtcNow;
        Work = Step.Registering;
        Say("Asking the relay for an identity…", false);
        _ = Task.Run(() => RegisterAsync(url));
    }

    public void Restore(string relayUrl, string token)
    {
        if (Busy) return;

        var url = Normalise(relayUrl);
        if (url.Length == 0)
        {
            Say("Type the relay address first — an identity belongs to one server.", true);
            return;
        }

        var candidate = Strip(token);
        if (candidate.Length == 0)
        {
            Say("Paste the line you saved when the identity was made.", true);
            return;
        }

        Work = Step.Checking;
        Say("Checking that identity with the relay…", false);
        _ = Task.Run(() => CheckAsync(url, candidate));
    }

    public void Acknowledge()
    {
        FreshToken = null;
        if (cfg.RelaySecretAcknowledged) return;
        cfg.RelaySecretAcknowledged = true;
        cfg.Save();
    }

    public void Pump()
    {
        Outcome? done;
        lock (gate)
        {
            done = pending;
            pending = null;
        }

        if (done is null) return;

        Work = Step.Idle;
        Message = done.Message;
        MessageIsError = done.IsError;

        if (done.Token is null) return;

        cfg.RelayToken = done.Token;
        cfg.RelayUid = done.Uid ?? string.Empty;
        if (done.ShowOnce)
        {

            FreshToken = done.Token;
            cfg.RelaySecretAcknowledged = false;
        }

        cfg.Save();
    }

    private async Task RegisterAsync(string url)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

            using var content = new StringContent("{}", Encoding.UTF8, "application/json");
            using var resp = await Http.PostAsync($"{url}/v1/users", content, timeout.Token)
                                       .ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
            {
                var (words, bad) = DescribeRegisterRefusal(resp.StatusCode);
                Finish(new Outcome(null, null, false, words, bad));
                return;
            }

            var obj = JObject.Parse(body);
            var token = obj.Value<string>("token");
            var uid = obj.Value<string>("uid");
            if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(uid))
            {

                Finish(new Outcome(null, null, false,
                    "That address answered, but not with an identity — is it a DesCast relay?", true));
                return;
            }

            Plugin.Log.Information($"[relay] identity minted, uid {uid}");
            Finish(new Outcome(token, uid, true,
                "Identity created. Save the line below — it is the only copy.", false));
        }
        catch (Exception ex)
        {
            Finish(new Outcome(null, null, false, $"Could not reach the relay: {Plainly(ex)}", true));
        }
    }

    private async Task CheckAsync(string url, string token)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{url}/v1/me");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var resp = await Http.SendAsync(req, timeout.Token).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);

            if (resp.StatusCode == HttpStatusCode.Unauthorized)
            {

                Finish(new Outcome(null, null, false,
                    "This relay does not recognise that identity. Check you pasted the whole "
                    + "line, and that it came from this same address.", true));
                return;
            }

            if (!resp.IsSuccessStatusCode)
            {
                Finish(new Outcome(null, null, false,
                    $"The relay answered {(int)resp.StatusCode} when asked about that identity.", true));
                return;
            }

            var uid = JObject.Parse(body).Value<string>("uid");
            if (string.IsNullOrWhiteSpace(uid))
            {
                Finish(new Outcome(null, null, false,
                    "That address answered, but not like a DesCast relay.", true));
                return;
            }

            Plugin.Log.Information($"[relay] identity restored from a pasted token, uid {uid}");
            Finish(new Outcome(token, uid, false, $"Identity restored. You are {uid} here.", false));
        }
        catch (Exception ex)
        {
            Finish(new Outcome(null, null, false, $"Could not reach the relay: {Plainly(ex)}", true));
        }
    }

    private static (string Words, bool IsError) DescribeRegisterRefusal(HttpStatusCode status)
        => status switch
        {
            HttpStatusCode.Forbidden =>
                ("This relay is not taking new identities. Whoever runs it has to add you.", true),
            HttpStatusCode.TooManyRequests =>
                ("The relay asked us to slow down. Trying again shortly.", true),
            HttpStatusCode.ServiceUnavailable =>
                ("This relay is full.", true),

            HttpStatusCode.NotFound =>
                ("This relay does not keep identities — it is an open one, so nothing is "
                 + "needed here.", false),
            _ => ($"The relay refused to make an identity ({(int)status}).", true),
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
                _ => $"{s.SocketErrorCode}.",
            },
        _ => $"{ex.GetType().Name}.",
    };

    private void Say(string message, bool isError)
    {
        Message = message;
        MessageIsError = isError;
    }

    private void Finish(Outcome outcome)
    {
        lock (gate) pending = outcome;
    }

    private static string Normalise(string? url) => (url ?? string.Empty).Trim().TrimEnd('/');

    private static string Strip(string? s)
    {
        if (s is null) return string.Empty;
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
            if (!char.IsWhiteSpace(c)) sb.Append(c);
        return sb.ToString();
    }

    private sealed record Outcome(string? Token, string? Uid, bool ShowOnce, string Message, bool IsError);
}
