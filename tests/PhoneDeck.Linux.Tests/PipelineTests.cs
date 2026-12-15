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
