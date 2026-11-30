using static ScweenSpit.Native;

namespace ScweenSpit;

public readonly record struct MonitorGeometry(string Device, RECT Work, RECT Bounds, bool IsPrimary = false)
{
    /// <summary>Something a person can match to a physical screen: "primary", or where it sits.</summary>
    public string Describe() =>
        IsPrimary ? "primary" : $"at {Bounds.Left},{Bounds.Top}";
}

/// <summary>A materialised zone: where it is, and whether windows in it sit over the taskbar.</summary>
public readonly record struct Zone(RECT Rect, bool CoverTaskbar)
{
    public override string ToString() => CoverTaskbar ? $"{Rect} [over taskbar]" : Rect.ToString();
}

/// <summary>Screen geometry, split math and the window clamp itself.</summary>
/// <summary>Geometry helpers that read better as extensions.</summary>
static class RectExtensions
{
    /// <summary>
    /// Grows a zone out over the taskbar on the sides where it already reaches the edge of the work
    /// area, leaving internal edges alone. Measuring the whole zone against the monitor instead
    /// would shift the divider it shares with its neighbours whenever the taskbar is not at the
    /// bottom — the two zones would no longer meet.
    /// </summary>
    public static RECT ExtendedTo(this RECT rect, FracRect f, RECT bounds)
    {
        const double edge = 0.001;
        return new RECT
        {
            Left   = f.L <= edge     ? bounds.Left   : rect.Left,
            Top    = f.T <= edge     ? bounds.Top    : rect.Top,
            Right  = f.R >= 1 - edge ? bounds.Right  : rect.Right,
            Bottom = f.B >= 1 - edge ? bounds.Bottom : rect.Bottom,
        };
    }
}

public sealed class ZoneManager(SplitConfig config)
{
    /// <summary>Slack (px) for "already where we want it" and "covers the whole monitor" tests.</summary>
    private const int Tolerance = 2;
    private const int CoverSlack = 4;

    public SplitConfig Config { get; set; } = config;

    private static bool monitorInfoFailureLogged;

    // ---- monitors ----------------------------------------------------------

    public static bool TryGetMonitor(IntPtr hWnd, out MonitorGeometry geo)
    {
        var hMon = MonitorFromWindow(hWnd, MONITOR_DEFAULTTONEAREST);
        return TryGetMonitorInfo(hMon, out geo);
    }

    public static bool TryGetMonitorInfo(IntPtr hMonitor, out MonitorGeometry geo)
    {
        geo = default;
        if (hMonitor == IntPtr.Zero) return false;

        var mi = new MONITORINFOEX { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFOEX>() };
        if (!GetMonitorInfo(hMonitor, ref mi))
        {
            // A wrong cbSize is the classic cause here, and it would silently kill every clamp.
            if (!monitorInfoFailureLogged)
            {
                monitorInfoFailureLogged = true;
                Log.Write($"GetMonitorInfo FAILED (cbSize={mi.cbSize}, " +
                          $"err={System.Runtime.InteropServices.Marshal.GetLastWin32Error()})");
            }
            return false;
        }

        geo = new MonitorGeometry(mi.szDevice, mi.rcWork, mi.rcMonitor, (mi.dwFlags & 1) != 0);
        return true;
    }

