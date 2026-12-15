using System.Collections.Concurrent;
using System.Diagnostics;

namespace PhoneDeck.Linux.Input;

/// <summary>
/// Owns the input devices and the <see cref="InputRouter"/> on one thread. Everything that touches
/// them from elsewhere goes through <see cref="Post"/>, so the router needs no locks.
/// </summary>
internal sealed unsafe class InputThread : IInputDevices, IDisposable
{
    // The end-to-end test points this at a folder holding only its virtual devices.
    private static readonly string? TestFolder = Environment.GetEnvironmentVariable("PHONEDECK_INPUT_FOLDER");
    private static readonly string Folder = TestFolder ?? "/dev/input";

    /// <summary>
    /// linux/tests makes virtual devices with this name and presses the hotkey on them. A service
    /// reading the real devices must never act on them, or the tests type on a real phone.
    /// </summary>
    internal static bool IsTestDevice(string name, bool testing) => !testing && name.StartsWith("PhoneDeck test", StringComparison.Ordinal);

    private readonly Dictionary<string, EvdevDevice> _devices = [];
    private readonly HashSet<string> _skipped = [];
    private readonly ConcurrentQueue<Action> _work = new();
    private readonly Action<string> _log;
    private readonly int _wake = Libc.EventFd(0, Libc.NonBlock | Libc.CloseOnExec);
    private readonly Thread _thread;
    private readonly FileSystemWatcher _watcher;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private volatile bool _stopping;
    private bool _warnedDenied;

    public InputRouter Router { get; }

    /// <summary>Whether a keyboard could be opened. False usually means missing permission.</summary>
    public bool HasKeyboard { get; private set; }

    public InputThread(IReportSink sink, Action<string> log)
    {
        _log = log;
        Router = new InputRouter(this, sink);
        _thread = new Thread(Run) { Name = "input", IsBackground = true };
        _watcher = new FileSystemWatcher(Folder, "event*") { NotifyFilter = NotifyFilters.FileName | NotifyFilters.Attributes };
        // udev sets the permissions just after the device appears, so look again a little later.
        _watcher.Created += (_, _) => RescanSoon();
        _watcher.Changed += (_, _) => RescanSoon();
        _watcher.Deleted += (_, e) => Post(() => _skipped.Remove(e.FullPath));
    }

    public void Start()
    {
        Post(Rescan);
        _thread.Start();
        _watcher.EnableRaisingEvents = true;
    }

    public void Post(Action action)
    {
        _work.Enqueue(action);
        ulong one = 1;
        Libc.Write(_wake, &one, sizeof(ulong));
    }

    private void RescanSoon()
    {
        foreach (var delay in new[] { 200, 1500 })
            _ = Task.Delay(delay).ContinueWith(_ => { if (!_stopping) Post(Rescan); }, TaskScheduler.Default);
    }

    private void Rescan()
    {
        foreach (var path in Directory.GetFiles(Folder, "event*"))
        {
            if (_devices.ContainsKey(path) || _skipped.Contains(path)) continue;
            if (EvdevDevice.Open(path, out var denied) is not { } device)
            {
                if (!denied) _skipped.Add(path);
                else if (!_warnedDenied)
                {
                    _warnedDenied = true;
                    _log("[input] can't read some input devices: PhoneDeck's udev rule isn't installed, or sign out and in once");
                }
                continue;
            }

            if (IsTestDevice(device.Name, TestFolder is not null))
            {
                device.Dispose();
                _skipped.Add(path);
                continue;
            }

            _devices[path] = device;
            if (device.Kind == DeviceKind.Touchpad) Router.AddTouchpad(path, device.ResolutionX, device.ResolutionY);
            if (Router.Control == Control.Phone) device.Grab();
            _log($"[input] using {device.Kind.ToString().ToLowerInvariant()}: {device.Name}");
        }
        HasKeyboard = _devices.Values.Any(device => device.Kind == DeviceKind.Keyboard);
    }

    private void Run()
    {
        var events = new InputEvent[64];
        while (!_stopping)
        {
            while (_work.TryDequeue(out var action)) Guard(action);

            var open = _devices.Values.ToArray();
            var polled = new Libc.PollFd[open.Length + 1];
            polled[0] = new() { Fd = _wake, Events = Libc.PollIn };
            for (var i = 0; i < open.Length; i++) polled[i + 1] = new() { Fd = open[i].Fd, Events = Libc.PollIn };

            int ready;
            do
            {
                fixed (Libc.PollFd* pointer = polled) ready = Libc.Poll(pointer, (nuint)polled.Length, -1);
                if (ready <= 0) break;

                for (var i = 0; i < open.Length; i++)
                {
                    if (polled[i + 1].Returned == 0) continue;
                    var device = open[i];
                    var count = device.Read(events);
                    if (count < 0)
                    {
                        Drop(device);
                        ready = 0; // the list changed: build it again
                        continue;
                    }
                    var now = _clock.Elapsed.TotalMilliseconds;
                    for (var n = 0; n < count; n++)
                    {
                        var ev = events[n];
                        Guard(() => Router.Handle(device.Path, device.Kind, ev.Type, ev.Code, ev.Value, now));
                    }
                }

                if (polled[0].Returned != 0)
                {
                    ulong woken;
                    Libc.Read(_wake, &woken, sizeof(ulong));
                    break;
                }
            } while (ready > 0 && !_stopping);
        }

        Guard(() => Router.ToPc("stopping"));
        foreach (var device in _devices.Values) device.Dispose();
        _devices.Clear();
    }

    private void Drop(EvdevDevice device)
    {
        _devices.Remove(device.Path);
        device.Dispose();
        HasKeyboard = _devices.Values.Any(other => other.Kind == DeviceKind.Keyboard);
        Guard(() => Router.Removed(device.Path));
        _log($"[input] removed: {device.Name}");
    }

    /// <summary>A bug in one event must not end the thread while the keyboard is grabbed.</summary>
    private void Guard(Action action)
    {
        try { action(); }
        catch (Exception ex)
        {
            _log($"[input] error: {ex}");
            ((IInputDevices)this).Ungrab();
        }
    }

    bool IInputDevices.AnythingHeld() => _devices.Values.Any(device => device.AnythingHeld());

    void IInputDevices.Grab()
    {
        foreach (var device in _devices.Values)
            if (!device.Grab()) _log($"[input] could not take {device.Name}: another program holds it");
    }

    void IInputDevices.Ungrab()
    {
        foreach (var device in _devices.Values) device.Ungrab();
    }

    public void Dispose()
    {
        _watcher.Dispose();
        _stopping = true;
        Post(() => { });
        if (_thread.IsAlive) _thread.Join(2000);
        Libc.Close(_wake);
    }
}
