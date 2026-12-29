using System.Runtime.InteropServices;
using SteadyRec.Core;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using WinRT;

namespace SteadyRec.Capture;

/// <summary>
/// Delivers the picture that a screen, a part of it, or one window showed at a given clock time, using
/// Windows.Graphics.Capture. A window is followed wherever it goes: its picture simply changes size when it is
/// resized or moved to a screen with another scaling.
/// </summary>
public sealed class PictureSource : IDisposable
{
    // The picture being shown, one arriving, and those waiting for their moment. Pictures that would never be used are
    // given back at once, so this is enough for screens of any speed.
    private const int BufferCount = 7;
    // How long to keep the old picture while Windows prepares a complete one of the new size.
    private const long PartialPatience = 400 * Qpc.TicksPerMs;
    // A window coming back from the taskbar is empty until its program has painted it.
    private const long PaintingTime = 120 * Qpc.TicksPerMs;

    // After a window changed its size, its pictures are measured for this long.
    private const long ResizeTime = 500 * Qpc.TicksPerMs;

    private readonly GraphicsDevice _graphics;
    private readonly GraphicsCaptureItem _item;
    private readonly Direct3D11CaptureFramePool _pool;
    private readonly GraphicsCaptureSession _session;
    private readonly PixelArea? _area;
    private readonly nint _window;
    private readonly long _period;
    private readonly Lock _gate = new();
    private readonly Thread _collector;
    private readonly List<Shot> _waiting = [];
    private readonly List<(long Until, int Width, int Height)> _windowSizes = []; // the last one is the present size
    private ID3D11Texture2D? _row, _column;
    private Shot? _current;
    private SizeInt32 _size;
    private long? _start;
    private long _lastMinimized;
    private volatile bool _closed, _disposed;
    private Exception? _failure;

    private sealed record Shot(Direct3D11CaptureFrame Frame, ID3D11Texture2D Texture, long Time, int Width, int Height, bool Partial) : IDisposable
    {
        public void Dispose() { Texture.Dispose(); Frame.Dispose(); }
    }

    public long FramesReceived { get; private set; }
    public int SizeChanges { get; private set; }

    /// <summary>The window was closed or the screen unplugged: nothing more will come.</summary>
    public bool IsGone => _closed || _window != 0 && !AppWindows.Exists(_window);

    /// <param name="fps">Pictures per second that will be used, so that others need not be kept.</param>
    public PictureSource(GraphicsDevice graphics, CaptureTarget target, int fps, bool pointer = true)
    {
        _graphics = graphics;
        _period = Qpc.TicksPerSecond / fps;
        (_item, _area, _window) = target switch
        {
            ScreenTarget t => (CreateItem(t.Screen.Handle, window: false), (PixelArea?)null, (nint)0),
            AreaTarget t => (CreateItem(t.Screen.Handle, window: false), t.Area, 0),
            WindowTarget t => (CreateItem(t.Window.Handle, window: true), null, t.Window.Handle),
            _ => throw new ArgumentException("Unknown target."),
        };
        _item.Closed += (_, _) => _closed = true;
        _size = _item.Size;
        _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(graphics.WinRtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, BufferCount, _size);
        _session = _pool.CreateCaptureSession(_item);
        _session.IsCursorCaptureEnabled = pointer;
        _collector = new Thread(Collect) { IsBackground = true, Name = "Picture collector", Priority = ThreadPriority.AboveNormal };
    }

    public void Start()
    {
        _session.StartCapture();
        _collector.Start();
    }

    /// <summary>Clock time of the video's first picture; the others follow at the chosen rate.</summary>
    public void SetStart(long start) { lock (_gate) _start = start; }

    // Asks for pictures instead of using the FrameArrived event. Windows raises that event while holding a lock of its
    // own, which giving back a picture needs too: with our lock in between, both sides could wait for each other forever.
    private void Collect()
    {
        try
        {
            while (!_disposed)
            {
                NoteWindow();
                lock (_gate)
                    while (_pool.TryGetNextFrame() is { } frame)
                    {
                        // Again, because the picture can be newer than what was noted before.
                        // While minimized, Windows sometimes sends a tiny picture of the caption bar; when closing, an empty one.
                        if (!NoteWindow() && (_current ?? _waiting.LastOrDefault()) is not null) frame.Dispose();
                        else Add(frame);
                    }
                Qpc.SleepUntil(Qpc.Now + 6 * Qpc.TicksPerMs); // more than one picture only on screens faster than 160 Hz
            }
        }
        catch (Exception e) { _failure = e; }
    }

