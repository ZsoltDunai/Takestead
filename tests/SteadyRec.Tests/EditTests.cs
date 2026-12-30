using SteadyRec.Core;
using SteadyRec.Core.Editing;
using Xunit;

namespace SteadyRec.Tests;

public sealed class EditTests
{
    private static Recording Made(string name = "a.mp4", double seconds = 100, int width = 1920, int height = 1080, double fps = 30) =>
        new() { File = Path.GetFullPath(name), Bytes = 1000, Seconds = seconds, Width = width, Height = height, Fps = fps, HasSound = true };

    private static List<(int, long)> Pictures(Edit edit) => [.. edit.Pieces.SelectMany(p => Enumerable.Range(0, (int)p.Length).Select(i => (p.Recording, p.From + i)))];

    [Fact]
    public void Splitting_and_deleting_leaves_exactly_the_rest()
    {
        var edit = Edit.Of(Made(seconds: 1)).Split(10).Split(20);
        Assert.Equal([(0L, 10L), (10, 20), (20, 30)], edit.Pieces.Select(p => (p.From, p.To)));
        edit = edit.Delete(1);
        Assert.Equal(Enumerable.Range(0, 10).Concat(Enumerable.Range(20, 10)).Select(i => (0, (long)i)), Pictures(edit));
        Assert.Equal((1, 20L), edit.At(10));
        Assert.Equal((0, 9L), edit.At(9));
        Assert.Equal((1, 29L), edit.At(1000));
        Assert.False(edit.GoesOn(1));
        Assert.Same(edit, edit.Split(10)); // there is a cut already
        Assert.Same(edit, edit.Split(0));
        Assert.Same(edit, edit.Split(20));
        Assert.Single(edit.Delete(0).Delete(0).Pieces); // one always stays
    }

    [Fact]
    public void An_end_can_be_pulled_out_again_but_not_beyond_the_recording()
    {
        var edit = Edit.Of(Made(seconds: 2)).Trim(0, end: false, 25).Trim(0, end: true, -20);
        Assert.Equal((25, 40), (edit.Pieces[0].From, edit.Pieces[0].To));
        Assert.Equal((0, 60), (edit.Trim(0, false, -500).Pieces[0].From, edit.Trim(0, true, 500).Pieces[0].To));
        Assert.Equal(1, edit.Trim(0, true, -500).Length);
        Assert.Equal(1, edit.Trim(0, false, 500).Length);
    }

    [Fact]
    public void Fades_stay_at_the_outer_ends_when_splitting()
    {
        var edit = Edit.Of(Made()).With(0, p => p with { FadeInSeconds = 1, FadeOutSeconds = 2 }).Split(1000);
        Assert.Equal([(1.0, 0.0), (0, 2)], edit.Pieces.Select(p => (p.FadeInSeconds, p.FadeOutSeconds)));
    }

    [Fact]
    public void Thousands_of_random_steps_always_add_up_and_can_all_be_undone()
    {
        var random = new Random(1);
        var first = Edit.Of(Made(seconds: 60)).Add(Made("b.mp4", 20));
        var history = new EditHistory(first);
        var all = new List<Edit> { first };
        for (int i = 0; i < 5000; i++)
        {
            var now = history.Current;
            int piece = random.Next(now.Pieces.Count);
            long place = random.NextInt64(-5, now.Length + 5);
            var next = random.Next(9) switch
            {
                0 or 1 or 2 => now.Split(place),
                3 => now.Delete(piece),
                4 => now.Trim(piece, random.Next(2) == 0, random.NextInt64(-200, 200)),
                5 => now.Move(piece, random.Next(-2, now.Pieces.Count + 2)),
                6 => now.With(piece, p => p with { Volume = random.Next(200) }),
                7 when now.Marks.Count < 10 => now.Add(new Caption(random.Next(2), random.NextInt64(-50, 2000), random.NextInt64(-50, 2000)) { Text = "x" }),
                _ => now.Remove(random.Next(-1, now.Marks.Count + 1)),
            };
            Assert.All(next.Pieces, p => Assert.True(p.From >= 0 && p.From < p.To && p.To <= next.LengthOf(p.Recording)));
            Assert.All(next.Marks, m => Assert.True(m.From >= 0 && m.From < m.To && m.To <= next.LengthOf(m.Recording)));
            Assert.Equal(next.Pieces.Sum(p => p.Length), next.Length);
            long at = random.NextInt64(next.Length);
            var (number, picture) = next.At(at);
            Assert.Equal(at, next.StartOf(number) + picture - next.Pieces[number].From);
            if (!ReferenceEquals(next, now)) all.Add(next);
            history.Change(next);
        }
        Assert.True(all.Count > 2000);
        for (int i = all.Count - 1; i >= 0; i--) { Assert.Same(all[i], history.Current); Assert.Equal(i > 0, history.CanUndo); history.Undo(); }
        for (int i = 0; i < all.Count; i++) { Assert.Same(all[i], history.Current); history.Redo(); }
        Assert.False(history.CanRedo);
    }

