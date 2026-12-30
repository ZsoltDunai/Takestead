using System.Runtime.InteropServices;
using SteadyRec.Core;
using Vortice.Direct3D11;
using Vortice.MediaFoundation;

namespace SteadyRec.Capture;

/// <summary>
/// Writes H.264 video and AAC sound to an MP4 with the encoders built into Windows. While recording, the file consists of
/// short complete pieces, so a crash only costs the last moment; <see cref="Complete"/> makes it an ordinary MP4.
/// </summary>
public sealed class Mp4Writer : IDisposable
{
    private const int EmptyPool = unchecked((int)0xC00D4A3E); // MF_E_SAMPLEALLOCATOR_EMPTY
    private static readonly Guid BindFlagsKey = new("eacf97ad-065c-4408-bee3-fdcbfd128be2"); // MF_SA_D3D11_BINDFLAGS
    private static readonly Guid KeyframeSpacingKey = new("95f31b26-95a4-41aa-9303-246a7fc6eef1"); // CODECAPI_AVEncMPVGOPSize

    private readonly Lock _gate = new();
    private readonly IMFDXGIDeviceManager? _manager;
    private readonly IMFVideoSampleAllocatorEx? _pool;
    private readonly IMFSinkWriter _writer;
    private readonly int _video, _audio;
    private readonly long _frameDuration;
    private readonly string _path;
    private readonly int _lengthBytes;
    private bool _used, _closed;

    public string VideoEncoder { get; }

    public Mp4Writer(string path, GraphicsDevice graphics, int width, int height, int fps, int videoBitrate, bool hardware, bool withSound)
        : this(path, graphics, null, width, height, fps, videoBitrate, hardware, withSound) { }

    /// <summary>For pictures that are already compressed, all like the ones in <paramref name="like"/>: see <see cref="WriteCompressed"/>.</summary>
    public Mp4Writer(string path, Mp4File.Track like, int width, int height, int fps, int videoBitrate, bool withSound)
        : this(path, null, like.H264 ?? throw new InvalidDataException("Only H.264 can be copied."), width, height, fps, videoBitrate, false, withSound) { }

    private Mp4Writer(string path, GraphicsDevice? graphics, byte[]? description, int width, int height, int fps, int videoBitrate, bool hardware, bool withSound)
    {
        MediaFactory.MFStartup().CheckError();
        _path = path;
        _frameDuration = Qpc.TicksPerSecond / fps;
        if (graphics is not null)
        {
            _manager = MediaFactory.MFCreateDXGIDeviceManager();
            _manager.ResetDevice(graphics.Device).CheckError();
        }

        using (var options = MediaFactory.MFCreateAttributes(5))
        {
            options.Set(SinkWriterAttributeKeys.ReadwriteEnableHardwareTransforms, hardware ? 1u : 0u);
            if (_manager is not null) options.Set(SinkWriterAttributeKeys.D3DManager, _manager);
            // Copying is faster than the disk: then Windows makes the reading wait.
            options.Set(SinkWriterAttributeKeys.DisableThrottling, description is null ? 1u : 0u);
            options.Set(TranscodeAttributeKeys.TranscodeContainertype, TranscodeContainerTypeGuids.Fmpeg4);
            _writer = MediaFactory.MFCreateSinkWriterFromURL(path, null, options);
        }

        using var videoIn = VideoType(VideoFormatGuids.NV12, width, height, fps);
        using (var videoOut = VideoType(VideoFormatGuids.H264, width, height, fps))
        {
            videoOut.Set(MediaTypeAttributeKeys.AvgBitrate, (uint)videoBitrate);
            videoOut.Set(MediaTypeAttributeKeys.Mpeg2Profile, description is null ? 100u : description[1]); // 100: H.264 High
            if (description is not null)
            {
                _lengthBytes = (description[4] & 3) + 1;
                videoOut.SetBlob(MediaTypeAttributeKeys.MpegSequenceHeader, ParametersOf(description));
            }
            _video = _writer.AddStream(videoOut);
            if (description is not null) _writer.SetInputMediaType(_video, videoOut, null); // the same in and out: nothing is encoded
        }
        if (description is null) using (var encoder = MediaFactory.MFCreateAttributes(1))
        {
            encoder.Set(KeyframeSpacingKey, (uint)(fps * 2)); // seekable every 2 s
            _writer.SetInputMediaType(_video, videoIn, encoder);
        }

        if (withSound)
        {
            using (var audioOut = AudioType(AudioFormatGuids.Aac, AudioFormat.Bitrate / 8))
                _audio = _writer.AddStream(audioOut);
            using var audioIn = AudioType(AudioFormatGuids.Pcm, AudioFormat.SampleRate * AudioFormat.Channels * 2);
            audioIn.Set(MediaTypeAttributeKeys.AudioBlockAlignment, (uint)(AudioFormat.Channels * 2));
            _writer.SetInputMediaType(_audio, audioIn, null);
        }

        // Pictures return to this pool only when the encoder has finished with them, so none is overwritten early.
        if (_manager is not null)
        {
            _pool = new IMFVideoSampleAllocatorEx(MediaFactory.MFCreateVideoSampleAllocatorEx(typeof(IMFVideoSampleAllocatorEx).GUID));
            _pool.SetDirectXManager(_manager);
            using var poolOptions = MediaFactory.MFCreateAttributes(1);
            poolOptions.Set(BindFlagsKey, (uint)(BindFlags.RenderTarget | BindFlags.ShaderResource));
            _pool.InitializeSampleAllocatorEx(4, 30, poolOptions, videoIn);
        }

        _writer.BeginWriting();
        VideoEncoder = description is null ? FindEncoderName() : "copied";
    }

