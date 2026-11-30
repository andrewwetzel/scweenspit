namespace ScweenSpit;

/// <summary>Quick is a move that skips the wait for a burst to end; Wait is to ask again once it has.</summary>
public enum PutBack { Move, InPlace, Refuse, Quick, Wait }

/// <summary>
/// One put-back for each expansion of a fullscreen web app, never a tug of war, in every layout.
///
/// A browser grows its fullscreen window back for reasons of its own: a change of foreground
/// window, a change of work area, a change of displays, the end of a drag. Each of those is a cause, and buys one
/// put-back. Growing back with no cause since the last one is the app insisting, and is refused
/// however long it takes about it. A cause that arrives late hands the refused windows back for
/// another look, because it and the growth it explains come from different places in no fixed order.
///
/// The exception is input. A browser raises its window on every mouse press in a page, which makes
/// it grow with no change of foreground. While the window is in front, growth that follows new user
/// input is answered too, up to <see cref="InputLimit"/> times in <see cref="InputWindowMs"/>; past
/// that it is left alone until there is a cause.
///
/// No clock and no windows, so it can be tested on any OS.
/// </summary>
public sealed class PutBackGate<TKey> where TKey : notnull
{
    private readonly Dictionary<TKey, long> movedAt = new();
    private readonly Dictionary<TKey, long> refusedAt = new();
    private readonly HashSet<TKey> released = new();
    private readonly HashSet<TKey> stayedInFront = new();
    private readonly Dictionary<TKey, uint> inputAt = new();
    private readonly Dictionary<TKey, Queue<long>> answered = new();
    private readonly Dictionary<TKey, long> overAt = new();
    private long cause, causeTime = long.MinValue / 2;
    private string work = "";

    public const int InputLimit = 40;
    public const long InputWindowMs = 10_000;

    /// <summary>
    /// A browser restoring its window after a change of foreground is still mid-way through, and a
    /// quick move then would leave its page the old size. This long after a cause, wait instead.
    /// </summary>
    public const long AfterCauseMs = 500;

    /// <summary>Something happened that makes browsers grow. Returns the windows to look at again.</summary>
    public List<TKey> Cause(long now = 0)
    {
        cause++;
        causeTime = now;
        return refusedAt.Keys.ToList();
    }

    /// <summary>
    /// The displays and work areas as they are now. A difference is a cause: some software changes
    /// a work area without telling anyone.
    /// </summary>
    public void Work(string now, long time = 0)
    {
        if (now == work) return;
        work = now;
        cause++;
        causeTime = time;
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

    /// <summary>
    /// The whole decision about a window that covers its display. <paramref name="input"/> is the
    /// stamp of the latest user input, <paramref name="exact"/> whether the window is the display to the
    /// pixel: a press makes it so, while one being sent to the background is a pixel short, <paramref name="settled"/> whether the burst of events is over.
    /// </summary>
    public PutBack Grew(TKey window, bool inPlace, bool exact, bool foreground, bool settled, uint input, long now)
    {
        var plain = Decide(window, inPlace);
        if (plain == PutBack.Move) return settled ? PutBack.Move : PutBack.Wait;
        if (plain == PutBack.InPlace) return PutBack.InPlace;

        bool ours = foreground && (!inputAt.TryGetValue(window, out var seen) || seen != input)
                 && WithinLimit(window, now);
        if (settled) return ours ? PutBack.Move : PutBack.Refuse;
        
        // Last put back while behind another window: it is on its way to the front, and the browser
        // may not have finished, whether or not we have been told of the change yet.
        return ours && exact && stayedInFront.Contains(window) && now - causeTime >= AfterCauseMs
            ? PutBack.Quick : PutBack.Wait;
    }

    /// <summary>Whether a window has used up its answers to input, and is waiting for a cause.</summary>
    public bool OverLimit(TKey window) => overAt.TryGetValue(window, out var at) && at == cause;

    private bool WithinLimit(TKey window, long now)
    {
        if (OverLimit(window)) return false;
        if (!answered.TryGetValue(window, out var times)) return true;

        while (times.Count > 0 && now - times.Peek() >= InputWindowMs) times.Dequeue();
        if (times.Count < InputLimit) return true;

        overAt[window] = cause;
        return false;
    }

    /// <summary>Refused windows that input could still bring back, so worth watching for it.</summary>
    public bool AnyWaitingForInput => refusedAt.Keys.Any(w => !OverLimit(w));

    /// <summary>
    /// Whether there has been input since a window was refused. One put-back can use up the stamp of
    /// a press a busy browser has yet to act on, and a window left large raises no more events.
    /// </summary>
    public bool WorthAnotherLook(TKey window, uint input) =>
        refusedAt.ContainsKey(window) && !OverLimit(window)
        && (!inputAt.TryGetValue(window, out var seen) || seen != input);

    /// <summary>A put-back <see cref="Grew"/> asked for has been made.</summary>
    public void Answered(TKey window, bool foreground, uint input, long now)
    {
        if (foreground) stayedInFront.Add(window); else stayedInFront.Remove(window);
        if (Spent(window))
        {
            if (!answered.TryGetValue(window, out var times)) answered[window] = times = new();
            times.Enqueue(now);
        }
        inputAt[window] = input;
        Moved(window);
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
        inputAt.Remove(window);
        stayedInFront.Remove(window);
        overAt.Remove(window);
        // Entering fullscreen again is a fresh expansion and always gets its own put-back. The answers
        // to input already given still count towards the limit.
    }

    public void Forget(TKey window) { LeftFullscreen(window); answered.Remove(window); }

    public void Clear() { inputAt.Clear(); stayedInFront.Clear(); answered.Clear(); overAt.Clear(); movedAt.Clear(); refusedAt.Clear(); released.Clear(); }
    public List<TKey> Windows => movedAt.Keys.Union(refusedAt.Keys).Union(answered.Keys).Union(released).ToList();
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
