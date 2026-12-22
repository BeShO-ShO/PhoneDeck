using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Threading;
using PhoneDeck.Core;

namespace PhoneDeck.App.Services;

/// <summary>
/// Owns the peripheral for the lifetime of the app so every page observes one shared state.
/// </summary>
public sealed class PeripheralService : INotifyPropertyChanged
{
    private const int MaxLogLines = 500;

    public static PeripheralService Instance { get; } = new();

    private BleHidPeripheral? _peripheral;
    private CancellationTokenSource? _captureCancellation;
    private readonly DispatcherTimer _poll;
    private readonly Dispatcher _dispatcher = Application.Current.Dispatcher;

    private PeripheralService()
    {
        _poll = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _poll.Tick += (_, _) => RefreshCounters();
    }

    public ObservableCollection<string> Log { get; } = [];
    public ObservableCollection<HostTarget> Hosts { get; } = [];
    public ObservableCollection<TargetOption> Targets { get; } = [];

    private bool _applyingSelection;
    private bool _refreshingHosts;
    private int _pollTicks;
    // Set once the remembered host is restored or anything chooses a target, so a deliberate
    // choice made during this run is never overridden.
    private bool _targetDecided;
    // Null rather than empty: no hosts yet is a real signature the list still has to be built for.
    private string? _hostSignature;

    private bool _isRunning;
    public bool IsRunning { get => _isRunning; private set => Set(ref _isRunning, value); }

    private bool _isBusy;
    public bool IsBusy { get => _isBusy; private set => Set(ref _isBusy, value); }

    private bool _isCapturing;
    public bool IsCapturing { get => _isCapturing; private set => Set(ref _isCapturing, value); }

    private bool _inputLocal = true;

    /// <summary>
    /// In resident mode Ctrl+Alt+Q returns input to this PC without ending the session, so
    /// "capturing" and "actually driving a host" are different states. The UI shows this one.
    /// </summary>
    public bool IsRedirecting => IsCapturing && !_inputLocal;

    /// <summary>Capture is on but nothing is leaving this PC, which looks like capture being broken.</summary>
    public bool IsCapturingLocally => IsCapturing && _inputLocal;

    /// <summary>More than one phone is connected, so Home lets you pick which one gets input.</summary>
    public bool HasPhoneChoice => Targets.Count > 1;

    /// <summary>Running with nothing live: after a restart the phone has to be told to reconnect.</summary>
    public bool NeedsReconnect => IsRunning && KeyboardSubscribers == 0 && !ReconnectingForRoutine;

    private bool _reconnectingForRoutine;
    /// <summary>Bluetooth is restarting so the phone's routine can start; Home doesn't say it's off.</summary>
    public bool ReconnectingForRoutine
    {
        get => _reconnectingForRoutine;
        private set
        {
            Set(ref _reconnectingForRoutine, value);
            OnPropertyChanged(nameof(NeedsReconnect));
            OnPropertyChanged(nameof(ShowBluetoothOff));
        }
    }

    /// <summary>Home's "Bluetooth is off" bar, which a restart for the routine doesn't show.</summary>
    public bool ShowBluetoothOff => !IsRunning && !ReconnectingForRoutine;

    private string _headline = "Bluetooth is off";
    /// <summary>The home screen's main line: the connected device, or what is missing.</summary>
    public string Headline { get => _headline; private set => Set(ref _headline, value); }

    private string _detail = "Starting…";
    public string Detail { get => _detail; private set => Set(ref _detail, value); }

    public string CaptureButtonText => IsCapturing ? "Back to this PC" : "Launch DeX";

    public bool CanToggleCapture => IsCapturing || CanCapture;

    private string _connectionText = ConnectionSummary.Describe(false, []);
    public string ConnectionText { get => _connectionText; private set => Set(ref _connectionText, value); }

    private bool _requireEncryption = true;
    public bool RequireEncryption
    {
        get => _requireEncryption;
        set => Set(ref _requireEncryption, value);
    }

    private int _pointerIntervalMs = 10;
    public int PointerIntervalMs { get => _pointerIntervalMs; set => Set(ref _pointerIntervalMs, value); }

    private int _linkIntervalMs;

