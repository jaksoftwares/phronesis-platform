namespace Phronesis.Application.Identity;

/// <summary>
/// Turns a browser's user-agent string into something a person recognises in their device list, such as
/// "Chrome on Android". Deliberately coarse: no versions, no device models. Order matters, because most
/// browsers also claim to be the ones they are built on (Edge says Chrome and Safari, Chrome says Safari).
/// </summary>
public static class DeviceNames
{
    public const string Unknown = "Unknown device";

    private static readonly (string Marker, string Name)[] Browsers =
    [
        ("Edg/", "Edge"),
        ("EdgA/", "Edge"),
        ("EdgiOS/", "Edge"),
        ("OPR/", "Opera"),
        ("SamsungBrowser/", "Samsung Internet"),
        ("Firefox/", "Firefox"),
        ("FxiOS/", "Firefox"),
        ("CriOS/", "Chrome"),
        ("Chrome/", "Chrome"),
        ("Safari/", "Safari"),
    ];

    private static readonly (string Marker, string Name)[] Systems =
    [
        ("iPhone", "iPhone"),
        ("iPad", "iPad"),
        ("Android", "Android"),
        ("CrOS", "ChromeOS"),
        ("Windows", "Windows"),
        ("Mac OS X", "macOS"),
        ("Macintosh", "macOS"),
        ("Linux", "Linux"),
    ];

    public static string Describe(string? userAgent)
    {
        if (string.IsNullOrWhiteSpace(userAgent))
        {
            return Unknown;
        }

        var browser = First(Browsers, userAgent);
        var system = First(Systems, userAgent);
        return (browser, system) switch
        {
            ({ } b, { } s) => $"{b} on {s}",
            ({ } b, null) => b,
            (null, { } s) => s,
            _ => Unknown,
        };
    }

    private static string? First((string Marker, string Name)[] table, string userAgent) =>
        Array.Find(table, e => userAgent.Contains(e.Marker, StringComparison.Ordinal)).Name;
}
