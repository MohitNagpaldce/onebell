using System.Net;
using System.Text.Json.Nodes;

namespace OneBell.Tests;

public class SourceTests
{
    private const string Token = "secret-token";

    private static JsonNode Load(string name) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "testdata", $"{name}.json")))!;

    private static FetchOptions Options(int limit = 25, bool unreadOnly = true) =>
        new() { Since = Text.ParseTime("2026-12-29T12:00:00Z"), Limit = limit, UnreadOnly = unreadOnly };

    private static INotificationSource Source(string name, HttpClient http, string[]? channels = null) => name switch
    {
        "gmail" => new GmailSource(Token, http),
        "outlook" => new OutlookSource(Token, http),
        "teams" => new TeamsSource(Token, http),
        "sharepoint" => new SharePointSource(Token, null, http),
        "slack" => new SlackSource(Token, channels, http: http),
        _ => throw new ArgumentException(name),
    };

    [Theory]
    [InlineData("gmail")]
    [InlineData("outlook")]
    [InlineData("teams")]
    [InlineData("sharepoint")]
    [InlineData("slack")]
    public async Task Shared_test_data_gives_the_same_result_as_python(string name)
    {
        var data = Load(name);
        var channels = data["slack_channels"]?.AsArray().Select(c => (string)c!).ToArray();
        var source = Source(name, FakeHttp.FromRoutes(data).Client, channels);
        var result = await new Inbox(source).FetchAsync(Options());
        Assert.True(
            JsonNode.DeepEquals(data["expected"], JsonNode.Parse(result.ToJson())),
            $"expected {data["expected"]!.ToJsonString()}\nactual {result.ToJson()}");
    }

    [Fact]
    public async Task One_failing_source_does_not_hide_the_others()
    {
        var refuse = new FakeHttp((_, _) => FakeHttp.Reply("""{"error":{"message":"Token expired"}}""", 401));
        var result = await new Inbox(
            Source("teams", refuse.Client), Source("outlook", FakeHttp.FromRoutes(Load("outlook")).Client)).FetchAsync(Options());
        Assert.Equal("HTTP 401 (sign in again): Token expired", result.Errors["teams"]);
        Assert.Equal(["outlook", "outlook"], result.Notifications.Select(n => n.Source));
    }

    [Fact]
    public async Task Changed_reply_format_is_reported_as_an_error()
    {
        var odd = new FakeHttp((_, _) => FakeHttp.Reply("""{"unexpected":1}"""));
        var result = await new Inbox(Source("teams", odd.Client)).FetchAsync(Options());
        Assert.StartsWith("unexpected reply from teams", result.Errors["teams"]);
    }

    [Fact]
    public async Task Teams_read_messages_and_limit()
    {
        var fake = FakeHttp.FromRoutes(Load("teams"));
        var all = await Source("teams", fake.Client).FetchAsync(Options(unreadOnly: false));
        Assert.Equal(("read already", false), (all.Notifications[1].Preview, all.Notifications[1].IsUnread));
        fake.Calls.Clear();
        Assert.Single((await Source("teams", fake.Client).FetchAsync(Options(limit: 1))).Notifications);
        Assert.Equal(2, fake.Calls.Count);
    }

    [Fact]
    public async Task Graph_link_to_another_host_is_not_followed()
    {
        var data = Load("teams");
        data["routes"]![1]!["json"]!["@odata.nextLink"] = "https://graph.microsoft.com.evil.example/x";
        var error = await Assert.ThrowsAsync<OneBellException>(
            () => Source("teams", FakeHttp.FromRoutes(data).Client).FetchAsync(Options()));
        Assert.Contains("another host", error.Message);
    }

    [Fact]
    public async Task Sharepoint_sites_limit_the_search()
    {
        var data = Load("sharepoint");
        data["routes"]![1]!["body_contains"] = "AND (path:\"https://a.example/x\" OR path:\"https://b\")";
        var source = new SharePointSource(Token, ["https://a.example/x", "https://b"], FakeHttp.FromRoutes(data).Client);
        Assert.Single((await source.FetchAsync(Options())).Notifications);
        Assert.Throws<ArgumentException>(() => new SharePointSource(Token, ["x\" OR path:\"y"]));
    }

    [Fact]
    public async Task Slack_reports_skipped_conversations_and_errors()
    {
        var one = new SlackSource(Token, maxConversations: 1, http: FakeHttp.FromRoutes(Load("slack")).Client);
        Assert.Contains("only the first 1 direct", (await one.FetchAsync(Options())).Warnings[0]);
        var refuse = new FakeHttp((_, _) => FakeHttp.Reply("""{"ok":false,"error":"missing_scope","needed":"im:read"}"""));
        var error = await Assert.ThrowsAsync<OneBellException>(() => new SlackSource(Token, http: refuse.Client).CheckAsync());
        Assert.Equal("Slack auth.test failed: missing_scope (needs im:read)", error.Message);
    }

    [Fact]
    public async Task Rate_limit_waits_once_and_long_waits_are_errors()
    {
        static HttpResponseMessage Busy(int seconds)
        {
            var reply = FakeHttp.Reply("{}", 429);
            reply.Headers.Add("Retry-After", seconds.ToString());
            return reply;
        }
        var waits = new List<TimeSpan>();
        Task Delay(TimeSpan wait, CancellationToken _) { waits.Add(wait); return Task.CompletedTask; }

        var api = new ApiClient(ApiClient.Fixed(Token), FakeHttp.InOrder(Busy(3), FakeHttp.Reply("{}")).Client, Delay);
        await api.GetAsync("https://example.com", default);
        Assert.Equal([TimeSpan.FromSeconds(3)], waits);

        var slow = new ApiClient(ApiClient.Fixed(Token), FakeHttp.InOrder(Busy(600)).Client, Delay);
        var error = await Assert.ThrowsAsync<OneBellException>(() => slow.GetAsync("https://example.com", default));
        Assert.Contains("600 seconds", error.Message);
    }

    [Fact]
    public async Task Redirects_are_not_followed()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var served = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var reader = new StreamReader(client.GetStream());
            while (await reader.ReadLineAsync() is { Length: > 0 }) { }
            await client.GetStream().WriteAsync(
                "HTTP/1.1 302 Found\r\nLocation: /stolen\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray());
        });
        var error = await Assert.ThrowsAsync<OneBellException>(
            () => new ApiClient(ApiClient.Fixed(Token)).GetAsync($"http://127.0.0.1:{port}/a", default));
        await served;
        Assert.Equal(302, error.Status);
    }

    [Fact]
    public void Options_and_text_rules()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new FetchOptions { Limit = 0 });
        Assert.Equal("a]0;x b", Text.Clean("a\u001b]0;x\u0007\n b"));
        Assert.Throws<ArgumentException>(() => new Inbox(new GmailSource(Token), new GmailSource(Token)));
    }
}