    private void Add(Direct3D11CaptureFrame frame)
    {
        FramesReceived++;
        var content = frame.ContentSize;
        if (content.Width <= 0 || content.Height <= 0) { frame.Dispose(); return; }
        long time = frame.SystemRelativeTime.Ticks;

        var texture = TextureOf(frame);
        var buffer = texture.Description;
        // Right after growing, the picture is cut off at the size of the old buffer.
        var (width, height, cutOff) = Filled(texture, Math.Min(content.Width, (int)buffer.Width), Math.Min(content.Height, (int)buffer.Height));
        bool partial = cutOff || content.Width > buffer.Width || content.Height > buffer.Height || time < _lastMinimized + PaintingTime;
        var shot = new Shot(frame, texture, time, width, height, partial);

        // Only the last picture before each moment of the video is ever used; before the video starts, only the newest.
        if (_waiting.Count > 0 && _waiting[^1] is var last && (_start is null || Moment(last.Time) == Moment(shot.Time)) && (last.Partial || !shot.Partial))
        {
            last.Dispose();
            _waiting[^1] = shot;
        }
        else _waiting.Add(shot);

        if (content.Equals(_size)) return;
        _size = content;
        SizeChanges++;
        _pool.Recreate(_graphics.WinRtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, BufferCount, _size);
    }

    /// <returns>False while the window is minimized or hidden.</returns>
    private bool NoteWindow()
    {
        if (_window == 0) return true;
        if (AppWindows.IsMinimized(_window) || AppWindows.IsHidden(_window)) { _lastMinimized = Qpc.Now; return false; }
        var (width, height) = AppWindows.SizeOf(_window);
        long now = Qpc.Now;
        if (_windowSizes.Count == 0 || _windowSizes[^1] is var last && (last.Width != width || last.Height != height)) _windowSizes.Add((0, width, height));
        else _windowSizes.RemoveAll(s => s.Until != 0 && s.Until < now);
        if (_windowSizes.Count > 1 && _windowSizes[^2].Until == 0) _windowSizes[^2] = _windowSizes[^2] with { Until = now + ResizeTime };
        return true;
    }

    /// <summary>
    /// When a window gets smaller, Windows first sends a picture that already holds the smaller window but still claims
    /// the old size; the rest of it is empty. This finds where the window really ends. When the window got larger in the
    /// other direction at the same time, that side is cut off at the old size.
    /// </summary>
    private (int Width, int Height, bool CutOff) Filled(ID3D11Texture2D texture, int width, int height)
    {
        if (_windowSizes.Count < 2) return (width, height, false); // not resized lately
        int smallestWidth = _windowSizes.Min(s => s.Width), smallestHeight = _windowSizes.Min(s => s.Height);
        if (smallestWidth < 8 || smallestHeight < 8) return (width, height, false);

        // One row and one column that are inside the window at each of its recent sizes.
        int right = LastFilled(ref _row, texture, new Box(0, Math.Min(smallestHeight, height) / 2, 0, width, Math.Min(smallestHeight, height) / 2 + 1, 1));
        int bottom = LastFilled(ref _column, texture, new Box(Math.Min(smallestWidth, width) / 2, 0, 0, Math.Min(smallestWidth, width) / 2 + 1, height, 1));
        // Anything smaller than the window ever was is a see-through part of the window itself.
        if (right < smallestWidth - 2) right = width;
        if (bottom < smallestHeight - 2) bottom = height;
        bool Is(int size, int filled, int claimed) => Math.Abs(Math.Min(size, claimed) - filled) <= 2;
        bool cutOff = (right, bottom) != (width, height)
            && _windowSizes.Any(s => Is(s.Width, right, width) && Is(s.Height, bottom, height) && (s.Width > width + 2 || s.Height > height + 2));
        Trace?.Invoke(Qpc.Now, $"claimed {width}x{height}, filled {right}x{bottom}{(cutOff ? " cut off" : "")}, ends in {_rowEnd:X8} {_columnEnd:X8}, window {_windowSizes[^1].Width}x{_windowSizes[^1].Height}");
        return (right, bottom, cutOff);
    }

    /// <summary>For the test program: what was measured after a window changed its size.</summary>
    internal static Action<long, string>? Trace;
    private uint _rowEnd, _columnEnd;

