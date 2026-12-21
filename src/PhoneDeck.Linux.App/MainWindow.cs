using PhoneDeck.Core;
using PhoneDeck.Linux.App.Video;

namespace PhoneDeck.Linux.App;

/// <summary>Home, Settings and Details, as in the Windows app.</summary>
internal sealed class MainWindow
{
    private readonly Adw.Application _app;
    private readonly ServiceClient _service;
    private readonly Adw.ApplicationWindow _window;
    private readonly Adw.ToastOverlay _toasts = Adw.ToastOverlay.New();
    private readonly Adw.ActionRow _status = Adw.ActionRow.New();
    private readonly Gtk.Image _statusIcon = Gtk.Image.NewFromIconName("phone-symbolic");
    private readonly Gtk.Button _launch = Gtk.Button.New();
    private readonly Adw.Banner _banner = Adw.Banner.New("");
    private readonly Adw.ActionRow _pairRow = Adw.ActionRow.New();
    private readonly Adw.SplitButton _pair = Adw.SplitButton.New();
    private readonly Gio.SimpleAction _pairAction = Gio.SimpleAction.New("pair", null);
    private readonly Gio.SimpleAction _restartAction = Gio.SimpleAction.New("restart-service", null);
    private bool _restarting;
    private readonly Adw.ActionRow _device = Adw.ActionRow.New();
    private readonly Adw.PreferencesGroup _pictureGroup = Adw.PreferencesGroup.New();
    private readonly Adw.PreferencesGroup _shortcuts = Adw.PreferencesGroup.New();
    private readonly List<Gtk.Widget> _shortcutRows = [];
    private readonly Gtk.TextView _log = Gtk.TextView.New();
    private Settings _settings = Settings.Load();
    private ViewerWindow? _viewer;
    private WirelessClient? _wireless;
    private Adw.ActionRow? _wirelessChoice;
    private readonly Adw.ActionRow _wirelessInfo = Adw.ActionRow.New();

    public Adw.ApplicationWindow Window => _window;

    public MainWindow(Adw.Application app, ServiceClient service)
    {
        (_app, _service) = (app, service);
        _window = Adw.ApplicationWindow.New(app);
        _window.Title = "PhoneDeck";
        _window.SetDefaultSize(440, 680);

        var stack = Adw.ViewStack.New();
        stack.AddTitledWithIcon(Home(), "home", "Home", "go-home-symbolic");
        stack.AddTitledWithIcon(SettingsPage(), "settings", "Settings", "preferences-system-symbolic");
        stack.AddTitledWithIcon(Details(), "details", "Details", "dialog-information-symbolic");
        stack.OnNotify += (_, args) => { if (args.Pspec.GetName() == "visible-child") ShowLog(); };

        var header = Adw.HeaderBar.New();
        var switcher = Adw.ViewSwitcherBar.New();
        switcher.Stack = stack;
        switcher.Reveal = true;

        var view = Adw.ToolbarView.New();
        view.AddTopBar(header);
        view.AddTopBar(_banner);
        view.AddBottomBar(switcher);
        _toasts.SetChild(stack);
        view.SetContent(_toasts);
        _window.SetContent(view);

        _banner.OnButtonClicked += (_, _) => BannerAction();
        _service.Changed += ShowStatus;
        _service.Notice += text => _toasts.AddToast(Adw.Toast.New(GLib.Functions.MarkupEscapeText(text, -1)));
        ShowStatus();
        ShowDevice();
        ShowShortcuts();
        GLib.Functions.TimeoutAddSeconds(0, 3, () =>
        {
            // Only while someone is looking: a device plugged in shows up by itself.
            if (_window.IsActive) ShowDevice();
            return true;
        });
    }

    // --- Pages ------------------------------------------------------------------------------

