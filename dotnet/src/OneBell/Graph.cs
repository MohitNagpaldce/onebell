using System.Text.Json;

namespace OneBell;

internal static class Graph
{
    public const string Base = "https://graph.microsoft.com/v1.0";

    /// <summary>The next page link. The token goes with the request, so other hosts are refused.</summary>
    public static string? NextLink(JsonElement page)
    {
        if (page.Str("@odata.nextLink") is not { } link) return null;
        var home = new Uri(Base);
        return Uri.TryCreate(link, UriKind.Absolute, out var target)
            && target.Scheme == home.Scheme && target.Authority == home.Authority && target.UserInfo.Length == 0
                ? link
                : throw new OneBellException("Microsoft Graph returned a link to another host");
    }
}
