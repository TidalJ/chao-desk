namespace ChaoDesk.Host.Health;

/// <summary>
/// How often one kind of recovery may run: at most <c>max</c> within <c>span</c>, older ones expire. A fault that
/// comes straight back is not retried forever; the caller falls back to the next, coarser step instead.
/// </summary>
internal sealed class RecoveryBudget(int max, TimeSpan span)
{
    private readonly Queue<DateTime> _used = new();

    public bool TryTake(DateTime now)
    {
        while (_used.Count > 0 && now - _used.Peek() >= span) _used.Dequeue();
        if (_used.Count >= max) return false;
        _used.Enqueue(now);
        return true;
    }
}
