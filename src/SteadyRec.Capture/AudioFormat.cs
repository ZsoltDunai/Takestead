namespace SteadyRec.Capture;

/// <summary>Every sound source is brought to this format, then mixed.</summary>
public static class AudioFormat
{
    public const int SampleRate = 48_000;
    public const int Channels = 2;
    public const int Bitrate = 192_000;

    /// <summary>Clock time of a sample position, relative to the start of the recording.</summary>
    public static long TimeOf(long sample) => (long)((Int128)sample * Qpc.TicksPerSecond / SampleRate);

    public static double SampleAt(long time) => time * (double)SampleRate / Qpc.TicksPerSecond;
}
