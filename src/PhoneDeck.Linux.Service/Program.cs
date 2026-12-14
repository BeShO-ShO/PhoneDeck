using PhoneDeck.Linux;
using Tmds.DBus.Protocol;

const string Usage = """
    PhoneDeck for Linux: this PC as an Android phone's Bluetooth keyboard and mouse.

      phonedeck-service run          the background service (systemd starts this)
      phonedeck-service status       what is connected and who has the keyboard
      phonedeck-service phone        give the phone the keyboard and mouse
      phonedeck-service pc           bring them back to this PC
      phonedeck-service toggle       whichever of the two applies
      phonedeck-service pair         let a new phone pair for 3 minutes
      phonedeck-service type TEXT    type TEXT on the phone, after asking
      phonedeck-service back|home|recents|split
      phonedeck-service log          the service's recent log
    """;

var command = args.FirstOrDefault() ?? "help";
try
{
    switch (command)
    {
        case "run":
            return await new Daemon().RunAsync();
        case "status":
            foreach (var (name, value) in await CallAsync("GetStatus", static (message, _) => message.GetBodyReader().ReadDictionaryOfStringToVariantValue()))
                Console.WriteLine($"{name}: {(value.Type == VariantValueType.Array ? string.Join(", ", value.GetArray<string>()) : value.ToString())}");
            return 0;
        case "log":
            foreach (var line in await CallAsync("GetLog", static (message, _) => message.GetBodyReader().ReadArrayOfString())) Console.WriteLine(line);
            return 0;
        case "phone": await SendAsync("GivePhone"); return 0;
        case "pc": await SendAsync("GiveBack"); return 0;
        case "toggle": await SendAsync("Toggle"); return 0;
        case "pair":
            await SendAsync("OpenPairing", 180u);
            Console.WriteLine("Pairing is open for 3 minutes. Pair with this PC from the phone's Bluetooth settings.");
            return 0;
        case "type" when args.Length == 2:
            // Without a focused text field, keys act as phone shortcuts, so always ask.
            Console.Write("Is a text field focused on the phone? Type yes to send the text: ");
            if (Console.ReadLine()?.Trim().ToLowerInvariant() != "yes") return 1;
            await SendAsync("SendText", args[1]);
            return 0;
        case "back" or "home" or "recents" or "split": await SendAsync("Navigate", command); return 0;
        default:
            Console.WriteLine(Usage);
            return command is "help" or "--help" or "-h" ? 0 : 2;
    }
}
catch (DBusErrorReplyException ex)
{
    Console.Error.WriteLine(ex.ErrorName is "org.freedesktop.DBus.Error.ServiceUnknown" or "org.freedesktop.DBus.Error.NameHasNoOwner"
        ? "PhoneDeck's service isn't running. Start it with: systemctl --user start phonedeck"
        : ex.ErrorMessage);
    return 1;
}

static async Task<T> CallAsync<T>(string member, MessageValueReader<T> reader)
{
    using var bus = new DBusConnection(DBusAddress.Session!);
    await bus.ConnectAsync();
    return await bus.CallMethodAsync(Build(bus, member, null), reader, null);
}

static async Task SendAsync(string member, object? argument = null)
{
    using var bus = new DBusConnection(DBusAddress.Session!);
    await bus.ConnectAsync();
    await bus.CallMethodAsync(Build(bus, member, argument));
}

static MessageBuffer Build(DBusConnection bus, string member, object? argument)
{
    using var writer = bus.GetMessageWriter();
    writer.WriteMethodCallHeader(Ipc.BusName, Ipc.Path, Ipc.Interface, member, argument switch { string => "s", uint => "u", _ => null! });
    if (argument is string text) writer.WriteString(text);
    if (argument is uint number) writer.WriteUInt32(number);
    return writer.CreateMessage();
}
