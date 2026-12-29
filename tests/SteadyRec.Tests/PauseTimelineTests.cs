using SteadyRec.Capture;
using Xunit;

namespace SteadyRec.Tests;

public sealed class PauseTimelineTests
{
    private const int Block = 1024;
    private const long Second = Qpc.TicksPerSecond;
    private static long BlockTime(long block) => AudioFormat.TimeOf(block * Block);

    [Fact]
    public void Without_pauses_nothing_changes()
    {
        var line = new PauseTimeline(Block);
        Assert.Equal(5 * Second, line.ClockAt(5 * Second));
        Assert.Equal(5 * Second, line.LengthAt(5 * Second));
        Assert.False(line.IsLeftOut(100));
    }

    [Fact]
    public void The_video_waits_during_a_pause_and_goes_on_after_it()
    {
        var line = new PauseTimeline(Block);
        line.Pause(10 * Second);
        Assert.True(line.IsPaused);
        Assert.Equal(9 * Second, line.ClockAt(9 * Second));
        Assert.Null(line.ClockAt(11 * Second));
        Assert.InRange(line.LengthAt(14 * Second), 10 * Second, 10 * Second + BlockTime(1));

        line.Resume(15 * Second);
        Assert.False(line.IsPaused);
        Assert.InRange(line.ClockAt(11 * Second)!.Value, 16 * Second - BlockTime(1), 16 * Second + BlockTime(1));
        Assert.InRange(line.LengthAt(20 * Second), 15 * Second - BlockTime(1), 15 * Second + BlockTime(1));
    }

    [Fact]
    public void Sound_and_picture_lose_exactly_the_same_after_many_pauses()
    {
        var line = new PauseTimeline(Block);
        var random = new Random(1);
        long now = 0;
        for (int i = 0; i < 200; i++)
        {
            line.Pause(now += random.NextInt64(1, 3 * Second));
            line.Resume(now += random.NextInt64(1, 3 * Second)); // some are shorter than a sound block
        }
        long position = 0;
        for (long block = 0; BlockTime(block) < now; block++)
        {
            if (line.IsLeftOut(block)) continue;
            // The picture belonging to this block of sound was taken when the sound was heard.
            long error = Math.Abs(line.ClockAt(BlockTime(position++) + Second / 1000)!.Value - Second / 1000 - BlockTime(block));
            Assert.True(error <= 400, $"block {block}: {error / 10_000.0} ms apart"); // rounding, a few billionths of a second each
        }
        Assert.InRange(line.LengthAt(now) - BlockTime(position), -BlockTime(1), BlockTime(1));
    }

    [Fact]
    public void Pressing_twice_at_once_leaves_nothing_out_and_repeating_does_no_harm()
    {
        var line = new PauseTimeline(Block);
        line.Resume(Second);
        line.Pause(2 * Second);
        line.Pause(3 * Second);
        line.Resume(2 * Second);
        Assert.Empty(line.Finished);
        Assert.Equal(9 * Second, line.ClockAt(9 * Second));
    }

    [Fact]
    public void A_pause_before_the_first_picture_works()
    {
        var line = new PauseTimeline(Block);
        line.Pause(-Second / 10);
        Assert.Null(line.ClockAt(0));
        line.Resume(Second);
        Assert.InRange(line.ClockAt(0)!.Value, Second, Second + BlockTime(1));
    }
}
