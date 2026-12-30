using System.Globalization;
using System.Text.Json;

namespace OneBell;

/// <summary>
/// Files that other people changed recently, in SharePoint and OneDrive. Needs the delegated
/// <c>Files.Read.All</c> and <c>User.Read</c> permissions. Microsoft Graph has no list of SharePoint
/// notifications and no read state, so <c>IsUnread</c> is always null. Pass <c>sites</c> (site URLs)
/// to limit results to the sites you care about.
/// </summary>
public sealed class SharePointSource : INotificationSource
{
    private const int PageSize = 100;
    private readonly ApiClient _api;
    private readonly string[] _sites;

    public SharePointSource(TokenProvider token, IEnumerable<string>? sites = null, HttpClient? http = null)
    {
        _sites = sites?.ToArray() ?? [];
        if (_sites.Any(s => s.Contains('"')))
            throw new ArgumentException("a site URL cannot contain a double quote", nameof(sites));
        _api = new ApiClient(token, http);
    }

    public SharePointSource(string token, IEnumerable<string>? sites = null, HttpClient? http = null)
        : this(ApiClient.Fixed(token), sites, http) { }

    public string Name => "sharepoint";

    public async Task<SourceResult> FetchAsync(FetchOptions options, CancellationToken cancellationToken = default)
    {
        var me = await _api.GetAsync(
            $"{Graph.Base}/me", cancellationToken, ("$select", "displayName,mail,userPrincipalName")).ConfigureAwait(false);
        var day = options.Since.ToUniversalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var query = $"isDocument:true AND LastModifiedTime>={day}";
        if (_sites.Length > 0) query += $" AND ({string.Join(" OR ", _sites.Select(s => $"path:\"{s}\""))})";
        var reply = await _api.PostAsync($"{Graph.Base}/search/query", new
        {
            requests = new[]
            {
                new
                {
                    entityTypes = new[] { "driveItem" },
                    query = new { queryString = query },
                    from = 0,
                    size = PageSize,
                    sortProperties = new[] { new { name = "lastModifiedDateTime", isDescending = true } },
                },
            },
        }, cancellationToken).ConfigureAwait(false);
        return new SourceResult(reply.List("value")
            .SelectMany(answer => answer.List("hitsContainers"))
            .SelectMany(container => container.List("hits"))
            .Select(hit => hit.Find("resource") ?? throw new FormatException("missing field 'resource'"))
            .Where(file => !IsMe(file.Find("lastModifiedBy")?.Find("user"), me))
            .Select(Convert)
            .Where(item => item.Timestamp >= options.Since)
            .OrderByDescending(item => item.Timestamp)
            .Take(options.Limit)
            .ToList());
    }

    private Notification Convert(JsonElement file)
    {
        var sender = Text.Clean(file.Find("lastModifiedBy")?.Find("user")?.Str("displayName")).Or("Someone");
        return new Notification(
            $"sharepoint:{file.Find("parentReference")?.Str("driveId")}:{file.Str("id") ?? file.Str("webUrl")}",
            Name,
            NotificationKind.File,
            Text.Clean(file.Str("name")).Or("(unnamed file)"),
            $"{sender} changed this file",
            sender,
            Text.ParseTime(file.Need("lastModifiedDateTime")),
            file.Str("webUrl"));
    }

    private static bool IsMe(JsonElement? editor, JsonElement me)
    {
        if (editor?.Str("email") is { Length: > 0 } email)
            return email.Equals(me.Str("mail"), StringComparison.OrdinalIgnoreCase)
                || email.Equals(me.Str("userPrincipalName"), StringComparison.OrdinalIgnoreCase);
        return editor?.Str("displayName") is { Length: > 0 } name && name == me.Str("displayName");
    }
}
