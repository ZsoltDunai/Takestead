using NAudio.CoreAudioApi;
using NAudio.Wave;
using SteadyRec.Capture;

namespace SteadyRec.Editing;

/// <summary>
/// Plays sound on the device Windows uses, and is the clock for the picture: it tells which sample is being heard now.
/// Without a device, or when it is unplugged, time simply goes on in silence.
/// </summary>
internal sealed class SoundOut : IDisposable
{
    public delegate void Fill(long from, Span<float> stereo);

    private readonly Fill _fill;
    private readonly long _from;
    private readonly bool _silent;
    private readonly Thread _thread;
    private readonly Lock _gate = new();
    private long _clockTime, _clockSample;
    private volatile bool _stop;

    /// <param name="silent">For tests: everything as usual, but nobody hears it.</param>
    public SoundOut(long from, Fill fill, bool silent)
    {
        (_from, _fill, _silent) = (from, fill, silent);
        (_clockSample, _clockTime) = (from, long.MaxValue);
        _thread = new Thread(Run) { IsBackground = true, Name = "Editor sound", Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    /// <summary>The sample that is being heard now.</summary>
    public long Position
    {
        get
        {
            lock (_gate) return _clockTime == long.MaxValue ? _clockSample : _clockSample + (Qpc.Now - _clockTime) * AudioFormat.SampleRate / Qpc.TicksPerSecond;
        }
    }

    private void Set(long sample, long time)
    {
        lock (_gate)
        {
            long now = Qpc.Now, before = _clockTime == long.MaxValue ? _clockSample : _clockSample + (now - _clockTime) * AudioFormat.SampleRate / Qpc.TicksPerSecond;
            // Never backwards: the device reports in small steps.
            (_clockSample, _clockTime) = (Math.Max(before, sample + (now - time) * AudioFormat.SampleRate / Qpc.TicksPerSecond), now);
        }
    }

    private void Run()
    {
        try { Play(); }
        catch (Exception) when (!_stop) { } // unplugged, or there is no speaker at all
        if (!_stop) Set(Position, Qpc.Now);
    }

    private unsafe void Play()
    {
        using var devices = new MMDeviceEnumerator();
        using var device = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        using var client = device.CreateAudioClient();
        client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality,
            200 * Qpc.TicksPerMs, 0, WaveFormat.CreateIeeeFloatWaveFormat(AudioFormat.SampleRate, AudioFormat.Channels), Guid.Empty);
        using var render = client.AudioRenderClient;
        using var clock = client.AudioClockClient;
        int size = client.BufferSize;
        long next = _from;
        bool started = false;
        while (!_stop)
        {
            int free = size - client.CurrentPadding;
            if (free >= size / 8)
            {
                var data = new Span<float>((void*)render.GetBuffer(free), free * AudioFormat.Channels);
                try { _fill(next, data); } catch { data.Clear(); render.ReleaseBuffer(free, AudioClientBufferFlags.Silent); throw; }
                for (int i = 0; i < data.Length; i++) data[i] = _silent ? 0 : Math.Clamp(data[i], -1f, 1f);
                render.ReleaseBuffer(free, AudioClientBufferFlags.None);
                next += free;
            }
            if (!started) { client.Start(); started = true; }
            clock.GetPosition(out ulong position, out ulong at);
            if (position > 0) Set(_from + (long)(position * (double)AudioFormat.SampleRate / clock.Frequency), (long)at);
            Thread.Sleep(5);
        }
        client.Stop();
    }

    public void Dispose()
    {
        _stop = true;
        _thread.Join();
    }
}
