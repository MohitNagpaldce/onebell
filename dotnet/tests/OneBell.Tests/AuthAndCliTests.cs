using System.Net;
using System.Text.Json.Nodes;

namespace OneBell.Tests;

public sealed class AuthAndCliTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("onebell").FullName;
    private readonly CredentialStore _store;

    public AuthAndCliTests()
    {
        var path = Path.Combine(_folder, "config", "credentials.json");
        Environment.SetEnvironmentVariable("ONEBELL_CREDENTIALS", path);
        _store = new CredentialStore();
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("ONEBELL_CREDENTIALS", null);
        Directory.Delete(_folder, recursive: true);
    }

    private static JsonObject Account(params string[] services) => new()
    {
        ["client_id"] = "app",
        ["token_url"] = "https://login.example/token",
        ["access_token"] = "old",
        ["refresh_token"] = "r1",
        ["expires_at"] = 1000,
        ["services"] = new JsonArray(services.Select(s => (JsonNode)s).ToArray()),
    };

    private sealed class Clock(long seconds) : TimeProvider
    {
        public long Seconds { get; set; } = seconds;

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeSeconds(Seconds);
    }

    [Fact]
    public void Store_round_trip_and_permissions()
    {
        Assert.Empty(_store.Accounts());
        _store.Save("slack", new JsonObject { ["access_token"] = "x" });
        Assert.Equal("x", (string)_store.Accounts()["slack"]!["access_token"]!);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_store.FilePath));
        Assert.True(_store.Remove("slack"));
        Assert.False(_store.Remove("slack"));
        File.WriteAllText(_store.FilePath, "{");
        Assert.Contains("not valid JSON", Assert.Throws<OneBellException>(() => _store.Accounts()).Message);
    }

    [Fact]
    public async Task Token_is_reused_until_it_is_about_to_expire()
    {
        _store.Save("microsoft", Account("teams"));
        var fake = new FakeHttp((_, _) => FakeHttp.Reply("""{"access_token":"new","refresh_token":"r2","expires_in":3600}"""));
        var clock = new Clock(800);
        var token = new OAuthToken(_store, "microsoft", fake.Client, clock);
        Assert.Equal("old", await token.GetAsync());
        clock.Seconds = 900;
        Assert.Equal("new", await token.GetAsync());
        Assert.Equal("new", await token.GetAsync());
        Assert.Contains("refresh_token=r1", Assert.Single(fake.Calls).Body);
        var saved = _store.Accounts()["microsoft"]!;
        Assert.Equal(("r2", 4500L), ((string)saved["refresh_token"]!, (long)saved["expires_at"]!));
        Assert.Equal("teams", (string)saved["services"]![0]!);
    }

    [Fact]
    public async Task Revoked_sign_in_says_what_to_run()
    {
        _store.Save("google", Account());
        var fake = new FakeHttp((_, _) => FakeHttp.Reply("""{"error":"invalid_grant"}""", 400));
        var error = await Assert.ThrowsAsync<OneBellException>(() => new OAuthToken(_store, "google", fake.Client).GetAsync());
        Assert.Contains("run: onebell login google", error.Message);
    }

    [Fact]
    public async Task Microsoft_device_login()
    {
        var fake = FakeHttp.InOrder(
            FakeHttp.Reply("""{"device_code":"d","user_code":"ABC","verification_uri":"https://microsoft.com/devicelogin","expires_in":900,"interval":5}"""),
            FakeHttp.Reply("""{"error":"authorization_pending"}""", 400),
            FakeHttp.Reply("""{"error":"slow_down"}""", 400),
            FakeHttp.Reply("""{"access_token":"a","refresh_token":"r","expires_in":60}"""));
        var waits = new List<double>();
        var shown = "";
        var account = await SignIn.MicrosoftAsync(
            "app", ["teams"], text => shown = text, "contoso.com", fake.Client, new Clock(0),
            (wait, _) => { waits.Add(wait.TotalSeconds); return Task.CompletedTask; });
        Assert.Equal("https://login.microsoftonline.com/contoso.com/oauth2/v2.0/devicecode", fake.Calls[0].Url);
        Assert.Contains("scope=offline_access+User.Read+Chat.Read", fake.Calls[0].Body);
        Assert.Equal([5, 5, 10], waits);
        Assert.Contains("ABC", shown);
        Assert.Equal("r", (string)account["refresh_token"]!);
    }

    [Fact]
    public async Task Microsoft_login_refused()
    {
        var fake = FakeHttp.InOrder(
            FakeHttp.Reply("""{"device_code":"d","user_code":"A","verification_uri":"u","expires_in":9}"""),
            FakeHttp.Reply("""{"error":"authorization_declined"}""", 400));
        var error = await Assert.ThrowsAsync<OneBellException>(() => SignIn.MicrosoftAsync(
            "app", ["teams"], _ => { }, http: fake.Client, delay: (_, _) => Task.CompletedTask));
        Assert.Contains("authorization_declined", error.Message);
    }

    [Fact]
    public async Task Google_login_ignores_a_reply_with_the_wrong_state()
    {
        var fake = new FakeHttp((_, _) => FakeHttp.Reply("""{"access_token":"a","refresh_token":"r","expires_in":60}"""));
        Task? visit = null;
        var account = await SignIn.GoogleAsync("app", "s", url =>
        {
            var query = new Uri(url).Query.TrimStart('?').Split('&').Select(p => p.Split('='))
                .ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
            visit = Task.Run(async () =>
            {
                using var browser = new HttpClient();
                var bad = await browser.GetAsync($"{query["redirect_uri"]}/?state=wrong&code=bad");
                Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
                var good = await browser.GetAsync($"{query["redirect_uri"]}/?state={query["state"]}&code=4%2Fgood");
                Assert.Equal(HttpStatusCode.OK, good.StatusCode);
            });
        }, fake.Client, TimeSpan.FromSeconds(10));
        await visit!;
        Assert.Contains("code=4%2Fgood", Assert.Single(fake.Calls).Body);
        Assert.Equal("a", (string)account["access_token"]!);
    }

    [Fact]
    public void Sources_follow_the_signed_in_accounts()
    {
        _store.Save("slack", new JsonObject { ["access_token"] = "x" });
        _store.Save("google", Account());
        _store.Save("microsoft", Account("outlook", "sharepoint"));
        Assert.Equal(["slack", "gmail", "outlook", "sharepoint"], _store.Sources().Select(s => s.Name));
    }

    [Fact]
    public async Task Command_line()
    {
        async Task<(int Code, string Out, string Err)> Run(string line)
        {
            StringWriter output = new(), errors = new();
            var code = await Cli.RunAsync(line.Split(' '), output, errors);
            return (code, output.ToString(), errors.ToString());
        }
        Assert.Contains("Budget 2027.xlsx", (await Run("demo")).Out);
        Assert.Contains("no accounts yet", (await Run("list")).Err);
        _store.Save("microsoft", Account("teams"));
        Assert.Equal("microsoft: teams", (await Run("status")).Out.Trim());
        Assert.Contains("--since takes", (await Run("list --since soon")).Err);
        Assert.Contains("at least 60", (await Run("watch --interval 5")).Err);
        Assert.Contains("unknown option", (await Run("list --nope 1")).Err);
        Assert.Equal(0, (await Run("logout microsoft")).Code);
        Assert.Empty(_store.Accounts());
    }
}
