namespace Takestead.Capture;

/// <summary>
/// Knows which stretches of clock time are left out of the recording. Pauses begin and end on whole sound blocks, so
/// that sound and picture always lose exactly the same amount and stay together after any number of pauses.
/// All times are relative to the start of the recording.
/// </summary>
public sealed class PauseTimeline(int blockSamples)
{
    private readonly Lock _gate = new();
    private readonly List<(long From, long To)> _pauses = []; // in blocks; To is MaxValue while paused

    public bool IsPaused { get { lock (_gate) return _pauses is [.., { To: long.MaxValue }]; } }

    /// <summary>Finished pauses as clock times.</summary>
    public IReadOnlyList<(long From, long To)> Finished
    {
        get { lock (_gate) return _pauses.Where(p => p.To != long.MaxValue).Select(p => (TimeOf(p.From), TimeOf(p.To))).ToList(); }
    }

    /// <summary>Leaves out everything from now on. Both threads work a little behind the clock, so neither is past it yet.</summary>
    public void Pause(long now)
    {
        lock (_gate)
            if (!IsPaused) _pauses.Add((Math.Max(BlockAfter(now), _pauses is [.., var last] ? last.To : 0), long.MaxValue));
    }

    /// <returns>How much time has been left out in total.</returns>
    public long Resume(long now)
    {
        lock (_gate)
        {
            if (IsPaused)
            {
                long from = _pauses[^1].From, to = Math.Max(from, BlockAfter(now));
                _pauses.RemoveAt(_pauses.Count - 1);
                if (to > from) _pauses.Add((from, to));
            }
            return LeftOut;
        }
    }

    /// <summary>How much time all finished pauses took.</summary>
    public long LeftOut { get { lock (_gate) return _pauses.Where(p => p.To != long.MaxValue).Sum(p => TimeOf(p.To) - TimeOf(p.From)); } }

    public bool IsLeftOut(long block)
    {
        lock (_gate) return _pauses.Any(p => block >= p.From && block < p.To);
    }

    /// <summary>The clock time shown at a position of the video. Null when that is only decided once the pause ends.</summary>
    public long? ClockAt(long position)
    {
        lock (_gate)
        {
            long leftOut = 0;
            foreach (var (from, to) in _pauses)
            {
                if (position + leftOut < TimeOf(from)) break;
                if (to == long.MaxValue) return null;
                leftOut += TimeOf(to) - TimeOf(from);
            }
            return position + leftOut;
        }
    }

    /// <summary>How long the video is when it is stopped at a clock time.</summary>
    public long LengthAt(long now)
    {
        lock (_gate)
            return now - _pauses.Where(p => TimeOf(p.From) < now).Sum(p => (p.To == long.MaxValue ? now : Math.Min(now, TimeOf(p.To))) - TimeOf(p.From));
    }

    private long TimeOf(long block) => AudioFormat.TimeOf(block * blockSamples);
    private long BlockAfter(long time) => Math.Max(0, (long)Math.Ceiling(AudioFormat.SampleAt(time) / blockSamples));
}
