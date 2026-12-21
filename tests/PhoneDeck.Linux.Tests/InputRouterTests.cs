using PhoneDeck.Core;
using PhoneDeck.Linux.Input;
using Xunit;

namespace PhoneDeck.Linux.Tests;

public class InputRouterTests
{
    private const int Ctrl = 29, Alt = 56, Q = 16, A = 30, Shift = 42, Win = 125;

    private sealed class Fake : IInputDevices, IReportSink
    {
        public readonly HashSet<int> Held = [];
        public readonly List<string> Sent = [];
        public bool Grabbed;
        public bool PhoneReady { get; set; } = true;
        public bool AnythingHeld() => Held.Count > 0;
        public void Grab() { Grabbed = true; Sent.Add("grab"); }
        public void Ungrab() { Grabbed = false; Sent.Add("ungrab"); }
        public void Keyboard(KeyModifiers modifiers, byte[] usages) => Sent.Add($"k {(int)modifiers} {string.Join(',', usages)}".Trim());
        public void Mouse(MouseButtons buttons, int dx, int dy, int wheel) => Sent.Add($"m {(int)buttons} {dx},{dy},{wheel}");
    }

    private readonly Fake _fake = new();
    private readonly InputRouter _router;
    private readonly List<string> _notices = [];
    private double _now;

    public InputRouterTests()
    {
        _router = new InputRouter(_fake, _fake);
        _router.Apply(new Settings());
        _router.Notice += _notices.Add;
        _router.AddTouchpad("pad", 32, 32);
    }

    private void Key(int code, bool down, string id = "kbd", DeviceKind kind = DeviceKind.Keyboard)
    {
        if (down) _fake.Held.Add(code);
        else _fake.Held.Remove(code);
        _router.Handle(id, kind, Ev.Key, code, down ? 1 : 0, _now);
    }

    private void Press(params int[] codes)
    {
        foreach (var code in codes) Key(code, true);
        foreach (var code in codes.Reverse()) Key(code, false);
    }

    private void ToPhone()
    {
        Press(Ctrl, Alt, Q);
        Assert.Equal(Control.Phone, _router.Control);
        _fake.Sent.Clear();
    }

    [Fact]
    public void NothingIsSentWhileThePcHasControl()
    {
        Press(A);
        _router.Handle("mouse", DeviceKind.Mouse, Ev.Rel, Ev.RelX, 5, 0);
        Assert.Empty(_fake.Sent);
    }

    [Fact]
    public void HotkeyWaitsForEveryKeyToComeUp()
    {
        Key(Ctrl, true); Key(Alt, true); Key(Q, true);
        Assert.Equal(Control.Switching, _router.Control);
        Key(Q, false); Key(Alt, false);
        Assert.False(_fake.Grabbed);
        Key(Ctrl, false);
        Assert.Equal(Control.Phone, _router.Control);
        Assert.Equal(["grab"], _fake.Sent);
    }

    [Fact]
    public void HotkeyNeedsExactlyItsModifiers()
    {
        Press(Ctrl, Alt, Shift, Q);
        Assert.Equal(Control.Pc, _router.Control);
    }

    [Fact]
    public void ChangedHotkeyReplacesTheOldOne()
    {
        _router.Apply(new Settings { Hotkey = "Win+F9" });
        Press(Ctrl, Alt, Q);
        Assert.Equal(Control.Pc, _router.Control);
        Press(Win, 67);
        Assert.Equal(Control.Phone, _router.Control);
    }

    [Fact]
    public void NoPhoneMeansNoSwitchButANotice()
    {
        _fake.PhoneReady = false;
        Press(Ctrl, Alt, Q);
        Assert.Equal(Control.Pc, _router.Control);
        Assert.Single(_notices);
    }

    [Fact]
    public void PhoneLeavingDuringTheSwitchCancelsIt()
    {
        Key(Ctrl, true); Key(Alt, true); Key(Q, true);
        _fake.PhoneReady = false;
        Key(Q, false); Key(Alt, false); Key(Ctrl, false);
        Assert.Equal(Control.Pc, _router.Control);
        Assert.False(_fake.Grabbed);
    }

