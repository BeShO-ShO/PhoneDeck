namespace PhoneDeck.Linux;

/// <summary>The service's address on the session bus, used by the window and the command line.</summary>
public static class Ipc
{
    public const string BusName = "io.github.beshosho.PhoneDeck.Service";
    public const string Path = "/io/github/beshosho/PhoneDeck/Service";
    public const string Interface = "io.github.beshosho.PhoneDeck.Service1";
}

/// <summary>
/// An optional wireless cast add-on (Castglass), a separate program on the session bus. Its interface is in
/// docs/wireless-addon.xml.
/// </summary>
public static class WirelessAddon
{
    /// <summary>
    /// The add-on's bus names, best first: Castglass, then the name it had as PhoneDeck Wireless,
    /// which goes once nobody has that any more. Path and interface are the same for both.
    /// </summary>
    public static readonly string[] BusNames = ["io.github.beshosho.Castglass.Receiver", "io.github.beshosho.PhoneDeck.Wireless"];
    public const string Path = "/io/github/beshosho/PhoneDeck/Wireless";
    public const string Interface = "io.github.beshosho.PhoneDeck.Wireless1";

    /// <summary>The add-on to use, given what D-Bus can start; null if none is installed.</summary>
    public static string? Find(IEnumerable<string> activatable)
    {
        var names = activatable.ToHashSet();
        return BusNames.FirstOrDefault(names.Contains);
    }

    /// <summary>Where the app sends people who don't have the add-on. A placeholder for now.</summary>
    public const string InfoUrl = "https://github.com/BeShO-ShO/PhoneDeck#wireless-add-on";
}
