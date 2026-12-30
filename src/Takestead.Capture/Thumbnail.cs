using System.Runtime.InteropServices;
using Takestead.Core;

namespace Takestead.Capture;

/// <summary>BGRA pixels without padding between the rows.</summary>
public sealed record Picture(byte[] Pixels, int Width, int Height);

/// <summary>Still pictures for choosing what to record. Uses GDI, so no yellow border appears.</summary>
public static partial class Thumbnail
{
    /// <summary>Null while Windows does not allow it, for example when the PC is locked.</summary>
    public static Picture? OfScreen(ScreenInfo screen, PixelArea? area, int maxWidth, int maxHeight)
    {
        var a = area ?? new(0, 0, screen.Width, screen.Height);
        double scale = Math.Min(1, Math.Min(maxWidth / (double)a.Width, maxHeight / (double)a.Height));
        nint desktop = GetDC(0);
        try { return Shrink(desktop, screen.X + a.X, screen.Y + a.Y, a.Width, a.Height, Math.Max(1, (int)(a.Width * scale)), Math.Max(1, (int)(a.Height * scale))); }
        finally { _ = ReleaseDC(0, desktop); }
    }

    /// <summary>Works while other windows cover it. Null for minimized windows and programs that do not respond.</summary>
    public static Picture? OfWindow(nint window, int maxWidth, int maxHeight)
    {
        if (AppWindows.IsMinimized(window) || AppWindows.IsHung(window) || !GetWindowRect(window, out var r)) return null;
        int width = r.Right - r.Left, height = r.Bottom - r.Top;
        if (width <= 0 || height <= 0) return null;
        nint desktop = GetDC(0), memory = CreateCompatibleDC(desktop), bitmap = CreateCompatibleBitmap(desktop, width, height);
        nint previous = SelectObject(memory, bitmap);
        try
        {
            if (!PrintWindow(window, memory, 2)) return null; // 2: include content drawn by the graphics chip
            // Leave out the invisible border that Windows adds for resizing. Programs that do not know about scaling draw
            // themselves smaller; Windows only enlarges them on the way to the screen.
            if (DwmGetWindowAttribute(window, 9, out var seen, 16) != 0) seen = r;
            double drawn = GetDpiForWindow(window) / (double)Screens.DpiOf(AppWindows.ScreenOf(window));
            int x = (int)((seen.Left - r.Left) * drawn), y = (int)((seen.Top - r.Top) * drawn);
            (width, height) = (Math.Max(1, (int)((seen.Right - seen.Left) * drawn)), Math.Max(1, (int)((seen.Bottom - seen.Top) * drawn)));
            double scale = Math.Min(1, Math.Min(maxWidth / (double)width, maxHeight / (double)height));
            return Shrink(memory, x, y, width, height, Math.Max(1, (int)(width * scale)), Math.Max(1, (int)(height * scale)));
        }
        finally
        {
            SelectObject(memory, previous);
            DeleteObject(bitmap);
            DeleteDC(memory);
            _ = ReleaseDC(0, desktop);
        }
    }

    private static Picture? Shrink(nint from, int x, int y, int fromWidth, int fromHeight, int width, int height)
    {
        height = Math.Max(1, height);
        nint memory = CreateCompatibleDC(from), bitmap = CreateCompatibleBitmap(from, width, height);
        nint previous = SelectObject(memory, bitmap);
        try
        {
            SetStretchBltMode(memory, 4); // HALFTONE: averages pixels instead of dropping them
            if (!StretchBlt(memory, 0, 0, width, height, from, x, y, fromWidth, fromHeight, 0x00CC0020)) return null;
            SelectObject(memory, previous);
            var header = new BitmapInfoHeader { Size = 40, Width = width, Height = -height, Planes = 1, BitCount = 32 };
            var pixels = new byte[width * height * 4];
            return GetDIBits(memory, bitmap, 0, (uint)height, pixels, ref header, 0) == 0 ? null : new Picture(pixels, width, height);
        }
        finally
        {
            DeleteObject(bitmap);
            DeleteDC(memory);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public int Size, Width, Height;
        public short Planes, BitCount;
        public int Compression, SizeImage, XPerMeter, YPerMeter, ColoursUsed, ColoursImportant;
    }

    [LibraryImport("dwmapi.dll")] private static partial int DwmGetWindowAttribute(nint window, int attribute, out Rect value, int size);
    [LibraryImport("user32.dll")] private static partial uint GetDpiForWindow(nint window);
    [LibraryImport("user32.dll")] private static partial nint GetDC(nint window);
    [LibraryImport("user32.dll")] private static partial int ReleaseDC(nint window, nint dc);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetWindowRect(nint window, out Rect rect);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool PrintWindow(nint window, nint dc, uint flags);
    [LibraryImport("gdi32.dll")] private static partial nint CreateCompatibleDC(nint dc);
    [LibraryImport("gdi32.dll")] private static partial nint CreateCompatibleBitmap(nint dc, int width, int height);
    [LibraryImport("gdi32.dll")] private static partial nint SelectObject(nint dc, nint item);
    [LibraryImport("gdi32.dll")] private static partial int SetStretchBltMode(nint dc, int mode);
    [LibraryImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool StretchBlt(nint to, int x, int y, int width, int height, nint from, int fromX, int fromY, int fromWidth, int fromHeight, uint operation);
    [LibraryImport("gdi32.dll")]
    private static partial int GetDIBits(nint dc, nint bitmap, uint first, uint lines, [Out] byte[] pixels, ref BitmapInfoHeader info, uint usage);
    [LibraryImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DeleteObject(nint item);
    [LibraryImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DeleteDC(nint dc);
}
