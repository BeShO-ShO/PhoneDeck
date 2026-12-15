extern alias app;

using app::PhoneDeck.Linux.App;
using Xunit;

namespace PhoneDeck.Linux.Tests;

public class PixelGridTests
{
    [Theory]
    [InlineData(1536, 941, 1.25)]   // the Surface Go 3 at 125 %, in a window
    [InlineData(1536, 1024, 1.25)]  // full screen
    [InlineData(1101, 703, 1.5)]
    [InlineData(800, 600, 1)]
    public void EdgesFallOnWholeScreenPixels(double width, double height, double scale)
    {
        var rect = PixelGrid.Letterbox(width, height, scale, 16.0 / 9);
        foreach (var edge in new[] { rect.Left, rect.Top, rect.Width, rect.Height })
        {
            Assert.Equal(Math.Round(edge * scale), edge * scale, 6);
            Assert.Equal(Math.Round(edge), edge, 6);
        }
        Assert.True(rect.Left + rect.Width <= width + 1e-9 && rect.Top + rect.Height <= height + 1e-9);
        Assert.InRange(rect.Width / rect.Height, 16.0 / 9 - 0.02, 16.0 / 9 + 0.02);
    }

    [Fact]
    public void FullScreenAt125PercentShowsEveryPixelOnce()
    {
        var rect = PixelGrid.Letterbox(1536, 1024, 1.25, 16.0 / 9);
        Assert.Equal((1920.0, 1080.0), (rect.Width * 1.25, rect.Height * 1.25));
    }
}
