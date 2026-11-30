using System.Windows.Forms;
using System.Drawing;
using Microsoft.Win32;
using static ScweenSpit.Native;

namespace ScweenSpit;

/// <summary>Tray presence, global hotkeys, and the lifetime of everything else.</summary>
public sealed class TrayApplicationContext : ApplicationContext
{
    private const int HotkeyPrev = 1, HotkeyNext = 2, HotkeyZones = 3, HotkeySpan = 4,
                      HotkeySettings = 5, HotkeyHandBack = 6, HotkeyFill = 7;

    private readonly NotifyIcon tray;
    private readonly HotkeyWindow hotkeys;
    private readonly ZoneManager zones;
    private readonly WinEventHookService hook;
    private readonly ZoneOverlay overlay = new();
    private readonly BarManager bars = new();
    private readonly NeedsIndicator needs;

    /// <summary>Whether the balloon showing now is about a need, so clicking it opens the list.</summary>
    private bool needsBalloon;

    /// <summary>The one approval the balloon showing now is about, opened directly when it is clicked.</summary>
    private (string Feed, string Id)? balloonApproval;

    // Sampling the foreground window when the menu item is clicked always returns our own window:
    // NotifyIcon calls SetForegroundWindow on its hidden window before showing the menu. So track
    // it continuously instead.
    private readonly System.Windows.Forms.Timer foregroundWatch = new() { Interval = 400 };
    private IntPtr lastForeground;

    // Explorer puts an auto-hidden taskbar back on screen whenever the pointer reaches its edge,
    // so keeping it hidden means saying so repeatedly rather than once.
    private readonly System.Windows.Forms.Timer taskbarWatch = new() { Interval = 2000 };

    // Debounced: a thickness spinner fires on every step, and re-placing every window under the bar
    // on each one would be both slow and unpleasant to watch.
    private readonly System.Windows.Forms.Timer reflow = new() { Interval = 600 };

    // Docking raises several display events in a row, so react once things have settled.
    private readonly System.Windows.Forms.Timer displaySettle = new() { Interval = 1500 };
    private readonly Control marshaller = new();
    private string topology = "";
    private readonly SplitConfig config;
    private SettingsForm? settings;
    private UpdateInfo? pendingUpdate;
    private bool updating;
    private readonly Action raised;

    public TrayApplicationContext()
    {
        config = SplitConfig.Load();
        zones  = new ZoneManager(config);
        hook   = new WinEventHookService(zones) { Overlay = overlay };

        overlay.ZonesEdited += (device, edited) =>
        {
            config.SetZones(device, edited);
            Log.Write($"zones resized on {device}: {edited.Count} zones");
            hook.CancelPending();
            RefitBars();
            UpdateTrayText();
        };

        // A divider drag moves the windows that were filling the zones either side of it, live. A
        // layout you can see the consequences of is a different thing to judge than one you cannot.
        overlay.PreviewBegan += device =>
        {
            if (MonitorFor(device) is { } geo) hook.BeginZonePreview(geo);
        };

        overlay.Previewing += (device, edited) =>
        {
            // Not saved: this runs twenty-five times a second, and the file is not the point of it.
            config.SetZones(device, edited, save: false);
            if (MonitorFor(device) is { } geo) hook.PreviewZones(geo);
        };

        overlay.PreviewEnded += device =>
        {
            // Once more against the layout that was actually committed, rather than leaving the
            // windows where the last frame of the drag put them — those differ by however far the
            // mouse travelled inside the last forty milliseconds.
            if (MonitorFor(device) is { } geo) hook.PreviewZones(geo);
            hook.EndZonePreview();
        };

        overlay.MarginsEdited += (device, m) =>
        {
            config.SetMargins(device, m);
            Log.Write($"margins on {device}: T{m.Top} B{m.Bottom} L{m.Left} R{m.Right}");
            RefitBars();
        };

        hotkeys = new HotkeyWindow(OnHotkey, StandDown, QuitForUninstall, () => hook?.NoteCause());
        hotkeys.CreateControl();

        tray = new NotifyIcon
        {
            Icon = Theme.AppIcon(),
            Text = "ScweenSpit",
            Visible = true,
            ContextMenuStrip = Theme.Dress(new ContextMenuStrip { Tag = "QuickMenu" }),
        };
        tray.ContextMenuStrip.Opening += (_, e) =>
        {
            BuildMenu();
            // WinForms pre-sets Cancel from DisplayedItems.Count, which is still 0 the first time
            // the strip is shown. Without this the very first right-click silently does nothing.
            e.Cancel = tray.ContextMenuStrip!.Items.Count == 0;
        };
        BuildMenu();
        tray.MouseUp += (_, e) => { if (e.Button == MouseButtons.Left) OpenSettings(); };

        bars.PinsChanged += () => config.Save();

        // A window we just brought forward may be one that covers the taskbar, or may be blocked by
        // one that does; either way the answer changes the moment the foreground does.
        raised = () => hook.RefreshTopmost();
        WindowList.Raised += raised;

        bars.MenuRequested += at =>
        {
            if (Theme.WasJustDismissedAt("QuickMenu", at))
                return;
            if (tray.ContextMenuStrip!.Visible)
            {
                tray.ContextMenuStrip.Close(ToolStripDropDownCloseReason.AppClicked);
                return;
            }
            BuildMenu();
            tray.ContextMenuStrip!.Show(at);
        };
        bars.SettingsRequested += OpenSettings;

        needs = new NeedsIndicator(config, () => bars.AnyShowsOrchestra, page => OpenSettings(page),
                                   action => { try { marshaller.BeginInvoke(action); } catch { } });
        tray.BalloonTipClicked += (_, _) =>
        {
            if (!needsBalloon) return;
            if (balloonApproval is { } a && NeedActions.OpenLatest(a.Feed, a.Id)) return;
            needs.Activate(null);
        };
        tray.BalloonTipClosed += (_, _) => { needsBalloon = false; balloonApproval = null; };
        OrchestraUsage.NeedsArrived += OnNeedsArrived;

        foregroundWatch.Tick += (_, _) =>
        {
            TrackForeground();

            // Keep our bars and cards behind any active screen-capture overlay before refreshing
            // taskbar-covering windows, and let them reclaim topmost in order once it closes.
            var overlay = WinEventHookService.ScreenCaptureOverlay();
            TaskbarWindow.SyncAllZOrder(overlay);
            needs.SyncZOrder(overlay);

            // A taskbar-covering window is only held above everything while it is in front, so this
            // has to follow the foreground rather than being decided once when it was placed.
            hook.RefreshTopmost(overlay: overlay);
        };
        foregroundWatch.Start();

        // Re-assert only the hide. Re-applying auto-hide here would make Explorer re-lay-out every
        // two seconds, which is itself what puts the taskbar back.
        taskbarWatch.Tick += (_, _) => { if (config.HideWindowsTaskbar) Taskbar.Hide(true); };
        reflow.Tick += (_, _) => { reflow.Stop(); ReflowAroundBars(); };

        // Touching Handle rather than CreateControl(): that one returns without doing anything for a
        // control that is not visible, and this one never is. Without a handle the BeginInvoke below
        // throws, into a catch that would swallow it.
        _ = marshaller.Handle;

        // What we started in, so the first real change is compared against the arrangement on screen
        // rather than against the empty string.
        topology = DisplayTopology.Signature();
        if (config.HandedBack is { } handedBack &&
            !string.IsNullOrEmpty(config.HandedBackFrom) &&
            topology == config.HandedBackFrom)
        {
            handedBack.ApplyTo(config);
            config.HandedBack = null;
            config.HandedBackFrom = null;
            config.Save();
            Log.Write($"restored handed-back settings on startup for {topology}");
        }

        if (config.ReconcileMonitorsAndTrackers(ZoneManager.AllMonitors()))
            config.Save();

        displaySettle.Tick += (_, _) => { displaySettle.Stop(); DisplaysChanged(); };
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

        // Signing out and shutting down end the message loop without disposing anything, so none of
        // the teardown below runs. Auto-hide is a state Explorer keeps, so it would still be on at
        // the next sign-in — a machine handed back in a state the user never chose.
        SystemEvents.SessionEnding += OnSessionEnding;

        ApplySnapSuppression();
        ApplyTaskbarVisibility();
        ApplyAnimationPreference();
        ApplyUsageTracking();
        bars.Apply(config, zones);
        needs.Update();
        reflow.Start();
        // Follows the menu however it was opened — the keyboard's Windows key as much as our own
        // button, since Windows puts it in the same wrong place either way.
        StartMenu.Watch(bars.StartAnchor);
        if (config.AutoClamp || config.DragToZone) hook.Start();
        RegisterHotkeys();
        UpdateTrayText();
        Startup.Refresh();
        LogStartup();
        CheckForUpdatesQuietly();
    }

