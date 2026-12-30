using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SteadyRec.Core.Editing;

namespace SteadyRec.Editing;

/// <summary>A caption as pixels, and where they go in the result.</summary>
public sealed record CaptionPicture(byte[] Pixels, int X, int Y, int Width, int Height)
{
    /// <summary>Where a caption is in the picture, for pulling at it.</summary>
    public static Share? PlaceOf(Caption caption, int width, int height) =>
        Arrange(caption, width, height) is { } a ? new(a.X / (double)width, a.Y / (double)height, a.Width / (double)width, a.Height / (double)height) : null;

    private static (FormattedText Text, double Size, double Above, int X, int Y, int Width, int Height)? Arrange(Caption caption, int width, int height)
    {
        if (string.IsNullOrWhiteSpace(caption.Text)) return null;
        double size = Math.Max(8, caption.Size * height), side = size * 0.6, above = size * 0.28;
        var text = new FormattedText(caption.Text.Trim(), CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
            size, Brushes.White, 1) { MaxTextWidth = Math.Max(size * 2, width * 0.9 - 2 * side), TextAlignment = TextAlignment.Center };
        double textWidth = Math.Ceiling(text.WidthIncludingTrailingWhitespace);
        // Whole pairs of pixels, because video keeps colours in pairs.
        int w = Math.Min(((int)Math.Ceiling(textWidth + 2 * side) + 1) & ~1, width & ~1), h = Math.Min(((int)Math.Ceiling(text.Height + 2 * above) + 1) & ~1, height & ~1);
        int x = Math.Clamp((int)(caption.X * width - w / 2.0), 0, width - w) & ~1, y = Math.Clamp((int)(caption.Y * height - h / 2.0), 0, height - h) & ~1;
        return (text, size, above, x, y, w, h);
    }

    /// <returns>Null when there is no text.</returns>
    public static CaptionPicture? Draw(Caption caption, int width, int height)
    {
        if (Arrange(caption, width, height) is not var (text, size, above, x, y, w, h)) return null;
        var visual = new DrawingVisual();
        using (var d = visual.RenderOpen())
        {
            d.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(200, 16, 16, 16)), null, new Rect(0, 0, w, h), size * 0.22, size * 0.22);
            d.DrawText(text, new Point((w - text.MaxTextWidth) / 2, above));
        }
        var bitmap = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var pixels = new byte[w * h * 4];
        bitmap.CopyPixels(pixels, w * 4, 0);
        return new(pixels, x, y, w, h);
    }
}
