using PhoneDeck.Core;
using Tmds.DBus.Protocol;
using Names = PhoneDeck.Linux.Bluetooth.BluezNames;

namespace PhoneDeck.Linux.Bluetooth;

/// <summary>
/// Makes this PC the phone's Bluetooth LE keyboard, mouse, touchscreen and pen through BlueZ. Keeps
/// itself registered while the service runs: Bluetooth turned off and on, and bluetoothd restarting,
/// are both picked up again.
/// </summary>
internal sealed class BluezPeripheral : IAsyncDisposable
{
    private const string AdvertisementPath = "/io/github/beshosho/PhoneDeck/advertisement";
    private const string AgentPath = "/io/github/beshosho/PhoneDeck/agent";
    private const ushort KeyboardAppearance = 0x03C1;

    private readonly string _busAddress;
    private readonly Action<string> _log;
    private readonly HidGatt _gatt;
    private readonly HostLockState _locks = new();
    private readonly PhoneTracker _tracker = new();
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _registering = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private DBusConnection? _bus;
    private Task? _loop;
    private string? _adapter;
    private bool _powered, _advertising, _registered;
    private bool _wasReady;
    private CancellationTokenSource? _pairing;
    private bool _pairableBefore;

    public BluezPeripheral(Action<string> log, string? busAddress = null)
    {
        _log = log;
        _busAddress = busAddress ?? DBusAddress.System ?? throw new InvalidOperationException("No system bus.");
        _gatt = new HidGatt(LampsWritten);
    }

    /// <summary>Anything a status display shows may have changed.</summary>
    public event Action? Changed;

    /// <summary>The last phone left. Control must come back to the PC.</summary>
    public event Action? PhoneLost;

    /// <summary>A phone is on the LE link and listening for keys or pointer motion.</summary>
    public bool Ready
    {
        get { lock (_gate) return (_gatt.Keyboard.Notifying || _gatt.Mouse.Notifying) && _tracker.Phones.Count > 0; }
    }

    public bool AdapterFound { get { lock (_gate) return _adapter is not null; } }
    public bool Powered { get { lock (_gate) return _powered; } }
    public bool Advertising { get { lock (_gate) return _advertising; } }
    public bool Pairing { get { lock (_gate) return _pairing is not null; } }
    public bool TouchReady => _gatt.Touch.Notifying;

    public string[] PhoneNames { get { lock (_gate) return _tracker.Phones.Select(phone => phone.Name).ToArray(); } }

    public bool CapsLockOn
    {
        get { lock (_gate) return _tracker.Phones.Any(phone => _locks.For(phone.Path).HasFlag(LockKeys.CapsLock)); }
    }

    public void Start() => _loop = Task.Run(RunAsync);

    public void Send(ReportKind kind, byte[] report)
    {
        var chrc = _gatt.For(kind);
        chrc.Value = report;
        if (!chrc.Notifying || _bus is not { } bus) return;

        using var writer = bus.GetMessageWriter();
        writer.WriteSignalHeader(Names.Bus, chrc.Path, Names.Properties, "PropertiesChanged", "sa{sv}as");
        writer.WriteString(Names.Characteristic);
        var changed = writer.WriteDictionaryStart();
        writer.WriteDictionaryEntryStart();
        writer.WriteString("Value");
        writer.WriteSignature("ay");
        writer.WriteArray(report);
        writer.WriteDictionaryEnd(changed);
        writer.WriteArray(Array.Empty<string>());
        bus.TrySendMessage(writer.CreateMessage());
    }

    // --- Connection and registration --------------------------------------------------------

