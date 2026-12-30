using System.Text.Json;

namespace OneBell;

/// <summary>
/// The latest message in each Teams chat. Needs the delegated <c>Chat.Read</c> and <c>User.Read</c>
/// permissions. Channel messages are not included, because reading them needs an administrator's approval.
/// </summary>
public sealed class TeamsSource(TokenProvider token, HttpClient? http = null) : INotificationSource
{
    private const int MaxPages = 4;
    private readonly ApiClient _api = new(token, http);

    public TeamsSource(string token, HttpClient? http = null) : this(ApiClient.Fixed(token), http) { }

    public string Name => "teams";

    public async Task<SourceResult> FetchAsync(FetchOptions options, CancellationToken cancellationToken = default)
    {
        var me = await _api.GetAsync($"{Graph.Base}/me", cancellationToken, ("$select", "id")).ConfigureAwait(false);
        var myId = me.Need("id");
        var items = new List<Notification>();
        var page = await _api.GetAsync(
            $"{Graph.Base}/me/chats", cancellationToken,
            ("$expand", "lastMessagePreview"),
            ("$orderby", "lastMessagePreview/createdDateTime desc"),
            ("$top", "50")).ConfigureAwait(false);
        for (var number = 1; ; number++)
        {
            foreach (var chat in page.List("value"))
            {
                if (chat.Find("lastMessagePreview") is not { } message) continue;
                if (Text.ParseTime(message.Need("createdDateTime")) < options.Since) return new SourceResult(items);
                if (Convert(chat, message, myId) is not { } item || (options.UnreadOnly && item.IsUnread == false)) continue;
                items.Add(item);
                if (items.Count == options.Limit) return new SourceResult(items);
            }
            if (number == MaxPages || Graph.NextLink(page) is not { } next) return new SourceResult(items);
            page = await _api.GetAsync(next, cancellationToken).ConfigureAwait(false);
        }
    }

    private Notification? Convert(JsonElement chat, JsonElement message, string myId)
    {
        if (message.True("isDeleted") || (message.Str("messageType") ?? "message") != "message") return null;
        var people = message.Find("from");
        var author = people?.Find("user") ?? people?.Find("application");
        if (author?.Str("id") == myId) return null;
        var sent = Text.ParseTime(message.Need("createdDateTime"));
        var readUntil = chat.Find("viewpoint")?.Str("lastMessageReadDateTime");
        var body = message.Find("body");
        var sender = Text.Clean(author?.Str("displayName")).Or("Unknown sender");
        return new Notification(
            $"teams:{chat.Need("id")}:{message.Need("id")}",
            Name,
            NotificationKind.Chat,
            Text.Clean(chat.Str("topic")).Or($"Chat with {sender}"),
            Text.Clean(body?.Str("content"), isHtml: body?.Str("contentType") == "html"),
            sender,
            sent,
            chat.Str("webUrl"),
            readUntil is null || sent > Text.ParseTime(readUntil));
    }
}
