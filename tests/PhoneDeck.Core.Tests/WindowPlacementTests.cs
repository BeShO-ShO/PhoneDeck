using PhoneDeck.Core;
using Xunit;

namespace PhoneDeck.Core.Tests;

public class WindowPlacementTests
{
    [Fact]
    public void RoundTrips()
    {
        var placement = new WindowPlacement(-1200, 40, 1280, 720);
        Assert.Equal("-1200,40,1280,720", placement.ToString());
        Assert.Equal(placement, WindowPlacement.Parse(placement.ToString()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("10,20,1280")]
    [InlineData("10,20,1280,720,5")]
    [InlineData("a,20,1280,720")]
    [InlineData("10,20,100,720")]
    [InlineData("10,20,1280,100")]
    public void RejectsMissingBrokenOrTinyValues(string? text) => Assert.Null(WindowPlacement.Parse(text));

    [Fact]
    public void ToleratesSpaces() =>
        Assert.Equal(new WindowPlacement(1, 2, 800, 600), WindowPlacement.Parse(" 1, 2 ,800,600 "));

    [Fact]
    public void ChecksTheTitleBarMiddle()
    {
        var placement = new WindowPlacement(100, 50, 800, 600);
        (int X, int Y) asked = default;
        Assert.True(placement.TitleIsOnScreen((x, y) => { asked = (x, y); return true; }));
        Assert.Equal((500, 60), asked);

        // A monitor to the left that has since been unplugged.
        var gone = new WindowPlacement(-1500, 50, 800, 600);
        Assert.False(gone.TitleIsOnScreen((x, _) => x >= 0));
    }

    // An external 1080p screen at 100% above a Surface at 150%, with the main window as WPF centred it.
    private static readonly WindowPlacement External = new(-500, -1080, 1920, 1032);

    [Fact]
    public void A_window_opened_above_the_screen_is_centred_on_it() =>
        Assert.Equal(new WindowPlacement(192, -944, 536, 760),
            new WindowPlacement(40, -1134, 536, 760).BroughtInto(External));

    [Theory]
    [InlineData(192, -944)]
    [InlineData(-500, -1080)]
    [InlineData(-900, -900)] // partly off the left
    [InlineData(192, -400)] // partly off the bottom
    public void A_window_within_reach_is_left_alone(int left, int top) =>
        Assert.Null(new WindowPlacement(left, top, 536, 760).BroughtInto(External));

    [Theory]
    [InlineData(-1000, -900)]
    [InlineData(1400, -900)]
    [InlineData(192, -60)]
    public void A_window_out_of_reach_is_brought_back(int left, int top) =>
        Assert.Equal(new WindowPlacement(192, -944, 536, 760),
            new WindowPlacement(left, top, 536, 760).BroughtInto(External));

    [Fact]
    public void A_window_larger_than_the_screen_is_made_to_fit() =>
        Assert.Equal(new WindowPlacement(0, 0, 500, 700),
            new WindowPlacement(-18, -30, 536, 760).BroughtInto(new WindowPlacement(0, 0, 500, 700)));
}
