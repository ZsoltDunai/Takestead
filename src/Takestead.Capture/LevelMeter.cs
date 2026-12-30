using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Takestead.Capture;

/// <summary>
/// Shows how loud a device is right now. Nothing is stored. A microphone only reports a level while something listens,
/// so it is opened as long as this object exists.
/// </summary>
public sealed class LevelMeter : IDisposable
{
    private readonly MMDevice _device;
    private readonly AudioMeterInformation _meter;   // kept, because asking the device for these every time is slow
    private readonly AudioEndpointVolume _volume;
    private readonly AudioClient? _listener;
    private readonly AudioCaptureClient? _packets;

    public string DeviceId { get; }

    public LevelMeter(SoundDeviceInfo info)
    {
        DeviceId = info.Id;
        using (var devices = new MMDeviceEnumerator()) _device = devices.GetDevice(info.Id);
        _meter = _device.AudioMeterInformation;
        _volume = _device.AudioEndpointVolume;
        if (info.Kind != SoundKind.Microphone) return;
        try
        {
            _listener = _device.CreateAudioClient();
            _listener.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality,
                200 * Qpc.TicksPerMs, 0, WaveFormat.CreateIeeeFloatWaveFormat(AudioFormat.SampleRate, AudioFormat.Channels), Guid.Empty);
            _packets = _listener.AudioCaptureClient;
            _listener.Start();
        }
        catch { Dispose(); throw; }
    }

    /// <summary>0 to 1, spread the way loudness is heard: 0 is -60 dB, 1 is the loudest possible.</summary>
    public double Read()
    {
        while (_packets is not null && _packets.GetNextPacketSize() > 0)
        {
            _packets.GetBuffer(out int frames, out _);
            _packets.ReleaseBuffer(frames);
        }
        float peak = _meter.MasterPeakValue;
        return peak <= 0 ? 0 : Math.Clamp(1 + Math.Log10(peak) / 3, 0, 1);
    }

    /// <summary>True when Windows' own volume makes this device silent or nearly silent.</summary>
    public bool IsTurnedDown => _volume.Mute || _volume.MasterVolumeLevelScalar < 0.02f;

    public void Dispose()
    {
        _packets?.Dispose();
        _listener?.Dispose();
        _volume.Dispose();
        _device.Dispose();
    }
}
