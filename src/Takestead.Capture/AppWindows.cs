using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Takestead.Capture;

public sealed record WindowInfo(nint Handle, string Title, string Program);

public static partial class AppWindows
{
    /// <summary>Windows a user would recognise, in the order they lie on the desktop. This program's own are left out.</summary>
    public static unsafe IReadOnlyList<WindowInfo> All()
    {
        var handles = new List<nint>();
        var state = GCHandle.Alloc(handles);
        try { EnumWindows(&OnWindow, GCHandle.ToIntPtr(state)); }
        finally { state.Free(); }

        var list = new List<WindowInfo>();
        foreach (nint window in handles)
        {
            if (!IsWindowVisible(window) || IsCloaked(window)) continue;
            long style = GetWindowLongPtrW(window, -20);
            const long toolWindow = 0x80, appWindow = 0x40000, noActivate = 0x08000000;
            if ((style & appWindow) == 0 && ((style & (toolWindow | noActivate)) != 0 || GetWindow(window, 4) != 0)) continue; // helpers and dialogs
            string title = TitleOf(window);
            if (title.Length == 0) continue;
            _ = GetWindowThreadProcessId(window, out uint id);
            if (id == Environment.ProcessId) continue;
            string program = "";
            try { using var process = Process.GetProcessById((int)id); program = NameOf(process); } catch (ArgumentException) { continue; }
            if (title is "Program Manager" && ClassOf(window) is "Progman") continue; // the desktop
            list.Add(new WindowInfo(window, title, program));
        }
        return list;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Names = new();

    private static string NameOf(Process process) => Names.GetOrAdd(process.ProcessName, name =>
    {
        try { return process.MainModule?.FileVersionInfo.FileDescription is { } d && !string.IsNullOrWhiteSpace(d) ? d.Trim() : name; }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { return name; } // runs as administrator
    });

    private static unsafe string ClassOf(nint window)
    {
        char* text = stackalloc char[64];
        return new string(text, 0, GetClassNameW(window, text, 64));
    }

    public static bool Exists(nint window) => IsWindow(window);
    public static bool IsMinimized(nint window) => IsIconic(window);
    /// <summary>Not minimized, but its program has hidden or closed it.</summary>
    public static bool IsHidden(nint window) => !IsWindowVisible(window);
    public static bool IsHung(nint window) => IsHungAppWindow(window);

    /// <summary>A minimized window has no picture. Shows it again without taking the keyboard.</summary>
    public static void Restore(nint window) { if (IsIconic(window)) ShowWindowAsync(window, 4); }

    /// <summary>Size in real pixels, without the invisible border that Windows puts around for easier dragging.</summary>
    public static (int Width, int Height) SizeOf(nint window) =>
        DwmGetWindowAttribute(window, 9, out Bounds b, Marshal.SizeOf<Bounds>()) == 0 ? (b.Right - b.Left, b.Bottom - b.Top) : (0, 0);

    private struct Bounds { public int Left, Top, Right, Bottom; }

    public static nint ScreenOf(nint window) => MonitorFromWindow(window, 2);

    private static unsafe string TitleOf(nint window)
    {
        char* text = stackalloc char[512];
        return new string(text, 0, GetWindowTextW(window, text, 512)).Trim();
    }

    // Windows keeps hidden store apps and windows on other virtual desktops as "cloaked".
    private static bool IsCloaked(nint window) => DwmGetWindowAttribute(window, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0;

    [UnmanagedCallersOnly]
    private static int OnWindow(nint window, nint state) { ((List<nint>)GCHandle.FromIntPtr(state).Target!).Add(window); return 1; }

    [LibraryImport("user32.dll")] private static unsafe partial int EnumWindows(delegate* unmanaged<nint, nint, int> callback, nint state);
    [LibraryImport("user32.dll")] private static unsafe partial int GetWindowTextW(nint window, char* text, int size);
    [LibraryImport("user32.dll")] private static unsafe partial int GetClassNameW(nint window, char* text, int size);
    [LibraryImport("user32.dll")] private static partial nint GetWindowLongPtrW(nint window, int index);
    [LibraryImport("user32.dll")] private static partial nint GetWindow(nint window, uint relation);
    [LibraryImport("user32.dll")] private static partial uint GetWindowThreadProcessId(nint window, out uint process);
    [LibraryImport("user32.dll")] private static partial nint MonitorFromWindow(nint window, uint fallback);
    [LibraryImport("dwmapi.dll")] private static partial int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);
    [LibraryImport("dwmapi.dll")] private static partial int DwmGetWindowAttribute(nint window, int attribute, out Bounds value, int size);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool IsWindow(nint window);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool IsIconic(nint window);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool IsWindowVisible(nint window);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool IsHungAppWindow(nint window);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool ShowWindowAsync(nint window, int command);
}
