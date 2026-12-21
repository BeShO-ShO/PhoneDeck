extern alias app;

using app::PhoneDeck.Linux.App.Video;
using PhoneDeck.Core;
using Xunit;

namespace PhoneDeck.Linux.Tests;

public class PipelineTests
{
    private static readonly CaptureFormat Raw = new(CapturePixels.Yuy2, 1920, 1080, 60, 1);
    private static readonly CaptureFormat Jpeg = new(CapturePixels.Mjpg, 1920, 1080, 60, 1);

    [Theory]
    [InlineData(PictureRange.Auto, "colorimetry=(string)2:3:5:1")]   // raw video is limited unless chosen
    [InlineData(PictureRange.Full, "colorimetry=(string)1:3:5:1")]
    public void RawVideoFollowsWindowsRule(PictureRange range, string expected) =>
        Assert.Contains(expected, CapturePipeline.Describe("src", Raw, range, gpu: true));

    [Fact]
    public void JpegIsFullRangeAndLabelledBeforeTheGpuDecodesIt()
    {
        var pipeline = CapturePipeline.Describe("src", Jpeg, PictureRange.Auto, gpu: true);
        Assert.Contains("image/jpeg,colorimetry=(string)1:3:5:1\" ! vajpegdec", pipeline);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheGpuPathEndsInSrgbFramesSoGtkConvertsNothing(bool jpeg)
    {
        var pipeline = CapturePipeline.Describe("src", jpeg ? Jpeg : Raw, PictureRange.Auto, gpu: true);
        Assert.Contains("vapostproc ! video/x-raw(memory:DMABuf)", pipeline);
        Assert.Contains("colorimetry=sRGB ! gtk4paintablesink", pipeline);
    }

    [Fact]
    public void WithoutTheGpuNothingNeedsVaapi() =>
        Assert.DoesNotContain("va", CapturePipeline.Describe("src", Jpeg, PictureRange.Auto, gpu: false).Replace("value", ""));
}

public class WirelessStreamTests
{
    [Theory]
    [InlineData("udp://127.0.0.1:41000", 41000)]
    [InlineData("udp://127.0.0.1:1", 1)]
    [InlineData("udp://127.0.0.1:65536", null)]
    [InlineData("udp://127.0.0.1:0", null)]
    [InlineData("udp://192.168.1.5:41000", null)]
    [InlineData("udp://127.0.0.1:41000 ! filesrc", null)]
    [InlineData("udp://127.0.0.1:-5", null)]
    [InlineData("unix:///tmp/x", null)]
    [InlineData("", null)]
    public void OnlyLoopbackUdpIsPlayed(string address, int? port) => Assert.Equal(port, CapturePipeline.StreamPort(address));

    [Theory]
    [InlineData("va", "vah264dec ! vapostproc")]
    [InlineData("openh264", "openh264dec ! videoconvert")]
    [InlineData("avdec", "avdec_h264 ! videoconvert")]
    public void StreamPipelineDecodesH264FromTheLoopback(string decoder, string expected)
    {
        var pipeline = CapturePipeline.DescribeStream(41000, decoder);
        Assert.StartsWith("udpsrc address=127.0.0.1 port=41000 ", pipeline);
        Assert.Contains("tsdemux", pipeline);
        Assert.Contains("alignment=au\" ! h264parse", pipeline); // or every picture is one late
        Assert.Contains(expected, pipeline);
        // Nothing waits before the decoder; after it, only the newest picture.
        Assert.True(pipeline.IndexOf(expected, StringComparison.Ordinal) < pipeline.IndexOf("queue name=newest", StringComparison.Ordinal));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(pipeline, "queue "));
        Assert.EndsWith("queue name=newest max-size-buffers=1 max-size-bytes=0 max-size-time=0 leaky=downstream ! gtk4paintablesink name=picture sync=false", pipeline);
    }

    [Fact]
    public void StreamSoundIsOptionalAndNeverHoldsUpThePicture()
    {
        Assert.DoesNotContain("audio", CapturePipeline.DescribeStream(41000, "va"));
        var pipeline = CapturePipeline.DescribeStream(41000, "va", "fdkaacdec");
        Assert.StartsWith(CapturePipeline.DescribeStream(41000, "va"), pipeline);
        var sound = pipeline[pipeline.IndexOf(" streams. ! audio/mpeg ! ", StringComparison.Ordinal)..];
        Assert.Contains("leaky=downstream ! aacparse ! fdkaacdec ! ", sound);
        Assert.Contains("async=false", sound);
    }
}

public class WirelessAddonTests
{
    private const string Castglass = "io.github.beshosho.Castglass.Receiver", Old = "io.github.beshosho.PhoneDeck.Wireless";

    [Theory]
    [InlineData(Castglass, Castglass)]
    [InlineData(Old, Old)]
    [InlineData(Castglass, Old, Castglass)]   // both: the new one
    [InlineData(null, "org.freedesktop.portal.Desktop", "io.github.beshosho.Castglass")] // its app alone isn't the add-on
    [InlineData(null)]
    public void FindsTheAddonByItsNewOrOldName(string? found, params string[] installed) => Assert.Equal(found, WirelessAddon.Find(installed));
}
