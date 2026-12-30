using System.Globalization;

namespace OneBell;

/// <summary>Mail in the Outlook inbox. Needs the delegated <c>Mail.Read</c> permission.</summary>
public sealed class OutlookSource(TokenProvider token, HttpClient? http = null) : INotificationSource
{
    private readonly ApiClient _api = new(token, http);

    public OutlookSource(string token, HttpClient? http = null) : this(ApiClient.Fixed(token), http) { }

    public string Name => "outlook";

    public async Task<SourceResult> FetchAsync(FetchOptions options, CancellationToken cancellationToken = default)
    {
        // Graph needs the sorted property to come first in the filter.
        var condition = $"receivedDateTime ge {Text.FormatTime(options.Since)}" + (options.UnreadOnly ? " and isRead eq false" : "");
        var page = await _api.GetAsync(
            $"{Graph.Base}/me/mailFolders/inbox/messages", cancellationToken,
            ("$select", "id,subject,bodyPreview,from,receivedDateTime,isRead,webLink"),
            ("$filter", condition),
            ("$orderby", "receivedDateTime desc"),
            ("$top", options.Limit.ToString(CultureInfo.InvariantCulture))).ConfigureAwait(false);
        return new SourceResult(page.List("value").Select(message =>
        {
            var sender = message.Find("from")?.Find("emailAddress");
            return new Notification(
                $"outlook:{message.Need("id")}",
                Name,
                NotificationKind.Mail,
                Text.Clean(message.Str("subject")).Or("(no subject)"),
                Text.Clean(message.Str("bodyPreview")),
                Text.Clean(sender?.Str("name") ?? sender?.Str("address")),
                Text.ParseTime(message.Need("receivedDateTime")),
                message.Str("webLink"),
                !message.True("isRead"));
        }).ToList());
    }
}
