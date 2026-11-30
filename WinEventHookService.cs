using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using static ScweenSpit.Native;

namespace ScweenSpit;

/// <summary>
/// Listens for window moves and clamps anything that grabs a whole monitor back into its zone.
/// Must be constructed and started on the UI thread: out-of-context hook callbacks are delivered
/// through that thread's message pump.
/// </summary>
public sealed class WinEventHookService : IDisposable
{
    /// <summary>Classes that are never ours to move.</summary>
    private static readonly HashSet<string> IgnoredClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Progman", "WorkerW",
        "TaskListThumbnailWnd", "tooltips_class32", "Windows.UI.Core.CoreWindow",
        "Button", "ForegroundStaging", "MultitaskingViewFrame", "XamlExplorerHostIslandWindow",
    };

    /// <summary>
    /// Processes that host Windows' built-in screen-snipping overlay (Win+Shift+S): ScreenClippingHost
    /// on Windows 10/11, and SnippingTool on newer Windows 11 builds.
    /// </summary>
    private static readonly HashSet<string> ScreenCaptureProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "ScreenClippingHost", "SnippingTool",
    };

    private const int OverlaySlack = 8;

    private const long PruneIntervalMs = 5_000;

    /// <summary>Never evict a stamp that the debounce still needs — otherwise raising DebounceMs
    /// past the prune interval silently stops working, which is the opposite of what the docs say.</summary>
    private long RetainMs => Math.Max(PruneIntervalMs, zones.Config.DebounceMs + 1_000);

    private readonly ZoneManager zones;
    private readonly ConcurrentDictionary<IntPtr, long> recent = new();

    // Last known non-fullscreen rectangle per window: once a window covers the whole monitor its
    // own rect no longer says which zone the user had it in. Pruned when the window dies.
    private readonly ConcurrentDictionary<IntPtr, RECT> lastNormal = new();

    // Owning process per window. Resolving a pid to a name is comparatively expensive and the answer
    // never changes for a given hwnd, so it is worth remembering.
    private static readonly ConcurrentDictionary<IntPtr, string> owners = new();

    // ---- drag-to-zone session ----------------------------------------------
    private readonly System.Windows.Forms.Timer dragTick = new() { Interval = 40 };
    private IntPtr dragWindow;
    private RECT dragStartRect;
    private bool dragSawFullscreen;
    private bool pinnedOverlay;

    // Re-evaluation after a drag that did not snap: a window Aero-snapped to maximized *inside* the
    // move loop is swallowed by the drag guard and would otherwise never be looked at again.
    private readonly System.Windows.Forms.Timer postDrag = new() { Interval = 200 };
    private IntPtr postDragWindow;
    private int anchorZone = -1;
    private string dragDevice = "";
    private Zone? dragTarget;

    /// <summary>Overlay used to show where a dragged window would land. Optional.</summary>
    public ZoneOverlay? Overlay { get; set; }

    // Apps like Chrome re-assert their fullscreen size multiple times during their transition sequence —
    // inside the debounce window, where we are deaf to ordinary moves. We re-check and re-clamp up to
    // MaxRapidClamps times until the window settles in its zone.
    private const int MaxRapidClamps = 6;
    private readonly ConcurrentDictionary<IntPtr, (Zone Zone, int Attempts, long CheckAt)> pendingVerify = new();
    private readonly System.Windows.Forms.Timer verify = new() { Interval = 100 };
    private readonly ConcurrentDictionary<IntPtr, (int Count, long WindowStart)> clampRate = new();

    // The delegate must outlive the hook: the GC has no idea user32 holds a pointer to it.
    private WinEventDelegate? callback;
    private GCHandle pin;
    private IntPtr hookLocation, hookMoveEnd, hookShow;

    // Windows we raised above the taskbar for a cover-taskbar zone; restored when they leave one.
    private readonly ConcurrentDictionary<IntPtr, byte> madeTopmost = new();
    private bool hadCaptureOverlay;

    // Windows currently placed in a zone that covers the taskbar. Kept apart from madeTopmost
    // because being in such a zone and being raised above everything are no longer the same thing.
    private readonly ConcurrentDictionary<IntPtr, byte> coversTaskbar = new();

    // Windows the user personally dragged across a display boundary. Their choice stands.
    private readonly ConcurrentDictionary<IntPtr, byte> allowedToSpan = new();

    // Fullscreen web apps get one put-back per expansion instead of the retries below.
    private readonly PutBackGate<IntPtr> webApps = new();

    /// <summary>Allowed to fill its display: asked for by hand, or a web app with their clamp off.</summary>
    private bool MayFill(IntPtr hWnd) =>
        (allowedToFill.ContainsKey(hWnd) && FullscreenHold.IsChromeless(GetWindowLongPtr(hWnd, GWL_STYLE)))
        || (!zones.Config.ClampWebApps && ZoneManager.IsFullscreenWebApp(hWnd));

    // Windows the user asked to fill their whole display. Fullscreen video, usually.
    private readonly ConcurrentDictionary<IntPtr, byte> allowedToFill = new();

    // Newly shown windows, checked after a short settle: an app that is still laying itself out
    // must not be fought over its own opening position.
    private readonly ConcurrentDictionary<IntPtr, long> pendingShow = new();
    private readonly System.Windows.Forms.Timer settle = new() { Interval = 100 };
    private const long SettleMs = 350;
    private long lastPrune;

    // Counters, reported on a heartbeat. They are what tells the three failure modes apart:
    // no events at all / events but everything filtered out / detected but the move did nothing.
    private long eventsSeen, targetsSeen, fullscreenSeen, clamps;
    private long lastBeat;

    public WinEventHookService(ZoneManager zones)
    {
        this.zones = zones;
        isManagedTopmost = hWnd => madeTopmost.ContainsKey(hWnd) || coversTaskbar.ContainsKey(hWnd);
        verify.Tick += (_, _) => DrainVerify();
        dragTick.Tick += (_, _) => DragUpdate();
        postDrag.Tick += (_, _) => { postDrag.Stop(); ReconcileAfterDrag(); };
        webAppRetry.Tick += (_, _) => RetryWebApp();
        webAppSettle.Tick += (_, _) => DrainWebApps();
        settle.Tick += (_, _) => DrainPendingShow();
    }

    public bool Running => hookLocation != IntPtr.Zero || hookMoveEnd != IntPtr.Zero || hookShow != IntPtr.Zero
                        || hookForeground != IntPtr.Zero;

    /// <summary>All hooks installed. A partial set still reports Running, but is not well.</summary>
    public bool Healthy => hookLocation != IntPtr.Zero && hookMoveEnd != IntPtr.Zero && hookShow != IntPtr.Zero
                        && hookForeground != IntPtr.Zero;

    public void Start()
    {
        if (Running) return;

        callback = OnWinEvent;
        pin = GCHandle.Alloc(callback);

        const uint flags = WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS;
        // MOVESIZESTART and MOVESIZEEND are adjacent, so one hook covers the whole drag.
        hookMoveEnd   = SetWinEventHook(EVENT_SYSTEM_MOVESIZESTART, EVENT_SYSTEM_MOVESIZEEND,
                                        IntPtr.Zero, callback, 0, 0, flags);
        hookLocation  = SetWinEventHook(EVENT_OBJECT_LOCATIONCHANGE, EVENT_OBJECT_LOCATIONCHANGE,
                                        IntPtr.Zero, callback, 0, 0, flags);
        // A window that opens straddling two displays may never move again, so LOCATIONCHANGE alone
        // would never see it.
        hookForeground = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND,
                                        IntPtr.Zero, callback, 0, 0, WINEVENT_OUTOFCONTEXT);
        hookShow      = SetWinEventHook(EVENT_OBJECT_SHOW, EVENT_OBJECT_SHOW,
                                        IntPtr.Zero, callback, 0, 0, flags);

        int err = Marshal.GetLastWin32Error();
        Log.Write($"hooks installed: moveend=0x{hookMoveEnd:X} location=0x{hookLocation:X} show=0x{hookShow:X} foreground=0x{hookForeground:X}" +
                  (Running ? "" : $"  *** BOTH FAILED, err={err} ***"));
    }

    public void Stop()
    {
        // Above the guard: the hotkey path arms the verify timer, and raises windows, while the
        // hooks are down. A window left HWND_TOPMOST sits over everything the user needs and there
        // is nothing left afterwards to put it back — so this is undone whatever the hooks are doing.
        CancelPending();
        pendingWebApps.Clear();
        webAppSettle.Stop();
        webAppRetry.Stop();
        RestoreTopmost();
        coversTaskbar.Clear();

        if (!Running) return;

        CancelDrag();
        if (hookLocation != IntPtr.Zero) { UnhookWinEvent(hookLocation); hookLocation = IntPtr.Zero; }
        if (hookMoveEnd  != IntPtr.Zero) { UnhookWinEvent(hookMoveEnd);  hookMoveEnd  = IntPtr.Zero; }
        if (hookForeground != IntPtr.Zero) { UnhookWinEvent(hookForeground); hookForeground = IntPtr.Zero; }
        if (hookShow     != IntPtr.Zero) { UnhookWinEvent(hookShow);     hookShow     = IntPtr.Zero; }
        if (pin.IsAllocated) pin.Free();
        callback = null;
        recent.Clear();
        lastNormal.Clear();
        owners.Clear();
        allowedToSpan.Clear();
        webApps.Clear();
        pendingShow.Clear();
        pendingVerify.Clear();
        clampRate.Clear();
        settle.Stop();
        Log.Write("hooks removed");
    }

    public void Dispose()
    {
        Stop();
        verify.Dispose();
        dragTick.Dispose();
        postDrag.Dispose();
        settle.Dispose();
        webAppSettle.Dispose();
        webAppRetry.Dispose();
    }

    // ---- the callback ------------------------------------------------------

    private void OnWinEvent(IntPtr hook, uint eventType, IntPtr hWnd,
                            int idObject, int idChild, uint thread, uint time)
    {
        // LOCATIONCHANGE also fires for carets, scrollbars and cursors — cheapest test first.
        if (idObject != OBJID_WINDOW || idChild != CHILDID_SELF || hWnd == IntPtr.Zero) return;

        eventsSeen++;
        Heartbeat();

        try
        {
            if (eventType == EVENT_SYSTEM_MOVESIZESTART) { DragBegin(hWnd); return; }
            // A browser resizes its fullscreen window at the end of every drag of another of its own.
            if (eventType == EVENT_SYSTEM_MOVESIZEEND)   { NoteCause(); DragEnd(hWnd); return; }
            if (eventType == EVENT_SYSTEM_FOREGROUND)    { NoteCause(); return; }
            if (eventType == EVENT_OBJECT_SHOW)          { QueueShow(hWnd); return; }

            if (!IsClampTarget(hWnd)) return;

            // The reentrancy guard is there to ignore the echo of our own ClampToZone calls.
            // But if the window is attempting to cover the monitor or maximize, it must not be
            // ignored just because it arrived within the debounce window!
            if (IsSuppressed(hWnd))
            {
                if (!GetWindowRect(hWnd, out var win) ||
                    !ZoneManager.TryGetMonitor(hWnd, out var geo) ||
                    !ZoneManager.NeedsClamp(hWnd, win, geo.Bounds))
                {
                    if (!FullscreenHold.IsChromeless(GetWindowLongPtr(hWnd, GWL_STYLE))) webApps.LeftFullscreen(hWnd);
                    return;
                }
            }

            targetsSeen++;
            Reconcile(hWnd);
        }
        catch (Exception ex)
        {
            // An exception escaping into unmanaged hook dispatch kills the process.
            Log.Write($"callback error: {ex}");
        }
    }

    /// <summary>Decides what, if anything, to do about one window's current state.</summary>
    private void Reconcile(IntPtr hWnd, bool settled = false)
    {
        if (!GetWindowRect(hWnd, out var win)) return;
        if (!ZoneManager.TryGetMonitor(hWnd, out var geo)) return;

        bool dragging = hWnd == dragWindow;
        if (!FullscreenHold.IsChromeless(GetWindowLongPtr(hWnd, GWL_STYLE))) webApps.LeftFullscreen(hWnd);

        if (!ZoneManager.NeedsClamp(hWnd, win, geo.Bounds))
        {
            // Recorded even mid-drag and even with clamping off: this is the rectangle that decides
            // which zone a later maximize lands in, and letting it go stale sends the window back
            // to whichever zone owns the middle of the screen.
            lastNormal[hWnd] = win;
            if (!dragging) KeepOnOneDisplay(hWnd, win, geo);
            return;
        }

        // The user is hand-placing it; do not fight them for it. Remember that we looked away, so
        // the end of the drag can take a second look.
        if (dragging) { dragSawFullscreen = true; return; }

        // Hooks may be up purely to serve drag-to-zone.
        bool webApp = ZoneManager.IsFullscreenWebApp(hWnd);
        if (webApp && !FullscreenHold.Holds(zones.Config.AutoClamp, zones.Config.ClampWebApps,
                allowedToFill.ContainsKey(hWnd), webApps.IsReleased(hWnd)))
        {
            LetGo(hWnd);
            return;
        }
        if (!zones.Config.AutoClamp) return;
        if (MayFill(hWnd))
        {
            LetGo(hWnd);
            return;
        }

        // Both of these are terminal states: the window stays fullscreen, so an unthrottled line
        // here repeats for the life of the window.
        if (zones.IsOptedOut(geo))
        {
            Log.WriteOnce($"optedout:{geo.Device}", $"{geo.Device} is opted out; leaving windows alone");
            return;
        }

        string owner = OwnerProcess(hWnd), cls = ClassNameOf(hWnd);
        if (zones.Config.IsExcluded(owner, cls))
        {
            Log.WriteOnce($"excluded:{hWnd}", $"excluded: {owner} / {cls}");
            return;
        }

        long now = Environment.TickCount64;
        if (webApp) { PutBackWebApp(hWnd, win, geo, owner, settled); return; }

        var (count, windowStart) = clampRate.TryGetValue(hWnd, out var cr) ? cr : (0, now);
        if (now - windowStart > 2_000)
        {
            count = 1;
            windowStart = now;
            clampRate[hWnd] = (count, windowStart);
        }
        else
        {
            count++;
            clampRate[hWnd] = (count, windowStart);
            if (count > MaxRapidClamps)
            {
                Log.WriteOnce($"stubborn:{hWnd}", $"0x{hWnd:X} ({owner}) re-asserted fullscreen {count} times; backing off");
                return;
            }
        }

        fullscreenSeen++;
        Log.Write($"fullscreen-ish: hwnd=0x{hWnd:X} proc={owner} class={cls} rect={win} " +
                  $"monitor={geo.Device} bounds={geo.Bounds} work={geo.Work} " +
                  $"maximized={ZoneManager.IsMaximized(hWnd)} style=0x{GetWindowLongPtr(hWnd, GWL_STYLE):X}");

        var zoneRects = zones.ZonesFor(geo);
        if (zoneRects.Count == 0) { Log.Write($"no zones for {geo.Device}"); return; }

        int index = ZoneManager.PickZoneIndex(zoneRects, ReferenceRect(hWnd, win));
        Log.Write($"  -> zone {index} of {zoneRects.Count}: {zoneRects[index]}");
        Apply(hWnd, zoneRects[index]);
    }

    // ---- fullscreen web apps -----------------------------------------------

    private readonly SettleQueue<IntPtr> pendingWebApps = new(quietMs: 80, limitMs: 400);
    private readonly System.Windows.Forms.Timer webAppSettle = new() { Interval = 20 };
    // Runs only while a window has been refused and input could still bring it back.
    private readonly System.Windows.Forms.Timer webAppRetry = new() { Interval = 200 };
    private IntPtr hookForeground;

    /// <summary>
    /// Something that makes browsers grow their fullscreen windows: the foreground, the work area or
    /// the displays changed, or a window was dragged or resized. Call on the UI thread.
    /// </summary>
    public void NoteCause()
    {
        long now = Environment.TickCount64;
        pendingWebApps.Restart(now);
        foreach (var hWnd in webApps.Cause(now)) QueueWebApp(hWnd);
    }

    private void NoteWork() =>
        webApps.Work(string.Join(";", ZoneManager.AllMonitors().Select(m => $"{m.Device} {m.Bounds} {m.Work}")),
            Environment.TickCount64);

    /// <summary>Not to be moved by anything: the user's own exemption, or a web app we do not clamp.</summary>
    private bool LeaveAlone(IntPtr hWnd) =>
        MayFill(hWnd)
        || (ZoneManager.IsFullscreenWebApp(hWnd)
            && (webApps.IsReleased(hWnd)
                || ((!zones.Config.AutoClamp || webApps.Spent(hWnd)) && Covers(hWnd))));

    private static bool Covers(IntPtr hWnd) =>
        GetWindowRect(hWnd, out var win) && ZoneManager.TryGetMonitor(hWnd, out var geo)
        && ZoneManager.IsBorderlessFullscreen(hWnd, win, geo.Bounds);

    /// <summary>A window left fullscreen is not ours to raise over the taskbar either.</summary>
    private void LetGo(IntPtr hWnd)
    {
        coversTaskbar.TryRemove(hWnd, out _);
        ApplyTopmost(hWnd, false);
    }

    private void QueueWebApp(IntPtr hWnd)
    {
        pendingWebApps.Add(hWnd, Environment.TickCount64);
        webAppSettle.Start();
    }

    private void RetryWebApp()
    {
        if (!webApps.AnyWaitingForInput) { webAppRetry.Stop(); return; }

        var front = GetForegroundWindow();
        if (webApps.WorthAnotherLook(front, LastInputTick())) QueueWebApp(front);
    }

    private void DrainWebApps()
    {
        foreach (var hWnd in pendingWebApps.Take(Environment.TickCount64))
        {
            if (!IsClampTarget(hWnd)) continue;

            try { Reconcile(hWnd, settled: true); }
            catch (Exception ex) { Log.Write($"web app put-back failed: {ex}"); }
        }
        if (pendingWebApps.IsEmpty) webAppSettle.Stop();
    }

    private void PutBackWebApp(IntPtr hWnd, RECT win, MonitorGeometry geo, string owner, bool settled)
    {
        var rects = zones.ZonesFor(geo);
        if (rects.Count == 0) return;

        var zone = rects[ZoneManager.PickZoneIndex(rects, ReferenceRect(hWnd, win))];

        NoteWork();
        uint input = LastInputTick();
        long now = Environment.TickCount64;
        bool foreground = GetForegroundWindow() == hWnd;
        switch (webApps.Grew(hWnd, ZoneManager.IsInPlace(hWnd, win, zone.Rect),
                             win.Equals(geo.Bounds), foreground, settled, input, now))
        {
            // A browser moves its window several times over for one activation. Deciding once that
            // has finished takes them as the single expansion they are.
            case PutBack.Wait:
                QueueWebApp(hWnd);
                break;

            // A click in a page grows the window in one step. Put back before the button comes up,
            // so that lands where it was aimed.
            case PutBack.Quick:
                Log.Write($"fullscreen web app: hwnd=0x{hWnd:X} grew after input -> {zone}");
                pendingWebApps.Remove(hWnd);
                webApps.Answered(hWnd, foreground, input, now);
                Apply(hWnd, zone, quick: true);
                break;

            case PutBack.Move:
                webApps.Answered(hWnd, foreground, input, now);
                Log.Write($"fullscreen web app: hwnd=0x{hWnd:X} proc={owner} rect={win} -> {zone}");
                Apply(hWnd, zone);
                break;

            case PutBack.Refuse:
                LetGo(hWnd);
                bool first = webApps.Refused(hWnd);
                if (webApps.AnyWaitingForInput) webAppRetry.Start();
                if (first)
                    Log.Write(webApps.OverLimit(hWnd)
                        ? $"0x{hWnd:X} ({owner}) grew too often after input; leaving it fullscreen"
                        : $"0x{hWnd:X} ({owner}) grew again with nothing to cause it " +
                          $"(foreground={foreground}); leaving it fullscreen");
                break;
        }
    }

    // ---- keeping windows on one display ------------------------------------

    /// <summary>
    /// Pulls a window that appeared straddling several displays back onto the one it mostly
    /// occupies. Windows the user dragged across a boundary themselves are exempt.
    /// </summary>
    private void KeepOnOneDisplay(IntPtr hWnd, RECT win, MonitorGeometry geo)
    {
        if (!zones.Config.KeepOnOneDisplay) return;
        if (allowedToSpan.ContainsKey(hWnd)) return;
        if (!ZoneManager.SpansDisplays(win, geo)) return;

        // A fullscreen web app is kept in its zone or left alone, and either way not from here: this
        // has no limit on how often it moves a window.
        if (ZoneManager.IsFullscreenWebApp(hWnd)) return;
        if (zones.Config.IsExcluded(OwnerProcess(hWnd), ClassNameOf(hWnd))) return;

        var target = ZoneManager.ContainWithin(win, zones.EffectiveWork(geo));
        Log.Write($"spanning: 0x{hWnd:X} {ClassNameOf(hWnd)} {win} -> {target} on {geo.Device}");
        Apply(hWnd, new Zone(target, CoverTaskbar: false));
    }

    /// <summary>Lets a window straddle displays for the rest of its life, or takes that back.</summary>
    public bool ToggleSpanAllowed(IntPtr hWnd)
    {
        if (allowedToSpan.TryRemove(hWnd, out _)) return false;
        allowedToSpan[hWnd] = 0;
        return true;
    }

    /// <summary>
    /// Lets a window fill its whole display when it goes fullscreen, for the rest of its life, or
    /// takes that back. Takes effect at once on a window that is fullscreen already.
    /// </summary>
    public bool ToggleFillAllowed(IntPtr hWnd)
    {
        if (allowedToFill.TryRemove(hWnd, out _))
        {
            webApps.LeftFullscreen(hWnd);
            Reconcile(hWnd);
            return false;
        }

        allowedToFill[hWnd] = 0;
        pendingVerify.TryRemove(hWnd, out _);
        pendingWebApps.Remove(hWnd);
        foreach (var key in allowedToFill.Keys)
            if (!IsWindow(key)) allowedToFill.TryRemove(key, out _);
        if (FullscreenHold.IsChromeless(GetWindowLongPtr(hWnd, GWL_STYLE))) LetGo(hWnd);

        // Only a fullscreen web app is known to want the whole display. Any other borderless
        // window may simply be small, and waits until it next goes fullscreen.
        if (ZoneManager.IsFullscreenWebApp(hWnd)
            && ZoneManager.TryGetMonitor(hWnd, out var geo))
        {
            Touch(hWnd);
            SetWindowPos(hWnd, HWND_TOP, geo.Bounds.Left, geo.Bounds.Top, geo.Bounds.Width, geo.Bounds.Height,
                SWP_NOACTIVATE | SWP_NOZORDER | SWP_FRAMECHANGED);
        }
        return true;
    }

    private void QueueShow(IntPtr hWnd)
    {
        if (!zones.Config.KeepOnOneDisplay) return;

        pendingShow[hWnd] = Environment.TickCount64 + SettleMs;
        settle.Start();
    }

    /// <summary>
    /// Re-examines recently shown windows once they have settled. Checking on the SHOW event itself
    /// catches apps mid-layout and starts a tug of war over their own opening position.
    /// </summary>
    private void DrainPendingShow()
    {
        long now = Environment.TickCount64;

        foreach (var entry in pendingShow)
        {
            if (now < entry.Value) continue;
            if (!pendingShow.TryRemove(entry.Key, out _)) continue;

            var hWnd = entry.Key;
            if (!IsClampTarget(hWnd)) continue;

            try { Reconcile(hWnd); }
            catch (Exception ex) { Log.Write($"settle reconcile failed: {ex}"); }
        }

        if (pendingShow.IsEmpty) settle.Stop();
    }

    /// <summary>Second look at a window whose fullscreen transition happened during its own drag.</summary>
    private void ReconcileAfterDrag()
    {
        var hWnd = postDragWindow;
        postDragWindow = IntPtr.Zero;

        if (hWnd == IntPtr.Zero || !IsClampTarget(hWnd)) return;
        try { Reconcile(hWnd); }
        catch (Exception ex) { Log.Write($"post-drag reconcile failed: {ex}"); }
    }

    /// <summary>
    /// Places every open window into its zone, once, on request. Deliberately not automatic: doing
    /// this at startup or on every settings change would restore maximized windows and drag a
    /// fullscreen game out of its display the moment anyone touched a spinner.
    /// </summary>
    public int ArrangeAll() => Arrange(null);

    /// <summary>
    /// Re-places only the windows sitting in <paramref name="area"/>. Used when a bar grows into
    /// space a window already occupies: the zone shrinks, but the windows in it do not follow of
    /// their own accord, so the bar ends up drawn over them.
    /// </summary>
    public int ArrangeOverlapping(RECT area) => Arrange(area);

    // ---- putting windows back ----------------------------------------------

    /// <summary>
    /// What each window looked like before ScweenSpit first moved it, so standing down can put it
    /// back. Only the first sighting is kept: every clamp after that is a rectangle of ours, and
    /// recording those would hand back a zone.
    /// </summary>
    private readonly ConcurrentDictionary<IntPtr, (RECT Rect, bool Maximised)> beforeUs = new();

    private void Remember(IntPtr hWnd, RECT zone)
    {
        if (beforeUs.ContainsKey(hWnd)) return;
        if (!GetWindowRect(hWnd, out var rect)) return;

        // A fullscreen web app's rectangle is the display, not a size it had. Its last ordinary one
        // is what to give back; one never seen at an ordinary size gets its zone.
        if (ZoneManager.IsFullscreenWebApp(hWnd))
        {
            beforeUs[hWnd] = (lastNormal.TryGetValue(hWnd, out var normal) ? normal : zone, false);
            return;
        }

        // Maximised is worth its own bit: a maximised window's rectangle is the whole display plus
        // its invisible border, and putting that back as a plain rectangle gives a window that looks
        // maximised, is not, and has its edges hanging off the screen.
        beforeUs[hWnd] = (rect, ZoneManager.IsMaximized(hWnd));
    }

    /// <summary>
    /// Puts every window we moved back the size and place it was. Returns how many were still there
    /// to put back.
    ///
    /// This is what standing down means to somebody looking at the screen. Turning off the clamp
    /// stops new windows being placed in zones and leaves every window already in one exactly where
    /// it is — which is not "back to normal" by any reading of it.
    /// </summary>
    public int PutWindowsBack()
    {
        int moved = 0;

        foreach (var (hWnd, was) in beforeUs)
        {
            if (!IsWindow(hWnd) || !IsWindowVisible(hWnd)) continue;

            Touch(hWnd);

            // Always-on-top goes with it. A window we raised over the taskbar and then left there
            // is the one that cannot be brought to the front by clicking anything.
            if ((GetWindowLongPtr(hWnd, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0)
                ZoneManager.SetTopmost(hWnd, false);

            if (ZoneManager.IsFullscreenWebApp(hWnd))
            {
                // Still fullscreen as far as its browser knows, so its old size would leave it
                // small and without a title bar. An ordinary move comes out as the whole display.
                // Released first, or the clamp would undo this; kept on record, because its own
                // size has not been given back yet.
                LetGo(hWnd);
                if (Running) webApps.Release(hWnd);
                pendingWebApps.Remove(hWnd);
                if (ZoneManager.TryGetMonitor(hWnd, out var geo))
                    SetWindowPos(hWnd, HWND_TOP, geo.Bounds.Left, geo.Bounds.Top, geo.Bounds.Width,
                        geo.Bounds.Height, SWP_NOACTIVATE | SWP_NOZORDER);
                moved++;
                continue;
            }

            if (was.Maximised) ShowWindow(hWnd, SW_SHOWMAXIMIZED);
            else if (!ZoneManager.ClampToZone(hWnd, was.Rect)) continue;

            lastNormal.TryRemove(hWnd, out _);
            moved++;
        }

        foreach (var hWnd in beforeUs.Keys)
            if (!ZoneManager.IsFullscreenWebApp(hWnd)) beforeUs.TryRemove(hWnd, out _);
        Log.Write($"put {moved} window(s) back where they were");
        return moved;
    }

    /// <summary>
    /// Takes always-on-top off every ordinary window that has it, and reports how many.
    ///
    /// For the leftovers of a run that was killed: those windows are still above everything, this
    /// process has no record of them, and the symptom — an application that will not come to the
    /// front until whatever is over it is minimised — gives no hint of the cause. Deliberately not
    /// automatic, because a window somebody pinned on purpose looks exactly the same from here.
    /// </summary>
    public static int DropAllTopmost()
    {
        int dropped = 0;

        foreach (var window in WindowList.Enumerate())
        {
            var hWnd = window.Handle;
            if ((GetWindowLongPtr(hWnd, GWL_EXSTYLE) & WS_EX_TOPMOST) == 0) continue;
            if (!IsClampTarget(hWnd)) continue;

            ZoneManager.SetTopmost(hWnd, false);
            Log.Write($"dropped always-on-top from {window.Process}: {window.Title}");
            dropped++;
        }

        return dropped;
    }

    // ---- live divider drag -------------------------------------------------

    /// <summary>
    /// Which zone each window on a display was filling when a divider drag began, so the drag can
    /// resize them with it.
    ///
    /// Remembered rather than re-decided each frame, because the alternative is asking "which zone
    /// is this window in now?" while the boundary is sliding under it — and a window straddling the
    /// divider would hop across to the other side halfway through the drag.
    /// </summary>
    private readonly Dictionary<IntPtr, int> following = [];

    /// <summary>How far off a zone a window may be and still count as filling it.</summary>
    private const int FillsTolerance = 12;

    public void BeginZonePreview(MonitorGeometry geo)
    {
        following.Clear();

        var rects = zones.ZonesFor(geo);
        if (rects.Count == 0) return;

        foreach (var window in WindowList.Enumerate(geo.Device))
        {
            var hWnd = window.Handle;
            if (!IsClampTarget(hWnd)) continue;
            if (zones.Config.IsExcluded(OwnerProcess(hWnd), ClassNameOf(hWnd))) continue;
            if (LeaveAlone(hWnd)) continue;
            if (!GetWindowRect(hWnd, out var rect)) continue;

            var painted = ZoneManager.TryGetPaintedRect(hWnd, out var p) ? p : rect;
            int index = ZoneManager.PickZoneIndex(rects, ReferenceRect(hWnd, rect));

            // Only the windows already filling a zone. One left at some size of its own is not
            // "in" a zone in any sense the user would recognise, and dragging a divider is no
            // reason to seize it.
            if (!Fills(painted, rects[index].Rect) && !Fills(rect, rects[index].Rect)) continue;

            following[hWnd] = index;
        }

        if (following.Count > 0) Log.Write($"divider drag on {geo.Device}: {following.Count} window(s) following");
    }

    /// <summary>Moves the remembered windows to wherever their zone is now.</summary>
    public void PreviewZones(MonitorGeometry geo)
    {
        if (following.Count == 0) return;

        var rects = zones.ZonesFor(geo);
        if (rects.Count == 0) return;

        foreach (var (hWnd, index) in following)
        {
            if (index >= rects.Count || !IsWindow(hWnd) || LeaveAlone(hWnd)) continue;
            Apply(hWnd, rects[index]);
        }
    }

    public void EndZonePreview() => following.Clear();

    /// <summary>
    /// Re-fits windows that are currently filling a zone ScweenSpit placed them in. Called when
    /// zone geometry or taskbar-covering settings change so existing zoned windows adjust at once
    /// without seizing unrelated floating windows.
    /// </summary>
    public int ReflowManagedWindows()
    {
        int moved = 0;

        foreach (var window in WindowList.Enumerate())
        {
            var hWnd = window.Handle;
            if (!lastNormal.TryGetValue(hWnd, out var prev)) continue;
            if (!IsClampTarget(hWnd)) continue;
            if (zones.Config.IsExcluded(OwnerProcess(hWnd), ClassNameOf(hWnd))) continue;
            if (LeaveAlone(hWnd)) continue;
            if (!GetWindowRect(hWnd, out var rect)) continue;

            var painted = ZoneManager.TryGetPaintedRect(hWnd, out var p) ? p : rect;
            if (!Fills(painted, prev) && !Fills(rect, prev)) continue;
            if (!ZoneManager.TryGetMonitor(hWnd, out var geo) || zones.IsOptedOut(geo)) continue;

            var rects = zones.ZonesFor(geo);
            if (rects.Count == 0) continue;

            Apply(hWnd, rects[ZoneManager.PickZoneIndex(rects, prev)]);
            moved++;
        }

        return moved;
    }

    /// <summary>
    /// Whether a window is sitting in a zone rather than merely overlapping it. Loose, because a
    /// clamped window's frame carries an invisible resize border that puts its reported rectangle a
    /// few pixels outside the zone it was placed in.
    /// </summary>
    private static bool Fills(RECT window, RECT zone) =>
        Math.Abs(window.Left - zone.Left) <= FillsTolerance
        && Math.Abs(window.Top - zone.Top) <= FillsTolerance
        && Math.Abs(window.Right - zone.Right) <= FillsTolerance
        && Math.Abs(window.Bottom - zone.Bottom) <= FillsTolerance;

    private int Arrange(RECT? within)
    {
        int moved = 0;

        foreach (var window in WindowList.Enumerate())
        {
            var hWnd = window.Handle;
            if (!IsClampTarget(hWnd)) continue;
            if (zones.Config.IsExcluded(OwnerProcess(hWnd), ClassNameOf(hWnd))) continue;
            if (LeaveAlone(hWnd)) continue;
            if (!GetWindowRect(hWnd, out var rect)) continue;
            var painted = ZoneManager.TryGetPaintedRect(hWnd, out var p) ? p : rect;
            if (within is { } area && ZoneManager.OverlapArea(painted, area) <= 0) continue;
            if (!ZoneManager.TryGetMonitor(hWnd, out var geo) || zones.IsOptedOut(geo)) continue;

            var rects = zones.ZonesFor(geo);
            if (rects.Count == 0) continue;

            Apply(hWnd, rects[ZoneManager.PickZoneIndex(rects, ReferenceRect(hWnd, rect))]);
            moved++;
        }

        Log.Write($"arrange{(within is null ? "" : " (overlapping)")}: {moved} window(s) placed");
        return moved;
    }

    // ---- drag to zone ------------------------------------------------------

    private void DragBegin(IntPtr hWnd)
    {
        if (!zones.Config.DragToZone || Overlay is null) return;
        if (!IsClampTarget(hWnd)) return;
        if (zones.Config.IsExcluded(OwnerProcess(hWnd), ClassNameOf(hWnd))) return;

        // Ask the window itself what is under the cursor: a sizing border means the user is
        // resizing, and snapping that to a zone on mouse-up would destroy the resize. Testing
        // "did the size change?" instead would break maximized and cross-DPI drags, which change
        // size legitimately.
        if (GetCursorPos(out var start) && IsOnSizingBorder(hWnd, start)) return;

        dragWindow = hWnd;
        pendingVerify.TryRemove(hWnd, out _);
        anchorZone = -1;
        dragDevice = "";
        dragTarget = null;
        dragSawFullscreen = false;

        // A deliberately pinned overlay must come back when the drag preview goes away.
        pinnedOverlay = Overlay is { Visible: true, Mode: OverlayMode.Display };

        GetWindowRect(hWnd, out dragStartRect);
        dragTick.Start();
    }

    /// <summary>
    /// Polled rather than event-driven: the cursor moves far more smoothly than LOCATIONCHANGE
    /// arrives, and the highlight has to follow the cursor rather than the window.
    /// </summary>
    private void DragUpdate()
    {
        if (dragWindow == IntPtr.Zero || Overlay is null) { dragTick.Stop(); return; }

        // A process that dies inside its own move loop never sends MOVESIZEEND, which would leave
        // this timer running forever, re-showing a full-screen overlay on every modifier press.
        if (!IsWindow(dragWindow) || !zones.Config.DragToZone) { CancelDrag(); return; }

        // Never fight a deliberately opened overlay.
        if (Overlay.Visible && Overlay.Mode == OverlayMode.Edit) return;

        // The modifier is a live gate: release it mid-drag and the overlay gets out of the way.
        if (!ModifierHeld(zones.Config.DragModifier)) { HideDragOverlay(); ClearDragTarget(); return; }

        if (!GetCursorPos(out var cursor)) { ClearDragTarget(); return; }
        if (!ZoneManager.TryGetMonitorAt(cursor, out var geo)) { ClearDragTarget(); return; }

        // A monitor opted out of zoning must not inherit the last target from another one.
        if (zones.IsOptedOut(geo)) { ClearDragTarget(); return; }

        var rects = zones.ZonesFor(geo);
        if (rects.Count == 0) { ClearDragTarget(); return; }

        // Nearest rather than exact: with Padding on, the gutters between zones belong to no zone,
        // and losing the target every time the cursor crosses one makes the gesture feel broken.
        int hit = ZoneManager.ZoneAtOrNearest(rects, cursor);

        if (!Overlay.Visible || Overlay.Mode != OverlayMode.Drag) Overlay.Show(zones, OverlayMode.Drag);

        if (anchorZone < 0 || dragDevice != geo.Device) { anchorZone = hit; dragDevice = geo.Device; }

        // Holding the span modifier grows the target across every zone between anchor and cursor.
        bool span = SpanHeld(zones.Config.SpanModifier) && anchorZone < rects.Count;
        dragTarget = span ? ZoneManager.Union(rects[anchorZone], rects[hit]) : rects[hit];
        if (!span) anchorZone = hit;

        Overlay.Highlight(geo.Device, dragTarget?.Rect);
    }

    private void ClearDragTarget()
    {
        dragTarget = null;
        anchorZone = -1;
        Overlay?.Highlight("", null);   // clears every monitor; Hide() would tear down all modes
    }

    /// <summary>
    /// Hides the overlay only if it is the drag preview, and puts back a pinned Win+Alt+Z overlay
    /// that the preview replaced. Not restored on teardown: the hooks are going down with it.
    /// </summary>
    private void HideDragOverlay(bool restorePinned = true)
    {
        if (Overlay is not { Visible: true, Mode: OverlayMode.Drag }) return;

        Overlay.Hide();
        if (restorePinned && pinnedOverlay) Overlay.Show(zones, OverlayMode.Display);
    }

    private void CancelDrag()
    {
        dragTick.Stop();
        dragWindow = IntPtr.Zero;
        dragTarget = null;
        anchorZone = -1;
        dragDevice = "";
        dragSawFullscreen = false;
        pinnedOverlay = false;
        postDrag.Stop();
        postDragWindow = IntPtr.Zero;
        HideDragOverlay(restorePinned: false);
    }

    private void DragEnd(IntPtr hWnd)
    {
        var target = dragTarget;
        var dragged = dragWindow;

        bool sawFullscreen = dragSawFullscreen;

        dragTick.Stop();
        dragWindow = IntPtr.Zero;
        dragTarget = null;
        anchorZone = -1;
        dragSawFullscreen = false;
        HideDragOverlay();
        pinnedOverlay = false;

        // Whatever else happens, a boundary crossed by hand is a decision, not an accident.
        if (dragged != IntPtr.Zero && dragged == hWnd
            && GetWindowRect(hWnd, out var dropped) && ZoneManager.TryGetMonitor(hWnd, out var onto)
            && ZoneManager.SpansDisplays(dropped, onto))
        {
            allowedToSpan[hWnd] = 0;
            Log.Write($"0x{hWnd:X} dragged across displays; allowed to span");
        }

        if (dragged == IntPtr.Zero || dragged != hWnd || target is null)
        {
            ArmPostDrag(dragged, sawFullscreen);
            return;
        }
        if (!ModifierHeld(zones.Config.DragModifier)) { ArmPostDrag(dragged, sawFullscreen); return; }

        // A resize is not a move: only snap when the window actually travelled.
        if (GetWindowRect(hWnd, out var now) && now.Left == dragStartRect.Left && now.Top == dragStartRect.Top
            && now.Width == dragStartRect.Width && now.Height == dragStartRect.Height)
            return;

        Log.Write($"drag-to-zone: 0x{hWnd:X} -> {target.Value}");
        Apply(hWnd, target.Value);
    }

    /// <summary>
    /// Schedules a second look at a window that went fullscreen during its own drag — Aero-snapping
    /// it to the top edge, for instance. The drag guard deliberately ignored that transition, and
    /// no further event is guaranteed to arrive.
    /// </summary>
    private void ArmPostDrag(IntPtr hWnd, bool sawFullscreen)
    {
        if (!sawFullscreen || hWnd == IntPtr.Zero || !zones.Config.AutoClamp) return;

        postDragWindow = hWnd;
        postDrag.Stop();
        postDrag.Start();
    }

    /// <summary>A gate: "None" means no key is required, so it is always satisfied.</summary>
    private static bool ModifierHeld(string name)
    {
        var vk = SplitConfig.ModifierKey(name);
        return vk is null || IsKeyDown(vk.Value);
    }

    /// <summary>
    /// An opt-in: "None" means never, not always. Spanning every drag because the span modifier
    /// reads as "off" would be the exact opposite of what the setting says.
    /// </summary>
    private static bool SpanHeld(string name) =>
        SplitConfig.ModifierKey(name) is { } vk && IsKeyDown(vk);

    /// <summary>
    /// Which rectangle should decide the zone: the last normal position if we saw one, else the
    /// pre-maximize rectangle, else the window as it stands (whole-monitor, so centre-of-screen).
    /// </summary>
    private RECT ReferenceRect(IntPtr hWnd, RECT win)
    {
        if (lastNormal.TryGetValue(hWnd, out var normal)) return normal;
        return ZoneManager.TryGetRestoreRect(hWnd, out var restore) ? restore : win;
    }

    /// <summary>Stamps the reentrancy guard, then moves the window. The order matters.</summary>
    public void Apply(IntPtr hWnd, Zone zone, bool quick = false)
    {
        if (MayFill(hWnd)) return;
        bool webApp = ZoneManager.IsFullscreenWebApp(hWnd);
        if (webApp) webApps.Moved(hWnd);

        Remember(hWnd, zone.Rect);
        Touch(hWnd);

        // Z-order is decided even when the rectangle is already right: a window can be in the
        // correct place and still be sitting underneath the taskbar.
        if (zone.CoverTaskbar) coversTaskbar[hWnd] = 0; else coversTaskbar.TryRemove(hWnd, out _);

        if (!ZoneManager.ClampToZone(hWnd, zone.Rect, quick))
        {
            RefreshTopmost(reassert: true);
            Log.Write("  -> ClampToZone declined (already in place?)");
            return;
        }
        clamps++;
        RefreshTopmost(reassert: true);

        // The window now lives here and is no longer fullscreen, so this IS its last normal
        // position. Without this the next maximize resolves against the pre-move rectangle and
        // flies back to the zone it came from, permanently.
        lastNormal[hWnd] = zone.Rect;
        Touch(hWnd); // restamp: the move itself is about to echo back as LOCATIONCHANGE

        // No re-checking a web app: that would be the second attempt it is not to get.
        if (webApp) { pendingVerify.TryRemove(hWnd, out _); return; }

        int attempts = pendingVerify.TryGetValue(hWnd, out var pv) ? pv.Attempts + 1 : 1;
        pendingVerify[hWnd] = (zone, attempts, Environment.TickCount64 + zones.Config.DebounceMs + 60);
        verify.Start();
    }

    /// <summary>
    /// Re-checks windows that recently transitioned to fullscreen or maximize.
    /// Apps like Chrome often re-assert their fullscreen size multiple times during their
    /// transition sequence. Bounded re-checking clamps them until they settle.
    /// </summary>
    private void DrainVerify()
    {
        long now = Environment.TickCount64;

        foreach (var (hWnd, state) in pendingVerify)
        {
            if (now < state.CheckAt) continue;

            if (!IsWindow(hWnd) || !IsClampTarget(hWnd) || ZoneManager.IsFullscreenWebApp(hWnd))
            {
                pendingVerify.TryRemove(hWnd, out _);
                continue;
            }

            if (!GetWindowRect(hWnd, out var win) ||
                !ZoneManager.TryGetMonitor(hWnd, out var geo) ||
                !ZoneManager.NeedsClamp(hWnd, win, geo.Bounds))
            {
                // Window is safely sitting in its zone or does not need clamp.
                pendingVerify.TryRemove(hWnd, out _);
                continue;
            }

            if (state.Attempts >= MaxRapidClamps)
            {
                Log.WriteOnce($"verify_stubborn:{hWnd}", $"0x{hWnd:X} ({OwnerProcess(hWnd)}) still fullscreen after {state.Attempts} re-checks; giving up");
                pendingVerify.TryRemove(hWnd, out _);
                continue;
            }

            Log.Write($"re-verify 0x{hWnd:X} (attempt {state.Attempts} of {MaxRapidClamps}): still fullscreen, re-clamping");
            Touch(hWnd);
            if (ZoneManager.ClampToZone(hWnd, state.Zone.Rect))
            {
                clamps++;
                lastNormal[hWnd] = state.Zone.Rect;
            }
            RefreshTopmost(reassert: true);
            Touch(hWnd);

            pendingVerify[hWnd] = (state.Zone, state.Attempts + 1, now + zones.Config.DebounceMs + 60);
        }

        if (pendingVerify.IsEmpty) verify.Stop();
    }

    /// <summary>Process name that owns a window, or "?" if it cannot be resolved.</summary>
    public static string OwnerProcessOf(IntPtr hWnd)
    {
        try
        {
            GetWindowThreadProcessId(hWnd, out uint pid);
            if (pid == 0) return "?";
            using var proc = System.Diagnostics.Process.GetProcessById((int)pid);
            return proc.ProcessName;
        }
        catch { return "?"; }
    }

    public static string OwnerProcess(IntPtr hWnd) => owners.GetOrAdd(hWnd, OwnerProcessOf);

    /// <summary>
    /// Drops any scheduled follow-up work.
    /// </summary>
    public void CancelPending()
    {
        verify.Stop();
        pendingVerify.Clear();
        postDrag.Stop();
        postDragWindow = IntPtr.Zero;
        pendingShow.Clear();
        settle.Stop();
    }

    /// <summary>Periodic one-liner: the fastest way to see which stage is starving.</summary>
    private void Heartbeat()
    {
        long now = Environment.TickCount64;
        if (now - lastBeat < 5_000) return;
        lastBeat = now;
        Log.Write($"[beat] events={eventsSeen} targets={targetsSeen} fullscreen={fullscreenSeen} clamps={clamps} " +
                  $"hooks={(Healthy ? "up" : Running ? "PARTIAL" : "DOWN")}");
    }

    private bool HasTaskbarToCover(IntPtr hWnd)
    {
        if (!zones.Config.HideWindowsTaskbar) return true;
        if (!zones.Config.ShowBars) return false;
        return ZoneManager.TryGetMonitor(hWnd, out var geo) && zones.Config.Bars.ContainsKey(geo.Device);
    }

    /// <summary>
    /// Raises a window over the taskbar, or puts it back. Only ever undone for windows this app
    /// raised: an app that was already always-on-top for its own reasons keeps that.
    /// </summary>
    private void ApplyTopmost(IntPtr hWnd, bool wanted, bool reassert = false)
    {
        bool have = madeTopmost.ContainsKey(hWnd);
        if (wanted == have && !(wanted && reassert)) return;

        ZoneManager.SetTopmost(hWnd, wanted);
        if (wanted) madeTopmost[hWnd] = 0;
        else madeTopmost.TryRemove(hWnd, out _);
    }

    /// <summary>
    /// Keeps a taskbar-covering window above the taskbar unless another active window overlapping
    /// its zone is in front. Also covers ScweenSpit's own taskbar when the Windows taskbar is hidden.
    /// Steps back while a screen-capture overlay is up so nothing is raised in front of the snip.
    /// </summary>
    public void RefreshTopmost(bool reassert = false, IntPtr overlay = default)
    {
        if (coversTaskbar.IsEmpty && madeTopmost.IsEmpty) return;

        if (overlay == IntPtr.Zero) overlay = ScreenCaptureOverlay();
        if (overlay != IntPtr.Zero)
        {
            hadCaptureOverlay = true;
            foreach (var hWnd in madeTopmost.Keys)
                if (!IsWindow(hWnd)) madeTopmost.TryRemove(hWnd, out _);
                else PlaceBelowOverlay(hWnd, overlay);
            return;
        }
        if (hadCaptureOverlay) { hadCaptureOverlay = false; reassert = true; }

        var foreground = GetForegroundWindow();
        RECT fgRect = default;
        bool hasFgRect = foreground != IntPtr.Zero && IsClampTarget(foreground)
                      && ZoneManager.TryGetPaintedRect(foreground, out fgRect);

        foreach (var hWnd in coversTaskbar.Keys)
        {
            if (!IsWindow(hWnd))
            {
                coversTaskbar.TryRemove(hWnd, out _);
                madeTopmost.TryRemove(hWnd, out _);
                continue;
            }

            bool anythingToCover = HasTaskbarToCover(hWnd);
            bool blockedByForeground = foreground != hWnd && hasFgRect
                && ZoneManager.TryGetPaintedRect(hWnd, out var winRect)
                && ZoneManager.OverlapArea(winRect, fgRect) > 0;

            ApplyTopmost(hWnd, anythingToCover && (hWnd == foreground || !blockedByForeground), reassert);
        }

        // Anything we raised that is no longer in such a zone goes back regardless.
        foreach (var hWnd in madeTopmost.Keys)
            if (!coversTaskbar.ContainsKey(hWnd)) ApplyTopmost(hWnd, false);
    }

    /// <summary>Drops every window we raised back to normal z-order.</summary>
    private void RestoreTopmost()
    {
        foreach (var hWnd in madeTopmost.Keys)
        {
            if (IsWindow(hWnd)) ZoneManager.SetTopmost(hWnd, false);
            madeTopmost.TryRemove(hWnd, out _);
        }
    }

    // ---- reentrancy guard --------------------------------------------------

    private void Touch(IntPtr hWnd) => recent[hWnd] = Environment.TickCount64;

    private bool IsSuppressed(IntPtr hWnd)
    {
        long now = Environment.TickCount64;

        if (now - lastPrune > PruneIntervalMs)
        {
            lastPrune = now;
            long retain = RetainMs;
            foreach (var kv in recent)
                if (now - kv.Value > retain) recent.TryRemove(kv.Key, out _);
            foreach (var key in lastNormal.Keys)
                if (!IsWindow(key)) lastNormal.TryRemove(key, out _);
            foreach (var key in owners.Keys)
                if (!IsWindow(key)) owners.TryRemove(key, out _);
            foreach (var key in allowedToSpan.Keys)
                if (!IsWindow(key)) allowedToSpan.TryRemove(key, out _);
            foreach (var key in allowedToFill.Keys)
                if (!IsWindow(key)) allowedToFill.TryRemove(key, out _);
            foreach (var key in webApps.Windows)
                if (!IsWindow(key)) webApps.Forget(key);
            foreach (var key in madeTopmost.Keys)
                if (!IsWindow(key)) madeTopmost.TryRemove(key, out _);

            foreach (var key in beforeUs.Keys)
                if (!IsWindow(key)) beforeUs.TryRemove(key, out _);
            foreach (var key in coversTaskbar.Keys)
                if (!IsWindow(key)) coversTaskbar.TryRemove(key, out _);
            foreach (var key in pendingVerify.Keys)
                if (!IsWindow(key)) pendingVerify.TryRemove(key, out _);
            foreach (var key in clampRate.Keys)
                if (!IsWindow(key)) clampRate.TryRemove(key, out _);
        }

        // WINEVENT_SKIPOWNPROCESS does not help here: we move *other* processes' windows,
        // so their LOCATIONCHANGE comes straight back at us.
        return recent.TryGetValue(hWnd, out long stamp) && now - stamp < zones.Config.DebounceMs;
    }

    // ---- screen-capture overlays -------------------------------------------

    private static Func<IntPtr, bool>? isManagedTopmost;
    private static IntPtr cachedOverlay;
    private static long cachedOverlayAt = -1_000;

    /// <summary>
    /// Window handle of an active screen-capture overlay (Win+Shift+S), or <see cref="IntPtr.Zero"/>.
    /// Sweeps top-level windows at most once per 400 ms tick and caches the result in between.
    /// </summary>
    public static IntPtr ScreenCaptureOverlay()
    {
        long now = Environment.TickCount64;
        if (now - cachedOverlayAt < 400)
            return cachedOverlay != IntPtr.Zero && IsWindow(cachedOverlay) && IsWindowVisible(cachedOverlay) && !IsCloaked(cachedOverlay)
                ? cachedOverlay : IntPtr.Zero;

        cachedOverlayAt = now;
        IntPtr found = IntPtr.Zero;
        List<MonitorGeometry>? monitors = null;

        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd) || IsIconic(hWnd)) return true;
            if ((GetWindowLongPtr(hWnd, GWL_EXSTYLE) & WS_EX_TOPMOST) == 0) return true;
            if (isManagedTopmost?.Invoke(hWnd) == true) return true;
            if (!GetWindowRect(hWnd, out var rect) || rect.Width < 200 || rect.Height < 200) return true;
            if (IsCloaked(hWnd)) return true;

            string proc = OwnerProcess(hWnd);
            if (!ScreenCaptureProcesses.Contains(proc)) return true;
            if (proc.Equals("SnippingTool", StringComparison.OrdinalIgnoreCase) &&
                ((GetWindowLongPtr(hWnd, GWL_STYLE) & (WS_CAPTION | WS_THICKFRAME)) != 0 ||
                 !CoversAnyMonitor(rect, monitors ??= ZoneManager.AllMonitors())))
                return true;

            found = hWnd;
            return true;
        }, IntPtr.Zero);

        return cachedOverlay = found;
    }

    private static bool CoversAnyMonitor(RECT r, List<MonitorGeometry> monitors) =>
        monitors.Any(m => r.Left <= m.Bounds.Left + OverlaySlack && r.Top <= m.Bounds.Top + OverlaySlack &&
                          r.Right >= m.Bounds.Right - OverlaySlack && r.Bottom >= m.Bounds.Bottom - OverlaySlack);

    private static bool IsAbove(IntPtr hWnd, IntPtr anchor)
    {
        for (int steps = 0; (anchor = GetWindow(anchor, GW_HWNDPREV)) != IntPtr.Zero && steps < 1024; steps++)
            if (anchor == hWnd) return true;
        return false;
    }

    /// <summary>
    /// Places <paramref name="hWnd"/> immediately behind <paramref name="overlay"/> without
    /// activating either window or dropping always-on-top. No-op when <paramref name="hWnd"/> is
    /// already behind <paramref name="overlay"/>.
    /// </summary>
    public static bool PlaceBelowOverlay(IntPtr hWnd, IntPtr overlay) =>
        hWnd != IntPtr.Zero && overlay != IntPtr.Zero && hWnd != overlay &&
        IsWindow(hWnd) && IsWindow(overlay) && IsAbove(hWnd, overlay) &&
        SetWindowPos(hWnd, overlay, 0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | ZoneManager.QuietFlag(hWnd));

    // ---- filtering ---------------------------------------------------------

    public static bool IsClampTarget(IntPtr hWnd)
    {
        if (!IsWindow(hWnd) || !IsWindowVisible(hWnd)) return false;

        // A minimized window still reports visible, but its rectangle is the iconic (-32000,-32000)
        // placeholder. Recording that as a last-known position resolves every later maximize to
        // zone 0, and nothing ever heals it.
        if (IsIconic(hWnd)) return false;
        if (GetAncestor(hWnd, GA_ROOT) != hWnd) return false;      // not a top-level window

        long style = GetWindowLongPtr(hWnd, GWL_STYLE);
        if ((style & WS_CHILD) != 0) return false;

        long exStyle = GetWindowLongPtr(hWnd, GWL_EXSTYLE);
        if ((exStyle & WS_EX_TOOLWINDOW) != 0) return false;

        if (IgnoredClasses.Contains(ClassNameOf(hWnd))) return false;
        if (IsCloaked(hWnd)) return false;                          // phantom UWP windows

        return true;
    }
}
