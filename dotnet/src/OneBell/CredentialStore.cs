using System.Text.Json;
using System.Text.Json.Nodes;

namespace OneBell;

/// <summary>
/// Keeps tokens in one JSON file that only your user account can read. The Python and .NET versions
/// of onebell share the file, so you sign in once for both.
/// </summary>
public sealed class CredentialStore(string? path = null)
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    private readonly object _lock = new();

    public string FilePath { get; } = path ?? DefaultPath();

    private static string DefaultPath()
    {
        if (Environment.GetEnvironmentVariable("ONEBELL_CREDENTIALS") is { Length: > 0 } chosen) return chosen;
        var folder = OperatingSystem.IsWindows()
            ? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
            : Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } xdg
                ? xdg
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        return Path.Combine(folder, "onebell", "credentials.json");
    }

    public JsonObject Accounts()
    {
        if (!File.Exists(FilePath)) return [];
        JsonNode? data;
        try
        {
            data = JsonNode.Parse(File.ReadAllText(FilePath));
        }
        catch (JsonException error)
        {
            throw new OneBellException($"{FilePath} is not valid JSON", null, error);
        }
        if ((data as JsonObject)?["accounts"] is not JsonObject accounts)
            throw new OneBellException($"{FilePath} is not an onebell credentials file");
        return (JsonObject)accounts.DeepClone();
    }

    public void Save(string name, JsonObject account)
    {
        lock (_lock)
        {
            var accounts = Accounts();
            accounts[name] = account.DeepClone();
            Write(accounts);
        }
    }

    public bool Remove(string name)
    {
        lock (_lock)
        {
            var accounts = Accounts();
            if (!accounts.Remove(name)) return false;
            Write(accounts);
            return true;
        }
    }

    private void Write(JsonObject accounts)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(FilePath))!;
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(folder);
        else
            Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var temporary = Path.Combine(folder, $".credentials-{Guid.NewGuid():N}");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var file = new StreamWriter(temporary, options))
                file.Write(new JsonObject { ["version"] = 1, ["accounts"] = accounts }.ToJsonString(Indented));
            File.Move(temporary, FilePath, overwrite: true);
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }

    /// <summary>Builds a source for every account that is signed in.</summary>
    public IReadOnlyList<INotificationSource> Sources(HttpClient? http = null)
    {
        var accounts = Accounts();
        var sources = new List<INotificationSource>();
        if (accounts["slack"] is { } slack)
            sources.Add(new SlackSource((string)slack["access_token"]!, Strings(slack["channels"]), http: http));
        if (accounts["google"] is not null)
            sources.Add(new GmailSource(new OAuthToken(this, "google", http).GetAsync, http));
        if (accounts["microsoft"] is { } microsoft)
        {
            var token = new OAuthToken(this, "microsoft", http);
            var services = Strings(microsoft["services"]);
            if (services.Contains("outlook")) sources.Add(new OutlookSource(token.GetAsync, http));
            if (services.Contains("teams")) sources.Add(new TeamsSource(token.GetAsync, http));
            if (services.Contains("sharepoint"))
                sources.Add(new SharePointSource(token.GetAsync, Strings(microsoft["sites"]), http));
        }
        return sources;
    }

    private static string[] Strings(JsonNode? list) =>
        (list as JsonArray)?.Select(item => (string)item!).ToArray() ?? [];
}
