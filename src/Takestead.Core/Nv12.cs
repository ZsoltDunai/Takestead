namespace Takestead.Core;

/// <summary>Small pictures for a preview from the colour layout that cameras use.</summary>
public static class Nv12
{
    /// <returns>Blue, green, red and an unused byte for each pixel.</returns>
    /// <param name="hd">The colours follow BT.709 instead of BT.601.</param>
    /// <param name="full">Brightness uses 0 to 255 instead of 16 to 235.</param>
    public static byte[] ToBgr(ReadOnlySpan<byte> picture, int width, int height, int newWidth, int newHeight, bool hd, bool full)
    {
        var (red, blue) = hd ? (1.5748, 1.8556) : (1.402, 1.772);
        var (greenFromBlue, greenFromRed) = hd ? (0.1873, 0.4681) : (0.3441, 0.7141);
        double bright = full ? 1 : 255 / 219.0, colour = full ? 1 : 255 / 224.0;
        int black = full ? 0 : 16;
        var result = new byte[newWidth * newHeight * 4];
        for (int y = 0; y < newHeight; y++)
        {
            int fromY = (int)((y + 0.5) * height / newHeight);
            for (int x = 0; x < newWidth; x++)
            {
                int fromX = (int)((x + 0.5) * width / newWidth);
                double light = (picture[fromY * width + fromX] - black) * bright;
                int pair = width * height + fromY / 2 * width + fromX / 2 * 2;
                double u = (picture[pair] - 128) * colour, v = (picture[pair + 1] - 128) * colour;
                int at = (y * newWidth + x) * 4;
                result[at] = Byte(light + blue * u);
                result[at + 1] = Byte(light - greenFromBlue * u - greenFromRed * v);
                result[at + 2] = Byte(light + red * v);
                result[at + 3] = 255;
            }
        }
        return result;
    }

    private static byte Byte(double value) => (byte)Math.Clamp(Math.Round(value), 0, 255);
}
