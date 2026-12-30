using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Takestead.Capture;

public enum SoundKind { Speaker, Microphone }

public sealed record SoundDeviceInfo(string Id, string Name, SoundKind Kind, bool IsDefault);

/// <summary>
/// Records one speaker (what it plays) or one microphone onto a <see cref="SoundTrack"/>. When the device is unplugged it
/// waits for its return, and the recording has silence meanwhile.
/// </summary>
public sealed class SoundDevice : IDisposable
{
    private const int CheckMs = 1000;

    private readonly bool _follow;
    private readonly Thread _thread;
    private string _id;
    private MMDevice _device;
    private AudioClient _client;
    private long _start;
    private volatile bool _stop, _break;

    public SoundTrack Track { get; } = new();
    public string Name { get; private set; }
    public SoundKind Kind { get; }
    /// <summary>Set while the device cannot be used.</summary>
    public Exception? Failure { get; private set; }
    /// <summary>How often another device, or the same one again, had to be opened on the way.</summary>
    public int Changes { get; private set; }

    public static IReadOnlyList<SoundDeviceInfo> All()
    {
        using var devices = new MMDeviceEnumerator();
        var list = new List<SoundDeviceInfo>();
        foreach (var (flow, kind) in new[] { (DataFlow.Render, SoundKind.Speaker), (DataFlow.Capture, SoundKind.Microphone) })
        {
            string? defaultId = DefaultId(devices, kind);
            foreach (var device in devices.EnumerateAudioEndPoints(flow, DeviceState.Active))
                using (device) list.Add(new SoundDeviceInfo(device.ID, device.FriendlyName, kind, device.ID == defaultId));
        }
        return list;
    }

    private static string? DefaultId(MMDeviceEnumerator devices, SoundKind kind)
    {
        if (!devices.TryGetDefaultAudioEndpoint(kind == SoundKind.Speaker ? DataFlow.Render : DataFlow.Capture, Role.Multimedia, out var preferred)) return null;
        using (preferred) return preferred!.ID;
    }

    /// <summary>Opens the device, which can take half a second. Nothing is recorded until <see cref="Start"/>.</summary>
    /// <param name="follow">Change along when Windows starts to use another device, for example a headset that was plugged in.</param>
    public SoundDevice(SoundDeviceInfo info, bool follow = false)
    {
        Kind = info.Kind;
        _follow = follow;
        (_id, _device, _client) = Open(info.Id);
        Name = info.Name;
        _thread = new Thread(Run) { IsBackground = true, Name = $"Sound: {Name}", Priority = ThreadPriority.Highest };
    }

    private (string, MMDevice, AudioClient) Open(string id)
    {
        using var devices = new MMDeviceEnumerator();
        var device = devices.GetDevice(id);
        AudioClient? client = null;
        try
        {
            client = device.CreateAudioClient();
            // Windows converts whatever the device uses to our format.
            var flags = AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality;
            if (Kind == SoundKind.Speaker) flags |= AudioClientStreamFlags.Loopback;
            client.Initialize(AudioClientShareMode.Shared, flags, 200 * Qpc.TicksPerMs, 0,
                WaveFormat.CreateIeeeFloatWaveFormat(AudioFormat.SampleRate, AudioFormat.Channels), Guid.Empty);
            return (id, device, client);
        }
        catch
        {
            client?.Dispose();
            device.Dispose();
            throw;
        }
    }

    /// <param name="start">Clock time that is position zero on the timeline.</param>
    public void Start(long start)
    {
        _start = start;
        _thread.Start();
    }

    /// <summary>For tests: as if the device was unplugged for a moment.</summary>
    internal void Break() => _break = true;

    private void Run()
    {
        while (true)
        {
            try { Record(); }
            catch (Exception e) { Failure = e; } // for example, the device was unplugged; the rest keeps recording
            _client.Dispose();
            _device.Dispose();
            do
            {
                if (_stop) return;
                if (Failure is not null) Thread.Sleep(200);
                try
                {
                    using var devices = new MMDeviceEnumerator();
                    (_id, _device, _client) = Open(_follow ? DefaultId(devices, Kind) ?? _id : _id);
                    Name = _device.FriendlyName;
                    Failure = null;
                    Changes++;
                }
                catch (Exception e) { Failure = e; }
            } while (Failure is not null);
        }
    }

    /// <summary>Returns when asked to stop, or when Windows uses another device.</summary>
    private unsafe void Record()
    {
        using var capture = _client.AudioCaptureClient;
        using var devices = new MMDeviceEnumerator();
        _client.Start();
        for (long check = Qpc.Now + CheckMs * Qpc.TicksPerMs; !_stop;)
        {
            while (capture.GetNextPacketSize() > 0)
            {
                nint data = capture.GetBuffer(out int frames, out var flags, out _, out long time);
                if ((flags & AudioClientBufferFlags.TimestampError) != 0)
                    time = Qpc.Now - AudioFormat.TimeOf(frames);
                // Silent packets still have to be placed, but their memory content is undefined.
                var samples = new Span<float>((void*)data, frames * AudioFormat.Channels);
                if ((flags & AudioClientBufferFlags.Silent) != 0) samples = new float[samples.Length];
                Track.Write(samples, AudioFormat.SampleAt(time - _start));
                capture.ReleaseBuffer(frames);
            }
            if (_break) { _break = false; throw new IOException("Unplugged by a test."); }
            if (_follow && Qpc.Now > check)
            {
                if (DefaultId(devices, Kind) is { } id && id != _id) break;
                check = Qpc.Now + CheckMs * Qpc.TicksPerMs;
            }
            Thread.Sleep(5);
        }
        _client.Stop();
    }

    public void Dispose()
    {
        _stop = true;
        if (_thread.ThreadState.HasFlag(ThreadState.Unstarted)) { _client.Dispose(); _device.Dispose(); }
        else _thread.Join();
    }
}
