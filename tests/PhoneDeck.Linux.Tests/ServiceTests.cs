using System.Runtime.InteropServices;
using PhoneDeck.Core;
using PhoneDeck.Linux.Bluetooth;
using PhoneDeck.Linux.Input;
using Xunit;

namespace PhoneDeck.Linux.Tests;

public class ReportPumpTests
{
    private readonly List<(ReportKind Kind, byte[] Report)> _sent = [];
    private void Send(ReportKind kind, byte[] report) { lock (_sent) _sent.Add((kind, report)); }

    [Fact]
    public async Task KeysAndClicksKeepTheirOrderAndAllArrive()
    {
        var pump = new ReportPump(Send, () => true) { IntervalMs = 1 };
        pump.Keyboard(KeyModifiers.None, [4]);
        pump.Keyboard(KeyModifiers.None, []);
        pump.Mouse(MouseButtons.Left, 0, 0, 0);
        pump.Mouse(MouseButtons.None, 0, 0, 0);
        await pump.DisposeAsync();
        Assert.Equal([ReportKind.Keyboard, ReportKind.Keyboard, ReportKind.Mouse, ReportKind.Mouse], _sent.Select(item => item.Kind));
        Assert.Equal([4, 0], _sent.Take(2).Select(item => (int)item.Report[2]));
        Assert.Equal([1, 0], _sent.Skip(2).Select(item => (int)item.Report[0]));
    }

    [Fact]
    public async Task MotionIsCoalescedButNeverLost()
    {
        var pump = new ReportPump(Send, () => true) { IntervalMs = 10 };
        for (var i = 0; i < 100; i++)
        {
            pump.Mouse(MouseButtons.None, 3, -1, 0);
            await Task.Delay(1);
        }
        await Task.Delay(150);
        await pump.DisposeAsync();
        Assert.Equal(300, _sent.Sum(item => BitConverter.ToInt16(item.Report, 1)));
        Assert.Equal(-100, _sent.Sum(item => BitConverter.ToInt16(item.Report, 3)));
        Assert.InRange(_sent.Count, 2, 60);
    }

    [Fact]
    public async Task HeldFingerIsResentAndLiftedOnStop()
    {
        var pump = new ReportPump(Send, () => true) { IntervalMs = 1 };
        pump.Touch([new(0, true, 100, 100)]);
        await Task.Delay(250);
        await pump.DisposeAsync();
        Assert.InRange(_sent.Count, 3, 8);
        Assert.Equal(0, _sent[^1].Report[0]);
    }

    [Fact]
    public async Task WaitingTouchMotionIsReplacedButLandingAndLiftingAreKept()
    {
        var pump = new ReportPump(Send, () => true) { IntervalMs = 40 };
        pump.Keyboard(KeyModifiers.None, []); // occupies the first interval
        await Task.Delay(10);
        pump.Touch([new(0, true, 1, 1)]);
        pump.Touch([new(0, true, 2, 2)]);
        pump.Touch([new(0, false, 2, 2)]);
        await Task.Delay(200);
        await pump.DisposeAsync();
        var touches = _sent.Where(item => item.Kind == ReportKind.Touch).Select(item => (item.Report[0], item.Report[2])).ToList();
        Assert.Equal([(3, 2), (0, 2)], touches);
    }

    [Theory]
    [InlineData("PhoneDeck test keyboard", false, true)]
    [InlineData("PhoneDeck test keyboard", true, false)]
    [InlineData("Microsoft Surface Keyboard", false, false)]
    public void TheRealServiceIgnoresTheTestsDevices(string name, bool testing, bool ignored) =>
        Assert.Equal(ignored, InputThread.IsTestDevice(name, testing));

    [Fact]
    public async Task AFailedSendDoesNotStopTheReleasesAfterIt()
    {
        var first = true;
        var pump = new ReportPump((kind, report) =>
        {
            if (first) { first = false; throw new InvalidOperationException("test"); }
            Send(kind, report);
        }, () => true) { IntervalMs = 1 };
        pump.Keyboard(KeyModifiers.None, [4]);
        pump.Keyboard(KeyModifiers.None, []);
        await pump.DisposeAsync();
        Assert.Equal(0, Assert.Single(_sent).Report[2]);
    }

    [Fact]
    public async Task ClearDropsEverythingWaiting()
    {
        var pump = new ReportPump(Send, () => true) { IntervalMs = 1000 };
        pump.Keyboard(KeyModifiers.None, [4]);
        await Task.Delay(50);
        pump.Keyboard(KeyModifiers.None, [5]);
        pump.Mouse(MouseButtons.None, 9, 9, 0);
        pump.Clear();
        await pump.DisposeAsync();
        Assert.Single(_sent);
    }
}

