namespace OneBell;

/// <summary>Implement this to add a service of your own to an <see cref="Inbox"/>.</summary>
public interface INotificationSource
{
    string Name { get; }

    Task<SourceResult> FetchAsync(FetchOptions options, CancellationToken cancellationToken = default);
}

/// <summary>Reads several sources at once and merges them, newest first.</summary>
public sealed class Inbox
{
    private readonly INotificationSource[] _sources;

    public Inbox(params IEnumerable<INotificationSource> sources)
    {
        _sources = sources.ToArray();
        if (_sources.Select(s => s.Name).Distinct().Count() != _sources.Length)
            throw new ArgumentException("each source needs a different name", nameof(sources));
    }

    /// <summary>Fetches from every source. One failing source is reported and does not hide the rest.</summary>
    public async Task<InboxResult> FetchAsync(FetchOptions? options = null, CancellationToken cancellationToken = default)
    {
        var chosen = options ?? new FetchOptions();
        var outcomes = await Task.WhenAll(_sources.Select(s => TryAsync(s, chosen, cancellationToken))).ConfigureAwait(false);
        return new InboxResult(
            outcomes.SelectMany(o => o.Result?.Notifications ?? [])
                .DistinctBy(n => n.Id)
                .OrderByDescending(n => n.Timestamp)
                .ThenBy(n => n.Id, StringComparer.Ordinal)
                .ToList(),
            outcomes.Where(o => o.Error is not null).ToDictionary(o => o.Name, o => o.Error!),
            outcomes.Where(o => o.Result?.Warnings.Count > 0).ToDictionary(o => o.Name, o => o.Result!.Warnings));
    }

    private static async Task<(string Name, SourceResult? Result, string? Error)> TryAsync(
        INotificationSource source, FetchOptions options, CancellationToken ct)
    {
        try
        {
            return (source.Name, await source.FetchAsync(options, ct).ConfigureAwait(false), null);
        }
        catch (OneBellException error)
        {
            return (source.Name, null, error.Message);
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            // A changed reply format must not take down the other sources.
            return (source.Name, null, $"unexpected reply from {source.Name}: {error.GetType().Name}: {error.Message}");
        }
    }
}
