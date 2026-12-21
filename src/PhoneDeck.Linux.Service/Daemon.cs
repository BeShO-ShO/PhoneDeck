using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using PhoneDeck.Core;
using PhoneDeck.Linux.Bluetooth;
using PhoneDeck.Linux.Input;
using Tmds.DBus.Protocol;

namespace PhoneDeck.Linux;

/// <summary>The background service: ties the radio, the input devices and the D-Bus API together.</summary>
internal sealed class Daemon : IServiceActions
{
    private const int LogLines = 300;

    private readonly ConcurrentQueue<string> _lines = new();
    private readonly BluezPeripheral _peripheral;
    private readonly ReportPump _pump;
    private readonly InputThread _input;
    private readonly DBusConnection _session = new(DBusAddress.Session ?? throw new InvalidOperationException("No session bus."));
    private readonly Lock _statusGate = new();
    private Settings _settings = Settings.Load();
    private volatile Control _control = Control.Pc;
    private string _lastStatus = "";
    private uint _notification;
    private uint _inhibitor;
    private bool _wirelessAddon;

    public Daemon()
    {
        _peripheral = new BluezPeripheral(Write);
        _pump = new ReportPump(_peripheral.Send, () => _peripheral.Ready);
        _input = new InputThread(_pump, Write);
        _input.Router.Changed += (control, why) =>
        {
            _control = control;
            Write(control == Control.Phone ? "[switch] the phone has the keyboard and mouse" : $"[switch] back to this PC ({why})");
            StatusChanged();
            _ = KeepAwakeAsync(control == Control.Phone);
            if (_settings.Notifications) _ = NotifyAsync(control == Control.Phone);
        };
        _input.Router.Notice += text =>
        {
            Write($"[switch] {text}");
            Signal("Notice", "s", (ref MessageWriter writer) => writer.WriteString(text));
            if (_settings.Notifications) _ = NotifyAsync("PhoneDeck", text);
        };
        _peripheral.PhoneLost += () => _input.Post(() =>
        {
            _input.Router.ToPc("the phone disconnected");
            _pump.Clear();
        });
        _peripheral.Changed += StatusChanged;
    }

    public async Task<int> RunAsync()
    {
        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Stop(PosixSignalContext context)
        {
            context.Cancel = true;
            stop.TrySetResult();
        }
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
        using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);

        await _session.ConnectAsync();
        _session.AddMethodHandler(new ServiceApi(this));
        if (!await _session.TryRequestNameAsync(Ipc.BusName, RequestNameOptions.None))
        {
            Console.Error.WriteLine("PhoneDeck is already running.");
            return 3;
        }

        _wirelessAddon = await FindWirelessAddonAsync();
        Apply();
        _input.Start();
        _peripheral.Start();
        Write("[service] started");
        _ = _session.DisconnectedAsync().ContinueWith(_ => stop.TrySetResult(), TaskScheduler.Default); // signed out

        await stop.Task;