    // ---- tray menu ---------------------------------------------------------

    private void BuildMenu()
    {
        var items = tray.ContextMenuStrip!.Items;
        items.Clear();

        items.Add(new ToolStripMenuItem("Settings…", null, (_, _) => OpenSettings()) { Font = new Font("Segoe UI", 9f, FontStyle.Bold) });

        var updateLabel = updating ? "Updating…"
                        : pendingUpdate is { } update ? $"Update to {update.Version}"
                        : $"Update (v{Updater.Current})";
        var updateItem = new ToolStripMenuItem(updateLabel, null, (_, _) => RunUpdateFromMenuAsync())
        {
            Enabled = !updating,
            ToolTipText = $"Running {Updater.Current}. Checks GitHub for a newer release and restarts into it.",
        };
        if (pendingUpdate is not null)
        {
            updateItem.ForeColor = Theme.Accent;
            updateItem.Font = new Font("Segoe UI", 9f, FontStyle.Bold);
        }
        items.Add(updateItem);
        items.Add(new ToolStripSeparator());
        items.Add(LayoutMenu());
        items.Add(new ToolStripSeparator());
        items.Add(new ToolStripMenuItem(overlay.Visible ? "Hide zones" : "Show zones", null, (_, _) => overlay.Toggle(zones)));
        items.Add(new ToolStripMenuItem("Drag zone dividers…", null, (_, _) => overlay.Show(zones, OverlayMode.Edit))
        {
            ToolTipText = "Drag the dividers on screen. Windows filling those zones resize as you " +
                          "drag. Click anywhere else, or press Escape, to finish.",
        });
        items.Add(new ToolStripMenuItem("Auto-clamp", null, (_, _) => { config.AutoClamp = !config.AutoClamp; config.Save(); ApplyChanges(); })
        {
            Checked = config.AutoClamp && hook.Running,
        });
        items.Add(SwitchMenu());
        items.Add(new ToolStripMenuItem("Drop always-on-top from every window", null, (_, _) =>
        {
            int dropped = WinEventHookService.DropAllTopmost();
            Notify(dropped > 0
                ? $"Dropped always-on-top from {dropped} window(s)."
                : "No window is pinned above the others.");
        })
        {
            ToolTipText = "For a window left above everything by a run that was killed — the one "
                        + "that will not come forward until whatever covers it is minimised.",
        });

        items.Add(new ToolStripMenuItem("Put windows back where they were", null, (_, _) =>
        {
            int back = hook.PutWindowsBack();
            Notify(back > 0 ? $"Put {back} window(s) back." : "No windows to put back.");
        })
        {
            ToolTipText = "Every window ScweenSpit has moved, returned to the size and place it was "
                        + "when it first touched it.",
        });
        items.Add(new ToolStripMenuItem("Exclude active window's app", null, (_, _) => ExcludeActiveApp()));
        items.Add(new ToolStripSeparator());

        bool handedBack = config.HandedBack is not null;
        items.Add(new ToolStripMenuItem(handedBack ? "Take ScweenSpit's settings back up" : "Hand back to Windows",
                                        null, (_, _) => { if (handedBack) TakeOverAgain(); else HandBackToWindows(); })
        {
            ToolTipText = handedBack
                ? "Put back the zones, bars and taskbar settings that were on before."
                : "Stock Windows: taskbar shown and staying shown, nothing clamped, no bars, snap "
                  + "handed back. Your layouts are kept for when you want them again.",
        });

        items.Add(new ToolStripSeparator());
        items.Add(new ToolStripMenuItem("Exit", null, (_, _) => { tray.Visible = false; ExitThread(); }));
    }

