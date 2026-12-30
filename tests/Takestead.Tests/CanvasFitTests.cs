using Takestead.Capture;
using Takestead.Core;
using Xunit;

namespace Takestead.Tests;

public class CanvasFitTests
{
    [Theory]
    [InlineData(1920, 1080, 1920, 1080, 0, 0, 1920, 1080)]    // same size
    [InlineData(2560, 1440, 1920, 1080, 0, 0, 1920, 1080)]    // same shape, larger screen
    [InlineData(1280, 1024, 1920, 1080, 284, 0, 1350, 1080)]  // squarer: bars left and right
    [InlineData(1080, 1920, 1920, 1080, 656, 0, 608, 1080)]   // a screen on its side
    [InlineData(3440, 1440, 1920, 1080, 0, 138, 1920, 804)]   // ultrawide: bars above and below
    public void Fits_in_proportion_and_centred(int sw, int sh, int cw, int ch, int x, int y, int w, int h) =>
        Assert.Equal((x, y, w, h), CanvasFit.Fit(sw, sh, cw, ch));

    [Fact]
    public void Never_stretches_and_never_leaves_the_canvas()
    {
        var random = new Random(1);
        for (int i = 0; i < 20_000; i++)
        {
            int sw = random.Next(200, 8000), sh = random.Next(200, 5000);
            var (x, y, w, h) = CanvasFit.Fit(sw, sh, 1920, 1080);
            Assert.True(x >= 0 && y >= 0 && x + w <= 1920 && y + h <= 1080);
            Assert.True(x % 2 == 0 && y % 2 == 0 && w % 2 == 0 && h % 2 == 0);
            Assert.True(w == 1920 || h == 1080);
            // Rounding to whole pixel pairs may move an edge by one pixel, never more.
            double scale = Math.Min(1920.0 / sw, 1080.0 / sh);
            Assert.True(Math.Abs(w - sw * scale) <= 1.001 && Math.Abs(h - sh * scale) <= 1.001);
        }
    }

    [Theory]
    [InlineData(CameraPlace.BottomRight, 1504, 832)]
    [InlineData(CameraPlace.BottomLeft, 32, 832)]
    [InlineData(CameraPlace.TopRight, 1504, 32)]
    [InlineData(CameraPlace.TopLeft, 32, 32)]
    public void Camera_goes_to_the_chosen_corner(CameraPlace place, int x, int y) =>
        Assert.Equal((x, y, 384, 216), CanvasFit.Corner(place, 0.2, 1280, 720, 1920, 1080));

    [Fact]
    public void Camera_always_stays_inside_the_video()
    {
        foreach (var place in new[] { CameraPlace.BottomRight, CameraPlace.BottomLeft, CameraPlace.TopRight, CameraPlace.TopLeft })
            foreach (var (cw, ch) in new[] { (1920, 1080), (1080, 1920), (3440, 1440), (640, 360) })
                foreach (var (sw, sh) in new[] { (1280, 720), (640, 480), (720, 1280) })
                    foreach (double share in new[] { 0.05, 0.2, 0.5, 1.0 })
                    {
                        var (x, y, w, h) = CanvasFit.Corner(place, share, sw, sh, cw, ch);
                        Assert.True(x >= 0 && y >= 0 && w > 0 && h > 0 && x + w <= cw && y + h <= ch, $"{place} {cw}x{ch} {sw}x{sh} {share}");
                        Assert.True(x % 16 == 0 && w % 16 == 0 && y % 2 == 0 && h % 2 == 0, $"not on whole blocks: {x},{y} {w}x{h}");
                    }
    }
}