    /// <summary>
    /// Encodes one picture that <paramref name="draw"/> paints.
    /// Returns false when the encoder is too far behind and the picture was dropped.
    /// </summary>
    public bool WriteFrame(long time, Action<ID3D11Texture2D> draw)
    {
        IMFSample sample;
        try { sample = _pool!.AllocateSample(); }
        catch (SharpGen.Runtime.SharpGenException e) when (e.HResult == EmptyPool) { return false; }

        using (sample)
        {
            using (var buffer = sample.GetBufferByIndex(0))
            using (var dxgi = buffer.QueryInterface<IMFDXGIBuffer>())
            using (var texture = new ID3D11Texture2D(dxgi.GetResource(typeof(ID3D11Texture2D).GUID)))
            {
                draw(texture);
                buffer.CurrentLength = buffer.MaxLength;
            }
            sample.SampleTime = time;
            sample.SampleDuration = _frameDuration;
            lock (_gate) _writer.WriteSample(_video, sample);
            _used = true;
        }
        return true;
    }

    /// <summary>Adds one picture as it is stored in an MP4 file.</summary>
    public unsafe void WriteCompressed(long time, long duration, bool isKey, ReadOnlySpan<byte> picture)
    {
        // In a file every part of a picture begins with its length, for Windows with a fixed mark of three or four bytes.
        int parts = 0;
        for (int at = 0; at + _lengthBytes <= picture.Length; at += _lengthBytes + PartLength(picture[at..])) parts++;
        int bytes = picture.Length + parts * (4 - _lengthBytes);
        using var buffer = MediaFactory.MFCreateMemoryBuffer(bytes);
        buffer.Lock(out nint data, out _, out _);
        try
        {
            var to = new Span<byte>((void*)data, bytes);
            for (int at = 0; at + _lengthBytes <= picture.Length;)
            {
                int length = PartLength(picture[at..]);
                to[0] = to[1] = to[2] = 0;
                to[3] = 1;
                picture.Slice(at + _lengthBytes, length).CopyTo(to[4..]);
                to = to[(4 + length)..];
                at += _lengthBytes + length;
            }
        }
        finally { buffer.Unlock(); }
        buffer.CurrentLength = bytes;
        using var sample = MediaFactory.MFCreateSample();
        sample.AddBuffer(buffer);
        sample.SampleTime = time;
        sample.SampleDuration = duration;
        if (isKey) sample.Set(SampleAttributeKeys.CleanPoint, 1u);
        lock (_gate) _writer.WriteSample(_video, sample);
        _used = true;
    }

    private int PartLength(ReadOnlySpan<byte> at)
    {
        int length = 0;
        for (int i = 0; i < _lengthBytes; i++) length = length << 8 | at[i];
        return length >= 0 && length <= at.Length - _lengthBytes ? length : throw new InvalidDataException("A picture in this file is damaged.");
    }

    /// <summary>What a decoder must know before the first picture, in the form that Windows wants.</summary>
    private static byte[] ParametersOf(byte[] description)
    {
        var all = new List<byte>();
        int at = 5;
        for (int kind = 0; kind < 2; kind++) // sequences, then pictures
            for (int count = description[at++] & (kind == 0 ? 31 : 255); count > 0; count--)
            {
                int length = description[at] << 8 | description[at + 1];
                all.AddRange([0, 0, 0, 1, .. description.AsSpan(at + 2, length)]);
                at += 2 + length;
            }
        return [.. all];
    }

