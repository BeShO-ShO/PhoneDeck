using PhoneDeck.Core;

namespace PhoneDeck.Linux.App;

/// <summary>
/// Letterboxing on whole pixels, so the picture's edges stay sharp and a 1080p picture can be shown
/// pixel for pixel. Edges are whole numbers both in GTK's units and in screen pixels. At 125 % that
/// means steps of 4 units (5 pixels), which a centred picture rarely lands on by itself.
/// </summary>
internal static class PixelGrid
{
    /// <summary>The smallest number of units that is also a whole number of pixels.</summary>
    public static int Step(double scale)
    {
        for (var step = 1; step <= 16; step++)
            if (Math.Abs(step * scale - Math.Round(step * scale)) < 1e-6) return step;
        return 1;
    }

    /// <returns>The picture in the area's own (logical) units.</returns>
    public static VideoRect Letterbox(double width, double height, double scale, double aspect)
    {
        if (width <= 0 || height <= 0 || scale <= 0) return new VideoRect(0, 0, 0, 0);
        double step = Step(scale);
        double Down(double value) => Math.Floor(value / step + 1e-9) * step;
        var fit = VideoRect.Letterbox(0, 0, width, height, aspect);
        var w = Down(fit.Width);
        var h = Down(fit.Height);
        return new VideoRect(Down((width - w) / 2), Down((height - h) / 2), w, h);
    }
}
