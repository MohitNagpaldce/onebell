using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OneBell;

/// <summary>Returns a valid access token, and refreshes and saves it when it is about to expire.</summary>
public sealed class OAuthToken(CredentialStore store, string name, HttpClient? http = null, TimeProvider? clock = null)
{
    private const int ExpiryMarginSeconds = 120;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HttpClient _http = http ?? ApiClient.SharedHttp;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<string> GetAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var account = store.Accounts()[name] as JsonObject ?? throw new OneBellException($"not signed in to {name}");
            if ((long)account["expires_at"]! - ExpiryMarginSeconds <= _clock.GetUtcNow().ToUnixTimeSeconds())
                await RefreshAsync(account, cancellationToken).ConfigureAwait(false);
            return (string)account["access_token"]!;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task RefreshAsync(JsonObject account, CancellationToken ct)
    {
        var form = new Dictionary<string, string>
        {
            ["client_id"] = (string)account["client_id"]!,
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = (string)account["refresh_token"]!,
        };
        if ((string?)account["client_secret"] is { Length: > 0 } secret) form["client_secret"] = secret;
        try
        {
            using var response = await SignIn.PostFormAsync(_http, (string)account["token_url"]!, form, ct).ConfigureAwait(false);
            SignIn.CopyTokens(await ApiClient.ReadJsonAsync(response, ct).ConfigureAwait(false), account, _clock);
        }
        catch (OneBellException error) when (error.Status is 400 or 401)
        {
            throw new OneBellException($"the {name} sign-in has expired, run: onebell login {name}", error.Status, error);
        }
        store.Save(name, account);
    }
}

/// <summary>Signs in and returns an account to pass to <see cref="CredentialStore.Save"/>.</summary>
public static class SignIn
{
    private const string GoogleAuthUrl = "https://accounts.google.com/o/oauth2/v2/auth";
    private const string GoogleTokenUrl = "https://oauth2.googleapis.com/token";
    private const string GmailScope = "https://www.googleapis.com/auth/gmail.readonly";

    private static readonly Dictionary<string, string> MicrosoftScopes = new()
    {
        ["outlook"] = "Mail.Read",
        ["teams"] = "Chat.Read",
        ["sharepoint"] = "Files.Read.All",
    };