    /// <summary>
    /// The individual switches, so standing part of ScweenSpit down does not mean opening a window
    /// to do it. Handing back the whole machine is one item further down; this is for the times when
    /// only one thing is in the way.
    /// </summary>
    private ToolStripMenuItem SwitchMenu()
    {
        var menu = new ToolStripMenuItem("Switches");
        Theme.Dress(menu.DropDown);

        void Add(string label, bool on, Action<bool> set, string? hint = null) =>
            menu.DropDownItems.Add(new ToolStripMenuItem(label, null, (_, _) =>
            {
                set(!on);
                config.Save();
                ApplyChanges();
            })
            {
                Checked = on,
                ToolTipText = hint,
            });

        Add("Clamp maximised windows to zones", config.AutoClamp, v => config.AutoClamp = v);
        Add("Keep fullscreen web apps in their zone", config.ClampWebApps, v => config.ClampWebApps = v);
        Add("Drag windows into zones", config.DragToZone, v => config.DragToZone = v);
        Add("Keep windows on one display", config.KeepOnOneDisplay, v => config.KeepOnOneDisplay = v);
        menu.DropDownItems.Add(new ToolStripSeparator());

        Add("Show ScweenSpit's taskbar", config.ShowBars, v => config.ShowBars = v);
        Add("Hide the Windows taskbar", config.HideWindowsTaskbar, v => config.HideWindowsTaskbar = v,
            "Kept on when ScweenSpit has no bar of its own on any attached display.");
        menu.DropDownItems.Add(new ToolStripSeparator());

        Add("Suppress Windows snap", config.SuppressWindowsSnap, v => config.SuppressWindowsSnap = v);
        Add("Stop the minimise animation", config.StopMinimiseAnimation, v => config.StopMinimiseAnimation = v);

        return menu;
    }

    /// <summary>
    /// The layouts available for the display the menu was opened on. Changing a display's split is
    /// the thing most worth reaching quickly, and it used to live three clicks into the settings
    /// window — behind a window that has to be found first.
    /// </summary>
    private ToolStripMenuItem LayoutMenu()
    {
        var at = Cursor.Position;
        if (!ZoneManager.TryGetMonitorAt(new POINT { X = at.X, Y = at.Y }, out var geo))
            return new ToolStripMenuItem("Layout") { Enabled = false };

        var menu = new ToolStripMenuItem($"Layout for this display ({geo.Describe()})");
        Theme.Dress(menu.DropDown);
        var current = config.ZonesFor(geo.Device);
        bool anyMatched = false;

        foreach (var (name, make) in SplitConfig.Presets)
        {
            bool active = ZoneEdges.Same(current, make());
            anyMatched |= active;

            var device = geo.Device;
            menu.DropDownItems.Add(new ToolStripMenuItem(name, null, (_, _) =>
            {
                config.SetZones(device, make());
                ApplyChanges();
                overlay.Flash(zones);
            })
            {
                Checked = active,
            });
        }

        // A layout dragged into shape matches no preset, and a menu with nothing ticked reads as a
        // menu that does not know what is going on.
        if (!anyMatched)
        {
            menu.DropDownItems.Insert(0, new ToolStripSeparator());
            menu.DropDownItems.Insert(0, new ToolStripMenuItem($"Custom — {current.Count} zones")
            {
                Checked = true,
                Enabled = false,
            });
        }

        var targetDevice = geo.Device;
        menu.DropDownItems.Add(new ToolStripSeparator());
        menu.DropDownItems.Add(new ToolStripMenuItem("+ Add vertical panel", null, (_, _) =>
        {
            config.SetZones(targetDevice, ZoneEdges.AddColumn(config.ZonesFor(targetDevice)));
            ApplyChanges();
            overlay.Flash(zones);
        }));
        menu.DropDownItems.Add(new ToolStripMenuItem("+ Add horizontal row", null, (_, _) =>
        {
            config.SetZones(targetDevice, ZoneEdges.AddRow(config.ZonesFor(targetDevice)));
            ApplyChanges();
            overlay.Flash(zones);
        }));
        if (current.Count > 1)
        {
            menu.DropDownItems.Add(new ToolStripMenuItem("Equalise sizes", null, (_, _) =>
            {
                config.SetZones(targetDevice, ZoneEdges.Equalise(config.ZonesFor(targetDevice)));
                ApplyChanges();
                overlay.Flash(zones);
            }));
        }
        menu.DropDownItems.Add(new ToolStripMenuItem("Edit & drag zones on screen…", null, (_, _) =>
            overlay.Show(zones, OverlayMode.Edit)));
        menu.DropDownItems.Add(new ToolStripMenuItem("Custom grids & per-zone splits…", null, (_, _) =>
            OpenSettings("Layouts")));

        return menu;
    }