    private Gtk.Widget Home()
    {
        var page = Adw.PreferencesPage.New();

        var phone = Adw.PreferencesGroup.New();
        _status.AddPrefix(_statusIcon);
        phone.Add(_status);
        _pairRow.Title = "Pair a new phone";
        _pairRow.Subtitle = "Only needed once for each phone";
        _pair.Valign = Gtk.Align.Center;
        // Actions, not clicks: turning off the pair action greys out only Pair. The arrow must keep
        // working, since the restart is wanted most when Bluetooth isn't ready to pair.
        _pairAction.OnActivate += (_, _) =>
        {
            if (_service.Status.Pairing) _service.Call("ClosePairing");
            else _service.OpenPairing(180);
        };
        _restartAction.OnActivate += (_, _) => RestartService();
        _window.AddAction(_pairAction);
        _window.AddAction(_restartAction);
        var more = Gio.Menu.New();
        more.Append("Restart Bluetooth service", "win.restart-service");
        _pair.MenuModel = more;
        _pair.DropdownTooltip = "If the phone won't connect, or its keyboard and mouse don't work";
        _pair.ActionName = "win.pair";
        _pairRow.AddSuffix(_pair);
        phone.Add(_pairRow);
        page.Add(phone);

        var start = Adw.PreferencesGroup.New();
        _launch.AddCssClass("suggested-action");
        _launch.AddCssClass("pill");
        _launch.OnClicked += (_, _) => Launch();
        start.Add(_launch);
        page.Add(start);

        var route = Adw.PreferencesGroup.New();
        route.Title = "Show the phone's screen with";
        var capture = Choice("Capture device", "The phone's video output through a USB capture device, shown on this PC", _settings.Route == ScreenRoute.CaptureDevice, null);
        var keyboard = Choice("Keyboard and mouse only", "For DeX on a separate monitor or TV", _settings.Route == ScreenRoute.KeyboardOnly, capture.Check);
        var wireless = Choice("Wireless (Castglass)", "The phone casts its screen to this PC over Wi-Fi, through Castglass", _settings.Route == ScreenRoute.Wireless, capture.Check);
        void Chose(Gtk.CheckButton check, ScreenRoute chosen)
        {
            if (!check.Active) return;
            Change(_settings with { Route = chosen });
            ShowStatus();
            ShowShortcuts();
        }
        capture.Check.OnToggled += (check, _) => Chose(check, ScreenRoute.CaptureDevice);
        keyboard.Check.OnToggled += (check, _) => Chose(check, ScreenRoute.KeyboardOnly);
        wireless.Check.OnToggled += (check, _) => Chose(check, ScreenRoute.Wireless);
        _wirelessChoice = wireless.Row;
        // Without the add-on, a pointer to it in place of the choice.
        _wirelessInfo.Title = "Wireless (Castglass)";
        _wirelessInfo.Subtitle = "Cast the phone's screen over Wi-Fi, without a capture device";
        var learn = Gtk.LinkButton.NewWithLabel(WirelessAddon.InfoUrl, "Learn more");
        learn.Valign = Gtk.Align.Center;
        _wirelessInfo.AddSuffix(learn);
        route.Add(capture.Row);
        route.Add(keyboard.Row);
        route.Add(wireless.Row);
        route.Add(_wirelessInfo);
        page.Add(route);

        _device.Title = "Capture device";
        _pictureGroup.Add(_device);
        _pictureGroup.Add(Switch("Sound", "Off can mean less delay", _settings.Sound, on =>
        {
            Change(_settings with { Sound = on });
            // A cast settles with the phone at its start whether it carries sound.
            if (_viewer is not null && Route() == ScreenRoute.Wireless) _toasts.AddToast(Adw.Toast.New("Applies to the next cast"));
            else _viewer?.Restart();
        }));
        _pictureGroup.Add(Switch("Touchscreen", "Touch and pen on the picture go to the phone", _settings.Touch, on => Change(_settings with { Touch = on })));
        page.Add(_pictureGroup);
        return page;
    }