    /// <summary>What the pump actually paces to: the host's negotiated interval or the minimum above.</summary>
    public int LinkIntervalMs { get => _linkIntervalMs; private set => Set(ref _linkIntervalMs, value); }

    private string _advertisementStatus = "Stopped";
    public string AdvertisementStatus { get => _advertisementStatus; private set => Set(ref _advertisementStatus, value); }

    private int _keyboardSubscribers;
    public int KeyboardSubscribers { get => _keyboardSubscribers; private set => Set(ref _keyboardSubscribers, value); }

    private int _mouseSubscribers;
    public int MouseSubscribers { get => _mouseSubscribers; private set => Set(ref _mouseSubscribers, value); }

    private string _target = "nothing yet";
    public string Target { get => _target; private set => Set(ref _target, value); }

    private bool _targetCapsLockOn;

    /// <summary>
    /// Lock-key state of the host receiving input, measured from its LED reports where the host
    /// sends them and inferred from forwarded keystrokes otherwise.
    /// </summary>
    public bool TargetCapsLockOn { get => _targetCapsLockOn; private set => Set(ref _targetCapsLockOn, value); }

    private string? _targetLockWarning;

    /// <summary>Null when nothing about the target's lock keys is worth saying.</summary>
    public string? TargetLockWarning { get => _targetLockWarning; private set => Set(ref _targetLockWarning, value); }

    public bool HasTargetLockWarning => TargetLockWarning is not null;

    public Task SendTouchFrameAsync(IReadOnlyList<TouchPoint> contacts) =>
        _peripheral?.SendTouchFrameAsync(contacts) ?? Task.CompletedTask;

    public Task SendPenAsync(PenFlags flags, int x, int y, int pressure) =>
        _peripheral?.SendPenAsync(flags, x, y, pressure) ?? Task.CompletedTask;

    public void LogTouch(string message) => Append($"[touch] {message}");

    public void LogApp(string message) => Append($"[app ] {message}");

    /// <summary>When capture last ended, so the key that ended it cannot immediately restart it.</summary>
    public long CaptureEndedAt { get; private set; }

    public async Task SendKeyTapsAsync(IReadOnlyList<KeyTap> taps)
    {
        if (_peripheral is not { } peripheral) return;

        foreach (var tap in taps)
        {
            await peripheral.SendKeyboardAsync(tap.Modifiers, tap.Usage);
            await Task.Delay(40);
            await peripheral.ReleaseKeysAsync();
            await Task.Delay(40);
        }
    }

    /// <summary>Capture needs a subscribed host, so it stays disabled until one appears.</summary>
    public bool CanCapture => IsRunning && KeyboardSubscribers > 0;