    [Fact]
    public void KeysReachThePhoneAndRepeatsDoNot()
    {
        ToPhone();
        Key(Shift, true); Key(A, true);
        _router.Handle("kbd", DeviceKind.Keyboard, Ev.Key, A, 2, 0);
        Key(A, false); Key(Shift, false);
        Assert.Equal(["k 2", "k 2 4", "k 2", "k 0"], _fake.Sent);
    }

    [Fact]
    public void HotkeyReturnsWithoutSendingItsKeyAndReleasesBeforeUngrabbing()
    {
        ToPhone();
        Press(Ctrl, Alt, Q);
        Assert.Equal(Control.Pc, _router.Control);
        Assert.Equal(["k 1", "k 5", "k 0", "ungrab"], _fake.Sent);
    }

    [Fact]
    public void CtrlAltTapReturns()
    {
        ToPhone();
        Press(Ctrl, Alt);
        Assert.Equal(Control.Pc, _router.Control);
        Assert.Equal("ungrab", _fake.Sent[^1]);
    }

    [Fact]
    public void CtrlAltWithAnotherKeyOrClickStays()
    {
        ToPhone();
        Press(Ctrl, Alt, A);
        Key(Ctrl, true); Key(Alt, true);
        Key(Ev.BtnLeft, true, "mouse", DeviceKind.Mouse); Key(Ev.BtnLeft, false, "mouse", DeviceKind.Mouse);
        Key(Alt, false); Key(Ctrl, false);
        Assert.Equal(Control.Phone, _router.Control);
    }

    [Fact]
    public void CtrlAltTapCanBeTurnedOff()
    {
        _router.Apply(new Settings { CtrlAltTapReturns = false });
        ToPhone();
        Press(Ctrl, Alt);
        Assert.Equal(Control.Phone, _router.Control);
    }

    [Fact]
    public void HeldKeysAndButtonsAreReleasedWhenControlComesBack()
    {
        ToPhone();
        Key(A, true);
        Key(Ev.BtnLeft, true, "mouse", DeviceKind.Mouse);
        _fake.Sent.Clear();
        _router.ToPc("test");
        Assert.Equal(["k 0", "m 0 0,0,0", "ungrab"], _fake.Sent);
    }

    [Fact]
    public void UnpluggedKeyboardLetsGoOfItsKeys()
    {
        ToPhone();
        Key(A, true);
        _fake.Sent.Clear();
        _router.Removed("kbd");
        Assert.Equal(["k 0"], _fake.Sent);
        Assert.Equal(Control.Phone, _router.Control);
    }

    [Fact]
    public void LostEventsLetGoOfHeldKeysAndButtons()
    {
        ToPhone();
        Key(A, true);
        Key(Ev.BtnLeft, true, "mouse", DeviceKind.Mouse);
        _fake.Sent.Clear();
        _router.Handle("kbd", DeviceKind.Keyboard, Ev.Syn, Ev.SynDropped, 0, 0);
        Assert.Equal(["k 0", "m 0 0,0,0"], _fake.Sent);
        Assert.Equal(Control.Phone, _router.Control);

        // A late release of a key already let go is nothing new; the next press works as usual.
        _fake.Sent.Clear();
        Key(A, false);
        Assert.Empty(_fake.Sent);
        Press(A);
        Assert.Equal(["k 0 4", "k 0"], _fake.Sent);
    }

    [Fact]
    public void AltGrIsRightAltAloneAndNeverTheHotkey()
    {
        const int altGr = 100;
        Press(altGr, Q);
        Assert.Equal(Control.Pc, _router.Control);
        ToPhone();
        Press(altGr, Q);
        Assert.Equal(["k 64", "k 64 20", "k 64", "k 0"], _fake.Sent);
        Assert.Equal(Control.Phone, _router.Control);
    }

    [Fact]
    public void MouseMotionButtonsAndWheel()
    {
        ToPhone();
        _router.Handle("mouse", DeviceKind.Mouse, Ev.Rel, Ev.RelX, 3, 0);
        Key(Ev.BtnRight, true, "mouse", DeviceKind.Mouse);
        _router.Handle("mouse", DeviceKind.Mouse, Ev.Rel, Ev.RelWheel, -1, 0);
        Key(Ev.BtnRight, false, "mouse", DeviceKind.Mouse);
        Assert.Equal(["m 0 3,0,0", "m 2 0,0,0", "m 2 0,0,-1", "m 0 0,0,0"], _fake.Sent);
    }