public class SmallPartsTests
{
    [Fact]
    public void InputEventMatchesTheKernelsLayout() => Assert.Equal(24, Marshal.SizeOf<InputEvent>());

    private static byte[] Bits(params int[] set)
    {
        var bits = new byte[96];
        foreach (var bit in set) bits[bit / 8] |= (byte)(1 << bit % 8);
        return bits;
    }

    [Fact]
    public void DevicesAreRecognised()
    {
        Assert.Equal(DeviceKind.Keyboard, EvdevDevice.KindOf(Bits(Ev.KeyA, Ev.KeySpace), Bits(), Bits(), Bits()));
        Assert.Equal(DeviceKind.Mouse, EvdevDevice.KindOf(Bits(Ev.BtnLeft), Bits(Ev.RelX), Bits(), Bits()));
        Assert.Equal(DeviceKind.Touchpad, EvdevDevice.KindOf(Bits(Ev.BtnToolFinger, Ev.BtnLeft), Bits(), Bits(Ev.AbsMtPositionX), Bits()));
        // A touchscreen, and a volume-key device.
        Assert.Null(EvdevDevice.KindOf(Bits(Ev.BtnTouch), Bits(), Bits(Ev.AbsMtPositionX), Bits(Ev.PropDirect)));
        Assert.Null(EvdevDevice.KindOf(Bits(115), Bits(), Bits(), Bits()));
    }

    [Theory]
    [InlineData(16, 'Q')]
    [InlineData(2, '1')]
    [InlineData(11, '0')]
    [InlineData(59, 0x70)]
    [InlineData(88, 0x7B)]
    [InlineData(29, ReturnKeyDetector.LeftControl)]
    public void VirtualKeys(int evdev, int expected) => Assert.Equal(expected, EvdevVirtualKeys.For(evdev));

    [Fact]
    public void OnlyThePhonesLeLinkCounts()
    {
        const string phone = "/dev_phone", mouse = "/dev_mouse";
        var tracker = new PhoneTracker();
        tracker.Set(phone, BluezNames.Device, "Alias", "Phone A");
        tracker.Set(phone, BluezNames.Device, "Paired", true);
        tracker.Set(phone, BluezNames.Device, "Connected", true);
        Assert.Single(tracker.Phones); // an older BlueZ without the LE details

        tracker.Set(phone, BluezNames.LeBearer, "Connected", false);
        Assert.Empty(tracker.Phones); // still connected, but for audio only

        tracker.Set(phone, BluezNames.LeBearer, "Connected", true);
        tracker.Set(phone, BluezNames.LeBearer, "Role", "central");
        tracker.Set(mouse, BluezNames.Device, "Paired", true);
        tracker.Set(mouse, BluezNames.LeBearer, "Connected", true);
        tracker.Set(mouse, BluezNames.LeBearer, "Role", "peripheral");
        Assert.Equal((phone, "Phone A"), Assert.Single(tracker.Phones));
    }

    [Fact]
    public void GattLayoutMatchesTheSpike()
    {
        // Phones cache this order at pairing, so it must not drift.
        var gatt = new HidGatt((_, _) => { });
        Assert.Equal(["2a4a", "2a4b", "2a4c", "2a4e", "2a4d", "2a4d", "2a4d", "2a4d", "2a4d", "2a4d", "2a19"],
            gatt.Characteristics.Select(chrc => chrc.Uuid[4..8]));
        Assert.Equal(["0101", "0102", "0201", "0301", "0403", "0501"],
            gatt.Characteristics.Where(chrc => chrc.ReportReference is not null).Select(chrc => Convert.ToHexString(chrc.ReportReference!)));
    }

    [Fact]
    public void SettingsSurviveARoundTripAndBadValues()
    {
        var path = Path.Combine(Path.GetTempPath(), $"phonedeck-{Guid.NewGuid():N}", "settings.json");
        try
        {
            Assert.Equal(new Settings(), Settings.Load(path));
            var changed = new Settings { Hotkey = "Ctrl+Alt+P", Route = ScreenRoute.KeyboardOnly, CaptureDevice = "USB Video" };
            changed.Save(path);
            Assert.Equal(changed, Settings.Load(path));

            File.WriteAllText(path, """{ "Hotkey": "nonsense", "ReportIntervalMs": -4 }""");
            Assert.Equal(new Settings { ReportIntervalMs = 5 }, Settings.Load(path));
            File.WriteAllText(path, "{ broken");
            Assert.Equal(new Settings(), Settings.Load(path));
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }
}