    /// <summary>
    /// Stock Windows, without throwing anything away: the taskbar back and staying back, nothing
    /// clamped, no bars, snap and the minimise animation handed over. The zone layouts stay in the
    /// config, unenforced, so taking over again is one click rather than a rebuild.
    /// </summary>
    /// <summary>
    /// Another copy of ScweenSpit was run with --restore. That copy is about to put the machine
    /// back, and this one would undo it within two seconds — the watchdog re-hides the taskbar for
    /// as long as the setting says to. So this one stands down first.
    /// </summary>
    /// <summary>
    /// Asked to go away by a copy being uninstalled. An uninstall that reports success while the
    /// program is still running, still hiding the taskbar, is not an uninstall.
    /// </summary>
    private void QuitForUninstall()
    {
        Log.Write("asked to quit by an uninstall");
        tray.Visible = false;
        ExitThread();
    }

    private void StandDown()
    {
        Log.Write("--restore from another copy; standing down");
        if (config.HandedBack is null) HandBackToWindows(); else ApplyChanges();
    }

    /// <summary>
    /// Stands everything down without throwing it away. <paramref name="returnTo"/> is the display
    /// arrangement to pick up again in, when this is the displays changing rather than a decision.
    /// </summary>
    private void HandBackToWindows(string? returnTo = null)
    {
        // Idempotent, or the second call captures the handed-back state as "what was on before" and
        // taking over again would restore nothing at all.
        if (config.HandedBack is null)
        {
            var before = new DisplayProfile { Name = "Before handing back" };
            before.CaptureFrom(config);
            config.HandedBack = before;
        }

        config.HandedBackFrom = returnTo;

        DisplayProfile.HandsOff().ApplyTo(config);
        config.Save();
        ApplyChanges();

        // After ApplyChanges, which stops the hooks: standing down and leaving every window at the
        // size of a zone is not standing down as far as anyone looking at the screen is concerned.
        int back = hook.PutWindowsBack();

        Notify(back > 0
            ? $"Handed back to Windows. {back} window{(back == 1 ? "" : "s")} put back where {(back == 1 ? "it was" : "they were")}, and your layouts are kept."
            : "Handed back to Windows. The taskbar is back, and your layouts are kept.");
        Log.Write("handed back to Windows");
    }

    private void TakeOverAgain()
    {
        if (config.HandedBack is not { } before) return;

        before.ApplyTo(config);
        config.HandedBack = null;
        config.HandedBackFrom = null;
        config.Save();
        ApplyChanges();

        Notify("ScweenSpit is managing windows again.");
        Log.Write("took its settings back up");
    }

    private void OpenSettings(string? page = null)
    {
        // An external WM_CLOSE (Task Manager "End task", taskbar Close) reports a CloseReason that
        // OnFormClosing does not cancel, so the instance can genuinely be disposed underneath us.
        if (settings is null || settings.IsDisposed)
            settings = new SettingsForm(config, zones, overlay, ApplyChanges, ReloadConfig,
                                        () => hook.Running, hook.ArrangeAll,
                                        () => { tray.Visible = false; ExitThread(); });
        settings.Reveal();
        if (page is not null) settings.GoTo(page);
    }

    // ---- state changes -----------------------------------------------------

    /// <summary>
    /// Brings the bars back into line with a layout that has just moved under them. A bar scoped to
    /// a zone is measured from that zone, so dragging a divider moves the bar — and the strip it
    /// reserves with it, or windows would be left overlapping wherever the bar used to be.
    ///
    /// Deliberately narrower than <see cref="ApplyChanges"/>: nothing else about the configuration
    /// has changed, and that one would take the hooks down and put them back up mid-edit.
    /// </summary>
    private void RefitBars()
    {
        bars.Reposition();

        // A bar that just moved is now drawn over whatever was already there.
        reflow.Stop();
        reflow.Start();
    }

    /// <summary>Re-reconciles everything with the current config. Safe to call repeatedly.</summary>
    private void ApplyChanges()
    {
        if (config.ReconcileMonitorsAndTrackers(ZoneManager.AllMonitors()))
            config.Save();

        ApplySnapSuppression();

        // Order matters: free the shell taskbar's reserved strip first, then let our bars claim it.
        ApplyTaskbarVisibility();
        ApplyAnimationPreference();
        ApplyUsageTracking();
        bars.Apply(config, zones);
        bars.Reposition();
        needs.Update();

        // A bar that just grew is now drawn over whatever was already there.
        reflow.Stop();
        reflow.Start();

        // Drag-to-zone rides the same hooks as clamping, so the hooks must stay up for either.
        if (config.AutoClamp || config.DragToZone) hook.Start(); else hook.Stop();
        UpdateTrayText();
    }

    /// <summary>The tooltip is the one status channel Windows cannot suppress.</summary>
    private void UpdateTrayText()
    {
        int zoneCount = ZoneManager.AllMonitors().Sum(g => zones.ZonesFor(g).Count);

        // hook.Running no longer means "clamping": the hooks also serve drag-to-zone. Report the
        // preference, but let a failed Start() override it rather than lying about being on.
        var text = !config.AutoClamp && !config.DragToZone ? $"ScweenSpit — hotkeys only, {zoneCount} zones"
                 : !hook.Running ? "ScweenSpit — hooks DOWN"
                 : config.AutoClamp ? $"ScweenSpit — clamping, {zoneCount} zones"
                 : $"ScweenSpit — drag-to-zone only, {zoneCount} zones";

        tray.Text = text.Length > 63 ? text[..63] : text;   // NotifyIcon.Text is capped at 63 chars
    }

