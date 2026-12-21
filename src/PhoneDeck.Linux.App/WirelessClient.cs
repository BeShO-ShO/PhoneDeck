using Tmds.DBus.Protocol;

namespace PhoneDeck.Linux.App;

/// <summary>What the wireless add-on last said: see docs/wireless-addon.xml.</summary>
internal sealed record WirelessState(string State, string Stream, string Message)
{
    public static readonly WirelessState Off = new("off", "", "");
    public bool Playing => State == "playing" && Stream.Length > 0;
}

/// <summary>
/// Talks to the optional wireless cast add-on on the session bus. Events arrive on GTK's thread.
/// The add-on stops by itself if this app leaves the bus.
/// </summary>
internal sealed class WirelessClient : IDisposable
{
    private readonly DBusConnection _bus = new(DBusAddress.Session ?? throw new InvalidOperationException("No session bus."));
    private Task? _connected;
    private string _name = WirelessAddon.BusNames[0];

    public WirelessState State { get; private set; } = WirelessState.Off;
    public event Action? Changed;

    private Task ConnectAsync() => _connected ??= ConnectOnceAsync();

    private async Task ConnectOnceAsync()
    {
        await _bus.ConnectAsync();
        await _bus.AddMatchAsync(
            new MatchRule { Type = MessageType.Signal, Path = WirelessAddon.Path, Interface = WirelessAddon.Interface, Member = "StateChanged" },
            static (message, _) => Read(message),
            notification => { if (notification.HasValue) Set(notification.Value); },
            emitOnCapturedContext: false, ObserverFlags.None);
    }

    private static WirelessState Read(Message message)
    {
        var reader = message.GetBodyReader();
        return new(reader.ReadString(), reader.ReadString(), reader.ReadString());
    }

    private void Set(WirelessState state) => GLib.Functions.IdleAdd(0, () =>
    {
        State = state;
        Changed?.Invoke();
        return false;
    });

    /// <summary>Asks the add-on to wait for a phone. D-Bus starts the add-on if it isn't running.</summary>
    public async Task StartAsync(string name, bool sound)
    {
        try
        {
            await ConnectAsync();
            // Each time, because an update can replace the add-on while this app is open.
            _name = WirelessAddon.Find(await _bus.ListActivatableServicesAsync()) ?? _name;
            await _bus.CallMethodAsync(BuildStart(name, sound));
            Set(await _bus.CallMethodAsync(Build("GetState"), static (message, _) => Read(message), null));
        }
        catch (DBusErrorReplyException ex) { Set(new("error", "", ex.ErrorMessage)); }
        catch (DBusConnectionException ex) { Set(new("error", "", ex.Message)); }
    }

    public async Task StopAsync()
    {
        if (_connected is null) return;
        try
        {
            await ConnectAsync();
            await _bus.CallMethodAsync(Build("Stop"));
        }
        catch (Exception ex) when (ex is DBusErrorReplyException or DBusConnectionException) { }
        Set(WirelessState.Off);
    }

    private MessageBuffer Build(string member)
    {
        using var writer = _bus.GetMessageWriter();
        writer.WriteMethodCallHeader(_name, WirelessAddon.Path, WirelessAddon.Interface, member);
        return writer.CreateMessage();
    }

    private MessageBuffer BuildStart(string name, bool sound)
    {
        using var writer = _bus.GetMessageWriter();
        writer.WriteMethodCallHeader(_name, WirelessAddon.Path, WirelessAddon.Interface, "Start", "sb");
        writer.WriteString(name);
        writer.WriteBool(sound);
        return writer.CreateMessage();
    }

    public void Dispose() => _bus.Dispose();
}
