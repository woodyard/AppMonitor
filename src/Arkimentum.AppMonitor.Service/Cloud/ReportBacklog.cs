namespace Arkimentum.AppMonitor.Service.Cloud;

/// <summary>
/// What waits for the next report (events, command acknowledgements): oldest first, sent in portions the server accepts,
/// and bounded, so a long time without a working connection neither fills the memory nor ends in a report the server
/// turns down for its size - which would be sent again, and turned down again, for good.
/// </summary>
public sealed class ReportBacklog<T>(int perReport, int capacity)
{
    private readonly List<T> _items = [];

    public int Count => _items.Count;

    /// <summary>Adds items and returns how many of the oldest had to be dropped to stay within the capacity.</summary>
    public int Add(IReadOnlyCollection<T> items)
    {
        _items.AddRange(items);
        var excess = Math.Max(0, _items.Count - capacity);
        _items.RemoveRange(0, excess);
        return excess;
    }

    public bool Contains(T item) => _items.Contains(item);

    /// <summary>The items for one report. They stay here until <see cref="Sent"/> says the server has them.</summary>
    public List<T> Next() => _items.Take(perReport).ToList();

    /// <summary>Removes the first <paramref name="count"/> items: the ones the accepted report carried.</summary>
    public void Sent(int count) => _items.RemoveRange(0, Math.Min(count, _items.Count));
}
