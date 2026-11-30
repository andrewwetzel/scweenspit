namespace ScweenSpit;

/// <summary>
/// The decisions behind holding a fullscreen web app in its zone. Nothing here touches a window, so
/// it can be tested on any OS.
/// </summary>
public static class FullscreenHold
{
    private const long WS_CAPTION = 0x00C00000L;

    /// <summary>
    /// Whether an application id belongs to an installed web app rather than a browser window.
    /// Chrome and Edge put "_crx_" in an app's id; Edge apps registered as packages end in "!App".
    /// Only asked of browsers, because every Store app has a "!" in its id too.
    /// </summary>
    public static bool IsInstalledWebApp(string process, string appId) =>
        Browsers.Contains(process)
        && (appId.Contains("_crx_", StringComparison.OrdinalIgnoreCase) || appId.Contains('!'));

    private static readonly HashSet<string> Browsers = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "brave", "vivaldi", "chromium",
    };

    /// <summary>No title bar. WS_CAPTION is two bits, and both are needed to have one.</summary>
    public static bool IsChromeless(long style) => (style & WS_CAPTION) != WS_CAPTION;

    /// <summary>
    /// A browser shrinks its background fullscreen window to one pixel short of the display, and
    /// will not lay the page out again while it remembers having done so.
    /// </summary>
    public static bool IsBackgroundShrink(int windowHeight, int monitorHeight) =>
        monitorHeight - windowHeight == 1;
}
