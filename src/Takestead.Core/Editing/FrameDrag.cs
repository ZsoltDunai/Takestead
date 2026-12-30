namespace Takestead.Core.Editing;

/// <summary>What pulling with the mouse does to a frame in the picture. Everything in shares of the picture.</summary>
public static class FrameDrag
{
    /// <param name="reachX">How near an edge counts as on it.</param>
    public static Grip At(Share f, double x, double y, double reachX, double reachY)
    {
        if (x < f.X - reachX || x > f.Right + reachX || y < f.Y - reachY || y > f.Bottom + reachY) return Grip.None;
        var grip = Grip.None;
        // In a very small frame the nearer edge counts.
        if (Math.Min(Math.Abs(x - f.X), Math.Abs(x - f.Right)) <= reachX) grip |= Math.Abs(x - f.X) < Math.Abs(x - f.Right) ? Grip.Left : Grip.Right;
        if (Math.Min(Math.Abs(y - f.Y), Math.Abs(y - f.Bottom)) <= reachY) grip |= Math.Abs(y - f.Y) < Math.Abs(y - f.Bottom) ? Grip.Top : Grip.Bottom;
        return grip == Grip.None ? Grip.Inside : grip;
    }

    /// <param name="before">The frame when the mouse was pressed, <paramref name="dx"/> and <paramref name="dy"/> how far it has moved since.</param>
    public static Share Free(Share before, Grip grip, double dx, double dy, double smallest)
    {
        if (grip == Grip.Inside) return Moved(before, dx, dy);
        double left = before.X, top = before.Y, right = before.Right, bottom = before.Bottom;
        if (grip.HasFlag(Grip.Left)) left = Math.Clamp(left + dx, 0, Math.Max(0, right - smallest));
        if (grip.HasFlag(Grip.Right)) right = Math.Clamp(right + dx, Math.Min(1, left + smallest), 1);
        if (grip.HasFlag(Grip.Top)) top = Math.Clamp(top + dy, 0, Math.Max(0, bottom - smallest));
        if (grip.HasFlag(Grip.Bottom)) bottom = Math.Clamp(bottom + dy, Math.Min(1, top + smallest), 1);
        return new(left, top, right - left, bottom - top);
    }

    /// <summary>Keeps the shape of the picture. The opposite side stays where it is.</summary>
    public static Share SameShape(Share before, Grip grip, double dx, double dy, double smallest)
    {
        if (grip == Grip.Inside) return Moved(before, dx, dy);
        double x = grip.HasFlag(Grip.Left) ? -dx : grip.HasFlag(Grip.Right) ? dx : double.NaN, y = grip.HasFlag(Grip.Top) ? -dy : grip.HasFlag(Grip.Bottom) ? dy : double.NaN;
        double growth = double.IsNaN(x) ? y : double.IsNaN(y) ? x : (x + y) / 2;
        if (double.IsNaN(growth)) return before;
        double size = Math.Clamp(before.Width + growth, smallest, 1);
        double left = grip.HasFlag(Grip.Left) ? before.Right - size : grip.HasFlag(Grip.Right) ? before.X : before.X + (before.Width - size) / 2;
        double top = grip.HasFlag(Grip.Top) ? before.Bottom - size : grip.HasFlag(Grip.Bottom) ? before.Y : before.Y + (before.Height - size) / 2;
        return new Share(left, top, size, size).Inside(smallest);
    }

    private static Share Moved(Share f, double dx, double dy) => f with { X = Math.Clamp(f.X + dx, 0, Math.Max(0, 1 - f.Width)), Y = Math.Clamp(f.Y + dy, 0, Math.Max(0, 1 - f.Height)) };
}
