using System.Runtime.InteropServices;

namespace SteadyRec.Capture;

public sealed record ScreenInfo(nint Handle, string DeviceName, int X, int Y, int Width, int Height, int ScalePercent, bool IsPrimary)
{
    public override string ToString() =>
        $"{DeviceName.Replace(@"\\.\", "")}  {Width}x{Height} at ({X},{Y})  {ScalePercent}%{(IsPrimary ? "  primary" : "")}";
}

public static partial class Screens
{
    /// <summary>All screens in physical pixels. The process must be per-monitor DPI aware.</summary>
    public static unsafe IReadOnlyList<ScreenInfo> All()
    {
        var list = new List<ScreenInfo>();
        var handle = GCHandle.Alloc(list);
        try { EnumDisplayMonitors(0, 0, &OnMonitor, GCHandle.ToIntPtr(handle)); }
        finally { handle.Free(); }
        return list.OrderByDescending(s => s.IsPrimary).ThenBy(s => s.X).ThenBy(s => s.Y).ToList();
    }

    internal static uint DpiOf(nint monitor) => GetDpiForMonitor(monitor, 0, out uint dpi, out _) == 0 ? dpi : 96;

    [UnmanagedCallersOnly]
    private static unsafe int OnMonitor(nint monitor, nint dc, Rect* rect, nint state)
    {
        var list = (List<ScreenInfo>)GCHandle.FromIntPtr(state).Target!;
        var info = new MonitorInfoEx { Size = sizeof(MonitorInfoEx) };
        if (GetMonitorInfoW(monitor, &info) == 0) return 1;
        GetDpiForMonitor(monitor, 0, out uint dpi, out _);
        var m = info.Monitor;
        list.Add(new ScreenInfo(monitor, new string(info.Device), m.Left, m.Top, m.Right - m.Left, m.Bottom - m.Top,
            (int)Math.Round(dpi * 100 / 96.0), (info.Flags & 1) != 0));
        return 1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct MonitorInfoEx
    {
        public int Size;
        public Rect Monitor, Work;
        public uint Flags;
        public fixed char Device[32];
    }

    [LibraryImport("user32.dll")]
    private static unsafe partial int EnumDisplayMonitors(nint dc, nint clip, delegate* unmanaged<nint, nint, Rect*, nint, int> callback, nint state);
    [LibraryImport("user32.dll")]
    private static unsafe partial int GetMonitorInfoW(nint monitor, MonitorInfoEx* info);
    [LibraryImport("shcore.dll")]
    private static partial int GetDpiForMonitor(nint monitor, int type, out uint x, out uint y);
}