    public unsafe void WriteSound(long firstSample, ReadOnlySpan<short> samples)
    {
        int bytes = samples.Length * sizeof(short);
        using var buffer = MediaFactory.MFCreateMemoryBuffer(bytes);
        buffer.Lock(out nint data, out _, out _);
        samples.CopyTo(new Span<short>((void*)data, samples.Length));
        buffer.Unlock();
        buffer.CurrentLength = bytes;

        using var sample = MediaFactory.MFCreateSample();
        sample.AddBuffer(buffer);
        long end = firstSample + samples.Length / AudioFormat.Channels;
        sample.SampleTime = AudioFormat.TimeOf(firstSample);
        sample.SampleDuration = AudioFormat.TimeOf(end) - AudioFormat.TimeOf(firstSample);
        lock (_gate) _writer.WriteSample(_audio, sample);
    }

    /// <summary>Waits for the encoders and completes the file.</summary>
    public void Complete()
    {
        Exception? failure = null;
        lock (_gate)
        {
            // Everything up to a failure, such as a graphics driver that was restarted, is already in the file.
            try { _writer.Finalize(); }
            catch (SharpGen.Runtime.SharpGenException e) { failure = e; }
            Close();
        }
        if (Mp4Pieces.Finish(_path) is null && _used) throw new IOException("Nothing usable was written to the file.", failure);
    }

    private void Close() { if (!_closed) _writer.Dispose(); _closed = true; }

    private string FindEncoderName()
    {
        using var writer = _writer.QueryInterfaceOrNull<IMFSinkWriterEx>();
        if (writer is null) return "unknown";
        for (int i = 0; i < 8; i++)
        {
            try
            {
                writer.GetTransformForStream(_video, i, out Guid category, out IMFTransform transform);
                using (transform)
                {
                    if (category != new Guid("f79eac7d-e545-4387-bdee-d647d7bde42a")) continue; // MFT_CATEGORY_VIDEO_ENCODER
                    using var attributes = transform.Attributes;
                    bool hardware = attributes.TextOrNull(TransformAttributeKeys.MftEnumHardwareUrlAttribute) is not null;
                    string? name = attributes.TextOrNull(TransformAttributeKeys.MftFriendlyNameAttribute);
                    if (string.IsNullOrWhiteSpace(name)) name = attributes.TextOrNull(TransformAttributeKeys.MftEnumHardwareVendorIdAttribute) switch
                    {
                        "VEN_8086" => "Intel H.264",
                        "VEN_10DE" => "NVIDIA H.264",
                        "VEN_1002" => "AMD H.264",
                        _ => "H.264",
                    };
                    return $"{name}, {(hardware ? "on the graphics chip" : "in software")}";
                }
            }
            catch (SharpGen.Runtime.SharpGenException) { break; }
        }
        return "unknown";
    }

    private static IMFMediaType VideoType(Guid format, int width, int height, int fps)
    {
        var type = MediaFactory.MFCreateMediaType();
        type.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
        type.Set(MediaTypeAttributeKeys.Subtype, format);
        type.Set(MediaTypeAttributeKeys.FrameSize, Pair(width, height));
        type.Set(MediaTypeAttributeKeys.FrameRate, Pair(fps, 1));
        type.Set(MediaTypeAttributeKeys.PixelAspectRatio, Pair(1, 1));
        type.Set(MediaTypeAttributeKeys.InterlaceMode, 2u);      // progressive
        type.Set(MediaTypeAttributeKeys.VideoNominalRange, 2u);  // 16-235
        type.Set(MediaTypeAttributeKeys.YuvMatrix, 1u);          // BT.709
        type.Set(MediaTypeAttributeKeys.VideoPrimaries, 2u);     // BT.709
        type.Set(MediaTypeAttributeKeys.TransferFunction, 5u);   // BT.709
        return type;
    }

    private static IMFMediaType AudioType(Guid format, int bytesPerSecond)
    {
        var type = MediaFactory.MFCreateMediaType();
        type.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Audio);
        type.Set(MediaTypeAttributeKeys.Subtype, format);
        type.Set(MediaTypeAttributeKeys.AudioSamplesPerSecond, (uint)AudioFormat.SampleRate);
        type.Set(MediaTypeAttributeKeys.AudioNumChannels, (uint)AudioFormat.Channels);
        type.Set(MediaTypeAttributeKeys.AudioBitsPerSample, 16u);
        type.Set(MediaTypeAttributeKeys.AudioAvgBytesPerSecond, (uint)bytesPerSecond);
        return type;
    }

    private static ulong Pair(int high, int low) => (ulong)high << 32 | (uint)low;

    public void Dispose()
    {
        Close();
        _pool?.Dispose();
        _manager?.Dispose();
        MediaFactory.MFShutdown();
        if (!_used) File.Delete(_path); // cancelled before it began
    }
}

internal static class AttributeExtensions
{
    public static string? TextOrNull(this IMFAttributes attributes, Guid key)
    {
        try { return attributes.GetString(key); }
        catch (SharpGen.Runtime.SharpGenException) { return null; }
    }
}