    public static List<MonitorGeometry> AllMonitors()
    {
        var found = new List<MonitorGeometry>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (hMon, _, _, _) =>
        {
            if (TryGetMonitorInfo(hMon, out var geo)) found.Add(geo);
            return true;
        }, IntPtr.Zero);
        return found;
    }

    // ---- split math --------------------------------------------------------

    /// <summary>
    /// Materializes this monitor's fractional zones into pixel rectangles against its work area
    /// (which already excludes the taskbar), in reading order: top-to-bottom, then left-to-right,
    /// so hotkey cycling walks Quadrants as TL, TR, BL, BR rather than down the columns.
    /// Shared fractional edges round to identical pixels, so zones never gap or overlap.
    /// </summary>
    /// <summary>The zones as laid out, with room taken out for a zone-scoped bar.</summary>
    public List<Zone> ZonesFor(MonitorGeometry geo)
    {
        var zones = RawZonesFor(geo);

        if (Config.ShowBars && Config.Bars.TryGetValue(geo.Device, out var bar) && bar.Zone is int index
            && index >= 0 && index < zones.Count && !zones[index].CoverTaskbar
            && Strip(zones[index].Rect, bar) is { } strip)
        {
            zones[index] = zones[index] with { Rect = Shorten(zones[index].Rect, strip, SplitConfig.ParseEdge(bar.Edge)) };
        }

        return zones;
    }

    /// <summary>
    /// Where a zone-scoped bar sits: a strip along one edge of its zone. Computed from the zones
    /// BEFORE the bar is subtracted, or the bar would walk itself inwards on every layout pass.
    /// </summary>
    public RECT? BarStrip(MonitorGeometry geo, BarSettings bar)
    {
        if (!Config.ShowBars || bar.Zone is not int index) return null;

        var zones = RawZonesFor(geo);
        return index >= 0 && index < zones.Count ? Strip(zones[index].Rect, bar) : null;
    }

    /// <summary>
    /// Where a whole-display ScweenSpit bar sits on this monitor, or null when this monitor has no
    /// active whole-display bar.
    /// </summary>
    public RECT? WholeBarStrip(MonitorGeometry geo)
    {
        if (!Config.ShowBars || !Config.Bars.TryGetValue(geo.Device, out var bar)) return null;
        if (bar.Zone is int index && index >= 0 && index < Config.ZonesFor(geo.Device).Count) return null;
        return Strip(geo.Bounds, bar);
    }

    /// <summary>
    /// Any strip reserved by a ScweenSpit bar on this monitor — either scoped to one zone or
    /// spanning the whole display.
    /// </summary>
    public RECT? ActiveBarStrip(MonitorGeometry geo)
    {
        if (!Config.ShowBars || !Config.Bars.TryGetValue(geo.Device, out var bar)) return null;
        return BarStrip(geo, bar) ?? WholeBarStrip(geo);
    }

    private static RECT? Strip(RECT zone, BarSettings bar)
    {
        // A floating bar needs room for its gap on top of its own thickness, or setting 50px would
        // give a 30px bar in a 50px strip - thinner than asked for, and surrounded by dead space.
        int wanted = bar.Thickness + (bar.Floating ? bar.FloatMargin + bar.EdgeGap : 0);
        int thickness = Math.Min(wanted, Math.Min(zone.Width, zone.Height) / 2);
        if (thickness <= 0) return null;

        return SplitConfig.ParseEdge(bar.Edge) switch
        {
            BarEdge.Left  => zone with { Right = zone.Left + thickness },
            BarEdge.Right => zone with { Left = zone.Right - thickness },
            BarEdge.Top   => zone with { Bottom = zone.Top + thickness },
            _             => zone with { Top = zone.Bottom - thickness },
        };
    }

    private static RECT Shorten(RECT zone, RECT strip, BarEdge edge) => edge switch
    {
        BarEdge.Left  => zone with { Left = strip.Right },
        BarEdge.Right => zone with { Right = strip.Left },
        BarEdge.Top   => zone with { Top = strip.Bottom },
        _             => zone with { Bottom = strip.Top },
    };

    private static RECT ExcludeStrip(RECT area, RECT strip, BarEdge edge) => edge switch
    {
        BarEdge.Left  => area with { Left   = Math.Max(area.Left,   strip.Right) },
        BarEdge.Right => area with { Right  = Math.Min(area.Right,  strip.Left) },
        BarEdge.Top   => area with { Top    = Math.Max(area.Top,    strip.Bottom) },
        _             => area with { Bottom = Math.Min(area.Bottom, strip.Top) },
    };

    public List<Zone> RawZonesFor(MonitorGeometry geo)
    {
        var work = EffectiveWork(geo);

        return Config.ZonesFor(geo.Device)
            .Select(f => new Zone(f.CoverTaskbar ? Materialise(f, work).ExtendedTo(f, geo.Bounds)
                                                 : Materialise(f, work), f.CoverTaskbar))
            .Select(z => z with { Rect = Pad(z.Rect) })
            .Where(z => z.Rect.Width > 0 && z.Rect.Height > 0)
            .OrderBy(z => z.Rect.Top).ThenBy(z => z.Rect.Left)
            .ToList();
    }

    private static RECT Materialise(FracRect f, RECT area) => new()
    {
        Left   = area.Left + (int)Math.Round(f.L * area.Width),
        Top    = area.Top  + (int)Math.Round(f.T * area.Height),
        Right  = area.Left + (int)Math.Round(f.R * area.Width),
        Bottom = area.Top  + (int)Math.Round(f.B * area.Height),
    };

    /// <summary>
    /// The area zones are laid out in: what Windows reports as the work area, less the user's own
    /// margins. Margins that would leave nothing usable are ignored rather than obeyed.
    /// </summary>
    public RECT EffectiveWork(MonitorGeometry geo)
    {
        var basis = Basis(geo);

        var m = Config.LayoutFor(geo.Device).Margins;
        if (m is null || !m.Any) return basis;

        var fit = m.Fitted(basis.Width, basis.Height);
        return new RECT
        {
            Left = basis.Left + fit.Left,
            Top = basis.Top + fit.Top,
            Right = basis.Right - fit.Right,
            Bottom = basis.Bottom - fit.Bottom,
        };
    }

    /// <summary>
    /// The area zones are measured against, before margins.
    ///
    /// Normally the work area, so the taskbar is avoided. With the shell taskbar hidden its
    /// reservation is reclaimed from the full monitor bounds, and any whole-display ScweenSpit bar
    /// on this monitor is always kept clear so windows never disappear behind our own bar.
    /// </summary>
    public RECT Basis(MonitorGeometry geo)
    {
        var basis = Config.HideWindowsTaskbar ? geo.Bounds : geo.Work;
        if (WholeBarStrip(geo) is { } strip && Config.Bars.TryGetValue(geo.Device, out var bar))
            basis = ExcludeStrip(basis, strip, SplitConfig.ParseEdge(bar.Edge));
        return basis;
    }

    private RECT Pad(RECT r)
    {
        int p = Config.Padding;
        if (p <= 0) return r;
        // Refuse to pad a zone out of existence.
        if (r.Width <= 2 * p || r.Height <= 2 * p) return r;
        return new RECT { Left = r.Left + p, Top = r.Top + p, Right = r.Right - p, Bottom = r.Bottom - p };
    }

    /// <summary>A single zone spanning the whole work area means "leave this monitor alone".</summary>
    public bool IsOptedOut(MonitorGeometry geo)
    {
        var frac = Config.ZonesFor(geo.Device);
        bool wholeArea = frac.Count == 1 && !frac[0].CoverTaskbar
                                         && frac[0].L <= 0.001 && frac[0].T <= 0.001
                                         && frac[0].R >= 0.999 && frac[0].B >= 0.999;

        // "One full-size zone" only means "leave it alone" if that zone really is the whole area we
        // lay out in, and no ScweenSpit bar on this display needs space kept clear for it.
        var eff = EffectiveWork(geo);
        var naturalWork = Config.HideWindowsTaskbar ? geo.Bounds : geo.Work;
        bool hasZoneBar = Config.ShowBars && Config.Bars.TryGetValue(geo.Device, out var b) && b.Zone is not null;
        bool untouched = !hasZoneBar
                      && eff.Left == naturalWork.Left && eff.Top == naturalWork.Top
                      && eff.Right == naturalWork.Right && eff.Bottom == naturalWork.Bottom;

        return wholeArea && untouched;
    }

    /// <summary>Index of the zone containing a point, or -1.</summary>
    public static int ZoneIndexAt(List<Zone> zones, POINT p)
    {
        for (int i = 0; i < zones.Count; i++)
        {
            var z = zones[i].Rect;
            if (p.X >= z.Left && p.X < z.Right && p.Y >= z.Top && p.Y < z.Bottom) return i;
        }
        return -1;
    }

    /// <summary>
    /// The zone under a point, or the nearest one when the point falls in a gap — the gutter left
    /// by Padding, or a reserved margin band. Dropping in a 16px gutter should still land somewhere.
    /// </summary>
    public static int ZoneAtOrNearest(List<Zone> zones, POINT p)
    {
        int hit = ZoneIndexAt(zones, p);
        return hit >= 0 ? hit : PickZoneIndex(zones, new RECT { Left = p.X, Top = p.Y, Right = p.X, Bottom = p.Y });
    }

    /// <summary>Smallest zone covering both — how a window spans several at once.</summary>
    public static Zone Union(Zone a, Zone b) => new(new RECT
    {
        Left = Math.Min(a.Rect.Left, b.Rect.Left),
        Top = Math.Min(a.Rect.Top, b.Rect.Top),
        Right = Math.Max(a.Rect.Right, b.Rect.Right),
        Bottom = Math.Max(a.Rect.Bottom, b.Rect.Bottom),
    }, a.CoverTaskbar || b.CoverTaskbar);

    public static bool TryGetMonitorAt(POINT p, out MonitorGeometry geo) =>
        TryGetMonitorInfo(MonitorFromPoint(p, MONITOR_DEFAULTTONEAREST), out geo);

    /// <summary>Index of the zone holding the window's centre point; nearest zone centre otherwise.</summary>
    public static int PickZoneIndex(List<Zone> zones, RECT win)
    {
        int cx = (win.Left + win.Right) / 2, cy = (win.Top + win.Bottom) / 2;

        for (int i = 0; i < zones.Count; i++)
        {
            var z = zones[i].Rect;
            if (cx >= z.Left && cx < z.Right && cy >= z.Top && cy < z.Bottom) return i;
        }

        int best = 0;
        double bestDist = double.MaxValue;
        for (int i = 0; i < zones.Count; i++)
        {
            var z = zones[i].Rect;
            double dx = (z.Left + z.Right) / 2.0 - cx, dy = (z.Top + z.Bottom) / 2.0 - cy;
            double dist = dx * dx + dy * dy;
            if (dist < bestDist) { bestDist = dist; best = i; }
        }
        return best;
    }

    // ---- staying on one display --------------------------------------------

    /// <summary>Overlap between two rectangles, in pixels. Zero when they do not touch.</summary>
    public static long OverlapArea(RECT a, RECT b)
    {
        long w = Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left);
        long h = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top);
        return w > 0 && h > 0 ? w * h : 0;
    }

    /// <summary>
    /// True when the window has a real presence on a display other than <paramref name="home"/> —
    /// which is what "it opened across all my screens" actually means. A window merely hanging a
    /// few pixels off an edge, or pushed off-screen entirely, is not spanning and is left alone.
    /// </summary>
    public static bool SpansDisplays(RECT win, MonitorGeometry home)
    {
        long area = (long)win.Width * win.Height;
        if (area <= 0) return false;

        // Cheap exit for the overwhelmingly common case: it all fits on its own monitor.
        if (OverlapArea(win, home.Bounds) >= area * 98 / 100) return false;

        long threshold = Math.Max(MinSpanPixels, area * MinSpanPercent / 100);
        foreach (var other in AllMonitors())
        {
            if (other.Device == home.Device) continue;
            if (OverlapArea(win, other.Bounds) >= threshold) return true;
        }
        return false;
    }

    private const long MinSpanPixels = 20_000;   // ~140x140: smaller than this is a stray edge
    private const long MinSpanPercent = 3;

    /// <summary>
    /// Slides the window back inside <paramref name="area"/>, keeping its size where it fits and
    /// shrinking only when it genuinely cannot. Moving beats resizing: an app that reopens across
    /// two screens usually wants its remembered size, just not its remembered position.
    /// </summary>
    public static RECT ContainWithin(RECT win, RECT area)
    {
        int w = Math.Min(win.Width, area.Width);
        int h = Math.Min(win.Height, area.Height);
        int x = Math.Clamp(win.Left, area.Left, area.Right - w);
        int y = Math.Clamp(win.Top, area.Top, area.Bottom - h);
        return new RECT { Left = x, Top = y, Right = x + w, Bottom = y + h };
    }

    // ---- detection ---------------------------------------------------------

    public static bool IsMaximized(IntPtr hWnd)
    {
        var wp = new WINDOWPLACEMENT { length = System.Runtime.InteropServices.Marshal.SizeOf<WINDOWPLACEMENT>() };
        return GetWindowPlacement(hWnd, ref wp) && wp.showCmd == SW_SHOWMAXIMIZED;
    }

    /// <summary>
    /// The window's pre-maximize rectangle. Lets a maximized window clamp into the zone the user
    /// actually had it in, rather than whichever zone owns the monitor centre.
    /// </summary>
    public static bool TryGetRestoreRect(IntPtr hWnd, out RECT rect)
    {
        var wp = new WINDOWPLACEMENT { length = System.Runtime.InteropServices.Marshal.SizeOf<WINDOWPLACEMENT>() };
        rect = default;
        if (!GetWindowPlacement(hWnd, ref wp) || wp.showCmd != SW_SHOWMAXIMIZED) return false;

        rect = wp.rcNormalPosition;
        if (rect.Width <= 0 || rect.Height <= 0) return false;

        // WINDOWPLACEMENT is documented in *workspace* coordinates, which differ from screen
        // coordinates whenever the taskbar sits at the top or left of the monitor.
        if (TryGetMonitor(hWnd, out var geo))
        {
            int dx = geo.Work.Left - geo.Bounds.Left, dy = geo.Work.Top - geo.Bounds.Top;
            rect.Left += dx; rect.Right += dx;
            rect.Top += dy; rect.Bottom += dy;
        }
        return true;
    }

    /// <summary>Chromeless window that covers the monitor's full bounds — i.e. borderless fullscreen.</summary>
    public static bool IsBorderlessFullscreen(IntPtr hWnd, RECT win, RECT monitorBounds)
    {
        long style = GetWindowLongPtr(hWnd, GWL_STYLE);
        // A window is titled if it has WS_CAPTION (WS_BORDER | WS_DLGFRAME).
        // Chromeless windows, borderless fullscreen games, and PWAs lack WS_CAPTION
        // even if they retain WS_THICKFRAME for DWM resize borders or shadows.
        if (!FullscreenHold.IsChromeless(style)) return false;

        return win.Left   <= monitorBounds.Left   + CoverSlack
            && win.Top    <= monitorBounds.Top    + CoverSlack
            && win.Right  >= monitorBounds.Right  - CoverSlack
            && win.Bottom >= monitorBounds.Bottom - CoverSlack;
    }

    /// <summary>True when this window is currently claiming a whole monitor one way or the other.</summary>
    public static bool NeedsClamp(IntPtr hWnd, RECT win, RECT monitorBounds) =>
        IsMaximized(hWnd) || IsBorderlessFullscreen(hWnd, win, monitorBounds);

    // ---- the clamp ---------------------------------------------------------

    /// <summary>
    /// A fullscreen installed web app, which has to be moved without being asked.
    ///
    /// While fullscreen, Chromium answers WM_WINDOWPOSCHANGING by rewriting the requested rectangle
    /// to the whole display, for a resize and for a bare z-order change alike. SWP_NOSENDCHANGING
    /// is the only move it does not get to overrule. Ordinary browser windows are left out, so
    /// video played fullscreen from a tab is treated as it always was.
    /// </summary>
    public static bool IsFullscreenWebApp(IntPtr hWnd) =>
        FullscreenHold.IsChromeless(GetWindowLongPtr(hWnd, GWL_STYLE))
        && FullscreenHold.IsBrowser(WinEventHookService.OwnerProcess(hWnd))
        && FullscreenHold.IsInstalledWebApp(WinEventHookService.OwnerProcess(hWnd), WindowList.AppIdOf(hWnd));

    public static uint QuietFlag(IntPtr hWnd) => IsFullscreenWebApp(hWnd) ? SWP_NOSENDCHANGING : 0;

    /// <summary>
    /// Moves the window into <paramref name="zone"/>. Returns false when it was already there,
    /// which keeps us from emitting a pointless LOCATIONCHANGE storm.
    /// Callers must stamp the reentrancy guard *before* calling this.
    /// </summary>
    public static bool ClampToZone(IntPtr hWnd, RECT zone, bool quick = false)
    {
        if (!GetWindowRect(hWnd, out var win)) return false;

        bool maximized = IsMaximized(hWnd);
        if (!maximized && Near(win, AllowForInvisibleBorder(hWnd, zone))) return false;

        if (maximized && !ShowWindow(hWnd, SW_RESTORE))
            Log.Write($"  ShowWindow(SW_RESTORE) returned false for 0x{hWnd:X}");

        // Measured after any restore: a maximized window reports a different frame to a normal one.
        var target = AllowForInvisibleBorder(hWnd, zone);

        uint quiet = QuietFlag(hWnd);

        // A browser that has put its fullscreen window in the background ignores a quiet resize: the
        // window would move and the page inside keep its old size. Nothing outside can see that
        // state, so it is always cleared first: an ordinary move does that, and comes out as the
        // whole display. The quiet one below then sticks, unless the browser was too busy to take it.
        // A quick move is of a window that is in front and the display to the pixel, which is never so
        // in that state: the browser makes its background window a pixel short.
        if (quiet != 0 && !quick && TryGetMonitor(hWnd, out var geo) && IsBorderlessFullscreen(hWnd, win, geo.Bounds))
            SetWindowPos(hWnd, HWND_TOP, target.Left, target.Top, target.Width, target.Height,
                SWP_NOACTIVATE | SWP_NOZORDER);

        // The BOOL matters: UIPI refuses cross-integrity moves (an elevated window from an
        // unelevated us) and returns FALSE. Treating that as success would report a healthy
        // clamp in the log while nothing on screen moved.
        if (!SetWindowPos(hWnd, HWND_TOP, target.Left, target.Top, target.Width, target.Height,
                SWP_NOACTIVATE | SWP_FRAMECHANGED | SWP_SHOWWINDOW | SWP_NOZORDER | quiet))
        {
            int err = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
            Log.Write($"  SetWindowPos FAILED for 0x{hWnd:X} err={err}" +
                      (err == 5 ? " (ACCESS_DENIED - target window is elevated, we are not)" : ""));
            return false;
        }

        Log.Write($"clamp {hWnd:X} -> {zone} placed at {target} (maximized={maximized})");
        return true;
    }

    /// <summary>Largest invisible border we will believe in, per side.</summary>
    private const int MaxBorder = 24;

    /// <summary>
    /// The window's visible bounds on screen (excluding DWM's invisible resize border), falling
    /// back to <see cref="GetWindowRect"/> when DWM bounds are unavailable.
    /// </summary>
    public static bool TryGetPaintedRect(IntPtr hWnd, out RECT rect)
    {
        if (DwmGetWindowRect(hWnd, DWMWA_EXTENDED_FRAME_BOUNDS, out rect,
                             System.Runtime.InteropServices.Marshal.SizeOf<RECT>()) == 0
            && rect.Width > 0 && rect.Height > 0)
            return true;

        return GetWindowRect(hWnd, out rect);
    }

    /// <summary>
    /// Grows a target rectangle by a window's invisible resize border.
    ///
    /// GetWindowRect includes a border that DWM does not paint — roughly 7px at the left, right and
    /// bottom of an ordinary Windows 10/11 window. Place a window at a zone's rectangle and the
    /// visible edges land that far inside it, which is why tiled windows sit in a moat of unused
    /// pixels and never quite touch the screen edge or each other.
    /// </summary>
    public static RECT AllowForInvisibleBorder(IntPtr hWnd, RECT zone)
    {
        if (!GetWindowRect(hWnd, out var outer)) return zone;

        if (DwmGetWindowRect(hWnd, DWMWA_EXTENDED_FRAME_BOUNDS, out var painted,
                             System.Runtime.InteropServices.Marshal.SizeOf<RECT>()) != 0)
            return zone;

        return Expanded(zone, outer, painted);
    }

    /// <summary>
    /// The arithmetic behind <see cref="AllowForInvisibleBorder"/>, separated so it can be tested
    /// without a window. Returns the zone unchanged when the two rectangles do not describe a
    /// plausible border — mid-animation, or a shell surface we should not be second-guessing.
    /// </summary>
    public static RECT Expanded(RECT zone, RECT outer, RECT painted)
    {
        int left = painted.Left - outer.Left;
        int top = painted.Top - outer.Top;
        int right = outer.Right - painted.Right;
        int bottom = outer.Bottom - painted.Bottom;

        if (left < 0 || top < 0 || right < 0 || bottom < 0) return zone;
        if (left > MaxBorder || top > MaxBorder || right > MaxBorder || bottom > MaxBorder) return zone;

        return new RECT
        {
            Left = zone.Left - left,
            Top = zone.Top - top,
            Right = zone.Right + right,
            Bottom = zone.Bottom + bottom,
        };
    }

    /// <summary>
    /// Raises a window above the taskbar, or puts it back among ordinary windows. Required for a
    /// zone that covers the taskbar: the shell is topmost, so a normal window cannot draw over it.
    /// </summary>
    public static void SetTopmost(IntPtr hWnd, bool topmost)
    {
        SetWindowPos(hWnd, topmost ? HWND_TOPMOST : HWND_NOTOPMOST, 0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | QuietFlag(hWnd));
        Log.Write($"  topmost={topmost} for 0x{hWnd:X}");
    }

    /// <summary>The test <see cref="ClampToZone"/> itself uses for having nothing to do.</summary>
    public static bool IsInPlace(IntPtr hWnd, RECT win, RECT zone) =>
        !IsMaximized(hWnd) && Near(win, AllowForInvisibleBorder(hWnd, zone));

    private static bool Near(RECT a, RECT b) =>
        Math.Abs(a.Left - b.Left)   <= Tolerance && Math.Abs(a.Top - b.Top)       <= Tolerance &&
        Math.Abs(a.Right - b.Right) <= Tolerance && Math.Abs(a.Bottom - b.Bottom) <= Tolerance;
}
