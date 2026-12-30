namespace OneBell;

internal static class Parallelism
{
    /// <summary>Runs up to <paramref name="limit"/> at a time and keeps the input order.</summary>
    public static async Task<TOut[]> MapAsync<TIn, TOut>(IEnumerable<TIn> inputs, int limit, Func<TIn, Task<TOut>> work)
    {
        using var gate = new SemaphoreSlim(limit);
        return await Task.WhenAll(inputs.Select(async input =>
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                return await work(input).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        })).ConfigureAwait(false);
    }
}