    private void ReloadConfig()
    {
        var loaded = SplitConfig.Load();
        if (SplitConfig.LastLoadFailed)
        {
            // Replacing a working setup with defaults because of one typo - and handing Aero Snap
            // back system-wide as a side effect - is far worse than doing nothing.
            Notify("config.json could not be read. Keeping the running settings; a copy of the "
                 + "broken file is at config.json.bad.");
            return;
        }

        // The live backup outranks whatever is on disk: this process is holding the suppression,
        // and the on-disk value may predate it. Losing it would strand the user's real settings.
        var liveSnapRestore = config.SnapRestore;
        config.CopyFrom(loaded);
        config.SnapRestore ??= liveSnapRestore;

        hook.CancelPending();   // any armed re-check holds pixel rects from the old layout
        ApplyChanges();
        overlay.Flash(zones);
        Notify("Config reloaded");
    }

    /// <summary>
    /// Points the usage pollers at the current configuration. The save callback runs on the poll
    /// thread — claude.ai rotates the session key mid-session and it has to be written back — so it
    /// is marshalled onto this one, where every other write to the config file happens.
    /// </summary>
    private void ApplyUsageTracking()
    {
        void SaveFromPoller()
        {
            if (tray.ContextMenuStrip is { IsHandleCreated: true } menu && menu.InvokeRequired)
                menu.BeginInvoke(config.Save);
            else
                config.Save();
        }

        ClaudeUsage.Configure(config.Claude, SaveFromPoller);
        AntigravityUsage.Configure(config.Antigravity, SaveFromPoller);
        RemoteChatUsage.Configure(config.RemoteChats, SaveFromPoller);
        BambuUsage.Configure(config.Bambu, SaveFromPoller);
        OrchestraUsage.Configure(config.Orchestra);
    }

    private void ApplySnapSuppression()
    {
        if (config.SuppressWindowsSnap)
        {
            if (config.SnapRestore is null)
            {
                // Persist immediately. If this is written only by a later Save(), a kill in between
                // leaves the file saying "nothing to restore" while snap is actually off, and the
                // next launch adopts the already-zeroed values as the originals - permanently.
                config.SnapRestore = WindowsSnap.Suppress();
                config.Save();
            }
        }
        else if (config.SnapRestore is { } saved)
        {
            WindowsSnap.Restore(saved);
            config.SnapRestore = null;
            config.Save();
        }
    }

    private void TrackForeground()
    {
        var fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return;

        GetWindowThreadProcessId(fg, out uint pid);
        if (pid == Environment.ProcessId) return;          // our own tray/settings/overlay windows
        if (!WinEventHookService.IsClampTarget(fg)) return;

        lastForeground = fg;
    }

    /// <summary>
    /// Reconciles the shell taskbar with the preference, remembering its previous auto-hide state so
    /// it can be put back — including after a launch that was killed rather than closed.
    /// </summary>
    private void ApplyTaskbarVisibility()
    {
        // Unconditional, and not driven by any record: a run that was killed leaves the shell's bar
        // hidden, and a record that was lost with it leaves nothing to notice. Whatever the file
        // believes, if we are not hiding the taskbar then the taskbar should be on screen.
        if (!config.HideWindowsTaskbar && !SystemRestore.Visible())
        {
            Log.Write("taskbar was hidden and nothing here asked for that; showing it");
            Taskbar.SetHidden(false);
        }

        // Hiding the shell's taskbar is only ever a trade: ours instead of theirs. With no bar of
        // ours on any display that is attached, it is not a trade — it is a machine with no taskbar
        // at all, no notification area, and no way to reach this program by pointing at anything.
        if (config.HideWindowsTaskbar && !AnyBarOnScreen())
        {
            Log.Write("not hiding the Windows taskbar: no ScweenSpit bar on any attached display");
            Notify("Keeping the Windows taskbar: ScweenSpit has no bar on any display that is "
                 + "attached, and hiding it would leave you with none at all.");

            if (config.TaskbarRestore is not null) SystemRestore.Everything(config);
            else if (!SystemRestore.Visible()) Taskbar.SetHidden(false);

            taskbarWatch.Stop();
            return;
        }

        if (config.HideWindowsTaskbar)
        {
            if (config.TaskbarRestore is null)
            {
                config.TaskbarRestore = Taskbar.AutoHide;
                config.Save();          // persisted before we change anything, not after
            }
            Taskbar.SetHidden(true);
            taskbarWatch.Start();
        }
        else if (config.TaskbarRestore is { } wasAutoHidden)
        {
            taskbarWatch.Stop();
            Taskbar.SetHidden(false);
            Taskbar.AutoHide = wasAutoHidden;
            config.TaskbarRestore = null;
            config.Save();
        }

        // Auto-hide as a setting we hold, rather than one we only ever pushed at Windows. Without a
        // record of it a profile cannot put it back, which is how undocking left a taskbar that only
        // appeared on hover.
        if (!config.HideWindowsTaskbar && config.TaskbarAutoHide is { } wanted && Taskbar.AutoHide != wanted)
            Taskbar.AutoHide = wanted;
    }

