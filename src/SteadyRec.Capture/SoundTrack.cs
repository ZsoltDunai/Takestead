namespace SteadyRec.Capture;

/// <summary>
/// Places sound packets from one device on the recording's timeline.
///
/// Two things go wrong when packets are simply appended. A silent speaker delivers no packets at all, so later
/// sound would move forward. And each sound card has its own clock, so a long recording slowly drifts. Here each
/// packet's timestamp says where it belongs: gaps stay silent, and small errors are removed by playing the packet
/// a tiny bit faster or slower (at most 0.5%, which is not audible).
/// </summary>
public sealed class SoundTrack
{
    private const int Channels = AudioFormat.Channels;
    private const double MaxCorrection = 0.005;
    private const double ErrorSmoothing = 0.02;     // packets arrive about every 10 ms, so roughly half a second
    private const double CorrectionSeconds = 2.0;   // aim to remove an error over this long
    private const double JumpSamples = AudioFormat.SampleRate * 0.020;

    private readonly Lock _gate = new();
    private readonly float[] _ring;
    private readonly int _capacity;
    private readonly float[] _history = new float[3 * Channels]; // last three input samples, for interpolation
    private double _phase;          // position of the next output sample between history samples
    private long _next;             // timeline position of the next output sample
    private long _consumed;         // everything before this has been mixed
    private double _error;
    private bool _started;

    public SoundTrack(int seconds = 4)
    {
        _capacity = AudioFormat.SampleRate * seconds;
        _ring = new float[_capacity * Channels];
    }

    public long Packets { get; private set; }
    /// <summary>Times the sound had to jump: normal after silence, a fault during continuous sound.</summary>
    public int Jumps { get; private set; }
    /// <summary>Sound that arrived after its moment had been mixed.</summary>
    public long LateSamples { get; private set; }
    public double ErrorMs => _error * 1000 / AudioFormat.SampleRate;
    public double WorstErrorMs { get; private set; }

    /// <param name="samples">Interleaved stereo.</param>
    /// <param name="position">Timeline position of the first sample, from the packet's timestamp.</param>
    public void Write(ReadOnlySpan<float> samples, double position)
    {
        int count = samples.Length / Channels;
        if (count == 0) return;
        lock (_gate)
        {
            Packets++;
            double error = position - _next;
            if (!_started || Math.Abs(error) > JumpSamples)
            {
                if (_started) Jumps++;
                _started = true;
                _next = (long)Math.Round(position);
                _error = 0;
                _phase = 0;
                Array.Clear(_history);
            }
            else
            {
                _error += (error - _error) * ErrorSmoothing;
                WorstErrorMs = Math.Max(WorstErrorMs, Math.Abs(ErrorMs));
            }

            double stretch = Math.Clamp(_error / (AudioFormat.SampleRate * CorrectionSeconds), -MaxCorrection, MaxCorrection);
            Append(samples, count, 1 - stretch);
        }
    }

    private void Append(ReadOnlySpan<float> samples, int count, double step)
    {
        for (int i = 0; i < count; i++)
        {
            float left = samples[i * Channels], right = samples[i * Channels + 1];
            for (; _phase < 1; _phase += step)
            {
                Put(_next++,
                    Interpolate(_history[0], _history[2], _history[4], left, (float)_phase),
                    Interpolate(_history[1], _history[3], _history[5], right, (float)_phase));
            }
            _phase -= 1;
            Array.Copy(_history, Channels, _history, 0, 2 * Channels);
            _history[4] = left;
            _history[5] = right;
        }
    }

    private void Put(long position, float left, float right)
    {
        if (position < _consumed)
        {
            if (position >= 0) LateSamples++; // before zero is simply before the recording
            return;
        }
        if (position >= _consumed + _capacity) return;
        int at = (int)(position % _capacity) * Channels;
        _ring[at] = left;
        _ring[at + 1] = right;
    }

    // Catmull-Rom between b and c.
    private static float Interpolate(float a, float b, float c, float d, float t) =>
        b + 0.5f * t * (c - a + t * (2 * a - 5 * b + 4 * c - d + t * (3 * (b - c) + d - a)));

    /// <summary>Adds the next stretch of the timeline to <paramref name="mix"/>. Positions must be consecutive.</summary>
    public void MixInto(Span<float> mix)
    {
        lock (_gate)
        {
            for (int i = 0; i < mix.Length; i += Channels, _consumed++)
            {
                int at = (int)(_consumed % _capacity) * Channels;
                mix[i] += _ring[at];
                mix[i + 1] += _ring[at + 1];
                _ring[at] = _ring[at + 1] = 0;
            }
        }
    }
}
