using PhoneDeck.Core;
using PhoneDeck.Linux.App.Video;

namespace PhoneDeck.Linux.App;

/// <summary>The phone's screen, with Android's navigation buttons below it.</summary>
internal sealed class ViewerWindow
{
    private readonly Adw.ApplicationWindow _window;
    private readonly Gtk.Application _app;
    private readonly ServiceClient _service;
    private readonly Func<Settings> _settings;
    private readonly WirelessClient? _wireless;
    private string? _stream;
    private readonly Gtk.Picture _picture = Gtk.Picture.New();
    private readonly Gtk.GraphicsOffload _frame = Gtk.GraphicsOffload.New(null);
    private uint _direct;
    private VideoRect _placed;
    private (double, double) _placedIn;
    private long _drawn;
    private (long Device, long Sink, long Shown, long Drawn) _before, _last;
    private uint _watch;
    private readonly Gtk.Stack _stack = Gtk.Stack.New();
    private readonly Adw.StatusPage _message = Adw.StatusPage.New();
    private readonly Adw.HeaderBar _header = Adw.HeaderBar.New();
    private readonly Gtk.Button _back = Gtk.Button.New();
    private readonly PictureInput _input;
    private CapturePipeline? _pipeline;
    private CaptureAudio? _audio;
    private CaptureFormat _format;
    private bool _closed;
    private uint _inhibit;
    private uint _retry;
    private uint _away;

    public event Action? Closed;
    public Adw.ApplicationWindow Window => _window;

    /// <param name="wireless">Shows the wireless add-on's stream in place of a capture device.</param>
    public ViewerWindow(Gtk.Application app, ServiceClient service, Func<Settings> settings, WirelessClient? wireless = null)
    {
        (_app, _service, _settings, _wireless) = (app, service, settings, wireless);
        if (_wireless is not null) _wireless.Changed += WirelessChanged;
        _window = Adw.ApplicationWindow.New(app);
        _window.Title = "Phone screen";
        _window.SetDefaultSize(1100, 720);
        _window.AddCssClass("viewer");

        // The picture is placed by hand on whole screen pixels (see PixelGrid), through its margins,
        // which never stop the window from shrinking. The area around it takes the clicks and
        // touches that land beside it.
        _picture.ContentFit = Gtk.ContentFit.Fill;
        _picture.CanShrink = true;
        _picture.Hexpand = _picture.Vexpand = true;
        _stack.AddNamed(_message, "message");
        // Hands the GPU's frames to the screen without GTK drawing them first, which is less delay.
        // Only in steady full screen, and never with BlackBackground: GTK 4.24 left that black layer
        // on top of the picture after full screen (2026-12-15).
        _frame.SetChild(_picture);
        _frame.Enabled = Gtk.GraphicsOffloadEnabled.Disabled;
        _frame.Hexpand = _frame.Vexpand = true;
        _frame.AddTickCallback((_, _) =>
        {
            _drawn++;
            Place();
            return true;
        });
        _stack.AddNamed(_frame, "picture");

        var view = Adw.ToolbarView.New();
        view.AddTopBar(_header);
        view.SetContent(_stack);
        view.AddBottomBar(Bar());
        _window.SetContent(view);

        _input = new PictureInput(_frame, service, () => _placed, settings);
        _input.Picked += () => { if (_settings().ClickGivesControl && !_service.Status.PhoneHasControl) _service.Call("GivePhone"); };
        _input.TouchedOutside += () => { if (_settings().TouchOutsideReturns && _service.Status.PhoneHasControl) _service.Call("GiveBack"); };
        _input.DoubleClicked += ToggleFullScreen;

        var keys = Gtk.EventControllerKey.New();
        keys.OnKeyPressed += (_, args) =>
        {
            switch (args.Keyval)
            {
                case 0xffc8 or 'f': ToggleFullScreen(); return true; // F11
                case 0xff1b when _window.Fullscreened: ToggleFullScreen(); return true; // Esc
                default: return false;
            }
        };
        // The black surroundings need light text whatever the desktop's style is.
        _message.AddCssClass("on-black");
        _window.AddController(keys);
        _window.OnNotify += (_, args) =>
        {
            switch (args.Pspec.GetName())
            {
                case "fullscreened":
                    view.RevealTopBars = !_window.Fullscreened;
                    Console.WriteLine($"viewer: {(_window.Fullscreened ? "full screen" : "window")}");
                    DirectSoon();
                    if (_away != 0) CheckAway(1000);
                    break;
                // The phone has the controls only while its screen is the active window. Focus also
                // drops for a moment while GNOME resizes the window, so it must last.
                case "is-active":
                    Console.WriteLine($"viewer: {(_window.IsActive ? "in front" : "not in front")}");
                    if (!_window.IsActive) CheckAway(500);
                    break;
            }
        };
        _window.OnCloseRequest += (_, _) =>
        {
            Stop();
            return false;
        };
        _service.Changed += ShowControl;
        ShowControl();
    }

