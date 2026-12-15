namespace PhoneDeck.Linux;

/// <summary>The service's address on the session bus, used by the window and the command line.</summary>
public static class Ipc
{
    public const string BusName = "io.github.beshosho.PhoneDeck.Service";
    public const string Path = "/io/github/beshosho/PhoneDeck/Service";
    public const string Interface = "io.github.beshosho.PhoneDeck.Service1";
}
