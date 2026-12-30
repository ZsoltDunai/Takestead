using SteadyRec.Capture;
using SteadyRec.Core;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using Vortice.MediaFoundation;

namespace SteadyRec.Editing;

/// <summary>Decodes any picture of one MP4 file on the graphics chip. Use it from one thread at a time.</summary>
public sealed class VideoReader : IDisposable
{
    private readonly GraphicsDevice _graphics;
    private readonly IMFDXGIDeviceManager _manager;
    private readonly IMFSourceReader _reader;
    private readonly long _correction;
    private readonly long[] _keys;
    private readonly int _decodedWidth, _decodedHeight;
    private IMFSample? _next;
    private long _nextTime = long.MinValue;

    public string Path { get; }
    public int Width { get; }
    public int Height { get; }
    /// <summary>What <see cref="Show"/> decoded last.</summary>
    public Decoded Picture { get; }
    /// <summary>Time of <see cref="Picture"/> in 100 ns, or -1 before the first.</summary>
    public long Time { get; private set; } = -1;
    public long Length { get; }

    public VideoReader(GraphicsDevice graphics, string path, Mp4File? index = null)
    {
        var track = (index ?? Mp4File.Open(path)).Video ?? throw new InvalidDataException("The file has no video.");
        MediaFactory.MFStartup().CheckError();
        (_graphics, Path, Length) = (graphics, path, track.Length);
        _keys = track.Keys.Select(track.TimeOf).Order().ToArray();
        _manager = MediaFactory.MFCreateDXGIDeviceManager();
        try
        {
            _manager.ResetDevice(graphics.Device).CheckError();
            using (var options = MediaFactory.MFCreateAttributes(1))
            {
                options.Set(SourceReaderAttributeKeys.D3DManager, _manager);
                _reader = MediaFactory.MFCreateSourceReaderFromURL(path, options);
            }
            _reader.SetStreamSelection(SourceReaderIndex.AllStreams, false);
            _reader.SetStreamSelection(SourceReaderIndex.FirstVideoStream, true);
            using (var wanted = MediaFactory.MFCreateMediaType())
            {
                wanted.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
                wanted.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.NV12);
                _reader.SetCurrentMediaType(SourceReaderIndex.FirstVideoStream, wanted);
            }
            (Width, Height) = SizeOf(track);
            using (var actual = _reader.GetCurrentMediaType(SourceReaderIndex.FirstVideoStream))
            {
                ulong size = actual.GetUInt64(MediaTypeAttributeKeys.FrameSize);
                (_decodedWidth, _decodedHeight) = ((int)(size >> 32), (int)(uint)size);
                // Videos smaller than HD that say nothing use the older layout.
                bool old = actual.GetUInt32(MediaTypeAttributeKeys.YuvMatrix, out uint matrix).Success && matrix != 0 ? matrix != 1 : Height < 720;
                bool full = actual.GetUInt32(MediaTypeAttributeKeys.VideoNominalRange, out uint range).Success && range == 1;
                Picture = new(graphics.CreateNv12Texture(Width, Height), Width, Height, old, full);
            }
            if (track.Correction != 0 || !track.InOrder)
            {
                // Windows misunderstands the correction in files of other programs. The first picture shows by how much.
                Read();
                if (_next is not null) _correction = Enumerable.Range(0, Math.Min(track.Count, 64)).Min(track.TimeOf) - _nextTime;
                _nextTime += _correction;
            }
        }
        catch
        {
            Drop();
            Picture?.Texture.Dispose();
            _reader?.Dispose();
            _manager.Dispose();
            MediaFactory.MFShutdown();
            throw;
        }
    }

    internal static (int Width, int Height) SizeOf(Mp4File.Track video)
    {
        int U16(int at) => video.Description[at] << 8 | video.Description[at + 1];
        return (U16(16 + 32), U16(16 + 34));
    }

    /// <summary>Whether <see cref="Show"/> gets there without jumping, which takes much longer.</summary>
    public bool IsNear(long time) => Time >= 0 && time >= Time && !KeyBetween(_nextTime, time);

    private bool KeyBetween(long after, long upTo)
    {
        int i = Array.BinarySearch(_keys, after + 1);
        return (i < 0 ? ~i : i) is var k && k < _keys.Length && _keys[k] <= upTo;
    }

    /// <summary>Makes <see cref="Picture"/> the one that is on screen at this time: the last one that is not later.</summary>
    public void Show(long time)
    {
        if (Time >= 0 && time >= Time && (_next is null || time < _nextTime)) return;
        if (!IsNear(time))
        {
            Drop();
            Time = -1;
            _reader.SetCurrentPosition(Math.Max(0, time - _correction));
            Read();
        }
        IMFSample? best = null;
        long bestTime = 0;
        while (_next is not null && (_nextTime <= time || best is null && Time < 0)) // before the first picture, that one is shown
        {
            best?.Dispose();
            (best, bestTime, _next) = (_next, _nextTime, null);
            Read();
            if (bestTime > time) break;
        }
        if (best is null) return;
        using (best) Copy(best);
        Time = Math.Max(0, bestTime);
    }

    private void Read()
    {
        while (true)
        {
            var sample = _reader.ReadSample(SourceReaderIndex.FirstVideoStream, SourceReaderControlFlag.None, out _, out var flags, out long time);
            if ((flags & (SourceReaderFlag.EndOfStream | SourceReaderFlag.Error)) != 0) { sample?.Dispose(); (_next, _nextTime) = (null, long.MaxValue); return; }
            if (sample is null || sample.NativePointer == 0) continue;
            (_next, _nextTime) = (sample, time + _correction);
            return;
        }
    }

    private unsafe void Copy(IMFSample sample)
    {
        using var buffer = sample.GetBufferByIndex(0);
        using var dxgi = buffer.QueryInterfaceOrNull<IMFDXGIBuffer>();
        if (dxgi is not null)
        {
            using var texture = new ID3D11Texture2D(dxgi.GetResource(typeof(ID3D11Texture2D).GUID));
            _graphics.Context.CopySubresourceRegion(Picture.Texture, 0, 0, 0, 0, texture, (uint)dxgi.SubresourceIndex, new Box(0, 0, 0, Width, Height, 1));
            return;
        }
        // Decoded by the processor, when the graphics chip cannot do this file.
        using var whole = sample.ConvertToContiguousBuffer();
        whole.Lock(out nint data, out _, out int length);
        try
        {
            if (length < _decodedWidth * _decodedHeight * 3 / 2) return;
            var plain = new byte[Width * Height * 3 / 2];
            var from = new ReadOnlySpan<byte>((void*)data, length);
            for (int y = 0; y < Height; y++) from.Slice(y * _decodedWidth, Width).CopyTo(plain.AsSpan(y * Width));
            for (int y = 0; y < Height / 2; y++) from.Slice((_decodedHeight + y) * _decodedWidth, Width).CopyTo(plain.AsSpan((Height + y) * Width));
            fixed (byte* p = plain) _graphics.UploadNv12(Picture.Texture, (nint)p, Width);
        }
        finally { whole.Unlock(); }
    }

    private void Drop() { _next?.Dispose(); (_next, _nextTime) = (null, long.MinValue); }

    public void Dispose()
    {
        Drop();
        Picture.Texture.Dispose();
        _reader.Dispose();
        _manager.Dispose();
        MediaFactory.MFShutdown();
    }
}
