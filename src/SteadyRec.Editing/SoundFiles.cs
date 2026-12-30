using System.Buffers.Binary;
using System.Runtime.InteropServices;
using SteadyRec.Capture;
using SteadyRec.Core;
using Vortice.MediaFoundation;

namespace SteadyRec.Editing;

/// <summary>The sound of one file at 48,000 samples a second, two channels, from any place.</summary>
public interface ISoundFile : IDisposable
{
    /// <summary>In samples, on the timeline of the recording.</summary>
    long Length { get; }
    /// <summary>Fills everything; where the file has nothing there is silence.</summary>
    void Read(long from, Span<float> stereo);
}

public static class SoundFile
{
    /// <returns>Null when the file has no sound.</returns>
    public static ISoundFile? Open(string path) => path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) ? new WavFile(path)
        : Mp4File.Open(path).Sound is { Count: > 0 } track ? new AacFile(path, track) : null;
}

/// <summary>The WAV files that SteadyRec writes next to a recording.</summary>
internal sealed class WavFile : ISoundFile
{
    private readonly FileStream _file;
    private readonly long _start;

    public long Length { get; }

    public WavFile(string path)
    {
        _file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16);
        try
        {
            Span<byte> head = stackalloc byte[24];
            _file.ReadExactly(head[..12]);
            if (!head.StartsWith("RIFF"u8)) throw new InvalidDataException("This is not a WAV file.");
            bool usual = false;
            while (true)
            {
                _file.ReadExactly(head[..8]);
                uint size = BinaryPrimitives.ReadUInt32LittleEndian(head[4..]);
                if (head.StartsWith("data"u8))
                {
                    if (!usual) throw new InvalidDataException("This WAV file was not written by SteadyRec.");
                    _start = _file.Position;
                    // After a crash the size can be too small.
                    Length = (_file.Length - _start) / 4;
                    return;
                }
                long next = _file.Position + size + size % 2;
                if (head.StartsWith("fmt "u8))
                {
                    _file.ReadExactly(head[..16]);
                    usual = BinaryPrimitives.ReadUInt16LittleEndian(head[2..]) == AudioFormat.Channels && BinaryPrimitives.ReadUInt32LittleEndian(head[4..]) == AudioFormat.SampleRate && BinaryPrimitives.ReadUInt16LittleEndian(head[14..]) == 16;
                }
                _file.Position = next;
            }
        }
        catch (Exception e) { _file.Dispose(); throw e is EndOfStreamException ? new InvalidDataException("The WAV file is damaged.", e) : e; }
    }

    public void Read(long from, Span<float> stereo)
    {
        stereo.Clear();
        long count = stereo.Length / 2, first = Math.Clamp(from, 0, Length), last = Math.Clamp(from + count, first, Length);
        if (first == last) return;
        var pcm = new short[(last - first) * 2];
        _file.Position = _start + first * 4;
        _file.ReadAtLeast(MemoryMarshal.AsBytes(pcm.AsSpan()), pcm.Length * 2, throwOnEndOfStream: false);
        var to = stereo[(int)((first - from) * 2)..];
        for (int i = 0; i < pcm.Length; i++) to[i] = pcm[i] / 32768f;
    }

    public void Dispose() => _file.Dispose();
}

/// <summary>
/// The sound inside an MP4. The packets are read and placed by our own index: Windows' reader ignores the correction that
/// other programs store in their files, and drops the first moment after a jump.
/// </summary>
internal sealed class AacFile : ISoundFile
{
    private const int NeedMore = unchecked((int)0xC00D6D72), OtherFormat = unchecked((int)0xC00D6D61); // MF_E_TRANSFORM_...
    private const int WarmUp = 3; // packets; each one builds on the one before

    private readonly FileStream _file;
    private readonly Mp4File.Track _track;
    private readonly IMFTransform _decoder;
    private readonly IMFMediaType _format;
    private readonly int _channels, _packet;
    private readonly double _rate;
    private readonly long _correction;
    private float[] _decoded = [];
    private long _first; // place of the first decoded sample
    private int _count, _next;

    public long Length { get; }