    /// <summary>Gives control back if another window is still in front after this long.</summary>
    private void CheckAway(uint milliseconds)
    {
        if (_away != 0) GLib.Functions.SourceRemove(_away);
        _away = GLib.Functions.TimeoutAdd(0, milliseconds, () =>
        {
            _away = 0;
            if (_closed || _window.IsActive || !_service.Status.PhoneHasControl) return false;
            Console.WriteLine("viewer: not the active window, so back to this PC");
            _service.Call("GiveBack");
            return false;
        });
    }

    private double Aspect => _format.Height > 0 ? (double)_format.Width / _format.Height : TouchMapper.DefaultVideoAspect;

    private void Place()
    {
        var scale = _frame.GetNative()?.GetSurface()?.GetScale() ?? 1;
        // The area gives up the last few units to the window, which is black as well.
        double step = PixelGrid.Step(scale);
        double outerWidth = _stack.GetWidth(), outerHeight = _stack.GetHeight();
        var width = Math.Floor(outerWidth / step) * step;
        var height = Math.Floor(outerHeight / step) * step;
        var rect = PixelGrid.Letterbox(width, height, scale, Aspect);
        // The outer size counts too: its odd units go into the margins even when the picture stays.
        if ((rect == _placed && _placedIn == (outerWidth, outerHeight)) || rect.Width < 1 || rect.Height < 1) return;
        (_placed, _placedIn) = (rect, (outerWidth, outerHeight));
        _frame.MarginEnd = (int)(outerWidth - width);
        _frame.MarginBottom = (int)(outerHeight - height);
        _picture.MarginStart = (int)rect.Left;
        _picture.MarginTop = (int)rect.Top;
        _picture.MarginEnd = (int)(width - rect.Left - rect.Width);
        _picture.MarginBottom = (int)(height - rect.Top - rect.Height);
    }

    private Gtk.Widget Bar()
    {
        var bar = Gtk.CenterBox.New();
        bar.AddCssClass("toolbar");
        var buttons = Gtk.Box.New(Gtk.Orientation.Horizontal, 12);
        foreach (var (icon, tip, where) in new[]
                 {
                     ("view-dual-symbolic", "Split screen", "split"), ("view-app-grid-symbolic", "Recents", "recents"),
                     ("go-home-symbolic", "Home", "home"), ("go-previous-symbolic", "Back", "back"),
                 })
        {
            var button = Gtk.Button.NewFromIconName(icon);
            button.TooltipText = tip;
            button.FocusOnClick = false;
            button.OnClicked += (_, _) => _service.Navigate(where);
            buttons.Append(button);
        }
        bar.SetCenterWidget(buttons);

        var full = Gtk.Button.NewFromIconName("view-fullscreen-symbolic");
        full.TooltipText = "Full screen (F11)";
        full.FocusOnClick = false;
        full.OnClicked += (_, _) => ToggleFullScreen();
        bar.SetStartWidget(full);

        _back.OnClicked += (_, _) => _service.Call("Toggle");
        _back.FocusOnClick = false;
        bar.SetEndWidget(_back);
        return bar;
    }

    private void ToggleFullScreen()
    {
        // Off before the window changes, not after: see the constructor.
        StopDirect();
        if (_window.Fullscreened) _window.Unfullscreen();
        else _window.Fullscreen();
    }

    private void StopDirect()
    {
        if (_direct != 0) GLib.Functions.SourceRemove(_direct);
        _direct = 0;
        _frame.Enabled = Gtk.GraphicsOffloadEnabled.Disabled;
    }

