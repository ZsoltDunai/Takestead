using SteadyRec.Capture;
using Xunit;

namespace SteadyRec.Tests;

public class SoundTrackTests
{
    private const int Rate = AudioFormat.SampleRate;

    /// <summary>Feeds clicks from a sound card whose clock is wrong, and returns where the clicks ended up.</summary>
    private static List<long> RecordClicks(SoundTrack track, double seconds, double clockErrorPpm, double jitterMs = 0)
    {
        const int packet = 480;
        var random = new Random(1);
        var clicks = new List<long>();
        var mix = new float[1024 * 2];
        long mixed = 0;
        double realRate = Rate * (1 + clockErrorPpm / 1e6);
        double nextClick = 1;
        for (long sent = 0; sent < seconds * Rate; sent += packet)
        {
            var samples = new float[packet * 2];
            double at = sent / realRate;
            for (int i = 0; i < packet; i++)
                if ((sent + i) / realRate >= nextClick) { samples[i * 2] = samples[i * 2 + 1] = 1; nextClick++; }
            track.Write(samples, at * Rate + (random.NextDouble() - 0.5) * jitterMs * Rate / 1000);

            while (mixed + 1024 + Rate / 3 <= at * Rate)
            {
                Array.Clear(mix);
                track.MixInto(mix);
                for (int i = 0; i < 1024; i++)
                    if (mix[i * 2] > 0.4f && (clicks.Count == 0 || mixed + i - clicks[^1] > 100)) clicks.Add(mixed + i);
                mixed += 1024;
            }
        }
        return clicks;
    }

    // One hour each, side by side because each takes many seconds to simulate.
    [Fact]
    public Task Stays_in_sync_for_an_hour_when_the_sound_card_clock_is_wrong() => Task.WhenAll(
        Task.Run(() => CheckHour(clockErrorPpm: 0, jitterMs: 0)),
        Task.Run(() => CheckHour(clockErrorPpm: 100, jitterMs: 1)),   // a typical cheap sound card
        Task.Run(() => CheckHour(clockErrorPpm: -100, jitterMs: 1)),
        Task.Run(() => CheckHour(clockErrorPpm: 500, jitterMs: 1)));  // worse than any real one

    private static void CheckHour(double clockErrorPpm, double jitterMs)
    {
        var track = new SoundTrack();
        var clicks = RecordClicks(track, 3600, clockErrorPpm, jitterMs);

        Assert.InRange(clicks.Count, 3590, 3600);
        double worst = clicks.Select((at, i) => Math.Abs(at - (i + 1L) * Rate) * 1000.0 / Rate).Max();
        Assert.True(worst <= 3, $"{clockErrorPpm} ppm: {worst:0.0} ms off");
        Assert.True(track.Jumps == 0 && track.LateSamples == 0, $"{clockErrorPpm} ppm: {track.Jumps} jumps, {track.LateSamples} late");
    }

    [Fact]
    public void A_silent_speaker_leaves_silence_instead_of_moving_later_sound_forward()
    {
        var track = new SoundTrack();
        var second = Enumerable.Repeat(0.5f, 480 * 2).ToArray();
        track.Write(second, 0);
        track.Write(second, Rate); // nothing arrived for almost a second

        var mix = new float[(Rate + 480) * 2];
        track.MixInto(mix);
        Assert.Equal(0.5f, mix[200 * 2]);
        Assert.All(mix[(600 * 2)..(Rate * 2)], v => Assert.Equal(0, v));
        Assert.Equal(0.5f, mix[(Rate + 200) * 2]);
    }

    [Fact]
    public void Two_sources_are_added_together()
    {
        SoundTrack a = new(), b = new();
        a.Write(Enumerable.Repeat(0.25f, 960).ToArray(), 0);
        b.Write(Enumerable.Repeat(0.5f, 960).ToArray(), 0);
        var mix = new float[960];
        a.MixInto(mix);
        b.MixInto(mix);
        Assert.Equal(0.75f, mix[400], 3);
    }
}
