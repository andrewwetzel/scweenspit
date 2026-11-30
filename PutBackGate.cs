namespace ScweenSpit;

/// <summary>
/// One put-back for each expansion of a fullscreen web app, never a tug of war. An expansion the
/// user caused comes with a change of foreground window, or with leaving fullscreen and entering it
/// again; growing back without either is the app insisting, however long it takes about it.
/// No clock and no windows, so it can be tested on any OS.
/// </summary>
public sealed class PutBackGate<TKey> where TKey : notnull
{
    private readonly Dictionary<TKey, long> movedAt = new();
    private readonly Dictionary<TKey, long> refusedAt = new();

    /// <summary>Whether this foreground change has already had its put-back.</summary>
    public bool Spent(TKey window, long foreground) =>
        movedAt.TryGetValue(window, out var at) && at == foreground;

    public void Moved(TKey window, long foreground) => movedAt[window] = foreground;

    /// <summary>True the first time a window is refused for this foreground change: log that one.</summary>
    public bool Refuse(TKey window, long foreground)
    {
        if (refusedAt.TryGetValue(window, out var at) && at == foreground) return false;
        refusedAt[window] = foreground;
        return true;
    }

    /// <summary>The window has its title bar again, so its next fullscreen is a fresh one.</summary>
    public void LeftFullscreen(TKey window) { movedAt.Remove(window); refusedAt.Remove(window); }

    public void Clear() { movedAt.Clear(); refusedAt.Clear(); }
    public IEnumerable<TKey> Windows => movedAt.Keys.Union(refusedAt.Keys).ToList();
}
