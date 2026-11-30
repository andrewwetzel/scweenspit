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
        && (appId.Contains("_crx_", StringComparison.OrdinalIgnoreCase)
            || (appId.Contains('!') && !appId.StartsWith("Microsoft.MicrosoftEdge", StringComparison.OrdinalIgnoreCase)));

    public static bool IsBrowser(string process) => Browsers.Contains(process);

    private static readonly HashSet<string> Browsers = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "brave", "vivaldi", "chromium",
    };

    /// <summary>No title bar. WS_CAPTION is two bits, and both are needed to have one.</summary>
    public static bool IsChromeless(long style) => (style & WS_CAPTION) != WS_CAPTION;

    /// <summary>Whether a fullscreen web app is ours to hold: both switches on, and not let go by hand.</summary>
    public static bool Holds(bool autoClamp, bool clampWebApps, bool exempt, bool released) =>
        autoClamp && clampWebApps && !exempt && !released;

}
