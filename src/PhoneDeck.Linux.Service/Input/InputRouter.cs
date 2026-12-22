using PhoneDeck.Core;

namespace PhoneDeck.Linux.Input;

public enum DeviceKind { Keyboard, Mouse, Touchpad }

/// <summary>Who has the keyboard and mouse. Switching waits for every key to come up first.</summary>
public enum Control { Pc, Switching, Phone }

/// <summary>What the router needs done to the real devices. Implemented over evdev, faked in tests.</summary>
public interface IInputDevices
{
    /// <summary>True while any key, button or finger is down on any device.</summary>
    bool AnythingHeld();
    void Grab();
    void Ungrab();
}

/// <summary>Where the phone's reports go: the report pump, or a list in tests.</summary>
public interface IReportSink
{
    /// <summary>Whether a phone is listening, so input has somewhere to go.</summary>
    bool PhoneReady { get; }
    void Keyboard(KeyModifiers modifiers, byte[] usages);
    void Mouse(MouseButtons buttons, int dx, int dy, int wheel);
}

/// <summary>
/// Decides what each evdev event means: nothing while the PC has control (apart from the hotkey),
/// reports for the phone while it has. Runs on the input thread only.
/// </summary>
public sealed class InputRouter(IInputDevices devices, IReportSink sink)
{
    private readonly HeldKeys _keys = new();
    private readonly ReturnKeyDetector _return = new();
    private readonly HashSet<int> _down = [];
    private readonly Dictionary<string, TouchpadTranslator> _pads = [];
    private readonly Dictionary<string, MouseButtons> _padClick = [];
    private Settings _settings = new();
    private Hotkey _hotkey = Hotkey.Default;
    private MouseButtons _buttons;

    public Control Control { get; private set; } = Control.Pc;

    /// <summary>Control changed; the text says why, for the log.</summary>
    public event Action<Control, string>? Changed;

    /// <summary>Something the user should hear about, such as no phone to switch to.</summary>
    public event Action<string>? Notice;

    public void Apply(Settings settings)
    {
        _settings = settings;
        _hotkey = Hotkey.Parse(settings.Hotkey);
        _return.CtrlAltTap = settings.CtrlAltTapReturns;
        _return.CopilotKey = settings.CopilotKeyReturns;
        foreach (var pad in _pads.Values) Tune(pad);
    }

    public void AddTouchpad(string id, int resolutionX, int resolutionY)
    {
        _pads[id] = new TouchpadTranslator(resolutionX, resolutionY);
        Tune(_pads[id]);
    }

    /// <summary>
    /// A device went away. Its releases will never arrive, so what it held is let go now; which
    /// device held what isn't tracked, and letting everything go is the safe side.
    /// </summary>
    public void Removed(string id)
    {
        _pads.Remove(id);
        _padClick.Remove(id);
        LetGo();
    }

    /// <summary>Forgets every held key and button, releasing on the phone whatever it saw pressed.</summary>
    private void LetGo()
    {
        _down.Clear();
        _return.Reset();
        ReleaseAll();
        TryGrab();
    }

    public void ToPhone()
    {
        if (Control != Control.Pc) return;
        if (!sink.PhoneReady)
        {
            Notice?.Invoke("No phone is connected. Tap Connect for this PC in the phone's Bluetooth settings.");
            return;
        }
        Control = Control.Switching;
        TryGrab();
    }

    public void ToPc(string why)
    {
        if (Control == Control.Pc) return;
        var had = Control == Control.Phone;
        Control = Control.Pc;
        if (!had) return;
        // Releases are queued before the devices go back, so nothing stays pressed on the phone.
        ReleaseAll();
        devices.Ungrab();
        Changed?.Invoke(Control, why);
    }

    public void Toggle(string why)
    {
        if (Control == Control.Pc) ToPhone();
        else ToPc(why);
    }

    public void Handle(string id, DeviceKind kind, int type, int code, int value, double nowMs)
    {
        // 2 is auto-repeat, which the phone does for itself.
        if (type == Ev.Key && value is not (0 or 1)) return;

        // The kernel's buffer overflowed and events were lost, releases perhaps among them. Letting
        // go keeps a key from staying down on the phone; one really still held must be pressed again.
        if (type == Ev.Syn && code == Ev.SynDropped)
        {
            LetGo();
            return;
        }

        switch (kind)
        {
            case DeviceKind.Keyboard when type == Ev.Key: Key(code, value == 1); break;
            case DeviceKind.Touchpad when _pads.TryGetValue(id, out var pad): Touchpad(id, pad, type, code, value, nowMs); break;
            case DeviceKind.Mouse: Mouse(type, code, value); break;
        }

        if (type == Ev.Key && value == 0) TryGrab();
    }

    private void Key(int code, bool pressed)
    {
        var key = EvdevVirtualKeys.For(code);
        if (pressed) _down.Add(key);
        else _down.Remove(key);

        if (pressed && _hotkey.Matches(key, HeldModifiers()))
        {
            // Not sent: the phone must never see the hotkey's own key.
            Toggle("hotkey");
            return;
        }

        if (Control != Control.Phone) return;

        var returns = _return.Feed(key, pressed);
        if (_keys.Change(code, pressed) is { } report) sink.Keyboard(report.Modifiers, report.Usages);
        if (returns) ToPc("return key");
    }