    /// <summary>
    /// Raised on a system thread, and several times over while a dock settles. Marshalled onto the
    /// UI thread and debounced, because everything it leads to touches windows.
    /// </summary>
    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        try
        {
            marshaller.BeginInvoke(() => { displaySettle.Stop(); displaySettle.Start(); });
        }
        catch (Exception ex) { Log.Write($"display change could not be marshalled: {ex.Message}"); }
    }

    private void OnSessionEnding(object? sender, SessionEndingEventArgs e)
    {
        taskbarWatch.Stop();
        SystemRestore.OnSessionEnding(config);
    }

    /// <summary>
    /// Whether a bar of ours would actually appear somewhere. Bars are configured per display by
    /// the name Windows gives it, so a perfectly good configuration describes no bar at all once
    /// the display it names has been unplugged.
    /// </summary>
    private bool AnyBarOnScreen()
    {
        if (!config.ShowBars || config.Bars.Count == 0) return false;

        foreach (var geo in ZoneManager.AllMonitors())
            if (config.Bars.ContainsKey(geo.Device)) return true;

        return false;
    }

    /// <summary>The display with this device name, if it is still attached.</summary>
    private static MonitorGeometry? MonitorFor(string device)
    {
        foreach (var geo in ZoneManager.AllMonitors())
            if (geo.Device == device) return geo;
        return null;
    }

    private void DisplaysChanged()
    {
        var now = DisplayTopology.Signature();
        if (now == "none")
        {
            Log.Write("displays now none — ignoring transient zero-display state");
            return;
        }

        var was = topology;
        bool different = now != topology;
        topology = now;

        Log.Write($"displays now {now} — {DisplayTopology.Describe()}");

        if (different) Decide(now, was);

        // Whether or not anything above matched: a display may have gone, and a bar reserving space
        // on it has to go with it. Nothing else in the app watches for that.
        ApplyChanges();
    }

    /// <summary>
    /// What a change of displays means. In order of how much the user has said about it: an
    /// arrangement they saved settings for, the one they were in when ScweenSpit last stood down,
    /// then anything else.
    /// </summary>
    private void Decide(string now, string was)
    {
        if (now == "none") return;
        // Back where we handed back from — the monitor is plugged in again. Picking up is the whole
        // point of having recorded it; leaving it stood down would be safe and useless.
        if (config.HandedBack is not null && now == config.HandedBackFrom)
        {
            TakeOverAgain();
            return;
        }

        if (config.FollowDisplayChanges && config.Profiles.TryGetValue(now, out var profile))
        {
            profile.ApplyTo(config);

            // The user said what this arrangement should look like, which settles the question more
            // firmly than anything ScweenSpit decided on its own.
            config.HandedBack = null;
            config.HandedBackFrom = null;

            config.Save();
            Notify($"Switched to {profile.Name ?? now}.");
            Log.Write($"applied profile for {now}");
            return;
        }

        // Nothing saved for this arrangement. The automatic direction is the unsafe one: zones
        // measured against a monitor that has been unplugged, a bar reserving space on it, and the
        // shell's taskbar hidden in favour of one that is no longer anywhere. Stand down instead —
        // that is always recoverable, and being stranded on a laptop panel is not.
        if (config.HandBackOnUnknownDisplays)
        {
            bool already = config.HandedBack is not null;
            HandBackToWindows(returnTo: was);

            if (!already)
                Notify("Displays changed, so ScweenSpit stood down. Plug the display back in to pick "
                     + "up again, or use Take ScweenSpit's settings back up.");
            return;
        }

        if (config.HideWindowsTaskbar)
        {
            Notify(config.FollowDisplayChanges
                ? "New display arrangement. Save settings for it in Settings \u2192 Displays."
                : "Displays changed. Following them is switched off in Settings \u2192 Displays.");
            Log.Write($"no profile for {now}; settings left as they are");
        }
    }

    /// <summary>Moves windows out from under any bar that has taken space they were occupying.</summary>
    private void ReflowAroundBars()
    {
        hook.ReflowManagedWindows();

        foreach (var geo in ZoneManager.AllMonitors())
        {
            if (zones.ActiveBarStrip(geo) is { } strip)
                hook.ArrangeOverlapping(strip);
        }

        var overlay = WinEventHookService.ScreenCaptureOverlay();
        TaskbarWindow.SyncAllZOrder(overlay);
        needs.SyncZOrder(overlay);
        hook.RefreshTopmost(reassert: true, overlay: overlay);
    }

    /// <summary>Same bookkeeping as the snap and taskbar settings: remember, change, put back.</summary>
    private void ApplyAnimationPreference()
    {
        if (config.StopMinimiseAnimation)
        {
            if (config.AnimationRestore is null)
            {
                config.AnimationRestore = Taskbar.MinimiseAnimation;
                config.Save();
            }
            Taskbar.MinimiseAnimation = false;
        }
        else if (config.AnimationRestore is { } wasOn)
        {
            Taskbar.MinimiseAnimation = wasOn;
            config.AnimationRestore = null;
            config.Save();
        }
    }

    private void ExcludeActiveApp()
    {
        var hWnd = lastForeground;
        if (hWnd == IntPtr.Zero || !IsWindow(hWnd)) { Notify("No recent window to exclude."); return; }

        var name = WinEventHookService.OwnerProcessOf(hWnd);
        if (name is "?" or "ScweenSpit") { Notify($"Cannot exclude '{name}'."); return; }

        if (config.Exclude.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            config.Exclude.RemoveAll(e => e.Equals(name, StringComparison.OrdinalIgnoreCase));
            Notify($"{name} is no longer excluded.");
        }
        else
        {
            config.Exclude.Add(name);
            Notify($"{name} will no longer be clamped.");
        }
        config.Save();
    }

    // ---- diagnostics -------------------------------------------------------

    private void LogStartup()
    {
        var monitors = ZoneManager.AllMonitors();
        Log.Write($"autoclamp={config.AutoClamp} drag={config.DragToZone}/{config.DragModifier} " +
                  $"debounce={config.DebounceMs}ms hooks={(hook.Running ? "up" : "DOWN")} monitors={monitors.Count}");

        int total = 0;
        foreach (var geo in monitors)
        {
            var rects = zones.ZonesFor(geo);
            total += rects.Count;
            Log.Write($"monitor {geo.Device} bounds={geo.Bounds} work={geo.Work} basis={zones.Basis(geo)} optedOut={zones.IsOptedOut(geo)}");
            for (int i = 0; i < rects.Count; i++)
                Log.Write($"    zone {i}: {rects[i]}  ({rects[i].Rect.Width}x{rects[i].Rect.Height})");
        }

        Notify(monitors.Count == 0
            ? "No monitors detected — see the log."
            : $"{monitors.Count} monitor(s), {total} zones. Clamping {(hook.Running ? "active" : "off")}.");
    }

    /// <summary>
    /// Looks for a newer release in the background, at most once a day, and does no more than say so.
    /// Installing is always a deliberate act — an app that replaces itself unasked is a liability.
    /// </summary>
    private async void CheckForUpdatesQuietly()
    {
        if (!config.CheckForUpdates) return;
        if (config.LastUpdateCheck is { } last && DateTime.Now - last < TimeSpan.FromDays(1)) return;

        try
        {
            var update = await Updater.CheckAsync(config);
            config.LastUpdateCheck = DateTime.Now;
            config.Save();

            if (update is null) return;

            pendingUpdate = update;
            Notify($"Version {update.Version} is available — click Update in the menu to install it.");
        }
        catch (Exception ex)
        {
            // A failed check is not worth interrupting anyone over.
            Log.WriteOnce("update-check", $"update check failed: {ex.Message}");
        }
    }

    private async void RunUpdateFromMenuAsync()
    {
        if (updating) return;

        if (Updater.LauncherPath() is null)
        {
            OpenSettings("Updates");
            return;
        }

        updating = true;
        try
        {
            var update = await Updater.CheckAsync(config) ?? pendingUpdate;
            config.LastUpdateCheck = DateTime.Now;
            config.Save();

            if (update is null || update.Version <= Updater.Current)
            {
                pendingUpdate = null;
                Notify($"Version {Updater.Current} is the latest.");
                return;
            }

            pendingUpdate = update;
            Notify($"Downloading ScweenSpit {update.Version} and restarting…");

            if (!string.IsNullOrWhiteSpace(update.Notes))
                Log.Write($"update {update.Version} notes: {update.Notes.Trim()}");

            var replaced = await Updater.ApplyAsync(update);

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(replaced)
            {
                Arguments = $"--replacing {Environment.ProcessId}",
                UseShellExecute = true,
            });
            tray.Visible = false;
            ExitThread();
        }
        catch (Exception ex)
        {
            Log.Write($"menu update failed: {ex}");
            Notify($"Update failed: {ex.Message}");
            OpenSettings("Updates");
        }
        finally
        {
            updating = false;
        }
    }

    private void Notify(string message)
    {
        needsBalloon = false;
        balloonApproval = null;
        tray.ShowBalloonTip(3000, "ScweenSpit", message, ToolTipIcon.Info);
    }

    /// <summary>
    /// Something the orchestrator is now waiting on you for. Raised once per need, off the UI thread;
    /// several arriving together are one notification, not a stack of them.
    /// </summary>
    private void OnNeedsArrived(IReadOnlyList<OrchestraNeedItem> arrived)
    {
        try
        {
            marshaller.BeginInvoke(() =>
            {
                needs.Announce();
                if (!config.Orchestra.NeedsToast || arrived.Count == 0) return;

                bool blocking = arrived.Any(i => i.Need.Blocking);
                var first = arrived.FirstOrDefault(i => i.Need.Blocking) ?? arrived[0];
                // One approval: the notification is a link straight to its page in the console.
                bool single = arrived.Count == 1 && NeedActions.IsApproval(first.Need) && NeedActions.GoesToPage(first.Need);
                string title = arrived.Count == 1
                    ? $"{(blocking ? "Blocking — " : "")}{OrchestraUsage.NeedKindLabel(first.Need.Kind)}"
                    : $"{arrived.Count} things need you{(blocking ? " (blocking)" : "")}";
                string text = first.Need.Title
                    + (first.Need.Where is { Length: > 0 } where ? $"\n{where}" : "")
                    + (arrived.Count > 1 ? $"\n…and {arrived.Count - 1} more" : "")
                    + (single ? "\nClick to open the approval page." : "\nClick to see what needs you.");

                needsBalloon = true;
                balloonApproval = single ? (first.Feed.Url, first.Need.Id) : null;
                tray.ShowBalloonTip(10_000, title.Length > 63 ? title[..63] : title,
                                    text.Length > 255 ? text[..255] : text,
                                    blocking ? ToolTipIcon.Warning : ToolTipIcon.Info);
            });
        }
        catch (Exception ex) { Log.Write($"need notification could not be marshalled: {ex.Message}"); }
    }

    // ---- hotkeys -----------------------------------------------------------

    private void RegisterHotkeys()
    {
        const uint mods = MOD_WIN | MOD_ALT | MOD_NOREPEAT;
        bool ok = RegisterHotKey(hotkeys.Handle, HotkeyPrev,  mods, VK_LEFT)
                & RegisterHotKey(hotkeys.Handle, HotkeyNext,  mods, VK_RIGHT)
                & RegisterHotKey(hotkeys.Handle, HotkeyZones, mods, VK_Z)
                & RegisterHotKey(hotkeys.Handle, HotkeySpan,  mods, VK_S)
                & RegisterHotKey(hotkeys.Handle, HotkeyFill,  mods, VK_F);

        // The two that have to work when nothing else does. Hiding the shell's taskbar takes the
        // notification area with it, and a bar of ours needs a display it is configured for — so
        // there are arrangements with no icon of ours anywhere on screen, and the settings window
        // is then unreachable by pointing at anything. A keystroke needs nothing to be visible.
        bool reachable = RegisterHotKey(hotkeys.Handle, HotkeySettings, mods, VK_HOME)
                       & RegisterHotKey(hotkeys.Handle, HotkeyHandBack, mods, VK_END);

        if (!ok) Notify("Some Win+Alt hotkeys could not be registered (already in use).");

        // Worth its own line in the log: if this is the arrangement with no icon on screen, this
        // line is the difference between a machine that can be recovered and one that cannot.
        Log.Write(reachable
            ? "rescue hotkeys: Win+Alt+Home opens settings, Win+Alt+End hands back to Windows"
            : "*** rescue hotkeys COULD NOT be registered; --restore is the way back ***");

        if (!reachable)
            Notify("Win+Alt+Home / Win+Alt+End are taken by something else. If ScweenSpit becomes "
                 + "unreachable, run ScweenSpit.exe --restore.");
    }

    private void OnHotkey(int id)
    {
        if (id == HotkeySettings) { OpenSettings(); return; }
        if (id == HotkeyHandBack) { if (config.HandedBack is null) HandBackToWindows(); else TakeOverAgain(); return; }
        if (id == HotkeyZones) { overlay.Toggle(zones); return; }

        if (id == HotkeyFill)
        {
            var target = GetForegroundWindow();
            if (target == IntPtr.Zero || !WinEventHookService.IsClampTarget(target)) return;

            Notify(hook.ToggleFillAllowed(target)
                ? "This window may fill the whole display when fullscreen."
                : "This window follows the normal rules again.");
            return;
        }

        if (id == HotkeySpan)
        {
            var target = GetForegroundWindow();
            if (target == IntPtr.Zero || !WinEventHookService.IsClampTarget(target)) return;

            bool allowed = hook.ToggleSpanAllowed(target);
            Notify(allowed
                ? "This window may span displays."
                : "This window will be kept on one display.");
            return;
        }

        var hWnd = GetForegroundWindow();
        if (hWnd == IntPtr.Zero || !WinEventHookService.IsClampTarget(hWnd)) return;
        if (!GetWindowRect(hWnd, out var win) || !ZoneManager.TryGetMonitor(hWnd, out var geo)) return;

        // The preset's own label promises inaction; an explicit gesture should not override that.
        if (zones.IsOptedOut(geo)) { Notify($"{geo.Device.TrimStart('\\', '.')} is set to be left alone."); return; }
        if (config.IsExcluded(WinEventHookService.OwnerProcessOf(hWnd), Native.ClassNameOf(hWnd))) return;

        var rects = zones.ZonesFor(geo);
        if (rects.Count == 0) return;

        int delta = id == HotkeyNext ? 1 : -1;
        int index = (ZoneManager.PickZoneIndex(rects, win) + delta + rects.Count) % rects.Count;

        hook.Apply(hWnd, rects[index]);
    }

    // ---- plumbing ----------------------------------------------------------

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            // Before anything else, and before anything that could throw. Handing the machine back
            // is the one part of shutting down that the user cannot do without, and it used to come
            // last — after six disposals, any of which failing would have taken it with them.
            //
            // The watchdog goes first or it puts the taskbar straight back.
            taskbarWatch.Stop();
            SystemRestore.Everything(config);

            UnregisterHotKey(hotkeys.Handle, HotkeyPrev);
            UnregisterHotKey(hotkeys.Handle, HotkeyNext);
            UnregisterHotKey(hotkeys.Handle, HotkeyZones);
            UnregisterHotKey(hotkeys.Handle, HotkeySpan);
            UnregisterHotKey(hotkeys.Handle, HotkeyFill);
            UnregisterHotKey(hotkeys.Handle, HotkeySettings);
            UnregisterHotKey(hotkeys.Handle, HotkeyHandBack);

            foregroundWatch.Dispose();
            ClaudeUsage.Stop();      // stops the poll loops before the process winds down
            AntigravityUsage.Stop();
            RemoteChatUsage.Stop();
            BambuUsage.Stop();
            OrchestraUsage.NeedsArrived -= OnNeedsArrived;
            OrchestraUsage.Stop();
            needs.Dispose();
            StartMenu.Unwatch();     // before the bars go, since it asks them where to put things
            bars.Dispose();          // releases the appbar reservations
            hook.Dispose();
            overlay.Dispose();
            settings?.Dispose();

            WindowList.Raised -= raised;
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            SystemEvents.SessionEnding -= OnSessionEnding;
            displaySettle.Dispose();
            marshaller.Dispose();
            taskbarWatch.Dispose();
            reflow.Dispose();

            SystemRestore.Everything(config);

            tray.Visible = false;
            tray.Dispose();
            hotkeys.DestroyHandle();
        }
        base.Dispose(disposing);
    }

    /// <summary>Hidden window: RegisterHotKey needs an HWND and a WndProc to deliver WM_HOTKEY to.</summary>
    private sealed class HotkeyWindow(Action<int> onHotkey, Action onStandDown, Action onQuit, Action onWorkArea) : NativeWindow
    {
        // Unparented on purpose. A message-only window would be tidier and would never receive the
        // broadcast below, which is the entire reason this one exists.
        public void CreateControl() => CreateHandle(new CreateParams());

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_DISPLAYCHANGE || (m.Msg == WM_SETTINGCHANGE && (int)m.WParam == SPI_SETWORKAREA))
                onWorkArea();

            if (m.Msg == WM_HOTKEY) onHotkey((int)m.WParam);
            else if (m.Msg != 0 && m.Msg == SystemRestore.StandDownMessage) onStandDown();
            else if (m.Msg != 0 && m.Msg == SystemRestore.QuitMessage) onQuit();
            base.WndProc(ref m);
        }
    }
}
