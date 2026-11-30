using Xunit;

namespace ScweenSpit.Tests;

/// <summary>
/// A model of Chromium's fullscreen window (HWNDMessageHandler) against the real gate and queue:
/// any announced position change comes out as the whole display, a press in the page is one, and
/// losing the focus to a window on the same display sets a state in which the page ignores quiet
/// moves. It stands in for Windows; only a PC can show that Windows agrees.
/// </summary>
public class BrowserScenarioTests
{
    private const int App = 1;
    private readonly PutBackGate<int> gate = new();
    private readonly SettleQueue<int> queue = new(80, 400);
    private long now = 10_000;
    private uint input = 1;

    // The window, as Windows and the browser see it.
    private bool fullscreen, big, pageBig, background, foreground = true;
    private int display = 1, zoneDisplay;
    private int moves, quickMoves, quickMovesInBackground;

    // The switches.
    private bool autoClamp = true, clampWebApps = true, exempt;

    // ---- the browser -------------------------------------------------------

    private void EnterFullscreen() { input++; fullscreen = true; Grow(); Settle(); }
    private void LeaveFullscreen() { input++; fullscreen = big = pageBig = false; gate.LeftFullscreen(App); Settle(); }

    private void Grow() { big = pageBig = true; Look(settled: false); }

    private void Press()
    {
        input++;
        if (fullscreen && !big) Grow();
    }

    private void SwitchAway(bool sameDisplay, bool eventFirst = true)
    {
        input++;
        foreground = false;
        if (eventFirst) Foreground();
        if (sameDisplay) { background = true; big = true; Look(settled: false); }
        if (!eventFirst) Foreground();
        Settle();
    }

    private void SwitchBack(bool press, bool eventFirst = true)
    {
        input++;
        foreground = true;
        if (eventFirst) Foreground();
        big = pageBig = true;
        Look(settled: false);
        background = false;     // cleared only after the resize
        if (!eventFirst) Foreground();
        if (press) Press();
        Settle();
    }

    // ---- what the app does on each event -----------------------------------

    private void Foreground()
    {
        queue.Restart(now);
        foreach (var w in gate.Cause(now)) queue.Add(w, now);
    }

    private void Look(bool settled)
    {
        if (!fullscreen || !big) return;
        if (!FullscreenHold.Holds(autoClamp, clampWebApps, exempt, gate.IsReleased(App))) return;

        switch (gate.Grew(App, false, exact: !background, foreground, settled, input, now))
        {
            case PutBack.Wait: queue.Add(App, now); break;
            case PutBack.Quick: queue.Remove(App); quickMoves++; if (background) quickMovesInBackground++; Move(clear: false); break;
            case PutBack.Move: Move(clear: true); break;
            case PutBack.Refuse: gate.Refused(App); break;
        }
    }

    private void Move(bool clear)
    {
        gate.Answered(App, foreground, input, now);
        moves++;
        if (clear) background = false;
        big = false;
        if (!background) pageBig = false;
        zoneDisplay = display;
    }

    private void Pass(long ms)
    {
        for (long end = now + ms; now < end;)
        {
            now += 20;
            if (now % 200 == 0 && foreground && gate.WorthAnotherLook(App, input)) queue.Add(App, now);
            foreach (var _ in queue.Take(now)) Look(settled: true);
        }
    }

    private void Settle() => Pass(1_000);

    private void AssertHeld()
    {
        Assert.True(fullscreen);
        Assert.False(big);
        Assert.False(pageBig);
        Assert.Equal(display, zoneDisplay);
    }

    // ---- scenarios ---------------------------------------------------------

    [Fact]
    public void A_click_inside_is_put_back_before_the_button_comes_up()
    {
        EnterFullscreen();
        Press();
        AssertHeld();           // no time has passed
        Assert.Equal(2, moves);
        Assert.Equal(1, quickMoves);
    }

    [Fact]
    public void Every_click_is_put_back_and_none_costs_more_than_one_move()
    {
        EnterFullscreen();
        for (int i = 0; i < 100; i++) { Press(); AssertHeld(); Pass(500); }
        Assert.Equal(101, moves);
    }

    [Fact]
    public void A_triple_click_is_put_back()
    {
        EnterFullscreen();
        for (int i = 0; i < 3; i++) { Press(); Pass(120); AssertHeld(); }
    }

    [Fact]
    public void The_old_rule_alone_would_leave_a_click_large()
    {
        EnterFullscreen();
        Assert.Equal(PutBack.Refuse, gate.Decide(App, inPlace: false));
    }

    [Theory]
    [InlineData(true, true)] [InlineData(true, false)] [InlineData(false, true)] [InlineData(false, false)]
    public void A_click_in_another_window_and_back(bool sameDisplay, bool eventFirst)
    {
        EnterFullscreen();
        SwitchAway(sameDisplay, eventFirst);
        AssertHeld();
        SwitchBack(press: true, eventFirst);
        AssertHeld();
        Press();
        AssertHeld();
    }

    /// <summary>Alt+Tab and the taskbar look the same from here: a change of foreground and no press in the page.</summary>
    [Theory]
    [InlineData(true)] [InlineData(false)]
    public void Alt_tab_or_a_taskbar_click_away_and_back(bool sameDisplay)
    {
        EnterFullscreen();
        SwitchAway(sameDisplay);
        AssertHeld();
        SwitchBack(press: false);
        AssertHeld();
        Press();
        AssertHeld();
    }

    /// <summary>The taskbar takes the focus for a moment before handing it on.</summary>
    [Fact]
    public void Focus_bouncing_through_the_taskbar()
    {
        EnterFullscreen();
        input++;
        foreground = false;
        Foreground();
        background = big = true;
        Look(settled: false);
        Pass(40);
        SwitchBack(press: false);
        AssertHeld();
    }

