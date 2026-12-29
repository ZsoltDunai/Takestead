using SteadyRec.Capture;
using SteadyRec.Core;
using Xunit;

namespace SteadyRec.Tests;

public sealed class PixelAreaTests
{
    [Theory]
    [InlineData(100, 100, 801, 603, 100, 100, 800, 602)]     // whole blocks
    [InlineData(1900, 1070, 200, 200, 1720, 880, 200, 200)]  // pushed back onto the screen
    [InlineData(-50, -20, 300, 300, 0, 0, 300, 300)]
    [InlineData(500, 500, 3, 3, 500, 500, 64, 64)]           // never too small to encode
    [InlineData(0, 0, 5000, 5000, 0, 0, 1920, 1080)]
    public void An_area_always_fits_the_screen(int x, int y, int w, int h, int fx, int fy, int fw, int fh) =>
        Assert.Equal(new PixelArea(fx, fy, fw, fh), new PixelArea(x, y, w, h).FitTo(1920, 1080));

    [Fact]
    public void Dragging_works_in_every_direction()
    {
        var expected = new PixelArea(10, 20, 90, 180);
        Assert.Equal(expected, PixelArea.Between(10, 20, 100, 200));
        Assert.Equal(expected, PixelArea.Between(100, 200, 10, 20));
        Assert.Equal(expected, PixelArea.Between(100, 20, 10, 200));
    }

    [Theory]
    [InlineData(1920, 1080, 1920, 1080)]
    [InlineData(803, 601, 800, 600)]
    [InlineData(5120, 1440, 4096, 1152)] // wider than the encoder accepts
    [InlineData(90, 40, 128, 128)]
    public void The_video_has_the_size_of_the_source_where_possible(int w, int h, int cw, int ch) =>
        Assert.Equal((cw, ch), CanvasFit.CanvasFor(w, h));

    [Fact]
    public void Leftover_pixels_are_cut_off_but_a_resized_window_is_scaled()
    {
        Assert.Equal(new PixelArea(0, 0, 800, 600), CanvasFit.WithoutLeftoverPixels(new(0, 0, 803, 601), 800, 600));
        Assert.Equal(new PixelArea(0, 0, 804, 600), CanvasFit.WithoutLeftoverPixels(new(0, 0, 804, 600), 800, 600));
        Assert.Equal(new PixelArea(0, 0, 799, 600), CanvasFit.WithoutLeftoverPixels(new(0, 0, 799, 600), 800, 600));
    }
}