        Write("[service] stopping");
        _input.Dispose();             // queues the releases and gives the devices back
        await _pump.DisposeAsync();   // sends them
        await _peripheral.DisposeAsync();
        _session.Dispose();
        return 0;
    }

    private void Apply()
    {
        _pump.IntervalMs = _settings.ReportIntervalMs;
        var settings = _settings;
        _input.Post(() => _input.Router.Apply(settings));
    }

    private void Write(string line)
    {
        Console.WriteLine(line);
        _lines.Enqueue($"{DateTime.Now:HH:mm:ss} {line}");
        while (_lines.Count > LogLines) _lines.TryDequeue(out _);
    }

    // --- IServiceActions --------------------------------------------------------------------

    public Dictionary<string, VariantValue> Status() => new()
    {
        ["Control"] = _control == Control.Phone ? "phone" : "pc",
        ["Ready"] = _peripheral.Ready,
        ["Phones"] = VariantValue.Array(_peripheral.PhoneNames),
        ["Bluetooth"] = !_peripheral.AdapterFound ? "missing" : !_peripheral.Powered ? "off" : _peripheral.Advertising ? "on" : "starting",
        ["Pairing"] = _peripheral.Pairing,
        ["CapsLock"] = _peripheral.CapsLockOn,
        ["HasKeyboard"] = _input.HasKeyboard,
        ["Hotkey"] = _settings.Hotkey,
        ["WirelessAddon"] = _wirelessAddon,
    };

    /// <summary>Whether a wireless cast add-on is installed: D-Bus can start its session service.</summary>
    private async Task<bool> FindWirelessAddonAsync()
    {
        try
        {
            var found = WirelessAddon.Find(await _session.ListActivatableServicesAsync());
            if (found is not null) Write($"[service] the wireless cast add-on is installed: {found}");
            return found is not null;
        }
        catch (DBusErrorReplyException) { return false; }
    }

    public string[] Log() => _lines.ToArray();
    public void GivePhone() => _input.Post(_input.Router.ToPhone);
    public void GiveBack(string why) => _input.Post(() => _input.Router.ToPc(why));
    public void Toggle() => _input.Post(() => _input.Router.Toggle("asked"));

    public bool Navigate(string where)
    {
        var taps = where switch
        {
            "back" => PhoneNavigation.Back, "home" => PhoneNavigation.Home,
            "recents" => PhoneNavigation.Recents, "split" => PhoneNavigation.SplitScreen, _ => null
        };
        if (taps is null) return false;
        if (_peripheral.Ready) _pump.Tap(taps);
        return true;
    }

    public void SendText(string text)
    {
        if (!_peripheral.Ready) throw new InvalidOperationException("No phone is connected.");
        var taps = new List<KeyTap>();
        foreach (var character in text)
            if (HidReports.TryMapChar(character, out var usage, out var modifiers)) taps.Add(new(modifiers, usage));
        _pump.Tap(taps);
    }

    public void Touch(TouchPoint[] frame)
    {
        if (_peripheral.Ready && _settings.Touch) _pump.Touch(frame);
    }

    public void Pen(PenFlags flags, double x, double y, double pressure)
    {
        if (!_peripheral.Ready || !_settings.Touch) return;
        var scaled = double.IsFinite(pressure) ? (int)(Math.Clamp(pressure, 0, 1) * HidReports.PenPressureMax) : 0;
        _pump.Pen(flags, ServiceApi.Scale(x), ServiceApi.Scale(y), scaled);
    }

    public Task OpenPairingAsync(int seconds) => _peripheral.OpenPairingAsync(TimeSpan.FromSeconds(Math.Max(seconds, 10)));
    public Task ClosePairingAsync() => _peripheral.ClosePairingAsync();

    public void Reload()
    {
        _settings = Settings.Load();
        Apply();
        StatusChanged();
        // An add-on installed since the service started shows up without a restart.
        _ = Task.Run(async () =>
        {
            _wirelessAddon = await FindWirelessAddonAsync();
            StatusChanged();
        });
    }

    // --- Telling others ---------------------------------------------------------------------

    private delegate void WriteBody(ref MessageWriter writer);

    private void Signal(string name, string signature, WriteBody body)
    {
        var writer = _session.GetMessageWriter();
        try
        {
            writer.WriteSignalHeader(null!, Ipc.Path, Ipc.Interface, name, signature);
            body(ref writer);
            _session.TrySendMessage(writer.CreateMessage());
        }
        finally { writer.Dispose(); }
    }

    private void StatusChanged()
    {
        lock (_statusGate)
        {
            var status = Status();
            var text = string.Join('|', status.Select(entry => $"{entry.Key}={entry.Value}"));
            if (text == _lastStatus) return;
            _lastStatus = text;
            try { Signal("StatusChanged", "a{sv}", (ref MessageWriter writer) => writer.WriteDictionary(status)); }
            catch (Exception ex) when (ex is DBusConnectionException or ObjectDisposedException or InvalidOperationException) { }
        }
    }

    private Task NotifyAsync(bool phone) => phone
        ? NotifyAsync("The phone has the keyboard and mouse",
            _settings.CtrlAltTapReturns ? $"{_settings.Hotkey}, or a tap of Ctrl+Alt, brings them back." : $"{_settings.Hotkey} brings them back.")
        : NotifyAsync("Back to this PC", "");

    private async Task NotifyAsync(string title, string text)
    {
        try
        {
            _notification = await _session.CallMethodAsync(Notification(title, text), static (message, _) => message.GetBodyReader().ReadUInt32(), null);
        }
        catch (Exception ex) when (ex is DBusErrorReplyException or DBusConnectionException or ObjectDisposedException)
        {
            Debug.WriteLine(ex.Message); // a missing notification is never worth failing over
        }
    }

    private MessageBuffer Notification(string title, string text)
    {
        using var writer = _session.GetMessageWriter();
        writer.WriteMethodCallHeader("org.freedesktop.Notifications", "/org/freedesktop/Notifications",
            "org.freedesktop.Notifications", "Notify", "susssasa{sv}i");
        writer.WriteString("PhoneDeck");
        writer.WriteUInt32(_notification); // replaces the last one, so they never pile up
        writer.WriteString("io.github.beshosho.PhoneDeck");
        writer.WriteString(title);
        writer.WriteString(text);
        writer.WriteArray(Array.Empty<string>());
        writer.WriteDictionary(new Dictionary<string, VariantValue> { ["transient"] = true });
        writer.WriteInt32(4000);
        return writer.CreateMessage();
    }

    /// <summary>
    /// GNOME sees no input while the phone has it, and would suspend an "idle" PC in the middle of
    /// use. The screen may still blank; the viewer window prevents that itself.
    /// </summary>
    private async Task KeepAwakeAsync(bool on)
    {
        try
        {
            if (on && _inhibitor == 0)
                _inhibitor = await _session.CallMethodAsync(InhibitCall(), static (message, _) => message.GetBodyReader().ReadUInt32(), null);
            else if (!on && _inhibitor != 0)
            {
                var cookie = _inhibitor;
                _inhibitor = 0;
                await _session.CallMethodAsync(UninhibitCall(cookie));
            }
        }
        catch (Exception ex) when (ex is DBusErrorReplyException or DBusConnectionException or ObjectDisposedException)
        {
            Debug.WriteLine(ex.Message); // not GNOME
        }
    }

    private MessageBuffer InhibitCall()
    {
        const uint suspend = 4;
        using var writer = _session.GetMessageWriter();
        writer.WriteMethodCallHeader("org.gnome.SessionManager", "/org/gnome/SessionManager", "org.gnome.SessionManager", "Inhibit", "susu");
        writer.WriteString("io.github.beshosho.PhoneDeck");
        writer.WriteUInt32(0);
        writer.WriteString("The phone has this PC's keyboard and mouse");
        writer.WriteUInt32(suspend);
        return writer.CreateMessage();
    }

    private MessageBuffer UninhibitCall(uint cookie)
    {
        using var writer = _session.GetMessageWriter();
        writer.WriteMethodCallHeader("org.gnome.SessionManager", "/org/gnome/SessionManager", "org.gnome.SessionManager", "Uninhibit", "u");
        writer.WriteUInt32(cookie);
        return writer.CreateMessage();
    }
}
