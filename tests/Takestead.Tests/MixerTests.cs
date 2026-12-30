using System.Runtime.InteropServices;
using NAudio.Wave;
using Takestead.Core.Editing;
using Takestead.Editing;
using Xunit;

namespace Takestead.Tests;

public sealed class MixerTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("Takestead").FullName;
    private readonly Mixer _mixer = new();
    public void Dispose() { _mixer.Dispose(); Directory.Delete(_folder, true); }

    /// <summary>Two seconds whose sample at each place tells the place: left rises, right is constant.</summary>
    private Recording Made()
    {
        string speaker = Path.Combine(_folder, "a.speaker.wav"), microphone = Path.Combine(_folder, "a.microphone.wav");
        foreach (var (path, value) in new[] { (speaker, 8000), (microphone, 2000) })
        {
            using var file = new WaveFileWriter(path, new WaveFormat(48000, 16, 2));
            var pcm = new short[96000 * 2];
            for (int i = 0; i < 96000; i++) (pcm[i * 2], pcm[i * 2 + 1]) = (path == speaker ? (short)(i / 4) : (short)0, (short)value);
            file.Write(MemoryMarshal.AsBytes(pcm.AsSpan()));
        }
        return new() { File = Path.Combine(_folder, "a.mp4"), Bytes = 1, Seconds = 2, Width = 100, Height = 100, Fps = 30, SpeakerFile = speaker, MicrophoneFile = microphone };
    }

    private float[] Read(Edit edit, long from, int count) { var all = new float[count * 2]; _mixer.Read(edit, from, all); return all; }

    [Fact]
    public void Sound_comes_from_the_exact_place_and_is_mixed_at_the_chosen_volumes()
    {
        var edit = Edit.Of(Made()).Split(20).Split(40).Delete(0).With(0, p => p with { SpeakerVolume = 50, MicrophoneVolume = 200 });
        var all = Read(edit, 1000, 500);
        for (int i = 0; i < 500; i++)
        {
            Assert.Equal((32000 + 1000 + i) / 4 / 32768.0 / 2, all[i * 2], 5);
            Assert.Equal((8000 * 0.5 + 2000 * 2) / 32768, all[i * 2 + 1], 5);
        }
    }

    [Fact]
    public void Reading_in_any_portions_gives_the_same()
    {
        var edit = Edit.Of(Made()).Split(13).Split(31).Move(2, 0).With(1, p => p with { FadeInSeconds = 0.1, FadeOutSeconds = 0.2 });
        var whole = Read(edit, 0, 96000);
        var parts = new List<float>();
        var random = new Random(1);
        while (parts.Count < whole.Length) parts.AddRange(Read(edit, parts.Count / 2, Math.Min(random.Next(1, 3000), (whole.Length - parts.Count) / 2)));
        for (int i = 0; i < whole.Length; i++) Assert.Equal(whole[i], parts[i], 6);
    }

    [Fact]
    public void No_cut_clicks_and_a_mere_split_changes_nothing()
    {
        var plain = Edit.Of(Made());
        var middle = Read(plain, 24000, 48000);
        Assert.Equal(middle, Read(plain.Split(30), 24000, 48000));

        var jumping = plain.Split(20).Split(40).Move(2, 0).Split(50).With(3, p => p with { SpeakerVolume = 10 });
        var all = Read(jumping, 0, 96000);
        double most = 0;
        for (int i = 1; i < 96000; i++) most = Math.Max(most, Math.Abs(all[i * 2 + 1] - all[i * 2 - 1]));
        Assert.InRange(most, 0.0005, 10000 / 32768.0 / 200); // no step larger than that of a 5 ms fade
        Assert.True(Math.Abs(all[1]) < 0.01 && Math.Abs(all[^1]) < 0.01);
    }

    [Fact]
    public void Fades_reach_silence_and_after_the_end_there_is_silence()
    {
        var edit = Edit.Of(Made()).With(0, p => p with { FadeInSeconds = 0.5, FadeOutSeconds = 0.5 });
        var all = Read(edit, 0, 100000);
        double Level(int at) => all[at * 2 + 1] / (10000 / 32768.0);
        Assert.Equal([0, 0.5, 1, 1, 0.5, 0], new[] { 0, 12000, 24000, 70000, 84000, 95999 }.Select(i => Math.Round(Level(i), 2)));
        Assert.All(all[(96000 * 2)..], v => Assert.Equal(0, v));
    }

    [Fact]
    public void Too_loud_is_limited_when_saving()
    {
        var pcm = new short[4];
        Mixer.ToPcm([3, -3, 0.5f, 0], pcm);
        Assert.Equal([32767, -32767, 16384, 0], pcm);
    }
}