    /// <summary>Straight to the screen once full screen has settled.</summary>
    private void DirectSoon()
    {
        StopDirect();
        if (!_window.Fullscreened) return;
        _direct = GLib.Functions.TimeoutAdd(0, 1000, () =>
        {
            _direct = 0;
            // Not for the wireless stream: GTK kept its layer at full-screen size, frozen, after
            // leaving full screen, even when it was turned on only once the picture showed.
            if (_closed || !_window.Fullscreened || _stack.VisibleChildName != "picture" || _wireless is not null) return false;
            _frame.Enabled = Gtk.GraphicsOffloadEnabled.Enabled;
            Console.WriteLine("viewer: straight to the screen");
            return false;
        });
    }

    private void ShowControl()
    {
        if (_closed) return;
        var phone = _service.Status.PhoneHasControl;
        _back.Label = phone ? "Back to this PC" : "Control the phone";
        _back.Sensitive = phone || _service.Status.Ready;
        // The pointer can't move while the phone has the mouse, so it would sit on the picture.
        _frame.SetCursorFromName(phone ? "none" : null);
        if (!_service.Status.Ready) _input.Cancel();
    }

    public void Open(bool fullScreen)
    {
        // GNOME sees no input while the phone has it, so it would blank the screen mid-use.
        _inhibit = _app.Inhibit(_window, Gtk.ApplicationInhibitFlags.Idle, "Showing the phone's screen");
        Start(hardware: true);
        _watch = GLib.Functions.TimeoutAddSeconds(0, 5, () =>
        {
            var (device, sink, shown) = _pipeline?.Frames ?? default;
            (_before, _last) = (_last, (device, sink, shown, _drawn));
            return true;
        });
        if (fullScreen) _window.Fullscreen();
        _window.Present();
    }

    private void WirelessChanged()
    {
        if (_closed || _wireless is null) return;
        var state = _wireless.State;
        if (state.Playing && state.Stream == _stream && _pipeline is not null) return;
        Start(hardware: true);
    }

    /// <summary>The add-on's stream, or what to do until there is one.</summary>
    private void StartWireless(bool hardware)
    {
        var state = _wireless!.State;
        _stream = state.Playing ? state.Stream : null;
        if (_stream is null)
        {
            Say(state.State switch
                {
                    "connecting" => "The phone is connecting",
                    "error" => "Wireless isn't working",
                    "off" => "Starting wireless",
                    _ => "Waiting for the phone",
                },
                state.Message.Length > 0 ? state.Message : "On the phone, open Smart View or DeX and choose this PC.");
            return;
        }
        try
        {
            _pipeline = CapturePipeline.ForStream(_stream, hardware);
            _pipeline.Failed += reason =>
            {
                Console.Error.WriteLine($"viewer: wireless: {reason}");
                if (hardware) Start(hardware: false);
                else Say("The picture stopped", reason);
            };
            _pipeline.Stalled += () =>
            {
                Console.Error.WriteLine($"viewer: wireless picture froze, {Flow()}");
                Say("No picture", "The phone isn't sending anything. Is it still casting?");
                RetrySoon();
            };
            ShowPicture(_pipeline);
            Console.WriteLine("viewer: wireless");
        }
        catch (Exception ex) when (ex is GLib.GException or InvalidOperationException)
        {
            Console.Error.WriteLine($"viewer: wireless: {ex.Message}");
            Say("The picture can't be shown", ex.Message);
        }
    }