    public async Task StartAsync()
    {
        if (IsRunning || IsBusy) return;
        IsBusy = true;
        try
        {
            var peripheral = new BleHidPeripheral(RequireEncryption);
            peripheral.Log += Append;
            peripheral.TargetChanged += OnTargetChanged;
            peripheral.CapsLockChanged += OnCapsLockChanged;
            await Task.Run(peripheral.StartAsync);
            _peripheral = peripheral;
            IsRunning = true;
            _targetDecided = false;
            peripheral.SelectLocal();
            _poll.Start();
            RefreshCounters();
            await RefreshHostsAsync();
        }
        catch (Exception ex)
        {
            Append($"startup failed: {ex.Message}");
            _peripheral = null;
            IsRunning = false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task StopAsync()
    {
        if (!IsRunning || IsBusy) return;
        IsBusy = true;
        try
        {
            await StopCaptureAsync();
            _poll.Stop();
            if (_peripheral is not null)
            {
                _peripheral.TargetChanged -= OnTargetChanged;
                _peripheral.CapsLockChanged -= OnCapsLockChanged;
                // Cleanup below still has to run, or the app stays stuck showing a running peripheral.
                try { await _peripheral.DisposeAsync(); }
                catch (Exception ex) { Append($"stop error: {ex.Message}"); }
            }
            _peripheral = null;
            IsRunning = false;
            Hosts.Clear();
            Targets.Clear();
            _routineTrigger.Reset();
            OnPropertyChanged(nameof(HasPhoneChoice));
            _hostSignature = null;
            AdvertisementStatus = "Stopped";
            KeyboardSubscribers = MouseSubscribers = 0;
            ConnectionText = ConnectionSummary.Describe(false, []);
            if (!ReconnectingForRoutine)
            {
                Headline = "Bluetooth is off";
                Detail = "Start it from the Details page.";
            }
            Target = "nothing yet";
            Append("peripheral stopped");
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task RefreshHostsAsync()
    {
        if (_peripheral is null || _refreshingHosts) return;
        _refreshingHosts = true;
        try
        {
            await _peripheral.RefreshHostNamesAsync();
            if (_peripheral is null) return;

            var signature = Signature(_peripheral);
            if (signature != _hostSignature)
            {
                Hosts.Clear();
                foreach (var host in _peripheral.Hosts()) Hosts.Add(host);
                _hostSignature = signature;
                RebuildTargets();
                RestoreLastTarget();
            }
            FireRoutineTriggers();

            SyncTargetState();
        }
        finally
        {
            _refreshingHosts = false;
        }
    }

    private readonly RoutineTrigger _routineTrigger = new();

    /// <summary>
    /// A phone that just connected gets its routine started, if that is switched on and Wireless is
    /// chosen: the routine casts, which isn't wanted with a capture device or a separate monitor.
    /// </summary>
    private void FireRoutineTriggers()
    {
        // Tracked even while switched off, so turning it on doesn't fire for a phone already connected.
        var fire = _routineTrigger.Update(Hosts.Select(h => h.DeviceId), Environment.TickCount64);
        if (!AppSettings.Instance.TriggerPhoneRoutine
            || !DisplayRoutes.IsWireless(AppSettings.Instance.DisplayRoute)) return;
        foreach (var host in Hosts.Where(h => fire.Contains(h.DeviceId, StringComparer.OrdinalIgnoreCase)))
            RoutineTriggerService.Fire(host, LogFromAnyThread);
    }

    /// <summary>
    /// Starts the phone's routine because you chose Wireless. A routine runs while this PC stays
    /// connected and only starts again after it disconnects, and the keyboard and mouse keep it
    /// connected. So Bluetooth is restarted here: the phone disconnects, the routine ends, and when
    /// the phone reconnects the trigger fires as on a fresh start (27 Nov 2026).
    /// </summary>
    public async Task RestartForRoutineAsync()
    {
        if (!AppSettings.Instance.TriggerPhoneRoutine || !IsRunning || IsBusy || IsCapturing) return;
        var phones = Hosts.ToList();
        if (phones.Count == 0) return; // nothing connected: the next connect fires by itself

        var phone = phones.FirstOrDefault(p => string.Equals(p.DeviceId, AppSettings.Instance.LastHostId, StringComparison.OrdinalIgnoreCase))
                    ?? phones[0];
        bool PhoneIsBack() => Hosts.Any(h => string.Equals(h.DeviceId, phone.DeviceId, StringComparison.OrdinalIgnoreCase));

        LogApp("routine: you chose Wireless; disconnecting the keyboard and mouse so the phone's routine can start again");
        // Home stays as it is meanwhile, apart from Launch DeX being unavailable: the brief
        // "Bluetooth is off" looked like something had gone wrong.
        ReconnectingForRoutine = true;
        try
        {
            await StopAsync();
            // Windows goes on showing the phone connected (its Audio and Calls link stays), so
            // there is nothing to wait for; the phone drops the keyboard and mouse as soon as
            // they're gone, and this pause lets its routine end (27 Nov 2026: waiting for Windows
            // took the full 10 s).
            await Task.Delay(RoutineTrigger.DisconnectPause);
            foreach (var each in phones) _routineTrigger.Forget(each.DeviceId);
            await StartAsync();

            // The phone usually reconnects by itself, and the connect fires the trigger.
            var end = Environment.TickCount64 + (long)RoutineTrigger.ReconnectWait.TotalMilliseconds;
            while (IsRunning && !PhoneIsBack() && Environment.TickCount64 < end) await Task.Delay(250);
        }
        finally
        {
            ReconnectingForRoutine = false;
        }

        // If it doesn't, opening its Audio fires the routine anyway.
        if (!IsRunning || !DisplayRoutes.IsWireless(AppSettings.Instance.DisplayRoute) || PhoneIsBack()) return;
        LogApp($"routine: {phone.Name ?? phone.Address} didn't reconnect; opening its Audio anyway");
        _routineTrigger.NoteFired(phone.DeviceId, Environment.TickCount64);
        RoutineTriggerService.Fire(phone, LogFromAnyThread);
    }

    private void LogFromAnyThread(string message) => _dispatcher.BeginInvoke(() => LogApp(message));

    public void Select(TargetOption option)
    {
        if (_peripheral is null || _applyingSelection) return;

        // A list rebuild can re-raise Checked for the current target; only a real change is a choice.
        var alreadySelected = option.Kind == TargetKind.Local
            ? _peripheral.IsLocalTarget
            : !_peripheral.IsLocalTarget && string.Equals(
                _peripheral.SelectedHostId, option.DeviceId, StringComparison.OrdinalIgnoreCase);
        if (!alreadySelected) _targetDecided = true;

        switch (option.Kind)
        {
            case TargetKind.Local:
                _peripheral.SelectLocal();
                break;
            default:
                // Indexes shift as hosts subscribe and drop, so the device id is the only stable handle.
                var index = IndexOf(option.DeviceId);
                if (index < 0)
                {
                    Append($"[host] {option.Title} is no longer subscribed");
                    _ = RefreshHostsAsync();
                    return;
                }

                _peripheral.SelectHost(index);
                break;
        }

        Target = _peripheral.SelectedHostDisplay;
        Append($"[host] -> {Target}");
        SyncSelection();
    }

    /// <summary>
    /// Reselects the remembered host when it reconnects. Only the target changes: input stays on
    /// this PC until capture is turned on.
    /// </summary>
    private void RestoreLastTarget()
    {
        if (_peripheral is null) return;

        var index = TargetRestore.FindIndex(_targetDecided, IsCapturing, _peripheral.IsLocalTarget,
            AppSettings.Instance.LastHostId, _peripheral.Hosts().Select(h => h.DeviceId).ToList());
        if (index < 0) return;

        _targetDecided = true;
        if (!_peripheral.SelectHost(index)) return;

        Target = _peripheral.SelectedHostDisplay;
        Append($"[host] restored last target -> {Target}");
        SyncSelection();
    }

    private void PreferRemoteTarget()
    {
        if (_peripheral is null) return;

        var index = TargetRestore.StartIndex(_peripheral.IsLocalTarget, AppSettings.Instance.LastHostId,
            _peripheral.Hosts().Select(h => h.DeviceId).ToList());
        if (index < 0 || !_peripheral.SelectHost(index)) return;

        Target = _peripheral.SelectedHostDisplay;
        Append($"[host] capture starting on {Target}");
        SyncSelection();
    }

    private int IndexOf(string? deviceId)
    {
        if (_peripheral is null || deviceId is null) return -1;
        var hosts = _peripheral.Hosts();
        for (var i = 0; i < hosts.Count; i++)
            if (string.Equals(hosts[i].DeviceId, deviceId, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    // Friendly names resolve after a host subscribes, so they belong in the signature: that is
    // what lets the list correct itself instead of needing a refresh button.
    private static string Signature(BleHidPeripheral peripheral) =>
        string.Join('|', peripheral.Hosts().Select(h => $"{h.DeviceId}:{h.Name}"));

    private void RebuildTargets()
    {
        if (_peripheral is null) return;

        Targets.Clear();
        var hosts = _peripheral.Hosts();
        for (var i = 0; i < hosts.Count; i++)
        {
            Targets.Add(new TargetOption
            {
                Title = hosts[i].Name is { Length: > 0 } name ? name : hosts[i].Address,
                Detail = hosts[i].Address,
                Kind = TargetKind.Host,
                DeviceId = hosts[i].DeviceId
            });
        }

        // "This PC" is no longer offered: switching between the phone and this PC does that job.
        // Home shows the list only when there is a choice to make.
        OnPropertyChanged(nameof(HasPhoneChoice));
        SyncSelection();
    }

    private void SyncSelection()
    {
        if (_peripheral is null) return;

        // Writing IsSelected re-enters through the RadioButton's Checked event, so suppress it.
        _applyingSelection = true;
        try
        {
            foreach (var option in Targets)
            {
                option.IsSelected = option.Kind switch
                {
                    TargetKind.Local => _peripheral.IsLocalTarget,
                    _ => !_peripheral.IsLocalTarget && _peripheral.SelectedHostId == option.DeviceId
                };
            }
        }
        finally
        {
            _applyingSelection = false;
        }
    }

    /// <param name="armEarly">
    /// A tray launch has no window to press the toggle in, so it arms before any host has subscribed.
    /// </param>
    public async Task StartCaptureAsync(bool armEarly = false)
    {
        if (_peripheral is null || IsCapturing) return;
        if (!armEarly && !CanCapture) return;

        // A tray launch arms on This PC on purpose; a deliberate start should reach the phone.
        if (!armEarly) PreferRemoteTarget();

        _captureCancellation = new CancellationTokenSource();
        IsCapturing = true;

        var peripheral = _peripheral;
        var token = _captureCancellation.Token;
        // The Wireless Display app's cast carries touch itself, so PhoneDeck must not send it too;
        // the pen it ignores, so PhoneDeck sends that. PhoneDeck's own receiver carries neither.
        var settings = AppSettings.Instance;
        var touchGoesToHost = DisplayRoutes.SendsTouch(settings.DisplayRoute, settings.TouchLayerEnabled);
        var penGoesToHost = DisplayRoutes.SendsPen(settings.DisplayRoute, settings.TouchLayerEnabled);

        // Ctrl+Alt+Q ends the session, so the toggle has to follow the hotkey rather than the click.
        _ = Task.Run(async () =>
        {
            try
            {
                await CaptureSession.RunAsync(peripheral, Append, verbose: false, () => PointerIntervalMs,
                    // No target cycling in the app: switching between the phone and this PC replaced it.
                    stopEndsSession: true, token, chordSwitch: false,
                    touchGoesToHost: touchGoesToHost,
                    capsLockSwitch: false,
                    switchGesture: false,
                    evenPacing: () => AppSettings.Instance.EvenPointerPacing,
                    penGoesToHost: penGoesToHost,
                    stopHotkey: settings.CaptureHotkeyValue,
                    ctrlAltTapReturns: settings.CtrlAltTapReturns,
                    copilotKeyReturns: settings.CopilotKeyReturns,
                    paste: settings.PasteShortcut ? new PasteOptions(PasteText.Shortcut, ReadClipboardAsync, note => NoteRequested?.Invoke(note)) : null,
                    sideButtonIsBack: settings.SideButtonIsBack);
            }
            catch (Exception ex)
            {
                Append($"capture error: {ex.Message}");
            }
            finally
            {
                await _dispatcher.InvokeAsync(() =>
                {
                    CaptureEndedAt = Environment.TickCount64;
                    IsCapturing = false;
                    SyncTargetState();
                    SyncSelection();
                });
            }
        });

        await Task.CompletedTask;
    }

    /// <summary>Something to tell the user while the phone has control. Raised on any thread.</summary>
    public event Action<string>? NoteRequested;

    // The clipboard needs the UI thread, and another app can hold it for a moment.
    private async Task<string?> ReadClipboardAsync()
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await _dispatcher.InvokeAsync(() =>
                    System.Windows.Clipboard.ContainsText() ? System.Windows.Clipboard.GetText() : null);
            }
            catch (System.Runtime.InteropServices.COMException) when (attempt < 5)
            {
                await Task.Delay(50);
            }
        }
    }

    public async Task StopCaptureAsync()
    {
        if (!IsCapturing) return;
        _captureCancellation?.Cancel();
        // The hook thread unwinds asynchronously; the session's finally clause clears the flag.
        for (var i = 0; i < 50 && IsCapturing; i++) await Task.Delay(20);
    }

    /// <summary>
    /// Ctrl+D+C retargets from the hook thread, so the UI only learns about it here.
    /// </summary>
    private void OnTargetChanged()
    {
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.BeginInvoke(OnTargetChanged);
            return;
        }

        // Covers hotkey switches as well as the list, so whichever host was used last is remembered.
        if (_peripheral?.SelectedHostId is { } hostId)
        {
            _targetDecided = true;
            AppSettings.Instance.LastHostId = hostId;
        }

        SyncTargetState();
        SyncSelection();
    }

    private void SyncTargetState()
    {
        if (_peripheral is null) return;

        if (_inputLocal != _peripheral.IsLocalTarget)
        {
            _inputLocal = _peripheral.IsLocalTarget;
            OnPropertyChanged(nameof(IsRedirecting));
            OnPropertyChanged(nameof(IsCapturingLocally));
        }

        Target = _peripheral.SelectedHostDisplay;
        TargetCapsLockOn = _peripheral.TargetCapsLockOn;
        SetLockWarning(_peripheral.TargetLockWarning);
    }

    private void SetLockWarning(string? warning)
    {
        if (TargetLockWarning == warning) return;
        TargetLockWarning = warning;
        OnPropertyChanged(nameof(HasTargetLockWarning));
    }

    // An LED report can arrive between polls, and a stale lock warning is worse than none.
    private void OnCapsLockChanged()
    {
        if (_peripheral is null) return;
        TargetCapsLockOn = _peripheral.TargetCapsLockOn;
        SetLockWarning(_peripheral.TargetLockWarning);
    }

    private void RefreshCounters()
    {
        if (_peripheral is null) return;
        AdvertisementStatus = _peripheral.AdvertisementStatus.ToString();
        KeyboardSubscribers = _peripheral.SubscribedKeyboardClients;
        MouseSubscribers = _peripheral.SubscribedMouseClients;
        var hostNames = _peripheral.Hosts()
            .Select(h => h.Name is { Length: > 0 } name ? name : h.Address).ToList();
        ConnectionText = ConnectionSummary.Describe(true, hostNames);
        // While reconnecting for the routine, the phone's name stays until it is back.
        if (!ReconnectingForRoutine || hostNames.Count > 0)
        {
            Headline = hostNames.Count switch
            {
                0 => "No phone connected",
                1 => hostNames[0],
                _ => $"{hostNames.Count} devices connected"
            };
            Detail = hostNames.Count == 0
                ? "On your phone, tap Connect for this PC in Bluetooth settings."
                : _peripheral.ConnectionIntervalMs(_peripheral.SelectedHostId) is { } linkMs
                    ? $"Connected · Bluetooth link {linkMs} ms"
                    : "Connected";
        }
        // Ctrl+D+C changes the target without going through the UI, so mirror it back.
        SyncTargetState();
        LinkIntervalMs = _peripheral.MouseReportIntervalMs(PointerIntervalMs);

        // Hosts subscribe long after the peripheral starts, so the list cannot be built only once.
        _pollTicks++;
        if (Signature(_peripheral) != _hostSignature || _pollTicks % 5 == 0) _ = RefreshHostsAsync();
        else SyncSelection();

        OnPropertyChanged(nameof(CanCapture));
    }

    // Written at once, on the caller's thread, so lines logged during exit reach the file even
    // though the page's copy is added later on the UI thread. Each line is flushed as written,
    // so the file is complete when the process ends.
    private readonly SessionLog _file = new(AppPaths.InLogs("PhoneDeck-session.log"));

    public string LogFilePath => _file.Path;

    private void Append(string message)
    {
        _file.Write($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}  {message.TrimEnd()}");
        AppendToPage(message);
    }

    private void AppendToPage(string message)
    {
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.BeginInvoke(() => AppendToPage(message));
            return;
        }

        Log.Add($"{DateTime.Now:HH:mm:ss}  {message.TrimEnd()}");
        while (Log.Count > MaxLogLines) Log.RemoveAt(0);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        OnPropertyChanged(name);
        if (name is nameof(IsRunning) or nameof(KeyboardSubscribers))
        {
            OnPropertyChanged(nameof(CanCapture));
            OnPropertyChanged(nameof(NeedsReconnect));
            OnPropertyChanged(nameof(CanToggleCapture));
            OnPropertyChanged(nameof(ShowBluetoothOff));
        }
        if (name is nameof(IsCapturing))
        {
            OnPropertyChanged(nameof(IsRedirecting));
            OnPropertyChanged(nameof(IsCapturingLocally));
            OnPropertyChanged(nameof(CaptureButtonText));
            OnPropertyChanged(nameof(CanToggleCapture));
        }
    }
}
