using Xunit;

namespace ScweenSpit.Tests;

public class PutBackGateTests
{
    private readonly PutBackGate<int> gate = new();

    [Fact]
    public void One_put_back_for_each_foreground_change()
    {
        Assert.False(gate.Spent(1, 7));
        gate.Moved(1, 7);
        Assert.True(gate.Spent(1, 7));
        Assert.False(gate.Spent(1, 8));
    }

    [Fact]
    public void A_refusal_is_reported_once_per_foreground_change()
    {
        gate.Moved(1, 7);
        Assert.True(gate.Refuse(1, 7));
        Assert.False(gate.Refuse(1, 7));
        Assert.True(gate.Refuse(1, 8));
    }

    [Fact]
    public void Leaving_fullscreen_allows_another()
    {
        gate.Moved(1, 7);
        gate.LeftFullscreen(1);
        Assert.False(gate.Spent(1, 7));
    }

    [Fact]
    public void Windows_do_not_affect_each_other()
    {
        gate.Moved(1, 7);
        Assert.False(gate.Spent(2, 7));
    }
}