    [Fact]
    public void Pulling_at_a_slider_is_one_step_to_undo()
    {
        var history = new EditHistory(Edit.Of(Made()));
        for (int v = 99; v > 50; v--) history.Change(history.Current.With(0, p => p with { Volume = v }), "volume");
        history.Close();
        history.Change(history.Current.With(0, p => p with { Volume = 10 }), "volume");
        history.Undo();
        Assert.Equal(51, history.Current.Pieces[0].Volume);
        history.Undo();
        Assert.Equal(100, history.Current.Pieces[0].Volume);
        Assert.False(history.CanUndo);
    }

    [Fact]
    public void Marks_stay_with_their_place_in_the_recording()
    {
        var edit = Edit.Of(Made()).Add(new Caption(0, 300, 360) { Text = "x" });
        Assert.Equal([(0, 300L, 360L)], edit.Places());
        edit = edit.Split(100).Split(200).Delete(1); // 100 pictures before it are gone
        Assert.Equal([(0, 200L, 260L)], edit.Places());
        edit = edit.Split(230);
        Assert.Equal([(0, 200L, 230L), (0, 230L, 260L)], edit.Places());
        Assert.Equal([(0, 200L, 230L)], edit.Delete(2).Places());
        Assert.Empty(edit.Delete(2).Delete(1).Places());
    }

    [Fact]
    public void A_zoom_begins_and_ends_softly_and_never_leaves_the_picture()
    {
        var edit = Edit.Of(Made()).Add(new Zoom(0, 100, 200) { X = 0.95, Y = 0.1, Factor = 2 });
        Assert.Equal(Share.All, edit.ViewAt(0, 99));
        Assert.Equal(Share.All, edit.ViewAt(0, 100));
        Assert.Equal(Share.All, edit.ViewAt(0, 199));
        Assert.Equal(new Share(0.5, 0, 0.5, 0.5), edit.ViewAt(0, 150));
        double before = 1;
        for (int i = 100; i <= 115; i++)
        {
            var view = edit.ViewAt(0, i);
            Assert.True(view.Width <= before && view.X >= 0 && view.Y >= 0 && view.Right <= 1.0000001 && view.Bottom <= 1.0000001);
            Assert.True(before - view.Width < 0.06, "no jump");
            before = view.Width;
        }
        Assert.Equal(0.5, before, 6);
    }

    [Fact]
    public void A_place_seen_through_a_zoom_is_moved_and_enlarged()
    {
        var seen = new Share(0.5, 0.25, 0.1, 0.1).SeenThrough(new Share(0.5, 0, 0.5, 0.5));
        Assert.Equal((0, 0.5, 0.2, 0.2), (seen.X, seen.Y, Math.Round(seen.Width, 9), Math.Round(seen.Height, 9)));
    }