    private void Start(bool hardware)
    {
        StopVideo();
        _before = _last = (0, 0, 0, _drawn);
        if (_wireless is not null)
        {
            StartWireless(hardware);
            return;
        }
        var wanted = _settings().CaptureDevice;
        var devices = CaptureDevices.Find();
        var device = devices.FirstOrDefault(found => found.Name == wanted) ?? (wanted is null ? devices.FirstOrDefault() : null);
        if (TestSource is null && device is null)
        {
            Say("No capture device", wanted is null ? "Plug in a USB capture device with the phone connected to it." : $"{wanted} isn't plugged in.");
            RetrySoon();
            return;
        }

        string source;
        if (TestSource is { } test) (source, _format) = test;
        else
        {
            var formats = CaptureDevices.Formats(device!.Node);
            // For comparing delay: PHONEDECK_CAPTURE=mjpg or yuy2 keeps only that kind of mode.
            if (Environment.GetEnvironmentVariable("PHONEDECK_CAPTURE") is { Length: > 0 } only)
                formats = formats.Where(found => found.Pixels.ToString().Equals(only, StringComparison.OrdinalIgnoreCase)).ToList();
            if (CaptureFormatChooser.Choose(formats) is not { } best)
            {
                Say("No picture", $"{device.Name} offers no mode PhoneDeck can show.");
                return;
            }
            (source, _format) = (CapturePipeline.Source(device.Node), formats[best]);
        }

        try
        {
            _pipeline = new CapturePipeline(source, _format, _settings().Range, hardware);
            _pipeline.Failed += reason =>
            {
                Console.Error.WriteLine($"viewer: {_format}: {reason}");
                // The GPU path is stricter than some devices: try the CPU once.
                if (hardware) Start(hardware: false);
                else
                {
                    Say("The picture stopped", reason);
                    RetrySoon();
                }
            };
            _pipeline.Stalled += () =>
            {
                var seen = _pipeline?.Frames.Shown > 0;
                Console.Error.WriteLine($"viewer: the picture froze, {Flow()}");
                if (seen) Start(hardware);
                else
                {
                    Say("No picture", "The capture device isn't sending anything.");
                    RetrySoon();
                }
            };
            ShowPicture(_pipeline);
            Console.WriteLine($"viewer: {(TestSource is null ? device?.Name : "test picture")}, {_format}");
        }
        catch (Exception ex) when (ex is GLib.GException or InvalidOperationException)
        {
            Console.Error.WriteLine($"viewer: {_format}: {ex.Message}");
            Say("The picture can't be shown", ex.Message);
            return;
        }
        if (_settings().Sound && device is not null) _ = StartSoundAsync(device);
    }

    /// <summary>Where frames got to lately, to tell a stopped device from a stuck screen.</summary>
    private string Flow()
    {
        if (_pipeline is null) return "no picture";
        var (device, sink, shown) = _pipeline.Frames;
        return $"frames in the last 5 to 10 s: {device - _before.Device} from the device, {sink - _before.Sink} at the sink, "
               + $"{shown - _before.Shown} in GTK, {_drawn - _before.Drawn} drawn";
    }

    /// <summary>A moving test picture in place of a device, set by --test-picture.</summary>
    public static (string Source, CaptureFormat Format)? TestSource { get; set; }

    private async Task StartSoundAsync(CaptureDevice device)
    {
        var audio = await CaptureAudio.TryStartAsync(device);
        if (_closed || _pipeline is null || _audio is not null) audio?.Dispose();
        else _audio = audio;
    }

    private void Say(string title, string text)
    {
        _message.Title = title;
        _message.Description = GLib.Functions.MarkupEscapeText(text, -1);
        _message.IconName = "video-display-symbolic";
        StopDirect();
        _stack.VisibleChildName = "message";
    }

    /// <summary>
    /// Shows a new picture. Straight-to-screen goes off first and only comes back once the picture
    /// is on screen: turned on while the message page showed, GTK kept that layer at full-screen
    /// size after leaving full screen, frozen (wireless, 2026-12-21).
    /// </summary>
    private void ShowPicture(CapturePipeline pipeline)
    {
        StopDirect();
        _picture.SetPaintable(pipeline.Paintable);
        _stack.VisibleChildName = "picture";
        pipeline.Play();
        DirectSoon();
    }

    private void RetrySoon()
    {
        if (_retry != 0) return;
        _retry = GLib.Functions.TimeoutAddSeconds(0, 2, () =>
        {
            _retry = 0;
            if (!_closed) Start(hardware: true);
            return false;
        });
    }

    /// <summary>Picks up changed settings: sound, levels or the device.</summary>
    public void Restart() => Start(hardware: true);

    private void StopVideo()
    {
        _audio?.Dispose();
        _audio = null;
        _picture.SetPaintable(null);
        _pipeline?.Dispose();
        _pipeline = null;
    }

    private void Stop()
    {
        if (_closed) return;
        _closed = true;
        Console.WriteLine($"viewer: closed, {Flow()}");
        StopDirect();
        if (_watch != 0) GLib.Functions.SourceRemove(_watch);
        _input.Cancel();
        _service.Changed -= ShowControl;
        if (_wireless is not null) _wireless.Changed -= WirelessChanged;
        if (_retry != 0) GLib.Functions.SourceRemove(_retry);
        if (_away != 0) GLib.Functions.SourceRemove(_away);
        if (_inhibit != 0) _app.Uninhibit(_inhibit);
        StopVideo();
        // Without its picture the phone is hard to use blind, so the keyboard comes back too.
        if (_service.Status.PhoneHasControl) _service.Call("GiveBack");
        Closed?.Invoke();
    }
}
