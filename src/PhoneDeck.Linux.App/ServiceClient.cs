using PhoneDeck.Core;
using Tmds.DBus.Protocol;

namespace PhoneDeck.Linux.App;

/// <summary>What the service last said about itself.</summary>
internal sealed record ServiceStatus(bool Running, bool PhoneHasControl, bool Ready, string[] Phones,
    string Bluetooth, bool Pairing, bool CapsLock, bool HasKeyboard, bool WirelessAddon = false)
{
    public static readonly ServiceStatus Stopped = new(false, false, false, [], "", false, false, true);

    public static ServiceStatus From(Dictionary<string, VariantValue> values)
    {
        bool Flag(string name) => values.TryGetValue(name, out var value) && value.GetBool();
        string Text(string name) => values.TryGetValue(name, out var value) ? value.GetString() : "";
        return new(true, Text("Control") == "phone", Flag("Ready"),
            values.TryGetValue("Phones", out var phones) ? phones.GetArray<string>() : [],
            Text("Bluetooth"), Flag("Pairing"), Flag("CapsLock"), Flag("HasKeyboard"), Flag("WirelessAddon"));
    }
}

/// <summary>
/// Talks to the background service over the session bus. Events arrive on GTK's thread. Calls don't
/// wait: a failed one is reported through <see cref="Notice"/>.
/// </summary>
internal sealed class ServiceClient : IDisposable
{
    private readonly DBusConnection _bus = new(DBusAddress.Session ?? throw new InvalidOperationException("No session bus."));

    public ServiceStatus Status { get; private set; } = ServiceStatus.Stopped;
    public event Action? Changed;
    public event Action<string>? Notice;

    private static void OnGtk(Action action) => GLib.Functions.IdleAdd(0, () =>
    {
        action();
        return false;
    });

    public async Task StartAsync()
    {
        await _bus.ConnectAsync();
        await _bus.AddMatchAsync(new MatchRule { Type = MessageType.Signal, Path = Ipc.Path, Interface = Ipc.Interface, Member = "StatusChanged" },
            static (message, _) => message.GetBodyReader().ReadDictionaryOfStringToVariantValue(),
            notification => { if (notification.HasValue) Set(ServiceStatus.From(notification.Value)); },
            emitOnCapturedContext: false, ObserverFlags.None);
        await _bus.AddMatchAsync(new MatchRule { Type = MessageType.Signal, Path = Ipc.Path, Interface = Ipc.Interface, Member = "Notice" },
            static (message, _) => message.GetBodyReader().ReadString(),
            notification =>
            {
                if (!notification.HasValue) return;
                var text = notification.Value;
                OnGtk(() => Notice?.Invoke(text));
            }, emitOnCapturedContext: false, ObserverFlags.None);
        await _bus.AddMatchAsync(new MatchRule { Type = MessageType.Signal, Sender = "org.freedesktop.DBus", Interface = "org.freedesktop.DBus", Member = "NameOwnerChanged", Arg0 = Ipc.BusName },
            static (message, _) =>
            {
                var reader = message.GetBodyReader();
                reader.ReadString();
                reader.ReadString();
                return reader.ReadString();
            },
            notification =>
            {
                if (!notification.HasValue) return;
                if (notification.Value.Length == 0) Set(ServiceStatus.Stopped);
                else _ = RefreshAsync();
            }, emitOnCapturedContext: false, ObserverFlags.None);
        await RefreshAsync();
    }

    /// <summary>Asks for the status. D-Bus starts the service if it is installed but not running.</summary>
    public async Task RefreshAsync()
    {
        try
        {
            Set(ServiceStatus.From(await _bus.CallMethodAsync(Build("GetStatus"),
                static (message, _) => message.GetBodyReader().ReadDictionaryOfStringToVariantValue(), null)));
        }
        catch (Exception ex) when (ex is DBusErrorReplyException or DBusConnectionException) { Set(ServiceStatus.Stopped); }
    }

    private void Set(ServiceStatus status) => OnGtk(() =>
    {
        Status = status;
        Changed?.Invoke();
    });

    public void Call(string member) => Send(Build(member));
    public void Navigate(string where) => Send(Build("Navigate", "s", (ref MessageWriter writer) => writer.WriteString(where)));
    public void OpenPairing(uint seconds) => Send(Build("OpenPairing", "u", (ref MessageWriter writer) => writer.WriteUInt32(seconds)));

    public void Touch(IReadOnlyList<(int Slot, bool Down, double X, double Y)> fingers) =>
        Send(Build("Touch", "a(ibdd)", (ref MessageWriter writer) =>
        {
            var array = writer.WriteArrayStart(DBusType.Struct);
            foreach (var (slot, down, x, y) in fingers)
            {
                writer.WriteStructureStart();
                writer.WriteInt32(slot);
                writer.WriteBool(down);
                writer.WriteDouble(x);
                writer.WriteDouble(y);
            }
            writer.WriteArrayEnd(array);
        }), quiet: true);

    public void Pen(PenFlags flags, double x, double y, double pressure) =>
        Send(Build("Pen", "uddd", (ref MessageWriter writer) =>
        {
            writer.WriteUInt32((uint)flags);
            writer.WriteDouble(x);
            writer.WriteDouble(y);
            writer.WriteDouble(pressure);
        }), quiet: true);

    public async Task<string[]> LogAsync()
    {
        try { return await _bus.CallMethodAsync(Build("GetLog"), static (message, _) => message.GetBodyReader().ReadArrayOfString(), null); }
        catch (Exception ex) when (ex is DBusErrorReplyException or DBusConnectionException) { return ["The service isn't running."]; }
    }

    private async void Send(MessageBuffer message, bool quiet = false)
    {
        try { await _bus.CallMethodAsync(message).ConfigureAwait(false); }
        catch (DBusErrorReplyException ex) when (!quiet) { OnGtk(() => Notice?.Invoke(ex.ErrorMessage)); }
        catch (Exception ex) when (ex is DBusErrorReplyException or DBusConnectionException or ObjectDisposedException) { }
    }

    private delegate void WriteBody(ref MessageWriter writer);

    private MessageBuffer Build(string member, string? signature = null, WriteBody? body = null)
    {
        var writer = _bus.GetMessageWriter();
        try
        {
            writer.WriteMethodCallHeader(Ipc.BusName, Ipc.Path, Ipc.Interface, member, signature);
            body?.Invoke(ref writer);
            return writer.CreateMessage();
        }
        finally { writer.Dispose(); }
    }

    public void Dispose() => _bus.Dispose();
}
