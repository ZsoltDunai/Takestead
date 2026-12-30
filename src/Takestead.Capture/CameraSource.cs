using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.MediaFoundation;

namespace Takestead.Capture;

public sealed record CameraInfo(string Id, string Name);

/// <summary>Delivers pictures from one webcam. The camera is on only while this object exists.</summary>
public sealed class CameraSource : IDisposable
{
    private const int MaxWidth = 1920, MaxHeight = 1080;
    private static readonly Guid DeviceTimestampKey = new("8f3e35e7-2dcd-4887-8622-2a58baa652b0"); // MFSampleExtension_DeviceTimestamp

    public delegate void Look(CameraSource camera, ReadOnlySpan<byte> picture);

    private readonly Look? _look;
    private readonly GraphicsDevice _graphics;
    private readonly IMFMediaSource _source;
    private readonly IMFSourceReader _reader;
    private readonly Slot[] _slots = new Slot[6];
    private readonly Lock _gate = new();
    private readonly Thread _thread;
    private Slot? _current;
    private long _delaySum;
    private volatile bool _stop;

    public string Name { get; }
    public int Width { get; }
    public int Height { get; }
    public double Fps { get; }
    public ColorSpaceType Colour { get; }
    public long Pictures { get; private set; }
    /// <summary>Average time from the camera's timestamp until the picture could be used.</summary>
    public double AverageDelayMs => Pictures == 0 ? 0 : _delaySum / (double)Pictures / Qpc.TicksPerMs;
    public Exception? Failure { get; private set; }

    private sealed class Slot(ID3D11Texture2D texture)
    {
        public readonly ID3D11Texture2D Texture = texture;
        public long Time = long.MinValue;
    }

    /// <summary>All cameras. Does not switch any of them on.</summary>
    public static IReadOnlyList<CameraInfo> All()
    {
        MediaFactory.MFStartup().CheckError();
        try
        {
            using var cameras = MediaFactory.MFEnumVideoDeviceSources();
            return cameras.Select(c => new CameraInfo(
                c.TextOrNull(CaptureDeviceAttributeKeys.SourceTypeVidcapSymbolicLink) ?? "",
                c.TextOrNull(CaptureDeviceAttributeKeys.FriendlyName) ?? "Camera")).ToList();
        }
        finally { MediaFactory.MFShutdown(); }
    }

    /// <summary>Switches the camera on, which can take a second or two.</summary>
    /// <param name="look">Gets every picture as it arrives.</param>
    public unsafe CameraSource(GraphicsDevice graphics, CameraInfo info, Look? look = null)
    {
        _look = look;
        MediaFactory.MFStartup().CheckError();
        _graphics = graphics;
        Name = info.Name;
        using (var cameras = MediaFactory.MFEnumVideoDeviceSources())
        {
            var camera = cameras.FirstOrDefault(c => c.TextOrNull(CaptureDeviceAttributeKeys.SourceTypeVidcapSymbolicLink) == info.Id)
                ?? throw new InvalidOperationException($"The camera \"{info.Name}\" is no longer connected.");
            _source = camera.ActivateObject<IMFMediaSource>();
        }
        try
        {
            using (var options = MediaFactory.MFCreateAttributes(1))
            {
                options.Set(SourceReaderAttributeKeys.EnableAdvancedVideoProcessing, 1u); // unpacks MJPEG and YUY2 for us
                _reader = MediaFactory.MFCreateSourceReaderFromMediaSource(_source, options);
            }

            using (var native = BestMode())
            {
                _reader.SetCurrentMediaType(SourceReaderIndex.FirstVideoStream, native);
                using var wanted = MediaFactory.MFCreateMediaType();
                wanted.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
                wanted.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.NV12);
                wanted.Set(MediaTypeAttributeKeys.FrameSize, native.GetUInt64(MediaTypeAttributeKeys.FrameSize));
                wanted.Set(MediaTypeAttributeKeys.FrameRate, native.GetUInt64(MediaTypeAttributeKeys.FrameRate));
                _reader.SetCurrentMediaType(SourceReaderIndex.FirstVideoStream, wanted);
            }
            using (var actual = _reader.GetCurrentMediaType(SourceReaderIndex.FirstVideoStream))
            {
                (Width, Height, Fps) = Mode(actual);
                bool hd = actual.GetUInt32(MediaTypeAttributeKeys.YuvMatrix, out uint matrix).Success && matrix == 1;
                bool full = actual.GetUInt32(MediaTypeAttributeKeys.VideoNominalRange, out uint range).Success && range == 1;
                Colour = (hd, full) switch
                {
                    (true, true) => ColorSpaceType.YcbcrFullG22LeftP709,
                    (true, false) => ColorSpaceType.YcbcrStudioG22LeftP709,
                    (false, true) => ColorSpaceType.YcbcrFullG22LeftP601,
                    (false, false) => ColorSpaceType.YcbcrStudioG22LeftP601,
                };
            }

            for (int i = 0; i < _slots.Length; i++)
                _slots[i] = new Slot(graphics.CreateNv12Texture(Width, Height));
            _thread = new Thread(Run) { IsBackground = true, Name = $"Camera: {Name}", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
        }
        catch
        {
            _source.Shutdown(); // switches the camera off again
            throw;
        }
    }

