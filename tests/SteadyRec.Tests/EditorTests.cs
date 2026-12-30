using System.Runtime.ExceptionServices;
using System.Windows;
using SteadyRec.App;
using SteadyRec.Core;
using SteadyRec.Core.Editing;
using Xunit;

namespace SteadyRec.Tests;

/// <summary>What the mouse does in the timeline and in the picture, without a window and without the real mouse.</summary>
public sealed class EditorTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("SteadyRec").FullName;
    public void Dispose() => Directory.Delete(_folder, true);

    // WPF wants a thread of its own kind.
    private static void OnWindowThread(Action body)
    {
        Exception? failure = null;
        var thread = new Thread(() => { try { body(); } catch (Exception e) { failure = e; } });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private EditorModel Model(Edit? edit = null)
    {
        string file = Path.Combine(_folder, "a.mp4");
        return new(file, ProjectFile.PathFor(file), edit ?? Edit.Of(new Recording { File = file, Bytes = 1, Seconds = 30, Width = 1920, Height = 1080, Fps = 30, HasSound = true }));
    }

    /// <summary>900 pictures in 900 units: one unit is one picture. The rows begin at 88.</summary>
    private static Timeline Shown(EditorModel model)
    {
        var line = new Timeline { Model = model };
        line.Sought += p => model.Position = p;
        line.Measure(new Size(1000, 400));
        line.Arrange(new Rect(0, 0, 1000, line.DesiredSize.Height));
        return line;
    }

    private static Point At(double picture, double y = 50) => new(88 + picture, y);
    private static void Drag(Timeline line, Point from, params Point[] to) { line.Press(from); foreach (var p in to) line.Pull(p); line.Release(); }
    private static List<(long, long)> Pieces(EditorModel model) => [.. model.Edit.Pieces.Select(p => (p.From, p.To))];

    [Fact]
    public void Clicking_puts_the_line_there_and_selects() => OnWindowThread(() =>
    {
        using var model = Model();
        var line = Shown(model);
        Drag(line, At(300.4, 10));
        Assert.Equal(300, model.Position);
        model.Split();
        Assert.Equal(1, model.SelectedPiece);
        Drag(line, At(100));
        Assert.Equal((0, 100L), (model.SelectedPiece, model.Position));
        Drag(line, At(500), At(502)); // a trembling hand is not a drag
        Assert.Equal((1, 502L - 2), (model.SelectedPiece, model.Position));
        Drag(line, At(10, 10), At(200, 10), At(5000, 10), At(-50, 10));
        Assert.Equal(0, model.Position);
    });

    [Fact]
    public void Pulling_at_the_ends_trims_and_is_one_step_to_undo() => OnWindowThread(() =>
    {
        using var model = Model();
        var line = Shown(model);
        model.Position = 300;
        model.Split();
        Drag(line, At(297), At(280), At(250), At(247)); // the end of the first
        Assert.Equal([(0L, 250L), (300, 900)], Pieces(model));
        Assert.Equal(249, model.Position); // its last picture is shown
        double unit = 900.0 / 850;
        Drag(line, At(253 * unit), At(260 * unit), At(303 * unit)); // the beginning of the second
        Assert.Equal([(0L, 250L), (350, 900)], Pieces(model));
        Assert.Equal(250, model.Position);
        model.Undo();
        Assert.Equal([(0L, 250L), (300, 900)], Pieces(model));
        model.Undo();
        Assert.Equal([(0L, 300L), (300, 900)], Pieces(model));
        model.Redo();
        Drag(line, At(247 * unit), At(5000)); // out again, but not beyond the recording
        Assert.Equal((0L, 900L), Pieces(model)[0]);
    });

    [Fact]
    public void Pulling_at_the_middle_changes_the_order() => OnWindowThread(() =>
    {
        using var model = Model();
        var line = Shown(model);
        foreach (long cut in new[] { 200, 500 }) { model.Position = cut; model.Split(); }
        Drag(line, At(100), At(300), At(420));
        Assert.Equal([(200L, 500L), (0, 200), (500, 900)], Pieces(model));
        Assert.Equal(1, model.SelectedPiece);
        Drag(line, At(700), At(20));
        Assert.Equal([(500L, 900L), (200, 500), (0, 200)], Pieces(model));
        Drag(line, At(100), At(180)); // not far enough to pass the next one
        Assert.Equal([(500L, 900L), (200, 500), (0, 200)], Pieces(model));
        Drag(line, At(100), At(890));
        Assert.Equal([(200L, 500L), (0, 200), (500, 900)], Pieces(model));
    });

    [Fact]
    public void Marks_can_be_moved_and_made_longer() => OnWindowThread(() =>
    {
        using var model = Model();
        var line = Shown(model);
        model.Position = 300;
        model.AddMark((r, from, to) => new Caption(r, from, to) { Text = "x" }, 3);
        Assert.Equal((300L, 390L), (model.Mark!.From, model.Mark.To));
        Drag(line, At(340, 100), At(350, 100), At(440, 100));
        Assert.Equal((400L, 490L), (model.Mark.From, model.Mark.To));
        Drag(line, At(488, 100), At(588, 100));
        Drag(line, At(402, 100), At(352, 100));
        Assert.Equal((350L, 590L), (model.Mark.From, model.Mark.To));
        Drag(line, At(450, 100), At(-5000, 100));
        Assert.Equal((0L, 240L), (model.Mark.From, model.Mark.To));
        model.Delete();
        Assert.Empty(model.Edit.Marks);
        Assert.Equal(0, model.SelectedPiece);
    });

    [Fact]
    public void Things_in_the_picture_can_be_pulled_at() => OnWindowThread(() =>
    {
        using var model = Model();
        model.AddMark((r, from, to) => new Zoom(r, from, to) { Factor = 2 }, 3); // its part is the middle half
        Assert.Equal(Grip.Left | Grip.Top, model.GripAt(new(0.25, 0.25), 0.01, 0.01));
        Assert.True(model.Press(new(0.5, 0.5), 0.01, 0.01));
        model.Pull(new(0.6, 0.5));
        model.Pull(new(0.9, 0.4));
        model.Release();
        Assert.Equal(new Share(0.5, 0.15, 0.5, 0.5), Rounded(((Zoom)model.Mark!).Part));
        model.Press(new(0.5, 0.65), 0.01, 0.01); // lower left corner
        model.Pull(new(0.6, 0.55));
        model.Release();
        Assert.Equal(new Share(0.6, 0.15, 0.4, 0.4), Rounded(((Zoom)model.Mark).Part));

        Assert.False(model.Press(new(0.1, 0.9), 0.01, 0.01)); // beside it: nothing is selected any more
        Assert.False(model.IsMark);
        model.AddMark((r, from, to) => new Cover(r, from, to) { Area = new(0.1, 0.1, 0.2, 0.2) }, null);
        Assert.Equal(900, model.Mark!.To); // a box stays to the end of the piece
        model.Press(new(0.3, 0.2), 0.01, 0.01);
        model.Pull(new(0.5, 0.9));
        model.Release();
        Assert.Equal(new Share(0.1, 0.1, 0.4, 0.2), Rounded(((Cover)model.Mark).Area));

        model.AddMark((r, from, to) => new Caption(r, from, to) { Text = "Hello" }, 3);
        model.SelectedMark = -1;
        Assert.True(model.Press(new(0.5, 0.88), 0.01, 0.01)); // the caption lies above the others
        model.Pull(new(0.3, 0.38));
        model.Release();
        var caption = (Caption)model.Mark!;
        Assert.Equal((0.3, 0.38), (Math.Round(caption.X, 2), Math.Round(caption.Y, 2)));
        int steps = 0;
        while (model.CanUndo) { model.Undo(); steps++; }
        Assert.Equal(7, steps);
    });

    private static Share Rounded(Share s) => new(Math.Round(s.X, 6), Math.Round(s.Y, 6), Math.Round(s.Width, 6), Math.Round(s.Height, 6));

    [Fact]
    public void Frames_never_leave_the_picture() 
    {
        var random = new Random(4);
        for (int i = 0; i < 5000; i++)
        {
            var before = new Share(random.NextDouble(), random.NextDouble(), random.NextDouble(), random.NextDouble()).Inside(1 / 3.0);
            var square = before with { Height = before.Width, Y = Math.Min(before.Y, 1 - before.Width) };
            var grip = (Grip)random.Next(1, 17);
            double dx = random.NextDouble() * 4 - 2, dy = random.NextDouble() * 4 - 2;
            foreach (var f in new[] { FrameDrag.Free(before, grip, dx, dy, 0.01), FrameDrag.SameShape(square, grip, dx, dy, 1 / 3.0) })
                Assert.True(f.X >= -1e-9 && f.Y >= -1e-9 && f.Right <= 1 + 1e-9 && f.Bottom <= 1 + 1e-9 && f.Width >= 0.0099 && f.Height >= 0.0099, $"{before} {grip} {dx} {dy} -> {f}");
        }
    }

    [Fact]
    public void Deleting_a_piece_leaves_the_line_where_it_was_cut() => OnWindowThread(() =>
    {
        using var model = Model();
        foreach (long cut in new[] { 200, 500 }) { model.Position = cut; model.Split(); }
        model.SelectedPiece = 1;
        model.Position = 350;
        model.Delete();
        Assert.Equal((200L, 600L, 1), (model.Position, model.Edit.Length, model.SelectedPiece));
        model.Delete();
        Assert.Equal((199L, 200L, 0), (model.Position, model.Edit.Length, model.SelectedPiece));
        Assert.False(model.CanDelete);
    });

    [Fact]
    public void The_edit_is_kept_in_a_file_and_only_when_something_was_done() => OnWindowThread(() =>
    {
        string project = Path.Combine(_folder, "a.edit.json");
        Model().Dispose();
        Assert.False(File.Exists(project));
        var model = Model();
        model.Position = 100;
        model.Split();
        model.Volume = 50;
        model.Dispose();
        var saved = ProjectFile.Load(project);
        Assert.Equal([(0L, 100L, 100), (100, 900, 50)], saved.Pieces.Select(p => (p.From, p.To, p.Volume)));
    });

    [Theory]
    [InlineData(0, "00:00.0")]
    [InlineData(29, "00:00.9")]
    [InlineData(30 * 75 + 15, "01:15.5")]
    [InlineData(30 * 3725, "1:02:05.0")]
    public void Times_are_easy_to_read(long picture, string expected) => Assert.Equal(expected, EditorModel.Clock(picture, 30));
}