    private Gtk.Widget SettingsPage()
    {
        var page = Adw.PreferencesPage.New();

        var switching = Adw.PreferencesGroup.New();
        switching.Title = "Switching between the phone and this PC";
        var hotkey = Adw.EntryRow.New();
        hotkey.Title = "Hotkey, such as Ctrl+Alt+Q or Win+F9";
        hotkey.SetText(_settings.Hotkey);
        hotkey.ShowApplyButton = true;
        hotkey.OnApply += (row, _) =>
        {
            var read = Hotkey.Parse(row.GetText()).ToString();
            if (!string.Equals(read, row.GetText().Replace(" ", ""), StringComparison.OrdinalIgnoreCase))
                _toasts.AddToast(Adw.Toast.New($"That isn't a hotkey PhoneDeck can use, so it is {read}"));
            row.SetText(read);
            Change(_settings with { Hotkey = read });
            ShowShortcuts();
            ShowStatus();
        };
        switching.Add(hotkey);
        switching.Add(Switch("Click or touch the picture to control the phone", null, _settings.ClickGivesControl, on => Change(_settings with { ClickGivesControl = on }, shortcuts: true)));
        switching.Add(Switch("Tap Ctrl+Alt to return to this PC", "Pressed and released on their own", _settings.CtrlAltTapReturns, on => Change(_settings with { CtrlAltTapReturns = on }, shortcuts: true)));
        switching.Add(Switch("The Copilot key returns to this PC", "On keyboards that have one", _settings.CopilotKeyReturns, on => Change(_settings with { CopilotKeyReturns = on }, shortcuts: true)));
        switching.Add(Switch("Touch beside the picture to return to this PC", null, _settings.TouchOutsideReturns, on => Change(_settings with { TouchOutsideReturns = on }, shortcuts: true)));
        switching.Add(Switch("Show a short note when control changes hands", null, _settings.Notifications, on => Change(_settings with { Notifications = on })));
        page.Add(switching);

        var pad = Adw.PreferencesGroup.New();
        pad.Title = "Touchpad, while the phone has it";
        pad.Add(Number("Pointer speed", null, 1, 30, _settings.TouchpadSpeed, value => Change(_settings with { TouchpadSpeed = value })));
        pad.Add(Switch("Natural scrolling", null, _settings.NaturalScroll, on => Change(_settings with { NaturalScroll = on })));
        pad.Add(Switch("Tap to click", null, _settings.TapToClick, on => Change(_settings with { TapToClick = on })));
        page.Add(pad);

        var picture = Adw.PreferencesGroup.New();
        picture.Title = "Capture device";
        picture.Add(DeviceChoice());
        var levels = Combo("Black and white levels", "Crushed blacks: try Full. Washed out: try Limited.", ["Automatic", "Full", "Limited"], (int)_settings.Range);
        levels.OnNotify += (row, args) =>
        {
            if (args.Pspec.GetName() != "selected" || (int)_settings.Range == (int)levels.Selected) return;
            Change(_settings with { Range = (PictureRange)levels.Selected });
            _viewer?.Restart();
        };
        picture.Add(levels);
        page.Add(picture);

        var advanced = Adw.PreferencesGroup.New();
        advanced.Title = "Advanced";
        advanced.Add(Number("Time between reports (ms)", "Raise it if the pointer stutters or trails", 5, 100, _settings.ReportIntervalMs, value => Change(_settings with { ReportIntervalMs = (int)value })));
        page.Add(advanced);

        var about = Adw.PreferencesGroup.New();
        var version = Gtk.Label.New($"PhoneDeck {AppVersion.Current}");
        version.Selectable = true;
        version.AddCssClass("dim-label");
        version.AddCssClass("caption");
        about.Add(version);
        page.Add(about);
        return page;
    }

    private Gtk.Widget Details()
    {
        var page = Adw.PreferencesPage.New();
        _shortcuts.Title = "Shortcuts";
        page.Add(_shortcuts);

        var log = Adw.PreferencesGroup.New();
        log.Title = "Log";
        var copy = Gtk.Button.NewFromIconName("edit-copy-symbolic");
        copy.TooltipText = "Copy the log";
        copy.AddCssClass("flat");
        copy.OnClicked += (_, _) =>
        {
            _window.GetClipboard().SetText(_log.Buffer?.Text ?? "");
            _toasts.AddToast(Adw.Toast.New("Copied"));
        };
        log.HeaderSuffix = copy;
        _log.Editable = false;
        _log.Monospace = true;
        _log.WrapMode = Gtk.WrapMode.WordChar;
        _log.AddCssClass("card");
        _log.TopMargin = _log.BottomMargin = _log.LeftMargin = _log.RightMargin = 10;
        log.Add(_log);
        page.Add(log);
        return page;
    }

    // --- Rows -------------------------------------------------------------------------------

    private static (Adw.ActionRow Row, Gtk.CheckButton Check) Choice(string title, string subtitle, bool active, Gtk.CheckButton? group)
    {
        var check = Gtk.CheckButton.New();
        check.Valign = Gtk.Align.Center;
        if (group is not null) check.SetGroup(group);
        check.Active = active;
        var row = Adw.ActionRow.New();
        row.Title = title;
        row.Subtitle = subtitle;
        row.AddPrefix(check);
        row.ActivatableWidget = check;
        return (row, check);
    }