    private async Task RunAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                using var bus = new DBusConnection(_busAddress);
                await bus.ConnectAsync();
                bus.AddMethodHandler(new GattHandler(this));
                bus.AddMethodHandler(new AdvertisementHandler(this));
                bus.AddMethodHandler(new AgentHandler(this));
                _bus = bus;
                await WatchAsync(bus);
                await RefreshAsync(bus);
                await Task.WhenAny(bus.DisconnectedAsync(), Task.Delay(Timeout.Infinite, _stop.Token));
                if (_stop.IsCancellationRequested) await UnregisterAsync(bus);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _log($"[bt] lost the system bus: {ex.Message}");
            }
            _bus = null;
            Reset();
            try { await Task.Delay(3000, _stop.Token); }
            catch (OperationCanceledException) { }
        }
    }

    private async Task WatchAsync(DBusConnection bus)
    {
        // BlueZ restarting loses our registration; its name coming back means doing it again.
        await bus.AddMatchAsync(
            new MatchRule { Type = MessageType.Signal, Sender = "org.freedesktop.DBus", Interface = "org.freedesktop.DBus", Member = "NameOwnerChanged", Arg0 = Names.Bus },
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
                var owner = notification.Value;
                Reset();
                if (owner.Length > 0) _ = RefreshAsync(bus);
                else _log("[bt] the Bluetooth service stopped");
            }, emitOnCapturedContext: false, ObserverFlags.None);

        await bus.AddMatchAsync(
            new MatchRule { Type = MessageType.Signal, Sender = Names.Bus, Interface = Names.Properties, Member = "PropertiesChanged" },
            static (message, _) =>
            {
                var reader = message.GetBodyReader();
                return (Path: message.PathAsString!, Interface: reader.ReadString(), Values: reader.ReadDictionaryOfStringToVariantValue());
            },
            notification =>
            {
                if (!notification.HasValue) return;
                var change = notification.Value;
                Update(bus, change.Path, change.Interface, change.Values);
            }, emitOnCapturedContext: false, ObserverFlags.None);

        await bus.AddMatchAsync(
            new MatchRule { Type = MessageType.Signal, Sender = Names.Bus, Interface = Names.ObjectManager, Member = "InterfacesAdded" },
            static (message, _) =>
            {
                var reader = message.GetBodyReader();
                return (Path: reader.ReadObjectPathAsString(), Interfaces: ReadInterfaces(ref reader));
            },
            notification =>
            {
                if (!notification.HasValue) return;
                var added = notification.Value;
                foreach (var (iface, values) in added.Interfaces) Update(bus, added.Path, iface, values);
                if (added.Interfaces.ContainsKey(Names.AdvertisingManager)) _ = RefreshAsync(bus); // a new adapter
            }, emitOnCapturedContext: false, ObserverFlags.None);

        await bus.AddMatchAsync(
            new MatchRule { Type = MessageType.Signal, Sender = Names.Bus, Interface = Names.ObjectManager, Member = "InterfacesRemoved" },
            static (message, _) =>
            {
                var reader = message.GetBodyReader();
                return (Path: reader.ReadObjectPathAsString(), Interfaces: reader.ReadArrayOfString());
            },
            notification =>
            {
                if (!notification.HasValue) return;
                var removed = notification.Value;
                if (removed.Interfaces.Contains(Names.Device)) lock (_gate) _tracker.Remove(removed.Path);
                if (removed.Interfaces.Contains(Names.Adapter) && removed.Path == _adapter) Reset();
                CheckPhones();
            }, emitOnCapturedContext: false, ObserverFlags.None);
    }

    /// <summary>Reads everything BlueZ knows, then registers if that is still to be done.</summary>
    private async Task RefreshAsync(DBusConnection bus)
    {
        await _registering.WaitAsync();
        try
        {
            var objects = await bus.CallMethodAsync(Call(bus, "/", Names.ObjectManager, "GetManagedObjects"), static (message, _) =>
            {
                var reader = message.GetBodyReader();
                var found = new Dictionary<string, Dictionary<string, Dictionary<string, VariantValue>>>();
                var end = reader.ReadDictionaryStart();
                while (reader.HasNext(end)) found[reader.ReadObjectPathAsString()] = ReadInterfaces(ref reader);
                return found;
            }, null);

            foreach (var (path, interfaces) in objects)
            {
                if (_adapter is null && interfaces.ContainsKey(Names.GattManager) && interfaces.ContainsKey(Names.AdvertisingManager))
                    lock (_gate) _adapter = path;
                foreach (var (iface, values) in interfaces) Update(null, path, iface, values);
            }

            if (_adapter is null)
            {
                _log("[bt] no Bluetooth adapter that can act as a keyboard was found");
                return;
            }

            if (!_registered)
            {
                await bus.CallMethodAsync(Call(bus, _adapter, Names.GattManager, "RegisterApplication", "oa{sv}", HidGatt.Root));
                _registered = true;
                _log("[bt] keyboard, mouse, touch and pen registered");
                // A phone that reconnects at once must find the service there already.
                await Task.Delay(500);
            }
            await AdvertiseAsync(bus);
        }
        catch (Exception ex) when (ex is DBusErrorReplyException or DBusConnectionException or InvalidOperationException)
        {
            _log($"[bt] could not register with BlueZ: {ex.Message}");
        }
        finally
        {
            _registering.Release();
            CheckPhones();
        }
    }

    private async Task AdvertiseAsync(DBusConnection bus)
    {
        if (_advertising || !_powered || _adapter is null) return;
        var adapter = _adapter;
        try { await RegisterAsync(); }
        catch (DBusErrorReplyException ex) when (ex.ErrorName == "org.bluez.Error.AlreadyExists")
        {
            // BlueZ keeps the advertisement while Bluetooth is off, so after off and on it refuses
            // a second one. Take the old one back first, so the phone can surely find this PC.
            await bus.CallMethodAsync(Call(bus, adapter, Names.AdvertisingManager, "UnregisterAdvertisement", "o", AdvertisementPath));
            await RegisterAsync();
        }
        lock (_gate) _advertising = true;
        _log("[bt] ready for the phone to connect");

        Task RegisterAsync() =>
            bus.CallMethodAsync(Call(bus, adapter, Names.AdvertisingManager, "RegisterAdvertisement", "oa{sv}", AdvertisementPath));
    }

    private async Task UnregisterAsync(DBusConnection bus)
    {
        await ClosePairingAsync();
        if (_adapter is null) return;
        try
        {
            if (_advertising) await bus.CallMethodAsync(Call(bus, _adapter, Names.AdvertisingManager, "UnregisterAdvertisement", "o", AdvertisementPath));
            if (_registered) await bus.CallMethodAsync(Call(bus, _adapter, Names.GattManager, "UnregisterApplication", "o", HidGatt.Root));
        }
        catch (Exception ex) when (ex is DBusErrorReplyException or DBusConnectionException) { }
    }

    private void Reset()
    {
        lock (_gate)
        {
            _adapter = null;
            _powered = _advertising = _registered = false;
            _tracker.Clear();
            foreach (var chrc in _gatt.Characteristics) chrc.Notifying = false;
        }
        CheckPhones();
    }

    // --- State ------------------------------------------------------------------------------

    private void Update(DBusConnection? bus, string path, string iface, Dictionary<string, VariantValue> values)
    {
        var turnedOn = false;
        lock (_gate)
        {
            if (iface == Names.Adapter && path == _adapter && values.TryGetValue("Powered", out var powered))
            {
                turnedOn = powered.GetBool() && !_powered;
                _powered = powered.GetBool();
                if (!_powered) _advertising = false;
            }
            else if (iface is Names.Device or Names.LeBearer)
            {
                foreach (var (name, value) in values)
                {
                    if (value.Type == VariantValueType.Bool) _tracker.Set(path, iface, name, value.GetBool());
                    else if (value.Type == VariantValueType.String) _tracker.Set(path, iface, name, value.GetString());
                }
            }
            else if (iface != Names.Adapter) return;
        }
        if (turnedOn && bus is not null) _ = RefreshAsync(bus);
        if (bus is not null) CheckPhones();
    }

    // A phone that reconnects while the service isn't registered yet (as at a restart) finds no
    // service, so BlueZ has no subscriptions to restore, and the phone, which thinks it is still
    // subscribed, never asks again. Dropping the link once makes it reconnect properly. Windows has
    // the same problem (DEVELOPMENT.md); BlueZ lets us fix it here.
    private static readonly int SilentPhoneMs = int.TryParse(Environment.GetEnvironmentVariable("PHONEDECK_SILENT_PHONE_MS"), out var ms) ? ms : 8000;
    private readonly HashSet<string> _nudged = [];
    private string _knownPhones = "";
    private string[] _knownPaths = [];

    private void CheckPhones()
    {
        bool lost;
        string? arrived = null;
        lock (_gate)
        {
            var phones = _tracker.Phones;
            // The phone can change its lock keys while it is away, so don't remember them.
            foreach (var gone in _knownPaths.Except(phones.Select(phone => phone.Path))) _locks.Forget(gone);
            _knownPaths = phones.Select(phone => phone.Path).ToArray();
            var names = string.Join(", ", phones.Select(phone => phone.Name));
            if (names != _knownPhones)
            {
                arrived = names.Length > 0 ? $"[bt] connected: {names}" : "[bt] the phone disconnected";
                _knownPhones = names;
            }
            var ready = (_gatt.Keyboard.Notifying || _gatt.Mouse.Notifying) && phones.Count > 0;
            // Once per phone until it listens again, so a phone that never does isn't cycled.
            if (ready) _nudged.Clear();
            if (!ready && phones.Count > 0 && arrived is not null) _ = NudgeLaterAsync();
            lost = _wasReady && !ready;
            _wasReady = ready;
        }
        if (arrived is not null) _log(arrived);
        if (lost) PhoneLost?.Invoke();
        Changed?.Invoke();
    }

    private async Task NudgeLaterAsync()
    {
        await Task.Delay(SilentPhoneMs);
        string[] silent;
        lock (_gate)
        {
            if (_gatt.Keyboard.Notifying || _gatt.Mouse.Notifying || _bus is null) return;
            silent = _tracker.Phones.Select(phone => phone.Path).Where(path => _nudged.Add(path)).ToArray();
        }
        foreach (var path in silent)
        {
            _log("[bt] the phone connected but isn't listening for keys; reconnecting it");
            try { await _bus!.CallMethodAsync(Call(_bus!, path, Names.Device, "Disconnect")); }
            catch (Exception ex) when (ex is DBusErrorReplyException or DBusConnectionException) { _log($"[bt] could not reconnect it: {ex.Message}"); }
        }
    }

    private void LampsWritten(string? device, byte lamps)
    {
        bool changed;
        LockKeys state;
        lock (_gate) (_, changed, state) = _locks.NoteLedReport(device ?? "", lamps);
        if (!changed) return;
        _log($"[bt] the phone's Caps Lock is {(state.HasFlag(LockKeys.CapsLock) ? "on" : "off")}");
        Changed?.Invoke();
    }

    // --- Pairing ----------------------------------------------------------------------------

    /// <summary>
    /// Lets a new phone pair for a while. Only then is PhoneDeck BlueZ's default pairing agent, so
    /// GNOME handles every other device as usual.
    /// </summary>
    public async Task OpenPairingAsync(TimeSpan duration)
    {
        if (_bus is not { } bus || _adapter is not { } adapter) throw new InvalidOperationException("Bluetooth isn't ready.");
        await ClosePairingAsync();

        // "No input, no output" gives Just Works pairing; Android can't finish a passkey one here.
        await bus.CallMethodAsync(RegisterAgentCall(bus));
        await bus.CallMethodAsync(Call(bus, "/org/bluez", Names.AgentManager, "RequestDefaultAgent", "o", AgentPath));
        _pairableBefore = await GetPairableAsync(bus, adapter);
        await SetPairableAsync(bus, adapter, true);

        var window = new CancellationTokenSource();
        lock (_gate) _pairing = window;
        _log($"[bt] pairing is open for {duration.TotalSeconds:0} seconds");
        Changed?.Invoke();
        _ = Task.Delay(duration, window.Token).ContinueWith(_ => ClosePairingAsync(), TaskContinuationOptions.OnlyOnRanToCompletion);
    }

    public async Task ClosePairingAsync()
    {
        CancellationTokenSource? window;
        lock (_gate) (window, _pairing) = (_pairing, null);
        if (window is null) return;
        window.Cancel();
        if (_bus is { } bus)
        {
            try
            {
                await bus.CallMethodAsync(Call(bus, "/org/bluez", Names.AgentManager, "UnregisterAgent", "o", AgentPath));
                if (!_pairableBefore && _adapter is { } adapter) await SetPairableAsync(bus, adapter, false);
            }
            catch (Exception ex) when (ex is DBusErrorReplyException or DBusConnectionException) { }
        }
        _log("[bt] pairing is closed");
        Changed?.Invoke();
    }

    private static MessageBuffer RegisterAgentCall(DBusConnection bus)
    {
        using var writer = bus.GetMessageWriter();
        writer.WriteMethodCallHeader(Names.Bus, "/org/bluez", Names.AgentManager, "RegisterAgent", "os");
        writer.WriteObjectPath(AgentPath);
        writer.WriteString("NoInputNoOutput");
        return writer.CreateMessage();
    }

    private static Task<bool> GetPairableAsync(DBusConnection bus, string adapter)
    {
        using var writer = bus.GetMessageWriter();
        writer.WriteMethodCallHeader(Names.Bus, adapter, Names.Properties, "Get", "ss");
        writer.WriteString(Names.Adapter);
        writer.WriteString("Pairable");
        return bus.CallMethodAsync(writer.CreateMessage(), static (message, _) => message.GetBodyReader().ReadVariantValue().GetBool(), null);
    }

    private static Task SetPairableAsync(DBusConnection bus, string adapter, bool value)
    {
        using var writer = bus.GetMessageWriter();
        writer.WriteMethodCallHeader(Names.Bus, adapter, Names.Properties, "Set", "ssv");
        writer.WriteString(Names.Adapter);
        writer.WriteString("Pairable");
        writer.WriteVariantBool(value);
        return bus.CallMethodAsync(writer.CreateMessage());
    }

    // --- D-Bus plumbing ---------------------------------------------------------------------

    private static MessageBuffer Call(DBusConnection bus, string path, string iface, string member, string? signature = null, string? argument = null)
    {
        using var writer = bus.GetMessageWriter();
        writer.WriteMethodCallHeader(Names.Bus, path, iface, member, signature);
        if (argument is not null) writer.WriteObjectPath(argument);
        if (signature == "oa{sv}") writer.WriteDictionary(new Dictionary<string, VariantValue>());
        return writer.CreateMessage();
    }

    private static Dictionary<string, Dictionary<string, VariantValue>> ReadInterfaces(ref Reader reader)
    {
        var interfaces = new Dictionary<string, Dictionary<string, VariantValue>>();
        var end = reader.ReadDictionaryStart();
        while (reader.HasNext(end)) interfaces[reader.ReadString()] = reader.ReadDictionaryOfStringToVariantValue();
        return interfaces;
    }

    private static void Reply(MethodContext context)
    {
        using var writer = context.CreateReplyWriter(null!);
        context.Reply(writer.CreateMessage());
    }

    /// <summary>The GATT tree: BlueZ lists it once, then reads, writes and subscribes.</summary>
    private sealed class GattHandler(BluezPeripheral owner) : IPathMethodHandler
    {
        private readonly Dictionary<string, Characteristic> _byPath = owner._gatt.Characteristics.ToDictionary(chrc => chrc.Path);
        private readonly Dictionary<string, Characteristic> _byDescriptor = owner._gatt.Characteristics
            .Where(chrc => chrc.ReportReference is not null).ToDictionary(chrc => chrc.DescriptorPath);

        public string Path => HidGatt.Root;
        public bool HandlesChildPaths => true;

        public ValueTask HandleMethodAsync(MethodContext context)
        {
            var request = context.Request;
            var path = request.PathAsString!;
            switch (request.InterfaceAsString, request.MemberAsString)
            {
                case (Names.ObjectManager, "GetManagedObjects") when path == HidGatt.Root:
                    ReplyObjects(context);
                    break;
                case (Names.Characteristic, "ReadValue") when _byPath.TryGetValue(path, out var chrc):
                    ReplyBytes(context, chrc.Value, request.GetBodyReader().ReadDictionaryOfStringToVariantValue());
                    break;
                case (Names.Descriptor, "ReadValue") when _byDescriptor.TryGetValue(path, out var described):
                    ReplyBytes(context, described.ReportReference!, request.GetBodyReader().ReadDictionaryOfStringToVariantValue());
                    break;
                case (Names.Characteristic, "WriteValue") when _byPath.TryGetValue(path, out var chrc) && chrc.Written is not null:
                    var reader = request.GetBodyReader();
                    var data = reader.ReadArrayOfByte();
                    var options = reader.ReadDictionaryOfStringToVariantValue();
                    chrc.Written(options.TryGetValue("device", out var device) ? device.GetObjectPathAsString() : null, data);
                    Reply(context);
                    break;
                case (Names.Characteristic, "StartNotify") when _byPath.TryGetValue(path, out var chrc):
                    chrc.Notifying = true;
                    Reply(context);
                    owner.CheckPhones();
                    break;
                case (Names.Characteristic, "StopNotify") when _byPath.TryGetValue(path, out var chrc):
                    chrc.Notifying = false;
                    Reply(context);
                    owner.CheckPhones();
                    break;
                case (Names.Characteristic, "Confirm"):
                    Reply(context);
                    break;
                default:
                    context.ReplyUnknownMethodError();
                    break;
            }
            return default;
        }

        private static void ReplyBytes(MethodContext context, byte[] value, Dictionary<string, VariantValue> options)
        {
            // Long values, the report map above all, are read in pieces.
            var offset = options.TryGetValue("offset", out var from) ? from.GetUInt16() : 0;
            if (offset > value.Length)
            {
                context.ReplyError("org.bluez.Error.InvalidOffset", "");
                return;
            }
            using var writer = context.CreateReplyWriter("ay");
            writer.WriteArray(value.AsSpan(offset));
            context.Reply(writer.CreateMessage());
        }

        private void ReplyObjects(MethodContext context)
        {
            // Passed on by reference and never copied: a copy would give its buffer back twice, and
            // some later message would then be written over.
            var writer = context.CreateReplyWriter("a{oa{sa{sv}}}");
            try
            {
                var objects = writer.WriteDictionaryStart();
                foreach (var (path, uuid) in owner._gatt.Services)
                    WriteObject(ref writer, path, Names.Service, new() { ["UUID"] = uuid.ToString(), ["Primary"] = true });
                foreach (var chrc in owner._gatt.Characteristics)
                {
                    WriteObject(ref writer, chrc.Path, Names.Characteristic, new()
                    {
                        ["UUID"] = chrc.Uuid,
                        ["Service"] = VariantValue.ObjectPath(new ObjectPath(chrc.ServicePath)),
                        ["Flags"] = VariantValue.Array(chrc.Flags),
                    });
                    if (chrc.ReportReference is null) continue;
                    WriteObject(ref writer, chrc.DescriptorPath, Names.Descriptor, new()
                    {
                        ["UUID"] = HidDescriptors.ReportReference.ToString(),
                        ["Characteristic"] = VariantValue.ObjectPath(new ObjectPath(chrc.Path)),
                        ["Flags"] = VariantValue.Array(new[] { "encrypt-read" }),
                    });
                }
                writer.WriteDictionaryEnd(objects);
                context.Reply(writer.CreateMessage());
            }
            finally { writer.Dispose(); }
        }

        private static void WriteObject(ref MessageWriter writer, string path, string iface, Dictionary<string, VariantValue> properties)
        {
            writer.WriteDictionaryEntryStart();
            writer.WriteObjectPath(path);
            var interfaces = writer.WriteDictionaryStart();
            writer.WriteDictionaryEntryStart();
            writer.WriteString(iface);
            writer.WriteDictionary(properties);
            writer.WriteDictionaryEnd(interfaces);
        }
    }

    private sealed class AdvertisementHandler(BluezPeripheral owner) : IPathMethodHandler
    {
        public string Path => AdvertisementPath;
        public bool HandlesChildPaths => false;

        public ValueTask HandleMethodAsync(MethodContext context)
        {
            switch (context.Request.MemberAsString)
            {
                case "GetAll":
                    using (var writer = context.CreateReplyWriter("a{sv}"))
                    {
                        writer.WriteDictionary(new Dictionary<string, VariantValue>
                        {
                            ["Type"] = "peripheral",
                            ["ServiceUUIDs"] = VariantValue.Array(new[] { HidDescriptors.HidService.ToString() }),
                            ["Appearance"] = KeyboardAppearance,
                            ["Discoverable"] = true,
                            ["Includes"] = VariantValue.Array(new[] { "local-name" }),
                        });
                        context.Reply(writer.CreateMessage());
                    }
                    break;
                case "Release":
                    lock (owner._gate) owner._advertising = false;
                    Reply(context);
                    break;
                default:
                    context.ReplyUnknownMethodError();
                    break;
            }
            return default;
        }
    }

    /// <summary>Accepts pairing without questions, but only while the pairing window is open.</summary>
    private sealed class AgentHandler(BluezPeripheral owner) : IPathMethodHandler
    {
        public string Path => AgentPath;
        public bool HandlesChildPaths => false;

        public ValueTask HandleMethodAsync(MethodContext context)
        {
            switch (context.Request.MemberAsString)
            {
                case "RequestAuthorization" or "RequestConfirmation" or "AuthorizeService" when owner.Pairing:
                    Reply(context);
                    break;
                case "Release" or "Cancel":
                    Reply(context);
                    break;
                default:
                    context.ReplyError("org.bluez.Error.Rejected", "PhoneDeck isn't pairing now");
                    break;
            }
            return default;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        if (_loop is not null)
        {
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (TimeoutException) { }
        }
    }
}