    [Fact]
    public void Quick_saving_only_makes_pieces_shorter()
    {
        var keys = new long[][] { [0, 60, 120, 180, 240, 300] };
        var edit = Edit.Of(Made(seconds: 10)).Split(50).Split(130).Split(170).Split(200);
        Assert.Equal(edit.Pieces, edit.ForQuickSave(keys)!.Pieces); // everything goes on: nothing to cut
        var cut = edit.Delete(1).ForQuickSave(keys)!; // 0-50, then 130-170 without a key picture inside, 170-200, 200-300
        Assert.Equal([(0L, 50L), (180, 200), (200, 300)], cut.Pieces.Select(p => (p.From, p.To)));
        Assert.Null(Edit.Of(Made(seconds: 10)).Split(10).Split(40).Delete(0).Delete(1).ForQuickSave(keys));

        var random = new Random(2);
        for (int i = 0; i < 300; i++)
        {
            for (int k = 0; k < 6; k++) edit = random.Next(3) switch { 0 => edit.Split(random.NextInt64(edit.Length)), 1 => edit.Delete(random.Next(edit.Pieces.Count)), _ => edit.Move(random.Next(edit.Pieces.Count), random.Next(edit.Pieces.Count)) };
            if (edit.ForQuickSave(keys) is not { } quick) { edit = Edit.Of(Made(seconds: 10)); continue; }
            var allowed = Pictures(edit).ToHashSet();
            Assert.All(Pictures(quick), p => Assert.Contains(p, allowed)); // nothing comes back that was cut out
            for (int n = 0; n < quick.Pieces.Count; n++) Assert.True(quick.GoesOn(n) || keys[0].Contains(quick.Pieces[n].From));
            if (edit.Length < 60) edit = Edit.Of(Made(seconds: 10));
        }
    }

    [Fact]
    public void What_quick_saving_leaves_out_is_known()
    {
        var edit = Edit.Of(Made(seconds: 10)).Split(70).Split(100).Split(115).Split(200).Delete(1); // 0-70, 100-115, 115-200, 200-300
        long[] keys = [0, 60, 120, 180, 240];
        var quick = edit.ForQuickSave([keys])!;
        Assert.Equal([(0L, 70L), (120, 200), (200, 300)], quick.Pieces.Select(p => (p.From, p.To)));
        Assert.Equal([(70L, 85L), (85, 90)], edit.LostIn(quick)); // the second completely, and the beginning of the third
        Assert.Empty(edit.LostIn(edit));
    }

    [Fact]
    public void Quick_saving_says_why_it_is_not_possible()
    {
        var edit = Edit.Of(Made());
        Assert.Null(edit.NoQuickSave());
        var with = edit.Add(new Zoom(0, 10, 20));
        Assert.Contains("zooms", with.NoQuickSave());
        Assert.Null(with.Split(30).Delete(0).NoQuickSave()); // the zoom is not in the result any more
        var camera = Edit.Of(Made() with { CameraFile = "c.mp4" });
        Assert.Contains("camera", camera.NoQuickSave());
        Assert.Null(camera.With(0, p => p with { ShowCamera = false }).NoQuickSave());
    }

    [Theory]
    [InlineData(29.97, 30)]
    [InlineData(60, 60)]
    [InlineData(144, 60)]
    [InlineData(0.2, 1)]
    public void Pictures_per_second_come_from_the_first_recording(double recorded, int expected) => Assert.Equal(expected, Edit.Of(Made(fps: recorded)).Fps);

    // The file it is saved in

    private static readonly string Folder = Path.Combine(Path.GetTempPath(), "SteadyRec tests");

    private static Edit Everything() => Edit.Of(Made(Path.Combine(Folder, "a.mp4"))).Add(Made(Path.Combine(Folder, "sub", "b.mp4"), 20)).Split(77)
        .With(0, p => p with { Volume = 30, SpeakerVolume = 40, MicrophoneVolume = 150, FadeInSeconds = 0.5, FadeOutSeconds = 1.5, ShowCamera = false, CameraPlace = CameraPlace.TopLeft, CameraPercent = 33 })
        .Add(new Zoom(0, 3, 90) { X = 0.4, Y = 0.6, Factor = 2 }).Add(new Caption(1, 5, 50) { Text = "Größe \"ő\" 漢字\nzwei", X = 0.3, Y = 0.2, Size = 0.06 }).Add(new Cover(0, 1, 5) { Area = new(0.1, 0.2, 0.3, 0.4) });

