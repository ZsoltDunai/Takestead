using Takestead.Core;
using Xunit;

namespace Takestead.Tests;

public sealed class AreaEditorTests
{
    private static AreaEditor With(int x, int y, int w, int h) => new(1920, 1080, new PixelArea(x, y, w, h));
    private static PixelArea? Do(AreaEditor e, int x1, int y1, int x2, int y2) { e.Press(x1, y1, 8); e.Drag((x1 + x2) / 2, y1); e.Drag(x2, y2); e.Release(); return e.Area; }

    [Fact]
    public void Dragging_on_empty_space_draws_an_area() =>
        Assert.Equal(new PixelArea(100, 200, 400, 300), Do(new AreaEditor(1920, 1080, null), 500, 500, 100, 200));

    [Fact]
    public void Dragging_inside_moves_it_and_stops_at_the_edge_of_the_screen()
    {
        Assert.Equal(new PixelArea(150, 130, 400, 300), Do(With(100, 100, 400, 300), 300, 250, 350, 280));
        Assert.Equal(new PixelArea(1520, 780, 400, 300), Do(With(100, 100, 400, 300), 300, 250, 1919, 1079));
    }

    [Theory]
    [InlineData(100, 250, 60, 900, 60, 100, 440, 300)]     // left edge: only the left side follows
    [InlineData(500, 400, 700, 500, 100, 100, 600, 400)]   // lower right corner
    [InlineData(100, 100, 700, 600, 500, 400, 200, 200)]   // pulled across the opposite corner
    public void Edges_and_corners_resize(int x1, int y1, int x2, int y2, int x, int y, int w, int h) =>
        Assert.Equal(new PixelArea(x, y, w, h), Do(With(100, 100, 400, 300), x1, y1, x2, y2));

    [Fact]
    public void A_click_beside_the_area_does_not_lose_it() =>
        Assert.Equal(new PixelArea(100, 100, 400, 300), Do(With(100, 100, 400, 300), 1000, 900, 1002, 901));

    [Fact]
    public void Arrow_keys_move_it_but_not_off_the_screen()
    {
        var editor = With(0, 100, 400, 300);
        editor.Nudge(-1, 1);
        Assert.Equal(new PixelArea(0, 101, 400, 300), editor.Area);
    }
}