    private static Adw.SwitchRow Switch(string title, string? subtitle, bool on, Action<bool> changed)
    {
        var row = Adw.SwitchRow.New();
        row.Title = title;
        if (subtitle is not null) row.Subtitle = subtitle;
        row.Active = on;
        row.OnNotify += (_, args) => { if (args.Pspec.GetName() == "active") changed(row.Active); };
        return row;
    }

    private static Adw.SpinRow Number(string title, string? subtitle, double low, double high, double value, Action<double> changed)
    {
        var row = Adw.SpinRow.NewWithRange(low, high, 1);
        row.Title = title;
        if (subtitle is not null) row.Subtitle = subtitle;
        row.Value = value;
        row.OnNotify += (_, args) => { if (args.Pspec.GetName() == "value") changed(row.Value); };
        return row;
    }

    private static Adw.ComboRow Combo(string title, string? subtitle, string[] choices, int selected)
    {
        var row = Adw.ComboRow.New();
        row.Title = title;
        if (subtitle is not null) row.Subtitle = subtitle;
        row.Model = Gtk.StringList.New(choices);
        row.Selected = (uint)selected;
        return row;
    }

    private Adw.ComboRow DeviceChoice()
    {
        // A chosen device stays listed while it is unplugged, so opening Settings can't lose it.
        var names = CaptureDevices.Find().Select(device => device.Name).Distinct().ToList();
        if (_settings.CaptureDevice is { } chosen && !names.Contains(chosen)) names.Add(chosen);
        names.Insert(0, "The first one found");
        var row = Combo("Device", null, names.ToArray(), Math.Max(0, _settings.CaptureDevice is { } name ? names.IndexOf(name) : 0));
        row.OnNotify += (_, args) =>
        {
            if (args.Pspec.GetName() != "selected" || row.Selected >= names.Count) return;
            Change(_settings with { CaptureDevice = row.Selected == 0 ? null : names[(int)row.Selected] });
            ShowDevice();
            _viewer?.Restart();
        };
        return row;
    }

    // --- State ------------------------------------------------------------------------------

    private void Change(Settings settings, bool shortcuts = false)
    {
        if (settings == _settings) return;
        _settings = settings;
        try { _settings.Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _toasts.AddToast(Adw.Toast.New("The settings could not be saved"));
        }
        _service.Call("Reload");
        if (shortcuts) ShowShortcuts();
    }

    private void ShowStatus()
    {
        var status = _service.Status;
        _status.Title = GLib.Functions.MarkupEscapeText(ConnectionSummary.Describe(status.Running, status.Phones), -1);
        _status.Subtitle = _restarting ? "Restarting the Bluetooth service"
            : !status.Running ? "PhoneDeck's background service isn't running"
            : status.PhoneHasControl ? "The phone has the keyboard and mouse"
            : status.Ready ? "Ready"
            : status.Phones.Length > 0 ? "Getting ready"
            : "Tap Connect for this PC in the phone's Bluetooth settings";
        _statusIcon.IconName = status.Ready ? "bluetooth-active-symbolic" : "bluetooth-disconnected-symbolic";

        _pair.Label = status.Pairing ? "Stop" : "Pair";
        _pairAction.Enabled = !_restarting && status.Bluetooth == "on";
        _pairRow.Subtitle = status.Pairing ? "Choose this PC in the phone's Bluetooth settings now" : "Only needed once for each phone";

        var route = Route();
        var picture = route != ScreenRoute.KeyboardOnly;
        if (_wirelessChoice is not null) _wirelessChoice.Visible = status.WirelessAddon;
        _wirelessInfo.Visible = !status.WirelessAddon;
        _pictureGroup.Visible = picture;
        _device.Visible = route == ScreenRoute.CaptureDevice;
        _launch.Label = status.PhoneHasControl ? "Back to this PC" : picture ? "Launch DeX" : $"Control the phone  ({_settings.Hotkey})";
        _launch.Sensitive = status.Ready || picture;

        _banner.Title = _restarting ? ""
            : !status.Running ? "The background service isn't running"
            : status.Bluetooth == "off" ? "Bluetooth is off"
            : status.Bluetooth == "missing" ? "No Bluetooth adapter was found"
            : !status.HasKeyboard ? "PhoneDeck can't read the keyboard. Sign out and in once after installing."
            : status.CapsLock ? "Caps Lock is on on the phone" : "";
        _banner.ButtonLabel = !status.Running ? "Start" : null;
        _banner.Revealed = _banner.Title.Length > 0;
    }

