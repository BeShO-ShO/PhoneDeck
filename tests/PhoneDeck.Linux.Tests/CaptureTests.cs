extern alias app;

using app::PhoneDeck.Linux.App;
using app::PhoneDeck.Linux.App.Video;
using Xunit;

namespace PhoneDeck.Linux.Tests;

public class CaptureTests
{
    private const string Usb = "/sys/devices/pci0000:00/0000:00:14.0/usb1/1-3";

    private static string Source(string name, string path) =>
        $$$"""{"name":"{{{name}}}","properties":{"sysfs.path":"{{{path}}}"}}""";

    [Fact]
    public void TheUsbDeviceIsTheParentOfTheInterface() =>
        Assert.Equal(Usb, CaptureDevices.UsbDevice(Usb + "/1-3:1.0/video4linux/video4", path => path == Usb));

    [Fact]
    public void ABuiltInCameraHasNoUsbDevice() =>
        Assert.Null(CaptureDevices.UsbDevice("/sys/devices/pci0000:00/0000:00:14.3/video4linux/video0", _ => false));

    [Fact]
    public void SoundComesFromTheSameUsbDevice()
    {
        var json = "[" + Source("builtin", "/devices/pci0000:00/0000:00:1f.3/sound/card0") + ","
            + Source("capture", "/devices/pci0000:00/0000:00:14.0/usb1/1-3/1-3:1.2/sound/card1") + "]";
        Assert.Equal("capture", CaptureAudio.SourceFor(Usb, json));
    }

    [Fact]
    public void AnotherPortWithTheSamePrefixIsNotTheSameDevice() =>
        Assert.Null(CaptureAudio.SourceFor(Usb, "[" + Source("other", "/devices/pci0000:00/0000:00:14.0/usb1/1-30/1-30:1.2/sound/card1") + "]"));

    [Fact]
    public void TheMonitorOfAnOutputIsNotAnInput() =>
        Assert.Null(CaptureAudio.SourceFor(Usb, "[" + Source("capture.monitor", "/devices/pci0000:00/0000:00:14.0/usb1/1-3/1-3:1.2/sound/card1") + "]"));

    [Fact]
    public void HomeSaysWhichDeviceIsFound()
    {
        Assert.Contains("None found", MainWindow.DeviceText(null, []));
        Assert.Contains("USB Video", MainWindow.DeviceText(null, ["USB Video"]));
    }
}
