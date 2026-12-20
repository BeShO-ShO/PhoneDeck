namespace PhoneDeck.Linux;

/// <summary>The service's address on the session bus, used by the window and the command line.</summary>
public static class Ipc
{
    public const string BusName = "io.github.beshosho.PhoneDeck.Service";
    public const string Path = "/io/github/beshosho/PhoneDeck/Service";
    public const string Interface = "io.github.beshosho.PhoneDeck.Service1";
}

/// <summary>
/// An optional wireless cast add-on, a separate program on the session bus. Its interface is in
/// docs/wireless-addon.xml.
/// </summary>
public static class WirelessAddon
{
    public const string BusName = "io.github.beshosho.PhoneDeck.Wireless";
    public const string Path = "/io/github/beshosho/PhoneDeck/Wireless";
    public const string Interface = "io.github.beshosho.PhoneDeck.Wireless1";

    /// <summary>Where the app sends people who don't have the add-on. A placeholder for now.</summary>
    public const string InfoUrl = "https://github.com/BeShO-ShO/PhoneDeck#wireless-add-on";
}
