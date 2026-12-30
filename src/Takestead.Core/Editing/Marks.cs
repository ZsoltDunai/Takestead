using System.Text.Json.Serialization;

namespace Takestead.Core.Editing;

/// <summary>A rectangle in shares of a picture: 0 is the left or upper edge, 1 the right or lower one.</summary>
public readonly record struct Share(double X, double Y, double Width, double Height)
{
    public static readonly Share All = new(0, 0, 1, 1);
    [JsonIgnore] public double Right => X + Width;
    [JsonIgnore] public double Bottom => Y + Height;

    public static Share Between(Share a, Share b, double t) =>
        new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.Width + (b.Width - a.Width) * t, a.Height + (b.Height - a.Height) * t);

    /// <summary>Where something in this whole picture is when only <paramref name="view"/> of it is shown.</summary>
    public Share SeenThrough(Share view) => new((X - view.X) / view.Width, (Y - view.Y) / view.Height, Width / view.Width, Height / view.Height);

    public Share Inside(double smallest)
    {
        double w = Math.Clamp(Usable(Width, 1), smallest, 1), h = Math.Clamp(Usable(Height, 1), smallest, 1);
        return new(Math.Clamp(Usable(X, 0), 0, 1 - w), Math.Clamp(Usable(Y, 0), 0, 1 - h), w, h);
    }

    private static double Usable(double value, double otherwise) => double.IsFinite(value) ? value : otherwise;
}

/// <summary>
/// Something that is drawn on a recording for a while. It belongs to a place in the recording, not in the result, so it
/// stays where it belongs when something before it is cut out.
/// </summary>
[JsonDerivedType(typeof(Zoom), "zoom"), JsonDerivedType(typeof(Caption), "caption"), JsonDerivedType(typeof(Cover), "cover")]
public abstract record Mark(int Recording, long From, long To)
{
    /// <summary>With every value in the range that makes sense, for example after the file was edited by hand.</summary>
    public abstract Mark Checked();
}

/// <summary>Shows only a part of the picture, enlarged.</summary>
public sealed record Zoom(int Recording, long From, long To) : Mark(Recording, From, To)
{
    public const double SoftSeconds = 0.5, Strongest = 3;
    /// <summary>The middle of the part.</summary>
    public double X { get; init; } = 0.5;
    public double Y { get; init; } = 0.5;
    public double Factor { get; init; } = 1.6;

    [JsonIgnore] public Share Part => new Share(X - 0.5 / Factor, Y - 0.5 / Factor, 1 / Factor, 1 / Factor).Inside(1 / Strongest);

    public Zoom On(Share part) => this with { Factor = Math.Clamp(1 / part.Width, 1, Strongest), X = part.X + part.Width / 2, Y = part.Y + part.Height / 2 };

    public override Mark Checked()
    {
        double factor = double.IsFinite(Factor) ? Math.Clamp(Factor, 1.05, Strongest) : 1.6, half = 0.5 / factor;
        return this with { Factor = factor, X = Inside(X, half), Y = Inside(Y, half) };
    }

    private static double Inside(double value, double half) => double.IsFinite(value) ? Math.Clamp(value, half, 1 - half) : 0.5;
}

/// <summary>Text on a dark background, in the picture that is finally seen: a zoom does not move it.</summary>
public sealed record Caption(int Recording, long From, long To) : Mark(Recording, From, To)
{
    public const int Longest = 300;
    public string Text { get; init; } = "";
    /// <summary>The middle of the text.</summary>
    public double X { get; init; } = 0.5;
    public double Y { get; init; } = 0.88;
    /// <summary>Height of the letters as a share of the picture's height.</summary>
    public double Size { get; init; } = 0.045;

    public override Mark Checked() => this with
    {
        Text = Text is null ? "" : Text.Length > Longest ? Text[..Longest] : Text,
        X = double.IsFinite(X) ? Math.Clamp(X, 0, 1) : 0.5, Y = double.IsFinite(Y) ? Math.Clamp(Y, 0, 1) : 0.88,
        Size = double.IsFinite(Size) ? Math.Clamp(Size, 0.02, 0.15) : 0.045,
    };
}

/// <summary>A solid box over something private. Not a blur: that can sometimes be undone.</summary>
public sealed record Cover(int Recording, long From, long To) : Mark(Recording, From, To)
{
    public Share Area { get; init; } = new(0.35, 0.4, 0.3, 0.2);
    public override Mark Checked() => this with { Area = Area.Inside(0.01) };
}
