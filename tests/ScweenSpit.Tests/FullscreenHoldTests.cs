using Xunit;

namespace ScweenSpit.Tests;

public class FullscreenHoldTests
{
    [Theory]
    [InlineData("chrome", "Chrome._crx_abcdefgh", true)]
    [InlineData("chrome", "Chrome._crx_abcdefgh.UserData.Profile1", true)]
    [InlineData("msedge", "MSEdge._crx_abcdefgh", true)]
    [InlineData("msedge", "example.com-1A2B3C4D_abcdefghjkmnp!App", true)]
    [InlineData("chrome", "Chrome", false)]
    [InlineData("chrome", "Chrome.UserData.Profile1", false)]
    [InlineData("msedge", "MSEdge", false)]
    [InlineData("chrome", "", false)]
    [InlineData("SomeGame", "Publisher.Game_abcdefgh!App", false)]
    public void Tells_a_web_app_from_everything_else(string process, string appId, bool expected) =>
        Assert.Equal(expected, FullscreenHold.IsInstalledWebApp(process, appId));

    [Theory]
    [InlineData(0x00C00000L, false)]
    [InlineData(0x00CF0000L, false)]
    [InlineData(0x00040000L, true)]   // a sizing frame is not a title bar
    [InlineData(0x00800000L, true)]   // nor is a border
    [InlineData(0L, true)]
    public void Chromeless_means_no_title_bar(long style, bool expected) =>
        Assert.Equal(expected, FullscreenHold.IsChromeless(style));

    [Theory]
    [InlineData(1439, 1440, true)]
    [InlineData(1440, 1440, false)]
    [InlineData(1438, 1440, false)]
    public void Background_shrink_is_exactly_one_pixel(int window, int monitor, bool expected) =>
        Assert.Equal(expected, FullscreenHold.IsBackgroundShrink(window, monitor));
}