    [Fact]
    public void An_edit_is_the_same_after_saving_and_opening()
    {
        Directory.CreateDirectory(Folder);
        string path = Path.Combine(Folder, "a.edit.json");
        try
        {
            var edit = Everything();
            ProjectFile.Save(path, edit);
            Assert.DoesNotContain(Folder.Replace("\\", "\\\\"), File.ReadAllText(path)); // the folder can be moved as a whole
            var project = ProjectFile.Load(path);
            Assert.Equal(edit.Recordings.Select(r => (r.File, r.Bytes, r.Seconds)), project.Recordings.Select(r => (r.File, r.Bytes, r.Seconds)));
            var again = project.ToEdit(edit.Recordings);
            Assert.Equal(edit.Pieces, again.Pieces);
            Assert.Equal(edit.Marks, again.Marks);
            Assert.Equal((edit.Fps, edit.Width, edit.Height), (again.Fps, again.Width, again.Height));
        }
        finally { Directory.Delete(Folder, true); }
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("not json")]
    [InlineData("""{"Fps":30,"Width":10,"Height":10,"Recordings":[],"Pieces":[]}""")]
    [InlineData("""{"Fps":30,"Width":10,"Height":10,"Recordings":[null],"Pieces":[{"Recording":0,"From":0,"To":5}]}""")]
    [InlineData("""{"Fps":30,"Width":10,"Height":10,"Recordings":[{"File":"a.mp4"}],"Pieces":[null]}""")]
    [InlineData("""{"Fps":0,"Width":10,"Height":10,"Recordings":[{"File":"a.mp4"}],"Pieces":[{"Recording":0,"From":0,"To":5}]}""")]
    [InlineData("""{"Fps":30,"Width":10,"Height":10,"Recordings":[{"File":"a.mp4"}],"Pieces":[{"Recording":0,"From":0,"To":5}],"Marks":[{"$type":"blur"}]}""")]
    [InlineData("""{"Version":2,"Fps":30}""")]
    public void A_damaged_file_is_refused_with_a_message(string content)
    {
        string path = Path.GetTempFileName();
        try { File.WriteAllText(path, content); Assert.Throws<InvalidDataException>(() => ProjectFile.Load(path)); }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Values_that_make_no_sense_are_put_right()
    {
        var project = new ProjectFile
        {
            Fps = 30, Width = 100, Height = 100, Recordings = [new("a.mp4", 1, 10)],
            Pieces = [new(0, -5, 5000) { Volume = 9999, CameraPercent = -3, FadeInSeconds = double.NaN, CameraPlace = (CameraPlace)77 }, new(4, 0, 5), new(0, 900, 950)],
            Marks = [new Zoom(0, -10, 99999) { Factor = double.NaN, X = 7 }, new Caption(0, 5, 2) { Text = null! }, new Cover(3, 0, 5), new Cover(0, 0, 5) { Area = new(5, double.NaN, -1, 9) }],
        };
        var edit = project.ToEdit([Made(seconds: 10)]);
        Assert.Equal([new Piece(0, 0, 300) { Volume = 200, CameraPercent = 10 }], edit.Pieces);
        Assert.Equal(3, edit.Marks.Count);
        Assert.All(edit.Marks, m => Assert.True(m.From >= 0 && m.From < m.To && m.To <= 300));
        var area = ((Cover)edit.Marks[2]).Area;
        Assert.True(area is { X: >= 0, Y: >= 0, Width: > 0, Height: > 0 } && area.Right <= 1 && area.Bottom <= 1);
    }
}
