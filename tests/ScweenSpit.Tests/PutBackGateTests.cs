using Xunit;

namespace ScweenSpit.Tests;

public class PutBackGateTests
{
    private readonly PutBackGate<int> gate = new();

    [Fact]
    public void Puts_a_window_back_once_then_stops_for_good_while_it_insists()
    {
        Assert.Equal(PutBack.Move, gate.Grew(1, 0));
        Assert.Equal(PutBack.StopNow, gate.Grew(1, 100));
        for (long t = 200; t < 60_000; t += 700)
            Assert.Equal(PutBack.Stopped, gate.Grew(1, t));
    }

    [Fact]
    public void A_later_expansion_gets_its_own_put_back()
    {
        Assert.Equal(PutBack.Move, gate.Grew(1, 0));
        Assert.Equal(PutBack.Move, gate.Grew(1, PutBackGate<int>.InsistMs));
    }

    [Fact]
    public void Leaving_full_size_rearms_but_does_not_excuse_insisting()
    {
        gate.Grew(1, 0);
        gate.Grew(1, 100);
        gate.Shrank(1);
        Assert.Equal(PutBack.StopNow, gate.Grew(1, 200));
        gate.Shrank(1);
        Assert.Equal(PutBack.Move, gate.Grew(1, 5_000));
    }

    [Fact]
    public void Windows_do_not_affect_each_other()
    {
        gate.Grew(1, 0);
        gate.Grew(1, 1);
        Assert.Equal(PutBack.Move, gate.Grew(2, 1));
    }
}
