using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace OneBell.Tests;

/// <summary>Answers from a function, and keeps every request.</summary>
public sealed class FakeHttp(Func<HttpRequestMessage, string, HttpResponseMessage> answer) : HttpMessageHandler
{
    public List<(string Url, string Body)> Calls { get; } = [];

    public HttpClient Client => new(this);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        lock (Calls) Calls.Add((request.RequestUri!.AbsoluteUri, body));
        return answer(request, body);
    }

    public static HttpResponseMessage Reply(string json, int status = 200) =>
        new((HttpStatusCode)status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static FakeHttp InOrder(params HttpResponseMessage[] replies)
    {
        var queue = new Queue<HttpResponseMessage>(replies);
        return new FakeHttp((_, _) => queue.Dequeue());
    }

    /// <summary>A request that matches no route in the shared test data fails the test.</summary>
    public static FakeHttp FromRoutes(JsonNode testCase) => new((request, body) =>
    {
        Assert.Equal("Bearer secret-token", request.Headers.Authorization?.ToString());
        var uri = request.RequestUri!;
        var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2)).GroupBy(p => Uri.UnescapeDataString(p[0]))
            .ToDictionary(g => g.Key, g => Uri.UnescapeDataString(g.Last()[1]));
        var text = body.Length > 0 ? (string)JsonNode.Parse(body)!["requests"]![0]!["query"]!["queryString"]! : "";
        foreach (var route in testCase["routes"]!.AsArray())
        {
            if ((string)route!["method"]! == request.Method.Method
                && (string)route["url"]! == uri.GetLeftPart(UriPartial.Path)
                && route["query"]!.AsObject().All(q => query.GetValueOrDefault(q.Key) == (string)q.Value!)
                && text.Contains((string?)route["body_contains"] ?? ""))
                return Reply(route["json"]!.ToJsonString());
        }
        throw new InvalidOperationException($"unexpected request: {request.Method} {uri} {text}");
    });
}
