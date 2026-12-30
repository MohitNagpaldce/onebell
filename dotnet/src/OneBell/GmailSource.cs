using System.Globalization;
using System.Net.Mail;
using System.Text.Json;

namespace OneBell;

/// <summary>Mail in the Gmail inbox. Needs the <c>gmail.readonly</c> scope.</summary>
public sealed class GmailSource(TokenProvider token, HttpClient? http = null) : INotificationSource
{
    private const string Base = "https://gmail.googleapis.com/gmail/v1/users/me/messages";
    private readonly ApiClient _api = new(token, http);

    public GmailSource(string token, HttpClient? http = null) : this(ApiClient.Fixed(token), http) { }

    public string Name => "gmail";

    public async Task<SourceResult> FetchAsync(FetchOptions options, CancellationToken cancellationToken = default)
    {
        var query = $"in:inbox after:{options.Since.ToUnixTimeSeconds()}" + (options.UnreadOnly ? " is:unread" : "");
        var listing = await _api.GetAsync(
            Base, cancellationToken, ("q", query),
            ("maxResults", options.Limit.ToString(CultureInfo.InvariantCulture))).ConfigureAwait(false);
        var ids = listing.List("messages").Select(m => m.Need("id"));
        return new SourceResult(await Parallelism.MapAsync(ids, 5, id => ReadAsync(id, cancellationToken)).ConfigureAwait(false));
    }

    private async Task<Notification> ReadAsync(string id, CancellationToken ct)
    {
        var message = await _api.GetAsync(
            $"{Base}/{id}", ct, ("format", "metadata"),
            ("metadataHeaders", "From"), ("metadataHeaders", "Subject")).ConfigureAwait(false);
        var headers = message.Find("payload")?.List("headers").ToList() ?? [];
        string? Header(string name) => headers
            .Where(h => string.Equals(h.Str("name"), name, StringComparison.OrdinalIgnoreCase))
            .Select(h => h.Str("value")).FirstOrDefault();

        return new Notification(
            $"gmail:{id}",
            Name,
            NotificationKind.Mail,
            Text.Clean(Header("subject")).Or("(no subject)"),
            Text.Clean(message.Str("snippet")),
            Text.Clean(SenderName(Header("from"))),
            DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(message.Need("internalDate"), CultureInfo.InvariantCulture)),
            $"https://mail.google.com/mail/#all/{message.Need("threadId")}",
            message.List("labelIds").Any(l => l.ValueKind == JsonValueKind.String && l.GetString() == "UNREAD"));
    }

    private static string SenderName(string? from) =>
        MailAddress.TryCreate(from, out var address) ? address.DisplayName.Or(address.Address) : from ?? "";
}
