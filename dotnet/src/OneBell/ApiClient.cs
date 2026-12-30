using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace OneBell;

/// <summary>Returns a valid access token each time it is called.</summary>
public delegate Task<string> TokenProvider(CancellationToken cancellationToken);

/// <summary>Sends authorised JSON requests, and waits once when a service says to slow down.</summary>
internal sealed class ApiClient(
    TokenProvider token, HttpClient? http = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    private static readonly TimeSpan MaxRetryWait = TimeSpan.FromSeconds(30);

    // Redirects are off so that a token is never sent on to a host we did not choose.
    internal static readonly HttpClient SharedHttp = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    { Timeout = TimeSpan.FromSeconds(30) };

    private readonly HttpClient _http = http ?? SharedHttp;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;

    public static TokenProvider Fixed(string token) => _ => Task.FromResult(token);

    public Task<JsonElement> GetAsync(string url, CancellationToken ct, params (string Key, string Value)[] query)
    {
        if (query.Length > 0)
            url += "?" + string.Join("&", query.Select(q => $"{Uri.EscapeDataString(q.Key)}={Uri.EscapeDataString(q.Value)}"));
        return SendAsync(HttpMethod.Get, url, null, ct);
    }

    public Task<JsonElement> PostAsync(string url, object payload, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, url, JsonSerializer.Serialize(payload), ct);

    private async Task<JsonElement> SendAsync(HttpMethod method, string url, string? body, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await token(ct).ConfigureAwait(false));
            if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            using var response = await SendAsync(_http, request, ct).ConfigureAwait(false);
            if ((int)response.StatusCode == 429 && attempt == 0)
            {
                var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(1);
                if (wait > MaxRetryWait)
                    throw new OneBellException($"rate limited, try again in {wait.TotalSeconds:F0} seconds", 429);
                await _delay(wait, ct).ConfigureAwait(false);
                continue;
            }
            return await ReadJsonAsync(response, ct).ConfigureAwait(false);
        }
    }

    internal static async Task<HttpResponseMessage> SendAsync(
        HttpClient http, HttpRequestMessage request, CancellationToken ct)
    {
        request.Headers.UserAgent.ParseAdd("onebell/0.1");
        request.Headers.Accept.ParseAdd("application/json");
        try
        {
            return await http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (Exception error) when (
            error is HttpRequestException || (error is TaskCanceledException && !ct.IsCancellationRequested))
        {
            var reason = error is TaskCanceledException ? "timed out" : error.Message;
            throw new OneBellException($"could not reach {request.RequestUri?.Host}: {reason}", null, error);
        }
    }

    internal static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        JsonElement? data = null;
        try
        {
            using var document = JsonDocument.Parse(text);
            data = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            // Reported below, together with the status.
        }
        if (!response.IsSuccessStatusCode) throw new OneBellException(Describe(status, data), status);
        if (data is not { ValueKind: JsonValueKind.Object } found)
            throw new OneBellException("the service sent a reply that is not JSON", status);
        return found;
    }

    private static string Describe(int status, JsonElement? data)
    {
        var message = $"HTTP {status}" + status switch
        {
            401 => " (sign in again)",
            403 => " (a permission is missing)",
            429 => " (rate limited)",
            _ => "",
        };
        var error = data?.Find("error");
        var detail = error?.ValueKind switch
        {
            JsonValueKind.Object => error?.Str("message") ?? error?.Str("code"),
            JsonValueKind.String => data?.Str("error_description") ?? error?.GetString(),
            _ => null,
        };
        return string.IsNullOrEmpty(detail) ? message : $"{message}: {detail}";
    }
}

internal static class JsonExtensions
{
    public static JsonElement? Find(this JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
        && value.ValueKind != JsonValueKind.Null
            ? value
            : null;

    public static string? Str(this JsonElement element, string name) =>
        element.Find(name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    public static bool True(this JsonElement element, string name) =>
        element.Find(name)?.ValueKind == JsonValueKind.True;

    public static IEnumerable<JsonElement> List(this JsonElement element, string name) =>
        element.Find(name) is { ValueKind: JsonValueKind.Array } value ? value.EnumerateArray() : [];

    /// <summary>A field the service always sends. Missing means the reply format has changed.</summary>
    public static string Need(this JsonElement element, string name) =>
        element.Str(name) ?? throw new FormatException($"missing field '{name}'");
}
