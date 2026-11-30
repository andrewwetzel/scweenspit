namespace ScweenSpit;

public enum PutBack { Move, InPlace, Refuse }

/// <summary>
/// One put-back for each expansion of a fullscreen web app, never a tug of war, in every layout.
///
/// A browser grows its fullscreen window back for reasons of its own: a change of foreground
/// window, a change of work area, a change of displays, the end of a drag. Each of those is a cause, and buys one
/// put-back. Growing back with no cause since the last one is the app insisting, and is refused
/// however long it takes about it. A cause that arrives late hands the refused windows back for
/// another look, because it and the growth it explains come from different places in no fixed order.
///
/// No clock and no windows, so it can be tested on any OS.
/// </summary>
public sealed class PutBackGate<TKey> where TKey : notnull
{
    private readonly Dictionary<TKey, long> movedAt = new();
    private readonly Dictionary<TKey, long> refusedAt = new();
    private readonly HashSet<TKey> released = new();
    private long cause;
    private string work = "";

    /// <summary>Something happened that makes browsers grow. Returns the windows to look at again.</summary>
    public List<TKey> Cause()
    {
        cause++;
        return refusedAt.Keys.ToList();
    }

    /// <summary>
    /// The displays and work areas as they are now. A difference is a cause: some software changes
    /// a work area without telling anyone.
    /// </summary>
    public void Work(string now)
    {
        if (now == work) return;
        work = now;
        cause++;
    }

    public bool Spent(TKey window) => movedAt.TryGetValue(window, out var at) && at == cause;

    /// <summary>
    /// What to do about a window that covers its display. <paramref name="inPlace"/> is whether it
    /// is exactly where it would be put, which a zone the size of the display makes possible.
    /// </summary>
    public PutBack Decide(TKey window, bool inPlace)
    {
        if (!Spent(window)) return PutBack.Move;
        return inPlace ? PutBack.InPlace : PutBack.Refuse;
    }

    public void Moved(TKey window)
    {
        movedAt[window] = cause;
        refusedAt.Remove(window);
        released.Remove(window);
    }

    /// <summary>True the first time a window is refused for this cause: log that one.</summary>
    public bool Refused(TKey window)
    {
        if (refusedAt.TryGetValue(window, out var at) && at == cause) return false;
        refusedAt[window] = cause;
        return true;
    }

    /// <summary>Put back to full size on request: not ours until it leaves fullscreen or is placed by hand.</summary>
    public void Release(TKey window) { released.Add(window); refusedAt.Remove(window); }
    public bool IsReleased(TKey window) => released.Contains(window);

    /// <summary>The window has its title bar again, so its next fullscreen is a fresh one.</summary>
    public void LeftFullscreen(TKey window)
    {
        movedAt.Remove(window);
        refusedAt.Remove(window);
        released.Remove(window);
    }

    public void Clear() { movedAt.Clear(); refusedAt.Clear(); released.Clear(); }
    public List<TKey> Windows => movedAt.Keys.Union(refusedAt.Keys).Union(released).ToList();
}

/// <summary>
/// Waits for a burst of events about a window to finish. Every event puts the decision off a little
/// further, up to a limit; a cause starts the limit again, since its own burst is still to come.
/// </summary>
public sealed class SettleQueue<TKey>(long quietMs, long limitMs) where TKey : notnull
{
    private readonly Dictionary<TKey, (long First, long Due)> waiting = new();

    public bool IsEmpty => waiting.Count == 0;

    public void Add(TKey window, long now)
    {
        long first = waiting.TryGetValue(window, out var w) ? w.First : now;
        waiting[window] = (first, Math.Min(now + quietMs, first + limitMs));
    }

    public void Restart(long now)
    {
        foreach (var window in waiting.Keys.ToList()) waiting[window] = (now, now + quietMs);
    }

    public List<TKey> Take(long now)
    {
        var due = waiting.Where(w => now >= w.Value.Due).Select(w => w.Key).ToList();
        foreach (var window in due) waiting.Remove(window);
        return due;
    }

    public void Remove(TKey window) => waiting.Remove(window);
    public void Clear() => waiting.Clear();
}
