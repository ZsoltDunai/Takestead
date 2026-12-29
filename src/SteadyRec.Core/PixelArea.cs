namespace SteadyRec.Core;

/// <summary>A rectangle in real pixels.</summary>
public readonly record struct PixelArea(int X, int Y, int Width, int Height)
{
    public const int Smallest = 64;

    public int Right => X + Width;
    public int Bottom => Y + Height;

    /// <summary>
    /// A selection that lies on the screen and has a size video can store without scaling: whole blocks of 4 across
    /// and 2 down. That keeps text in the recording exactly as sharp as on the screen.
    /// </summary>
    public PixelArea FitTo(int screenWidth, int screenHeight)
    {
        int width = Math.Clamp(Width, Smallest, screenWidth) / 4 * 4, height = Math.Clamp(Height, Smallest, screenHeight) / 2 * 2;
        return new(Math.Clamp(X, 0, screenWidth - width), Math.Clamp(Y, 0, screenHeight - height), width, height);
    }

    /// <summary>The rectangle between two corners, in whichever direction the mouse was dragged.</summary>
    public static PixelArea Between(int x1, int y1, int x2, int y2) =>
        new(Math.Min(x1, x2), Math.Min(y1, y2), Math.Abs(x2 - x1), Math.Abs(y2 - y1));
}

/// <summary>An area together with the screen it was chosen on.</summary>
public sealed record ChosenArea(string Screen, int X, int Y, int Width, int Height);