    private unsafe int LastFilled(ref ID3D11Texture2D? copy, ID3D11Texture2D texture, Box line)
    {
        bool row = line.Bottom - line.Top == 1;
        int length = row ? line.Right : line.Bottom;
        if (copy is null || (row ? copy.Description.Width : copy.Description.Height) < length)
        {
            copy?.Dispose();
            copy = _graphics.Device.CreateTexture2D(new Texture2DDescription
            {
                Width = row ? (uint)length : 1, Height = row ? 1 : (uint)length, MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Staging, CPUAccessFlags = CpuAccessFlags.Read,
            });
        }
        _graphics.Context.CopySubresourceRegion(copy, 0, 0, 0, 0, texture, 0, line);
        var data = _graphics.Context.Map(copy, 0, MapMode.Read);
        try
        {
            uint At(int i) => *(uint*)(data.DataPointer + (row ? i * 4 : i * (nint)data.RowPitch));
            if (row) _rowEnd = At(length - 1); else _columnEnd = At(length - 1);
            for (int i = length - 1; i >= 0; i--) if (At(i) != 0) return i + 1;
            return 0;
        }
        finally { _graphics.Context.Unmap(copy, 0); }
    }

    private long Moment(long time) => (long)Math.Floor((time - _start.GetValueOrDefault() - _period / 2) / (double)_period);

    /// <summary>
    /// Moves on to the newest picture composed at or before <paramref name="time"/>. Windows sends nothing while
    /// nothing changes, or while a window is minimized, so the current picture simply stays.
    /// </summary>
    public bool AdvanceTo(long time)
    {
        if (_failure is not null) throw new InvalidOperationException("Capturing the picture failed.", _failure);
        lock (_gate)
        {
            while (_waiting.Count > 0 && (_current is null || _waiting[0].Time <= time))
            {
                var next = _waiting[0];
                if (next.Partial && _current is not null)
                {
                    if (_waiting.Count == 1 && time - next.Time < PartialPatience) break;
                    if (_waiting.Count > 1) { _waiting.RemoveAt(0); next.Dispose(); continue; }
                }
                _waiting.RemoveAt(0);
                _current?.Dispose();
                _current = next;
            }
            return _current is not null;
        }
    }

    /// <summary>The part of <see cref="Texture"/> that holds the picture.</summary>
    public PixelArea Area
    {
        get
        {
            var shot = _current ?? throw new InvalidOperationException("No picture yet.");
            if (_area is not { } area) return new(0, 0, shot.Width, shot.Height);
            // The screen's resolution may have been lowered since the area was chosen.
            int x = Math.Clamp(area.X, 0, shot.Width - 2), y = Math.Clamp(area.Y, 0, shot.Height - 2);
            return new(x, y, Math.Min(area.Width, shot.Width - x), Math.Min(area.Height, shot.Height - y));
        }
    }

    /// <summary>The current picture. Valid until the next <see cref="AdvanceTo"/>.</summary>
    public ID3D11Texture2D Texture => (_current ?? throw new InvalidOperationException("No picture yet.")).Texture;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_collector.IsAlive) _collector.Join();
        _session.Dispose();
        _current?.Dispose();
        foreach (var shot in _waiting) shot.Dispose();
        _row?.Dispose();
        _column?.Dispose();
        _pool.Dispose();
    }

    private static GraphicsCaptureItem CreateItem(nint handle, bool window)
    {
        var interop = GraphicsCaptureItem.As<IGraphicsCaptureItemInterop>();
        var id = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");
        nint item = window ? interop.CreateForWindow(handle, id) : interop.CreateForMonitor(handle, id);
        try { return GraphicsCaptureItem.FromAbi(item); }
        finally { Marshal.Release(item); }
    }

    private static ID3D11Texture2D TextureOf(Direct3D11CaptureFrame frame)
    {
        // Do not dispose the surface: that closes it for the whole frame, not just for this reference.
        var access = frame.Surface.As<IDirect3DDxgiInterfaceAccess>();
        return new ID3D11Texture2D(access.GetInterface(typeof(ID3D11Texture2D).GUID));
    }

    [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        nint CreateForWindow(nint window, in Guid iid);
        nint CreateForMonitor(nint monitor, in Guid iid);
    }

    [ComImport, Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDirect3DDxgiInterfaceAccess
    {
        nint GetInterface(in Guid iid);
    }
}