    [Fact]
    public void A_click_soon_after_switching_back_waits_for_the_browser()
    {
        EnterFullscreen();
        SwitchAway(sameDisplay: true);
        input++;
        foreground = true;
        Foreground();
        Grow();
        background = false;
        Pass(120);
        AssertHeld();
        int before = quickMoves;
        Press();
        Assert.Equal(before, quickMoves);
        Settle();
        AssertHeld();
    }

    [Fact]
    public void Clicks_after_moving_to_a_second_display()
    {
        EnterFullscreen();
        LeaveFullscreen();
        display = 2;
        EnterFullscreen();
        AssertHeld();
        Press();
        AssertHeld();
        Assert.Equal(2, zoneDisplay);
    }

    [Fact]
    public void Leaving_fullscreen_leaves_the_window_alone()
    {
        EnterFullscreen();
        Press();
        LeaveFullscreen();
        int before = moves;
        Press();
        Settle();
        Assert.Equal(before, moves);
        EnterFullscreen();
        AssertHeld();
    }

    [Fact]
    public void Leaving_fullscreen_while_a_put_back_is_waiting_moves_nothing()
    {
        fullscreen = true;
        Grow();
        LeaveFullscreen();
        Assert.Equal(0, moves);
    }

    [Theory]
    [InlineData(false, true, false)] [InlineData(true, false, false)] [InlineData(true, true, true)]
    public void Switched_off_or_exempt_nothing_is_moved(bool clamp, bool webApps, bool isExempt)
    {
        (autoClamp, clampWebApps, exempt) = (clamp, webApps, isExempt);
        EnterFullscreen();
        Press();
        SwitchAway(sameDisplay: true);
        SwitchBack(press: true);
        Assert.Equal(0, moves);
        Assert.True(big);
    }

    [Fact]
    public void Switching_off_stops_it_at_the_next_click()
    {
        EnterFullscreen();
        clampWebApps = false;
        Press();
        Settle();
        Assert.Equal(1, moves);
    }

    // ---- a busy browser, and the order things really arrive in -------------

    /// <summary>Within one browser the window is resized before Windows calls anything else foreground.</summary>
    [Fact]
    public void Sent_to_the_background_while_still_reported_in_front()
    {
        EnterFullscreen();
        Press();
        Pass(2_000);
        input++;
        background = big = true;
        Look(settled: false);
        foreground = false;
        Foreground();
        Settle();
        AssertHeldInBackground();
    }

    private void AssertHeldInBackground()
    {
        Assert.Equal(0, quickMovesInBackground);
        AssertHeld();
    }

    /// <summary>Two presses queue up in a stalled browser; the first put-back uses up both stamps.</summary>
    [Fact]
    public void A_double_click_into_a_stalled_browser_comes_back_on_the_next_input()
    {
        EnterFullscreen();
        input += 4;
        Grow();
        Grow();
        Settle();
        Assert.True(big);
        input++;        // the mouse moves, or the next click
        Settle();
        AssertHeld();
    }

    [Fact]
    public void A_press_handled_after_the_put_back_comes_back_on_the_next_input()
    {
        EnterFullscreen();
        SwitchAway(sameDisplay: true);
        SwitchBack(press: false);
        Grow();
        Settle();
        Assert.True(big);
        input++;
        Settle();
        AssertHeld();
    }

    [Fact]
    public void Looking_again_stops_when_there_is_nothing_to_gain()
    {
        EnterFullscreen();
        Assert.False(gate.AnyWaitingForInput);
        for (int i = 0; i < 3_000; i++) { input++; if (!big) Grow(); Pass(20); }
        Settle();
        Assert.True(gate.OverLimit(App));
        Assert.False(gate.AnyWaitingForInput);
    }

    // ---- limits ------------------------------------------------------------

    [Fact]
    public void An_app_that_insists_without_input_is_not_fought()
    {
        EnterFullscreen();
        int before = moves;
        for (int i = 0; i < 1_000; i++) { if (!big) Grow(); Pass(20); }
        Assert.Equal(before, moves);
    }

    [Fact]
    public void One_input_buys_one_put_back()
    {
        EnterFullscreen();
        Press();
        int before = moves;
        for (int i = 0; i < 1_000; i++) { if (!big) Grow(); Pass(20); }
        Assert.Equal(before, moves);
    }

    [Fact]
    public void An_app_that_insists_while_the_mouse_moves_is_stopped_at_the_limit()
    {
        EnterFullscreen();
        int before = moves;
        for (int i = 0; i < 3_000; i++) { input++; if (!big) Grow(); Pass(20); }
        Assert.Equal(PutBackGate<int>.InputLimit, moves - before);
        Assert.True(gate.OverLimit(App));
    }

    [Fact]
    public void Past_the_limit_the_next_window_switch_brings_it_back()
    {
        EnterFullscreen();
        for (int i = 0; i < 3_000; i++) { input++; if (!big) Grow(); Pass(20); }
        Assert.True(big);
        SwitchAway(sameDisplay: true);
        Settle();
        SwitchBack(press: false);
        AssertHeld();
    }

    [Fact]
    public void Input_elsewhere_does_not_license_moves_in_the_background()
    {
        EnterFullscreen();
        SwitchAway(sameDisplay: false);
        int before = moves;
        for (int i = 0; i < 100; i++) { input++; if (!big) Grow(); Pass(20); }
        Assert.InRange(moves - before, 0, 1);
    }

    [Fact]
    public void A_closed_window_is_forgotten()
    {
        EnterFullscreen();
        Press();
        gate.LeftFullscreen(App);
        Assert.Contains(App, gate.Windows);
        gate.Forget(App);
        Assert.DoesNotContain(App, gate.Windows);
    }
}