    public AacFile(string path, Mp4File.Track track)
    {
        MediaFactory.MFStartup().CheckError();
        _track = track;
        _file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16);
        try
        {
            // Windows' reader knows how to describe the sound to the decoder.
            using (var reader = MediaFactory.MFCreateSourceReaderFromURL(path, null)) _format = reader.GetNativeMediaType(SourceReaderIndex.FirstAudioStream, 0);
            _decoder = new IMFTransform(Create(new("32d186a7-218f-4c75-8876-dd77273a8999"))); // the AAC decoder that is part of Windows
            _decoder.SetInputType(0, _format, 0);
            using (var output = ChooseOutput())
            {
                _channels = (int)output.GetUInt32(MediaTypeAttributeKeys.AudioNumChannels);
                _rate = output.GetUInt32(MediaTypeAttributeKeys.AudioSamplesPerSecond);
            }
            _packet = (int)Math.Round((track.Count > 1 ? track.Decoded[1] - track.Decoded[0] : track.Duration) * _rate / track.Scale);
            if (_packet <= 0) throw new InvalidDataException("The sound of this file cannot be used.");
            _correction = (long)Math.Round(track.Correction * _rate / Qpc.TicksPerSecond);
            Length = (long)Math.Round(track.Length * (double)AudioFormat.SampleRate / Qpc.TicksPerSecond);
        }
        catch { _decoder?.Dispose(); _format?.Dispose(); _file.Dispose(); MediaFactory.MFShutdown(); throw; }
    }

    private static nint Create(Guid kind)
    {
        Marshal.ThrowExceptionForHR(CoCreateInstance(kind, 0, 1, typeof(IMFTransform).GUID, out nint decoder));
        return decoder;
    }

    [DllImport("ole32.dll")] private static extern int CoCreateInstance(in Guid kind, nint outer, uint context, in Guid part, out nint result);

    private IMFMediaType ChooseOutput()
    {
        for (int i = 0; ; i++)
        {
            var type = _decoder.GetOutputAvailableType(0, i); // throws after the last one
            if (type.GetGUID(MediaTypeAttributeKeys.Subtype) == AudioFormatGuids.Float) { _decoder.SetOutputType(0, type, 0); return type; }
            type.Dispose();
        }
    }

    public void Read(long from, Span<float> stereo)
    {
        int count = stereo.Length / 2;
        if (_rate == AudioFormat.SampleRate)
        {
            long at = from - _correction;
            Need(at, at + count);
            for (int i = 0; i < count; i++) (stereo[i * 2], stereo[i * 2 + 1]) = At(at + i);
            return;
        }
        // Another rate: each sample is worked out from its neighbours (windowed sinc).
        const int reach = 16;
        double step = _rate / AudioFormat.SampleRate, begin = from * step - _correction, cut = Math.Min(1, 1 / step);
        Need((long)begin - reach, (long)(begin + count * step) + reach + 1);
        for (int i = 0; i < count; i++)
        {
            double place = begin + i * step;
            long middle = (long)Math.Floor(place);
            double left = 0, right = 0;
            for (int k = 1 - reach; k <= reach; k++)
            {
                double x = middle + k - place, angle = Math.PI * x * cut;
                double weight = (Math.Abs(angle) < 1e-9 ? 1 : Math.Sin(angle) / angle) * cut * (0.5 + 0.5 * Math.Cos(Math.PI * x / reach));
                var (l, r) = At(middle + k);
                left += l * weight;
                right += r * weight;
            }
            (stereo[i * 2], stereo[i * 2 + 1]) = ((float)left, (float)right);
        }
    }

    private (float, float) At(long place)
    {
        long i = place - _first;
        if (i < 0 || i >= _count || place + _correction < 0) return (0, 0);
        return _channels == 1 ? (_decoded[i], _decoded[i]) : (_decoded[i * _channels], _decoded[i * _channels + 1]);
    }

    /// <summary>Decodes on, or jumps when that is shorter.</summary>
    private void Need(long from, long to)
    {
        from = Math.Max(0, from);
        if (from < _first || _next == 0 || from > _first + _count + 20 * _packet)
        {
            _decoder.ProcessMessage(TMessageType.MessageCommandFlush, 0);
            _next = (int)Math.Clamp(from / _packet - WarmUp, 0, _track.Count);
            (_first, _count) = ((long)_next * _packet, 0);
        }
        // What lies before is not needed again when playing on.
        if (from - _first > 40 * _packet)
        {
            int drop = (int)Math.Min(from - _first - 4 * _packet, _count);
            Array.Copy(_decoded, drop * _channels, _decoded, 0, (_count - drop) * _channels);
            (_first, _count) = (_first + drop, _count - drop);
        }
        while (_first + _count < to && _next < _track.Count) Decode(_next++);
    }

    private unsafe void Decode(int packet)
    {
        int size = _track.Sizes[packet];
        using (var buffer = MediaFactory.MFCreateMemoryBuffer(Math.Max(1, size)))
        using (var sample = MediaFactory.MFCreateSample())
        {
            buffer.Lock(out nint data, out _, out _);
            _file.Position = _track.Offsets[packet];
            _file.ReadExactly(new Span<byte>((void*)data, size));
            buffer.Unlock();
            buffer.CurrentLength = size;
            sample.AddBuffer(buffer);
            sample.SampleTime = (long)packet * _packet * Qpc.TicksPerSecond / (long)_rate;
            _decoder.ProcessInput(0, sample, 0);
        }
        while (true)
        {
            using var buffer = MediaFactory.MFCreateMemoryBuffer(Math.Max(_packet, 2048) * 8 * sizeof(float));
            using var sample = MediaFactory.MFCreateSample();
            sample.AddBuffer(buffer);
            var output = new OutputDataBuffer { Sample = sample };
            var result = _decoder.ProcessOutput(ProcessOutputFlags.None, 1, ref output, out _);
            if (result.Code == NeedMore) return;
            if (result.Code == OtherFormat) { ChooseOutput().Dispose(); continue; }
            result.CheckError();
            buffer.Lock(out nint data, out _, out int length);
            try
            {
                int values = length / sizeof(float);
                if (_decoded.Length < _count * _channels + values) Array.Resize(ref _decoded, Math.Max(_decoded.Length * 2, _count * _channels + values));
                new ReadOnlySpan<float>((void*)data, values).CopyTo(_decoded.AsSpan(_count * _channels));
                _count += values / _channels;
            }
            finally { buffer.Unlock(); }
        }
    }

    public void Dispose()
    {
        _decoder.Dispose();
        _format.Dispose();
        _file.Dispose();
        MediaFactory.MFShutdown();
    }
}