    /// <summary>The largest picture up to Full HD that is still fluid; otherwise the most fluid one.</summary>
    private IMFMediaType BestMode()
    {
        IMFMediaType? best = null;
        (bool, long, double) bestScore = default;
        for (int i = 0; ; i++)
        {
            IMFMediaType type;
            try { type = _reader.GetNativeMediaType(SourceReaderIndex.FirstVideoStream, i); }
            catch (SharpGen.Runtime.SharpGenException) { break; } // past the last one
            var score = Score(type);
            if (best is null || score.CompareTo(bestScore) > 0) { best?.Dispose(); (best, bestScore) = (type, score); }
            else type.Dispose();
        }
        return best ?? throw new InvalidOperationException($"The camera \"{Name}\" offers no usable picture format.");
    }

    private static (bool, long, double) Score(IMFMediaType type)
    {
        var (width, height, fps) = Mode(type);
        if (width > MaxWidth || height > MaxHeight || width % 2 != 0 || height % 2 != 0) return (false, -1, 0);
        return fps >= 24 ? (true, (long)width * height, fps) : (false, (long)fps, width);
    }

    private static (int Width, int Height, double Fps) Mode(IMFMediaType type)
    {
        ulong size = type.GetUInt64(MediaTypeAttributeKeys.FrameSize);
        double fps = type.GetUInt64(MediaTypeAttributeKeys.FrameRate, out ulong rate).Success ? (rate >> 32) / (double)Math.Max(1, (uint)rate) : 0;
        return ((int)(size >> 32), (int)(uint)size, fps);
    }

    private void Run()
    {
        try
        {
            while (!_stop)
            {
                using var sample = _reader.ReadSample(SourceReaderIndex.FirstVideoStream, SourceReaderControlFlag.None, out _, out var flags, out _);
                if ((flags & (SourceReaderFlag.Error | SourceReaderFlag.EndOfStream)) != 0) throw new IOException($"The camera \"{Name}\" stopped.");
                if (sample is null || sample.NativePointer == 0) continue;

                long now = Qpc.Now;
                long time = sample.GetUInt64(DeviceTimestampKey, out ulong stamp).Success ? (long)stamp : now;
                if (Math.Abs(now - time) > Qpc.TicksPerSecond) time = now; // some drivers use another clock
                Store(sample, time);
                _delaySum += Qpc.Now - time;
                Pictures++;
            }
        }
        catch (Exception e) { if (!_stop) Failure = e; } // unplugged or taken by another program; the rest keeps recording
    }

    private unsafe void Store(IMFSample sample, long time)
    {
        using var buffer = sample.ConvertToContiguousBuffer();
        buffer.Lock(out nint data, out _, out int length);
        try
        {
            if (length < Width * Height * 3 / 2) return;
            _look?.Invoke(this, new ReadOnlySpan<byte>((void*)data, length));
            lock (_gate)
            {
                var slot = _slots.Where(s => s != _current).MinBy(s => s.Time)!;
                _graphics.UploadNv12(slot.Texture, data, Width);
                slot.Time = time;
            }
        }
        finally { buffer.Unlock(); }
    }

    /// <summary>
    /// Draws the newest picture taken at or before <paramref name="time"/>.
    /// Returns false when there is none, or when the camera has stopped.
    /// </summary>
    public bool Draw(long time, CanvasRenderer canvas, ID3D11Texture2D target)
    {
        if (Failure is not null) return false;
        lock (_gate)
        {
            _current = _slots.Where(s => s.Time != long.MinValue && s.Time <= time).MaxBy(s => s.Time) ?? _current;
            if (_current is null) return false;
            canvas.Draw(_current.Texture, new Core.PixelArea(0, 0, Width, Height), target);
            return true;
        }
    }

    public void WaitForFirstPicture(TimeSpan limit)
    {
        long giveUp = Qpc.Now + limit.Ticks;
        while (Pictures == 0)
        {
            if (Failure is not null) throw new IOException($"The camera \"{Name}\" could not be used. Another program may be using it.", Failure);
            if (Qpc.Now > giveUp) throw new TimeoutException($"The camera \"{Name}\" delivered no picture.");
            Thread.Sleep(10);
        }
    }

    public void Dispose()
    {
        _stop = true;
        _thread.Join(TimeSpan.FromSeconds(3)); // a picture arrives at least every fraction of a second
        try { _source.Shutdown(); } catch (SharpGen.Runtime.SharpGenException) { } // already gone when unplugged
        _reader.Dispose();
        _source.Dispose();
        foreach (var slot in _slots) slot.Texture.Dispose();
        MediaFactory.MFShutdown();
    }
}