    // Touchpad: event order as the kernel sends it, BTN_TOUCH before the finger count.
    private void Pad(int type, int code, int value) => _router.Handle("pad", DeviceKind.Touchpad, type, code, value, _now);

    private void PadDown(int x, int y, int fingerCode = Ev.BtnToolFinger)
    {
        Pad(Ev.Key, Ev.BtnTouch, 1); Pad(Ev.Key, fingerCode, 1);
        PadAt(x, y);
    }

    private void PadAt(int x, int y)
    {
        Pad(Ev.Abs, Ev.AbsX, x); Pad(Ev.Abs, Ev.AbsY, y); Pad(Ev.Syn, Ev.SynReport, 0);
    }

    private void PadUp(int fingerCode = Ev.BtnToolFinger)
    {
        Pad(Ev.Key, Ev.BtnTouch, 0); Pad(Ev.Key, fingerCode, 0); Pad(Ev.Syn, Ev.SynReport, 0);
    }

    [Theory]
    [InlineData(10, 1)]
    [InlineData(30, 1)]
    [InlineData(115, 1.75)]
    [InlineData(200, 2.5)]
    [InlineData(900, 2.5)]
    public void QuickerSwipesGoFurther(double mmPerS, double gain) =>
        Assert.Equal(gain, TouchpadTranslator.Gain(mmPerS), 6);

    [Fact]
    public void ASlowSwipeFollowsTheFingerAndAQuickOneGoesFurther()
    {
        int Swipe(double msPerFrame)
        {
            var pad = new TouchpadTranslator(10, 10);
            pad.SetFingers(1);
            var total = 0;
            for (var frame = 0; frame <= 20; frame++)
            {
                pad.Position(frame * 10, 0); // 1 mm a frame
                total += pad.Frame(frame * msPerFrame).Dx;
            }
            return total;
        }
        Assert.Equal(140, Swipe(100));  // 10 mm/s: 20 mm at 7 counts a mm
        Assert.InRange(Swipe(5), 305, 350); // 200 mm/s: nearly 2.5 times as far, after a short ramp
    }

    [Fact]
    public void TouchpadMovesThePointerWithoutJumpingToTheFinger()
    {
        ToPhone();
        PadDown(1000, 1000);
        PadAt(1032, 1000); // 1 mm
        Assert.Equal(["m 0 7,0,0"], _fake.Sent);
    }

    [Theory]
    [InlineData(Ev.BtnToolFinger, 1)]
    [InlineData(Ev.BtnToolDoubleTap, 2)]
    public void TouchpadTaps(int fingerCode, int button)
    {
        ToPhone();
        PadDown(1000, 1000, fingerCode);
        _now += 80;
        PadUp(fingerCode);
        Assert.Equal([$"m {button} 0,0,0", "m 0 0,0,0"], _fake.Sent);
    }

    [Fact]
    public void ClickpadClickIsNotAlsoATap()
    {
        ToPhone();
        PadDown(1000, 1000);
        Pad(Ev.Key, Ev.BtnLeft, 1); Pad(Ev.Key, Ev.BtnLeft, 0);
        PadUp();
        Assert.Equal(["m 1 0,0,0", "m 0 0,0,0"], _fake.Sent);
    }

    [Fact]
    public void TwoFingersScrollNaturallyAndDoNotMove()
    {
        ToPhone();
        PadDown(1000, 1000, Ev.BtnToolDoubleTap);
        PadAt(1000, 1160); // 5 mm down
        Assert.Equal(["m 0 0,0,2"], _fake.Sent);
    }

    [Fact]
    public void SecondFingerLandingDoesNotJump()
    {
        ToPhone();
        PadDown(1000, 1000);
        Pad(Ev.Key, Ev.BtnToolFinger, 0); Pad(Ev.Key, Ev.BtnToolDoubleTap, 1);
        PadAt(500, 400);
        Assert.Empty(_fake.Sent);
    }
}
