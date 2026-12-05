namespace Capture;

/// <summary>
/// A list of what is connected (cameras, audio devices) that is made again only when it is older
/// than <c>maxAge</c>: the state goes out every second, and listing devices is slow. A listing
/// that fails keeps the last one.
/// <para>Threads: any.</para>
/// </summary>
/// <param name="list">Makes the list.</param>
/// <param name="maxAge">How long a list is used before it is made again.</param>
/// <param name="what">What it lists, for the log: "cameras".</param>
internal sealed class TimedList<T>(Func<IReadOnlyList<T>> list, TimeSpan maxAge, string what)
{
    private readonly object _lock = new();
    private IReadOnlyList<T> _items = [];
    private long? _listedAt;

    /// <summary>The list, made again if it is too old.</summary>
    public IReadOnlyList<T> Get()
    {
        lock (_lock)
        {
            long now = Environment.TickCount64;
            if (_listedAt is not { } at || now - at >= (long)maxAge.TotalMilliseconds)
            {
                try
                {
                    _items = list();
                }
                catch (Exception ex)
                {
                    Log.Debug($"Listing the {what} failed: {ex.Message}");
                }

                _listedAt = now;
            }

            return _items;
        }
    }
}
