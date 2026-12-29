namespace SteadyRec.Core;

[Flags]
public enum Grip { None = 0, Left = 1, Top = 2, Right = 4, Bottom = 8, Inside = 16 }

/// <summary>What dragging does to a selection: draw a new one, move it, or pull at an edge or corner. All in pixels of one screen.</summary>
public sealed class AreaEditor(int screenWidth, int screenHeight, PixelArea? area)
{
    private const int AccidentalClick = 8;

    private Grip _grip;
    private int _pressX, _pressY;
    private PixelArea? _before;
    private bool _dragging;

    public PixelArea? Area { get; private set; } = area?.FitTo(screenWidth, screenHeight);

    /// <summary>What lies under the pointer. <paramref name="reach"/>: how near an edge counts as on it.</summary>
    public Grip At(int x, int y, int reach)
    {
        if (Area is not { } a || x < a.X - reach || x > a.Right + reach || y < a.Y - reach || y > a.Bottom + reach) return Grip.None;
        var grip = Grip.None;
        if (Math.Abs(x - a.X) <= reach) grip |= Grip.Left; else if (Math.Abs(x - a.Right) <= reach) grip |= Grip.Right;
        if (Math.Abs(y - a.Y) <= reach) grip |= Grip.Top; else if (Math.Abs(y - a.Bottom) <= reach) grip |= Grip.Bottom;
        return grip == Grip.None ? Grip.Inside : grip;
    }

    public void Press(int x, int y, int reach)
    {
        _grip = At(x, y, reach);
        (_pressX, _pressY, _before, _dragging) = (x, y, Area, true);
    }

    public void Drag(int x, int y)
    {
        if (!_dragging) return;
        x = Math.Clamp(x, 0, screenWidth);
        y = Math.Clamp(y, 0, screenHeight);
        if (_grip == Grip.None) Area = PixelArea.Between(_pressX, _pressY, x, y);
        else if (_before is { } b)
        {
            int dx = x - _pressX, dy = y - _pressY;
            Area = _grip == Grip.Inside
                ? (b with { X = b.X + dx, Y = b.Y + dy }).FitTo(screenWidth, screenHeight)
                : PixelArea.Between(
                    b.X + (_grip.HasFlag(Grip.Left) ? dx : 0), b.Y + (_grip.HasFlag(Grip.Top) ? dy : 0),
                    b.Right + (_grip.HasFlag(Grip.Right) ? dx : 0), b.Bottom + (_grip.HasFlag(Grip.Bottom) ? dy : 0));
        }
    }

    public void Release()
    {
        if (!_dragging) return;
        _dragging = false;
        bool accidental = _grip == Grip.None && Area is { } a && a.Width < AccidentalClick && a.Height < AccidentalClick;
        Area = accidental ? _before : Area?.FitTo(screenWidth, screenHeight);
    }

    public void Nudge(int dx, int dy)
    {
        if (Area is { } a && !_dragging) Area = (a with { X = a.X + dx, Y = a.Y + dy }).FitTo(screenWidth, screenHeight);
    }

    public void Clear() => Area = null;
}