    /// <summary>Signs in with a code typed at microsoft.com. Works over SSH and needs no local server.</summary>
    /// <param name="services">Any of <c>outlook</c>, <c>teams</c> and <c>sharepoint</c>.</param>
    /// <param name="show">Shows the address and code to the user.</param>
    public static async Task<JsonObject> MicrosoftAsync(
        string clientId, IReadOnlyCollection<string> services, Action<string> show, string tenant = "common",
        HttpClient? http = null, TimeProvider? clock = null, Func<TimeSpan, CancellationToken, Task>? delay = null,
        CancellationToken cancellationToken = default)
    {
        if (services.Count == 0 || services.Any(s => !MicrosoftScopes.ContainsKey(s)))
            throw new ArgumentException($"choose from {string.Join(", ", MicrosoftScopes.Keys)}", nameof(services));
        http ??= ApiClient.SharedHttp;
        clock ??= TimeProvider.System;
        delay ??= Task.Delay;
        var url = $"https://login.microsoftonline.com/{Uri.EscapeDataString(tenant)}/oauth2/v2.0";
        var scope = string.Join(" ", new[] { "offline_access", "User.Read" }.Concat(services.Select(s => MicrosoftScopes[s])));
        JsonElement started;
        using (var response = await PostFormAsync(
            http, $"{url}/devicecode", new() { ["client_id"] = clientId, ["scope"] = scope }, cancellationToken).ConfigureAwait(false))
            started = await ApiClient.ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        show($"Open {started.Need("verification_uri")} and enter the code {started.Need("user_code")}");

        var interval = started.Find("interval")?.GetInt32() ?? 5;
        var deadline = clock.GetUtcNow().AddSeconds(started.Find("expires_in")?.GetInt32() ?? 900);
        var form = new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
            ["device_code"] = started.Need("device_code"),
        };
        while (clock.GetUtcNow() < deadline)
        {
            await delay(TimeSpan.FromSeconds(interval), cancellationToken).ConfigureAwait(false);
            using var response = await PostFormAsync(http, $"{url}/token", form, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.BadRequest)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                using var problem = JsonDocument.Parse(body);
                var code = problem.RootElement.Str("error");
                if (code == "slow_down") interval += 5;
                if (code is "slow_down" or "authorization_pending") continue;
            }
            var account = new JsonObject
            {
                ["client_id"] = clientId,
                ["token_url"] = $"{url}/token",
                ["services"] = new JsonArray(services.Select(s => (JsonNode)s).ToArray()),
            };
            CopyTokens(await ApiClient.ReadJsonAsync(response, cancellationToken).ConfigureAwait(false), account, clock);
            return account;
        }
        throw new OneBellException("the sign-in code expired before it was used");
    }

    /// <summary>Signs in through the browser, with the reply sent to a one-time port on this computer.</summary>
    /// <param name="openUrl">Opens the address in the user's browser.</param>
    public static async Task<JsonObject> GoogleAsync(
        string clientId, string clientSecret, Action<string> openUrl, HttpClient? http = null,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        var state = Random(24);
        var verifier = Random(64);
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var redirect = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        openUrl(GoogleAuthUrl + "?" + string.Join("&", new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["redirect_uri"] = redirect,
            ["response_type"] = "code",
            ["scope"] = GmailScope,
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
            ["state"] = state,
            ["access_type"] = "offline",
            ["prompt"] = "consent",
        }.Select(p => $"{p.Key}={Uri.EscapeDataString(p.Value)}")));

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout ?? TimeSpan.FromMinutes(5));
        Dictionary<string, string> answer;
        try
        {
            do answer = await ReadReplyAsync(listener, state, limit.Token).ConfigureAwait(false);
            while (answer.Count == 0);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new OneBellException("no reply from the browser sign-in");
        }
        if (!answer.TryGetValue("code", out var code))
            throw new OneBellException($"Google sign-in failed: {answer.GetValueOrDefault("error", "no code returned")}");

        var form = new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["code"] = code,
            ["code_verifier"] = verifier,
            ["grant_type"] = "authorization_code",
            ["redirect_uri"] = redirect,
        };
        if (clientSecret.Length > 0) form["client_secret"] = clientSecret;
        using var response = await PostFormAsync(http ?? ApiClient.SharedHttp, GoogleTokenUrl, form, cancellationToken).ConfigureAwait(false);
        var account = new JsonObject
        {
            ["client_id"] = clientId,
            ["client_secret"] = clientSecret,
            ["token_url"] = GoogleTokenUrl,
        };
        CopyTokens(await ApiClient.ReadJsonAsync(response, cancellationToken).ConfigureAwait(false), account, TimeProvider.System);
        return account;
    }

    /// <summary>Reads one browser request. Returns nothing when it is not the reply we asked for.</summary>
    private static async Task<Dictionary<string, string>> ReadReplyAsync(TcpListener listener, string state, CancellationToken ct)
    {
        using var client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
        // Browsers can open a spare connection and send nothing, so do not wait on one for long.
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(ct);
        patience.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var reader = new StreamReader(client.GetStream(), Encoding.ASCII);
            var line = await reader.ReadLineAsync(patience.Token).ConfigureAwait(false) ?? "";
            while (await reader.ReadLineAsync(patience.Token).ConfigureAwait(false) is { Length: > 0 }) { }
            var target = line.Split(' ').ElementAtOrDefault(1) ?? "";
            var query = target[(target.IndexOf('?') + 1)..].Split('&')
                .Select(pair => pair.Split('=', 2))
                .Where(pair => pair.Length == 2)
                .GroupBy(pair => pair[0])
                .ToDictionary(group => group.Key, group => WebUtility.UrlDecode(group.Last()[1]));
            var valid = CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(query.GetValueOrDefault("state", "")), Encoding.UTF8.GetBytes(state));
            var text = valid ? "You can close this tab and go back to onebell." : "Not expected.";
            var reply = $"HTTP/1.1 {(valid ? "200 OK" : "400 Bad Request")}\r\nContent-Type: text/plain\r\n"
                + $"Content-Length: {text.Length}\r\nConnection: close\r\n\r\n{text}";
            await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(reply), patience.Token).ConfigureAwait(false);
            return valid ? query : [];
        }
        catch (Exception error) when (
            error is IOException || (error is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return [];
        }
    }

    internal static async Task<HttpResponseMessage> PostFormAsync(
        HttpClient http, string url, Dictionary<string, string> form, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent(form) };
        return await ApiClient.SendAsync(http, request, ct).ConfigureAwait(false);
    }

    internal static void CopyTokens(JsonElement reply, JsonObject account, TimeProvider clock)
    {
        account["access_token"] = reply.Need("access_token");
        account["expires_at"] = clock.GetUtcNow().ToUnixTimeSeconds() + (reply.Find("expires_in")?.GetInt64() ?? 3600);
        // Microsoft sends a new refresh token each time. Google usually sends none.
        if (reply.Str("refresh_token") is { Length: > 0 } refresh) account["refresh_token"] = refresh;
    }

    private static string Random(int bytes) => Base64Url(RandomNumberGenerator.GetBytes(bytes));

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
