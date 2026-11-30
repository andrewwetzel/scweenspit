namespace ScweenSpit;

public enum PutBack { Move, StopNow, Stopped }

/// <summary>
/// One put-back for each time a web app grows over its display, never a tug of war. A window that
/// grows again straight after being put back is left alone until it has been seen at some other
/// size. Takes the time as an argument, so it can be tested on any OS.
/// </summary>
public sealed class PutBackGate<TKey> where TKey : notnull
{
    /// <summary>Growing again within this long of a put-back is the app insisting.</summary>
    public const long InsistMs = 500;

    private readonly Dictionary<TKey, (long LastPutBack, bool Stopped)> windows = new();

    /// <summary>The window covers its display. Says whether to put it back.</summary>
    public PutBack Grew(TKey window, long now)
    {
        if (windows.TryGetValue(window, out var state))
        {
            if (state.Stopped) return PutBack.Stopped;
            if (now - state.LastPutBack < InsistMs)
            {
                windows[window] = state with { Stopped = true };
                return PutBack.StopNow;
            }
        }

        windows[window] = (now, false);
        return PutBack.Move;
    }

    /// <summary>The window no longer covers its display, so the next time it does is a new one.</summary>
    public void Shrank(TKey window)
    {
        if (windows.TryGetValue(window, out var state) && state.Stopped)
            windows[window] = state with { Stopped = false };
    }

    public void Forget(TKey window) => windows.Remove(window);
    public void Clear() => windows.Clear();
    public IEnumerable<TKey> Windows => windows.Keys.ToList();
}
