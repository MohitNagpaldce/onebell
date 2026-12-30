using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace OneBell;

public enum NotificationKind
{
    Mail,
    DirectMessage,
    Mention,
    Chat,
    File,
}

/// <summary>One item from any service. <c>IsUnread</c> is null when the service does not say.</summary>
public sealed record Notification(
    string Id,
    string Source,
    NotificationKind Kind,
    string Title,
    string Preview,
    string Sender,
    DateTimeOffset Timestamp,
    string? Url = null,
    bool? IsUnread = null);

/// <summary>What to ask each source for. <c>Limit</c> applies to each source separately.</summary>
public sealed record FetchOptions
{
    public const int MaxLimit = 100;

    private readonly int _limit = 25;

    public DateTimeOffset Since { get; init; } = DateTimeOffset.UtcNow.AddHours(-24);

    public int Limit
    {
        get => _limit;
        init => _limit = value is >= 1 and <= MaxLimit
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), $"Limit must be between 1 and {MaxLimit}");
    }

    public bool UnreadOnly { get; init; } = true;
}

public sealed record SourceResult(IReadOnlyList<Notification> Notifications, IReadOnlyList<string> Warnings)
{
    public SourceResult(IReadOnlyList<Notification> notifications) : this(notifications, []) { }
}

/// <summary>Everything that was fetched, plus what went wrong, keyed by source name.</summary>
public sealed record InboxResult(
    IReadOnlyList<Notification> Notifications,
    IReadOnlyDictionary<string, string> Errors,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Warnings);

/// <summary>A service refused a request or could not be reached. The message never contains a token.</summary>
public sealed class OneBellException(string message, int? status = null, Exception? inner = null)
    : Exception(message, inner)
{
    public int? Status { get; } = status;
}

internal static partial class Text
{
    public const int PreviewLength = 200;

    public static string Clean(string? value, bool isHtml = false)
    {
        var text = value ?? "";
        if (isHtml) text = Tag().Replace(text, " ");
        text = WebUtility.HtmlDecode(text);
        // Control characters could otherwise drive the reader's terminal.
        text = Space().Replace(Control().Replace(text, ""), " ").Trim();
        if (text.Length <= PreviewLength) return text;
        var end = PreviewLength - 1;
        if (char.IsHighSurrogate(text[end - 1])) end--;
        return text[..end].TrimEnd() + "…";
    }

    public static DateTimeOffset ParseTime(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).ToUniversalTime();

    public static string FormatTime(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    public static string Or(this string text, string fallback) => text.Length > 0 ? text : fallback;

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex Tag();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Space();

    [GeneratedRegex(@"[\x00-\x08\x0e-\x1f\x7f-\x9f]")]
    private static partial Regex Control();
}
