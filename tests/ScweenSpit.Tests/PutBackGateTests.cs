using Xunit;

namespace ScweenSpit.Tests;

public class PutBackGateTests
{
    private readonly PutBackGate<int> gate = new();

    /// <summary>What the app does on each event, in miniature. Returns whether it moved the window.</summary>
    private bool Grew(int window = 1, bool inPlace = false)
    {
        switch (gate.Decide(window, inPlace))
        {
            case PutBack.Move: gate.Moved(window); return true;
            case PutBack.Refuse: gate.Refused(window); return false;
            default: return false;
        }
    }

    // ---- at most one put-back per expansion, in every layout ---------------

    /// <summary>Zones that fall short of a 2560x1440 display by this much on each side.</summary>
    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)] [InlineData(5)]
    [InlineData(8)] [InlineData(12)] [InlineData(13)] [InlineData(40)] [InlineData(600)]
    public void An_insisting_app_is_moved_once_whatever_the_zone(int inset)
    {
        int moves = 0;
        for (int i = 0; i < 1_000; i++)
            if (Grew(inPlace: inset <= 2)) moves++;
        Assert.Equal(1, moves);
    }

    [Fact]
    public void An_insisting_app_gets_one_move_for_each_cause()
    {
        int moves = 0;
        for (int c = 0; c < 10; c++)
        {
            gate.Cause();
            for (int i = 0; i < 50; i++) if (Grew()) moves++;
        }
        Assert.Equal(10, moves);
    }

    [Fact]
    public void A_window_in_place_is_never_called_insisting()
    {
        Grew(inPlace: true);
        Assert.Equal(PutBack.InPlace, gate.Decide(1, inPlace: true));
    }

    [Fact]
    public void A_placement_by_hand_uses_up_the_put_back()
    {
        gate.Moved(1);
        Assert.False(Grew());
    }

    [Fact]
    public void Windows_do_not_affect_each_other()
    {
        Assert.True(Grew(1));
        Assert.True(Grew(2));
        Assert.False(Grew(1));
    }

    // ---- no guess of insisting from a work-area change ---------------------

    [Fact]
    public void Growth_after_a_work_area_change_is_put_back()
    {
        gate.Work("a");
        Assert.True(Grew());
        gate.Work("b");
        Assert.True(Grew());
    }

    [Fact]
    public void Growth_after_a_work_area_message_is_put_back_even_if_nothing_differs()
    {
        gate.Work("a");
        Assert.True(Grew());
        gate.Cause();
        gate.Work("a");
        Assert.True(Grew());
    }

    [Fact]
    public void Every_step_of_a_bar_being_resized_is_put_back()
    {
        for (int thickness = 30; thickness < 80; thickness++)
        {
            gate.Work($"bar {thickness}");
            Assert.True(Grew());
        }
    }

    [Fact]
    public void A_work_area_message_that_arrives_after_the_growth_still_counts()
    {
        Assert.True(Grew());
        Assert.False(Grew());
        Assert.Equal(new[] { 1 }, gate.Cause());
        Assert.True(Grew());
        Assert.Empty(gate.Cause());
    }

    [Fact]
    public void An_unchanged_work_area_is_not_a_cause()
    {
        gate.Work("a");
        Assert.True(Grew());
        gate.Work("a");
        Assert.False(Grew());
    }

    // ---- the rest ----------------------------------------------------------

    [Fact]
    public void A_refusal_is_reported_once_for_each_cause()
    {
        gate.Moved(1);
        Assert.True(gate.Refused(1));
        Assert.False(gate.Refused(1));
        gate.Cause();
        Assert.True(gate.Refused(1));
    }

    [Fact]
    public void Leaving_fullscreen_allows_another()
    {
        Assert.True(Grew());
        gate.LeftFullscreen(1);
        Assert.True(Grew());
    }

    [Fact]
    public void Released_until_it_leaves_fullscreen_or_is_placed_by_hand()
    {
        gate.Release(1);
        gate.Cause();
        Assert.True(gate.IsReleased(1));
        gate.LeftFullscreen(1);
        Assert.False(gate.IsReleased(1));
        gate.Release(1);
        gate.Moved(1);
        Assert.False(gate.IsReleased(1));
    }
}

public class SettleQueueTests
{
    private readonly SettleQueue<int> queue = new(80, 400);

    [Fact]
    public void Waits_for_the_burst_to_finish()
    {
        queue.Add(1, 0);
        queue.Add(1, 70);
        Assert.Empty(queue.Take(80));
        Assert.Equal(new[] { 1 }, queue.Take(150));
        Assert.True(queue.IsEmpty);
    }

    [Fact]
    public void Does_not_wait_for_ever()
    {
        for (int t = 0; t <= 400; t += 10) queue.Add(1, t);
        Assert.Equal(new[] { 1 }, queue.Take(400));
    }

    [Fact]
    public void A_cause_near_the_deadline_puts_it_off()
    {
        queue.Add(1, 0);
        queue.Restart(70);
        Assert.Empty(queue.Take(149));
        Assert.Equal(new[] { 1 }, queue.Take(150));
    }
}
