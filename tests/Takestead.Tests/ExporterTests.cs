using Takestead.Core.Editing;
using Takestead.Editing;
using Xunit;

namespace Takestead.Tests;

/// <summary>What must never go wrong when saving: other files stay, and nothing half finished is left behind.</summary>
public sealed class ExporterTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("Takestead").FullName;
    public void Dispose() => Directory.Delete(_folder, true);

    private string In(string name) => Path.Combine(_folder, name);
    private Edit Made() => Edit.Of(new Recording { File = In("a.mp4"), Bytes = 1, Seconds = 10, Width = 1920, Height = 1080, Fps = 30, HasSound = true, CameraFile = In("a.camera.mp4") });
    private void Write(string name, Action<string, Action> body, CancellationToken stop = default) => Exporter.Write(Made(), In(name), 1000, stop, body);

    [Fact]
    public void The_name_is_given_only_when_it_is_complete()
    {
        Write("b.mp4", (part, _) => { File.WriteAllText(part, "video"); Assert.False(File.Exists(In("b.mp4"))); });
        Assert.Equal("video", File.ReadAllText(In("b.mp4")));
        Assert.Single(Directory.GetFiles(_folder));
    }

    [Fact]
    public void Nothing_is_left_behind_and_the_old_file_stays_when_it_fails()
    {
        File.WriteAllText(In("b.mp4"), "old");
        Assert.Throws<InvalidOperationException>(() => Write("b.mp4", (part, _) => { File.WriteAllText(part, "half"); throw new InvalidOperationException(); }));
        using var stop = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => Write("b.mp4", (part, check) => { File.WriteAllText(part, "half"); stop.Cancel(); check(); }, stop.Token));
        Assert.Equal("old", File.ReadAllText(In("b.mp4")));
        Assert.Single(Directory.GetFiles(_folder));
    }

    [Theory]
    [InlineData("a.mp4")]
    [InlineData("A.MP4")]
    [InlineData("a.camera.mp4")]
    [InlineData("sub/../a.mp4")]
    public void Recordings_are_never_overwritten(string name) => Assert.Throws<IOException>(() => Write(name, (_, _) => Assert.Fail("It began.")));

    [Fact]
    public void A_file_that_is_in_use_is_noticed_before_the_work()
    {
        using var used = File.Create(In("b.mp4"));
        Assert.Throws<IOException>(() => Write("b.mp4", (_, _) => Assert.Fail("It began.")));
    }

    [Fact]
    public void Too_little_space_is_noticed_before_the_work_and_a_network_is_no_problem()
    {
        long free = Exporter.Free(In("b.mp4"));
        Assert.InRange(free, 1, long.MaxValue - 1);
        Assert.Throws<IOException>(() => Exporter.Write(Made(), In("b.mp4"), free, default, (_, _) => Assert.Fail("It began.")));
        Assert.Equal(long.MaxValue, Exporter.Free(@"\\127.0.0.1\not there\b.mp4"));
    }

    [Fact]
    public void Names_count_up()
    {
        Assert.Equal(In("a edited.mp4"), Exporter.NameFor(In("a.mp4")));
        File.WriteAllText(In("a edited.mp4"), "");
        Assert.Equal(In("a edited (2).mp4"), Exporter.NameFor(In("a.mp4")));
    }
}