    /// <summary>The chosen way to show the phone; Wireless only while the add-on is installed.</summary>
    private ScreenRoute Route() =>
        _settings.Route == ScreenRoute.Wireless && !_service.Status.WirelessAddon ? ScreenRoute.CaptureDevice : _settings.Route;

    private void BannerAction()
    {
        if (_service.Status.Running) return;
        try { System.Diagnostics.Process.Start("systemctl", ["--user", "start", "phonedeck.service"])?.Dispose(); }
        catch (System.ComponentModel.Win32Exception) { _toasts.AddToast(Adw.Toast.New("The service could not be started")); }
    }

    /// <summary>
    /// Restarts PhoneDeck's own service, not the system's Bluetooth, so it needs no password and
    /// leaves other Bluetooth devices alone. The unit may be stopped: restart starts it too.
    /// </summary>
    private async void RestartService()
    {
        if (_restarting) return;
        _restarting = true;
        _restartAction.Enabled = false;
        ShowStatus();
        var worked = false;
        try
        {
            using var process = System.Diagnostics.Process.Start("systemctl", ["--user", "restart", "phonedeck.service"]);
            await process.WaitForExitAsync().ConfigureAwait(false);
            worked = process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception) { }
        await _service.RefreshAsync().ConfigureAwait(false);
        GLib.Functions.IdleAdd(0, () =>
        {
            _restarting = false;
            _restartAction.Enabled = true;
            ShowStatus();
            _toasts.AddToast(Adw.Toast.New(worked
                ? "Restarted. The phone can take up to a minute to reconnect."
                : "The service could not be restarted"));
            return false;
        });
    }

    private void ShowDevice() => _device.Subtitle = GLib.Functions.MarkupEscapeText(DeviceText(_settings.CaptureDevice,
        CaptureDevices.Find().Select(device => device.Name).ToList()), -1);

    internal static string DeviceText(string? chosen, IReadOnlyList<string> found) =>
        chosen is not null ? CaptureDeviceStatus.Describe(chosen, found).Text
        : found.Count > 0 ? $"{found[0]} is plugged in." : "None found. Plug in a USB capture device.";

    private void ShowShortcuts()
    {
        foreach (var row in _shortcutRows) _shortcuts.Remove(row);
        _shortcutRows.Clear();
        foreach (var shortcut in ShortcutList.Build(_settings.Hotkey, _settings.ClickGivesControl, _settings.CtrlAltTapReturns,
                     _settings.CopilotKeyReturns, _settings.TouchOutsideReturns, builtInViewer: true, hasPicture: Route() != ScreenRoute.KeyboardOnly))
        {
            var row = Adw.ActionRow.New();
            row.Title = GLib.Functions.MarkupEscapeText(shortcut.Keys, -1);
            row.Subtitle = GLib.Functions.MarkupEscapeText(shortcut.Does, -1);
            _shortcuts.Add(row);
            _shortcutRows.Add(row);
        }
    }

    private async void ShowLog()
    {
        var lines = await _service.LogAsync();
        GLib.Functions.IdleAdd(0, () =>
        {
            _log.Buffer!.SetText(string.Join('\n', lines), -1);
            return false;
        });
    }

    /// <summary>Brings the phone's screen forward if it is open.</summary>
    public bool ShowViewer()
    {
        _viewer?.Window.Present();
        return _viewer is not null;
    }

    /// <param name="toggle">The button's way: if the phone has control, this takes it back.</param>
    public void Launch(bool toggle = true)
    {
        if (toggle && _service.Status.PhoneHasControl)
        {
            _service.Call("GiveBack");
            return;
        }
        if (Route() != ScreenRoute.KeyboardOnly)
        {
            if (_viewer is null)
            {
                var wireless = Route() == ScreenRoute.Wireless ? _wireless ??= new WirelessClient() : null;
                _viewer = new ViewerWindow(_app, _service, () => _settings, wireless);
                _viewer.Closed += () =>
                {
                    _viewer = null;
                    if (wireless is not null) _ = wireless.StopAsync();
                    _window.Present();
                };
                if (wireless is not null) _ = wireless.StartAsync("", _settings.Sound);
                _viewer.Open(fullScreen: !Snapshots.Active);
                _window.Visible = false; // so it never covers the picture; it returns with the viewer closed
            }
            else _viewer.Window.Present();
        }
        if (_service.Status.Ready && !_service.Status.PhoneHasControl) _service.Call("GivePhone");
    }
}
