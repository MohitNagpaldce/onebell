using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OneBell;

/// <summary>
/// Slack direct messages, plus mentions of you in the channels you list. Needs a user token
/// (<c>xoxp-</c>) with <c>im:read</c>, <c>im:history</c>, <c>mpim:read</c>, <c>mpim:history</c> and
/// <c>users:read</c>. Channels also need <c>channels:read</c> and <c>channels:history</c>
/// (<c>groups:read</c> and <c>groups:history</c> for private ones).
/// </summary>
public sealed partial class SlackSource(
    TokenProvider token, IEnumerable<string>? channels = null, int maxConversations = 30, HttpClient? http = null)
    : INotificationSource
{
    private const string Base = "https://slack.com/api";
    private const int MaxPages = 10;

    // Joins, topic changes and similar are left out. Messages from apps and with files are kept.
    private static readonly HashSet<string> KeepSubtypes = ["", "bot_message", "file_share", "me_message", "thread_broadcast"];

    private readonly ApiClient _api = new(token, http);
    private readonly string[] _channels = channels?.ToArray() ?? [];
    private readonly ConcurrentDictionary<string, Lazy<Task<string>>> _names = new();

    public SlackSource(string token, IEnumerable<string>? channels = null, int maxConversations = 30, HttpClient? http = null)
        : this(ApiClient.Fixed(token), channels, maxConversations, http) { }

    public string Name => "slack";

    /// <summary>Throws <see cref="OneBellException"/> if Slack does not accept the token.</summary>
    public Task CheckAsync(CancellationToken cancellationToken = default) => CallAsync("auth.test", cancellationToken);

    public async Task<SourceResult> FetchAsync(FetchOptions options, CancellationToken cancellationToken = default)
    {
        var me = await CallAsync("auth.test", cancellationToken).ConfigureAwait(false);
        var (direct, more) = await DirectConversationsAsync(cancellationToken).ConfigureAwait(false);
        string[] warnings = more
            ? [$"only the first {maxConversations} direct conversations were checked; raise maxConversations to check more"]
            : [];
        var jobs = direct.Select(c => (Channel: c, MentionsOnly: false)).Concat(_channels.Select(c => (Channel: c, MentionsOnly: true)));
        var batches = await Parallelism.MapAsync(
            jobs, 4, job => ReadAsync(job.Channel, job.MentionsOnly, me, options, cancellationToken)).ConfigureAwait(false);
        return new SourceResult(
            batches.SelectMany(b => b).OrderByDescending(n => n.Timestamp).Take(options.Limit).ToList(), warnings);
    }

    private async Task<(List<string> Ids, bool More)> DirectConversationsAsync(CancellationToken ct)
    {
        var found = new List<string>();
        var cursor = "";
        for (var number = 0; number < MaxPages; number++)
        {
            List<(string, string)> query = [("types", "im,mpim"), ("exclude_archived", "true"), ("limit", "200")];
            if (cursor.Length > 0) query.Add(("cursor", cursor));
            var page = await CallAsync("users.conversations", ct, [.. query]).ConfigureAwait(false);
            found.AddRange(page.List("channels").Where(c => !c.True("is_user_deleted")).Select(c => c.Need("id")));
            cursor = page.Find("response_metadata")?.Str("next_cursor") ?? "";
            if (cursor.Length == 0 || found.Count > maxConversations) break;
        }
        return (found.Take(maxConversations).ToList(), found.Count > maxConversations || cursor.Length > 0);
    }

    private async Task<List<Notification>> ReadAsync(
        string channel, bool mentionsOnly, JsonElement me, FetchOptions options, CancellationToken ct)
    {
        var mine = me.Need("user_id");
        var micros = (options.Since - DateTimeOffset.UnixEpoch).Ticks / 10;
        var history = await CallAsync(
            "conversations.history", ct, ("channel", channel),
            ("oldest", $"{micros / 1_000_000}.{micros % 1_000_000:D6}"), ("limit", "100")).ConfigureAwait(false);
        var messages = history.List("messages").Where(m =>
            m.Str("user") != mine
            && KeepSubtypes.Contains(m.Str("subtype") ?? "")
            && (!mentionsOnly || (m.Str("text") ?? "").Contains($"<@{mine}", StringComparison.Ordinal))).ToList();
        var items = new List<Notification>();
        if (messages.Count == 0) return items;

        var info = (await CallAsync("conversations.info", ct, ("channel", channel)).ConfigureAwait(false)).Find("channel");
        var lastRead = info?.Str("last_read");
        foreach (var message in messages)
        {
            var ts = message.Need("ts");
            bool? unread = lastRead is null ? null : ParseTs(ts) > ParseTs(lastRead);
            if (options.UnreadOnly && unread == false) continue;
            var sender = message.Str("user") is { } user
                ? await UserNameAsync(user, ct).ConfigureAwait(false)
                : Text.Clean(message.Str("username")).Or("An app");
            var title = mentionsOnly ? $"{sender} mentioned you in #{info?.Str("name") ?? channel}"
                : info?.True("is_mpim") == true ? $"Group message from {sender}"
                : $"Message from {sender}";
            items.Add(new Notification(
                $"slack:{channel}:{ts}",
                Name,
                mentionsOnly ? NotificationKind.Mention : NotificationKind.DirectMessage,
                Text.Clean(title),
                Text.Clean(await PlainAsync(message.Str("text") ?? "", ct).ConfigureAwait(false)),
                sender,
                ParseTs(ts),
                $"{me.Need("url")}archives/{channel}/p{ts.Replace(".", "")}",
                unread));
        }
        return items;
    }

    private Task<string> UserNameAsync(string user, CancellationToken ct) =>
        _names.GetOrAdd(user, id => new Lazy<Task<string>>(() => LookUpAsync(id, ct))).Value;

    private async Task<string> LookUpAsync(string id, CancellationToken ct)
    {
        try
        {
            var user = (await CallAsync("users.info", ct, ("user", id)).ConfigureAwait(false)).Find("user");
            string?[] names = [user?.Find("profile")?.Str("display_name"), user?.Str("real_name"), user?.Str("name")];
            return Text.Clean(names.FirstOrDefault(n => !string.IsNullOrEmpty(n))).Or(id);
        }
        catch (OneBellException)
        {
            // A name is a nicety. Show the id rather than lose the message.
            return id;
        }
        catch (OperationCanceledException)
        {
            _names.TryRemove(id, out _);
            throw;
        }
    }

    private async Task<string> PlainAsync(string text, CancellationToken ct)
    {
        foreach (var id in UserMention().Matches(text).Select(m => m.Groups[1].Value).Distinct())
        {
            var name = await UserNameAsync(id, ct).ConfigureAwait(false);
            text = UserMention().Replace(text, m => m.Groups[1].Value == id ? "@" + name : m.Value);
        }
        return Link().Replace(text, m => m.Groups[1].Value);
    }

    private async Task<JsonElement> CallAsync(string method, CancellationToken ct, params (string, string)[] query)
    {
        // Slack reports most failures as HTTP 200 with ok set to false.
        var data = await _api.GetAsync($"{Base}/{method}", ct, query).ConfigureAwait(false);
        if (data.True("ok")) return data;
        var needed = data.Str("needed") is { } scope ? $" (needs {scope})" : "";
        throw new OneBellException($"Slack {method} failed: {data.Str("error") ?? "unknown_error"}{needed}");
    }

    private static DateTimeOffset ParseTs(string value) =>
        DateTimeOffset.UnixEpoch.AddTicks((long)(decimal.Parse(value, CultureInfo.InvariantCulture) * TimeSpan.TicksPerSecond));

    [GeneratedRegex(@"<@([UW][A-Z0-9]+)(?:\|[^>]*)?>")]
    private static partial Regex UserMention();

    [GeneratedRegex(@"<(?:[^<>|]*\|)?([^<>|]*)>")]
    private static partial Regex Link();
}