    private HotkeyModifiers HeldModifiers()
    {
        var held = HotkeyModifiers.None;
        if (_down.Contains(ReturnKeyDetector.LeftControl) || _down.Contains(ReturnKeyDetector.RightControl)) held |= HotkeyModifiers.Ctrl;
        if (_down.Contains(ReturnKeyDetector.LeftAlt) || _down.Contains(ReturnKeyDetector.RightAlt)) held |= HotkeyModifiers.Alt;
        if (_down.Contains(ReturnKeyDetector.LeftShift) || _down.Contains(ReturnKeyDetector.RightShift)) held |= HotkeyModifiers.Shift;
        if (_down.Contains(ReturnKeyDetector.LeftWin) || _down.Contains(ReturnKeyDetector.RightWin)) held |= HotkeyModifiers.Win;
        return held;
    }

    private void Mouse(int type, int code, int value)
    {
        if (Control != Control.Phone) return;
        if (type == Ev.Key)
        {
            var button = code switch
            {
                Ev.BtnLeft => MouseButtons.Left, Ev.BtnRight => MouseButtons.Right,
                Ev.BtnMiddle => MouseButtons.Middle, _ => MouseButtons.None
            };
            if (button != MouseButtons.None) Button(button, value == 1);
        }
        else if (type == Ev.Rel)
        {
            if (code == Ev.RelX) Move(value, 0, 0);
            else if (code == Ev.RelY) Move(0, value, 0);
            else if (code == Ev.RelWheel) Move(0, 0, value);
        }
    }

    private void Touchpad(string id, TouchpadTranslator pad, int type, int code, int value, double nowMs)
    {
        switch (type)
        {
            case Ev.Abs when code == Ev.AbsX: pad.Position(value, null); break;
            case Ev.Abs when code == Ev.AbsY: pad.Position(null, value); break;
            case Ev.Key when Fingers(code) is > 0 and var count:
                if (value == 1) pad.SetFingers(count);
                else if (pad.Fingers == count) pad.SetFingers(0);
                break;
            case Ev.Key when code == Ev.BtnTouch:
                if (value == 1) pad.TouchDown(nowMs);
                else if (pad.TouchUp(nowMs) is var tap && tap != MouseButtons.None && Control == Control.Phone)
                {
                    Button(tap, true);
                    Button(tap, false);
                }
                break;
            case Ev.Key when code == Ev.BtnLeft:
                pad.Clicked();
                if (Control != Control.Phone) break;
                if (value == 1)
                {
                    // Two fingers down on a clickpad is a right click, as in GNOME.
                    _padClick[id] = pad.Fingers >= 2 ? MouseButtons.Right : MouseButtons.Left;
                    Button(_padClick[id], true);
                }
                else if (_padClick.Remove(id, out var pressed)) Button(pressed, false);
                break;
            case Ev.Syn when code == Ev.SynReport:
                var (dx, dy, wheel) = pad.Frame(nowMs);
                if (Control == Control.Phone && (dx, dy, wheel) != (0, 0, 0)) Move(dx, dy, wheel);
                break;
        }
    }

    private static int Fingers(int code) => code switch
    {
        Ev.BtnToolFinger => 1, Ev.BtnToolDoubleTap => 2, Ev.BtnToolTripleTap => 3,
        Ev.BtnToolQuadTap => 4, Ev.BtnToolQuintTap => 5, _ => 0
    };

    private void Button(MouseButtons button, bool pressed)
    {
        _return.Spoil(); // Ctrl+Alt+click is not a Ctrl+Alt tap
        var next = pressed ? _buttons | button : _buttons & ~button;
        if (next == _buttons) return;
        _buttons = next;
        sink.Mouse(_buttons, 0, 0, 0);
    }

    private void Move(int dx, int dy, int wheel)
    {
        if (wheel != 0) _return.Spoil();
        sink.Mouse(_buttons, dx, dy, wheel);
    }

    private void TryGrab()
    {
        // Only once everything is up: GNOME must see the hotkey's releases, or it keeps Ctrl and
        // Alt pressed for as long as the phone has the keyboard.
        if (Control != Control.Switching || devices.AnythingHeld()) return;
        if (!sink.PhoneReady)
        {
            Control = Control.Pc;
            return;
        }
        _down.Clear();
        _return.Reset();
        _keys.Clear();
        _buttons = MouseButtons.None;
        Control = Control.Phone;
        devices.Grab();
        Changed?.Invoke(Control, "switched");
    }

    private void ReleaseAll()
    {
        if (_keys.Any) sink.Keyboard(KeyModifiers.None, []);
        _keys.Clear();
        _padClick.Clear();
        if (_buttons != MouseButtons.None) sink.Mouse(MouseButtons.None, 0, 0, 0);
        _buttons = MouseButtons.None;
    }

    private void Tune(TouchpadTranslator pad)
    {
        pad.CountsPerMm = _settings.TouchpadSpeed;
        pad.NaturalScroll = _settings.NaturalScroll;
        pad.TapToClick = _settings.TapToClick;
    }
}
