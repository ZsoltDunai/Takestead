using System.Diagnostics;
using Takestead.Capture;
using Takestead.Core;
using Takestead.Core.Editing;
using Takestead.Editing;

namespace Takestead.Proof;

/// <summary>Edits numbered videos, saves them and reads everything back: is every picture, beep and box where it belongs?</summary>
internal static class EditTest
{
    private static bool _good = true;

    private static void Say(bool good, string text)
    {
        _good &= good;
        Console.WriteLine($"  {(good ? "ok   " : "WRONG")} {text}");
    }

    /// <param name="video">From "numbered --separate".</param>
    public static int Run(string part, string video, string folder)
    {
        Directory.CreateDirectory(folder);
        switch (part)
        {
            case "cuts": Cuts(video, folder); break;
            case "sound": SoundAndCamera(video, folder); break;
            case "marks": Marks(video, folder); break;
            case "quick": Quick(video, folder); break;
            case "foreign": Foreign(video, folder); break;
            case "long": Long(video, folder); break;
            case "stop": Stop(video, folder); break;
            default: throw new ArgumentException("Parts: cuts, sound, marks, quick, foreign, long, stop");
        }
        return _good ? 0 : 1;
    }

    private static double Save(Edit edit, string path)
    {
        var watch = Stopwatch.StartNew();
        Exporter.Save(edit, path, Exporter.BitrateFor(edit), null, CancellationToken.None);
        Console.WriteLine($"  saved {edit.Seconds:0.0} s in {watch.Elapsed.TotalSeconds:0.0} s ({edit.Seconds / watch.Elapsed.TotalSeconds:0.0} times real time), {new FileInfo(path).Length / 1e6:0.0} MB");
        return watch.Elapsed.TotalSeconds;
    }

    private static List<long> Expected(Edit edit) => [.. edit.Pieces.SelectMany(p => Enumerable.Range(0, (int)p.Length).Select(i => p.From + i))];

    private static void ComparePictures(string what, List<long> expected, List<long> found)
    {
        int wrong = expected.Zip(found).Count(p => p.First != p.Second);
        Say(expected.Count == found.Count && wrong == 0, $"{what}: {found.Count} of {expected.Count} pictures, {wrong} in the wrong place" + (wrong > 0 ? $"; first at {expected.Zip(found).TakeWhile(p => p.First == p.Second).Count()}: {string.Join(", ", expected.Zip(found).Where(p => p.First != p.Second).Take(6).Select(p => $"{p.Second} instead of {p.First}"))}" : ""));
    }

    /// <summary>Where the beeps of a recording are in the result. Only those that are in it from their beginning.</summary>
    private static List<double> BeepsOf(Edit edit, double offset)
    {
        var all = new List<double>();
        for (int i = 0; i < edit.Pieces.Count; i++)
        {
            var p = edit.Pieces[i];
            double from = p.From / (double)edit.Fps, to = p.To / (double)edit.Fps, start = edit.StartOf(i) / (double)edit.Fps;
            for (double t = Math.Ceiling(from - offset) + offset; t < to - 0.03; t++) if (t > from + 0.006 || edit.GoesOn(i)) all.Add(start + t - from);
        }
        return all;
    }

    private static void CompareBeeps(string what, List<double> expected, List<(double At, double Loud, int Tone)> found, int tone)
    {
        var mine = found.Where(f => f.Tone == tone).ToList();
        var off = expected.Select(e => mine.Count == 0 ? double.PositiveInfinity : mine.Select(f => (f.At - e) * 1000).MinBy(Math.Abs)).ToList();
        double worst = off.Count == 0 ? 0 : off.Max(Math.Abs);
        Say(worst < 2, $"{what}: {expected.Count} beeps, the worst {worst:0.00} ms from where it belongs");
    }

    private static Edit ManyCuts(Recording recording, Piece usual, int seed)
    {
        var random = new Random(seed);
        var edit = Edit.Of(recording, usual);
        for (int i = 0; i < 24; i++) edit = edit.Split(random.NextInt64(1, edit.Length));
        for (int i = 0; i < 6; i++) edit = edit.Delete(random.Next(edit.Pieces.Count));
        for (int i = 0; i < 6; i++) edit = edit.Move(random.Next(edit.Pieces.Count), random.Next(edit.Pieces.Count));
        return edit;
    }

    private static void Cuts(string video, string folder)
    {
        Console.WriteLine("Cuts, the whole recording as one sound");
        var (recording, usual) = RecordingFiles.Open(video);
        var edit = ManyCuts(recording with { SpeakerFile = null, MicrophoneFile = null, CameraFile = null }, usual, 3);
        string path = Path.Combine(folder, "cuts.mp4");
        Save(edit, path);
        Say(edit.Pieces.Count >= 18, $"{edit.Pieces.Count} pieces in another order");
        ComparePictures("video", Expected(edit), Numbered.Read(path));
        var beeps = Numbered.Beeps(path);
        CompareBeeps("first sound", BeepsOf(edit, 0), beeps, 1000);
        CompareBeeps("second sound", BeepsOf(edit, 0.5), beeps, 2000);
        var index = Mp4File.Open(path);
        Say(index.Video!.Count == edit.Length, $"{index.Video.Count} pictures are in the file, none is hidden");
        Say(Math.Abs(index.Video!.Length / 1e7 - edit.Seconds) < 0.002 && Math.Abs(index.Sound!.Length / 1e7 - edit.Seconds) < 0.05, $"length: video {index.Video.Length / 1e7:0.000} s, sound {index.Sound!.Length / 1e7:0.000} s, wanted {edit.Seconds:0.000} s");
    }

    private static void SoundAndCamera(string video, string folder)
    {
        Console.WriteLine("Separate sounds, camera and a second recording");
        var (recording, usual) = RecordingFiles.Open(video);
        Say(recording is { SpeakerFile: not null, MicrophoneFile: not null, CameraFile: not null }, "sounds and camera were found next to the recording");
        var edit = ManyCuts(recording, usual with { SpeakerVolume = 50, MicrophoneVolume = 100, CameraPercent = 50, CameraPlace = CameraPlace.BottomLeft }, 4);
        int quiet = edit.Pieces.Count / 2;
        edit = edit.With(quiet, p => p with { MicrophoneVolume = 0 });
        edit = edit.Add(recording with { SpeakerFile = null, MicrophoneFile = null, CameraFile = null }, usual).Trim(edit.Pieces.Count, end: true, by: -edit.LengthOf(0) + 90);
        string path = Path.Combine(folder, "sound.mp4");
        Save(edit, path);
        // The camera covers the lower left quarter, the numbers are at the top.
        ComparePictures("video", Expected(edit), Numbered.Read(path));
        var corner = CanvasFit.Corner(CameraPlace.BottomLeft, 0.5, 960, 540, 1920, 1080);
        var camera = Numbered.Read(path, new Rectangle(corner.X, corner.Y, corner.Width, corner.Height));
        int with = (int)(edit.Length - edit.Pieces[^1].Length);
        ComparePictures("camera", Expected(edit)[..with], camera[..Math.Min(with, camera.Count)]);
        Say(camera[with..].All(n => n < 0), "no camera in the second recording");

        var beeps = Numbered.Beeps(path);
        var silent = edit with { Pieces = edit.Pieces.RemoveAt(quiet) };
        CompareBeeps("PC sound", BeepsOf(edit, 0), beeps, 1000);
        double from = edit.StartOf(quiet) / 30.0, to = from + edit.Pieces[quiet].Length / 30.0;
        CompareBeeps("microphone", BeepsOf(edit, 0.5).Where(t => t < from - 0.01 || t > to + 0.01).ToList(), beeps, 2000);
        Say(!beeps.Any(b => b.Tone == 2000 && b.At > from + 0.06 && b.At < to - 0.01), "the microphone is silent in the piece where it was turned off");
        double pc = Middle(beeps.Where(b => b.Tone == 1000 && b.At < with / 30.0).Select(b => b.Loud)), voice = Middle(beeps.Where(b => b.Tone == 2000 && b.At < with / 30.0).Select(b => b.Loud)), one = 12000 / 32768.0;
        Say(Math.Abs(pc - one / 2) < 0.02 && Math.Abs(voice - one) < 0.03, $"volumes: PC {pc / one * 100:0}% (wanted 50), microphone {voice / one * 100:0}% (wanted 100)");
    }

    private static double Middle(IEnumerable<double> values) => values.Order().ToList() is { Count: > 0 } all ? all[all.Count / 2] : 0;

    private static void Marks(string video, string folder)
    {
        Console.WriteLine("Zoom, caption and box: is what is shown the same as what is saved?");
        var (recording, usual) = RecordingFiles.Open(video);
        var edit = Edit.Of(recording, usual).Split(200).Split(500).Delete(1).Split(420) with { };
        edit = edit.Add(new Zoom(0, 30, 120) { X = 0.3, Y = 0.3, Factor = 2 }).Add(new Caption(0, 60, 180) { Text = "Press \"Save\" – then wait: äöü ő 漢字" })
            .Add(new Cover(0, 20, 150) { Area = new(0.3, 0.3, 0.123, 0.0777) }).Add(new Zoom(0, 520, 700) { X = 0.9, Y = 0.8, Factor = 3 });
        edit = edit.Trim(edit.Pieces.Count - 1, end: true, by: -(edit.Length - 480));
        string path = Path.Combine(folder, "marks.mp4");
        Save(edit, path);

        using var graphics = new GraphicsDevice(Screens.All()[0].Handle);
        using var painter = new Painter(graphics, edit.Width, edit.Height);
        using var readers = new Readers(graphics, recording);
        using var reading = graphics.Device.CreateTexture2D(new Vortice.Direct3D11.Texture2DDescription { Width = 1920, Height = 1080, MipLevels = 1, ArraySize = 1, Format = Vortice.DXGI.Format.NV12, SampleDescription = new(1, 0), Usage = Vortice.Direct3D11.ResourceUsage.Staging, CPUAccessFlags = Vortice.Direct3D11.CpuAccessFlags.Read });
        var places = new[] { 10, 25, 35, 40, 60, 90, 115, 130, 160, 190, 205, 225, 300, 400, 460 };
        double worst = 0, sum = 0;
        int covered = 0, seen = 0;
        foreach (int place in places)
        {
            var (number, picture) = edit.At(place);
            readers.Show(Readers.TimeIn(edit, picture), true);
            painter.Paint(edit, edit.Pieces[number], picture, readers.Video.Picture, readers.Camera?.Picture);
            byte[] shown = Pixels(graphics, reading, painter.Canvas), saved = Numbered.Decode($"-ss {(place - 0.5) / 30:0.0000} -i \"{path}\" -frames:v 1 -f rawvideo -pix_fmt nv12 -");
            if (saved.Length != shown.Length) saved = Numbered.Decode($"-i \"{path}\" -vf select=eq(n\\,{place}) -frames:v 1 -f rawvideo -pix_fmt nv12 -");
            double error = 0;
            for (int i = 0; i < shown.Length; i++) error += Math.Abs(shown[i] - saved[i]);
            error /= shown.Length;
            if (error >= 2) Console.WriteLine($"        picture {place}: {error:0.00}");
            worst = Math.Max(worst, error);
            sum += error;
            if (edit.MarksAt<Cover>(0, picture).FirstOrDefault() is not { } cover) continue;
            var area = cover.Area.SeenThrough(edit.ViewAt(0, picture));
            int l = Math.Max(0, (int)Math.Floor(area.X * 1920)), t = Math.Max(0, (int)Math.Floor(area.Y * 1080)), r = Math.Min(1920, (int)Math.Ceiling(area.Right * 1920)), b = Math.Min(1080, (int)Math.Ceiling(area.Bottom * 1080));
            for (int y = t; y < b; y++) for (int x = l; x < r; x++) { seen++; if (Math.Abs(shown[y * 1920 + x] - 16) <= 1 && Math.Abs(saved[y * 1920 + x] - 16) <= 6) covered++; }
        }
        Say(worst < 2, $"{places.Length} pictures: usual difference {sum / places.Length:0.00} of 255, worst {worst:0.00} (that is the encoder)");
        Say(seen > 100_000 && covered == seen, $"the box hides everything under it: {covered} of {seen} pixels are black");
        Say(Numbered.Read(path).Take(20).SequenceEqual(Enumerable.Range(0, 20).Select(i => (long)i)), "pictures before the first zoom are readable and right");
    }

    private static unsafe byte[] Pixels(GraphicsDevice graphics, Vortice.Direct3D11.ID3D11Texture2D reading, Vortice.Direct3D11.ID3D11Texture2D from)
    {
        graphics.Context.CopyResource(reading, from);
        var map = graphics.Context.Map(reading, 0, Vortice.Direct3D11.MapMode.Read);
        var all = new byte[1920 * 1080 * 3 / 2];
        for (int y = 0; y < 1620; y++) new ReadOnlySpan<byte>((byte*)map.DataPointer + y * map.RowPitch, 1920).CopyTo(all.AsSpan(y * 1920));
        graphics.Context.Unmap(reading, 0);
        return all;
    }

    private static void Quick(string video, string folder)
    {
        Console.WriteLine("Saving without encoding");
        var (recording, usual) = RecordingFiles.Open(video);
        var edit = Edit.Of(recording with { CameraFile = null }, usual).Split(100).Split(400).Delete(1).Split(700).Move(2, 1);
        var quick = new QuickSave();
        var (plan, reason) = quick.Plan(edit);
        if (plan is null) { Say(false, $"not possible: {reason}"); return; }
        Say(plan.Pieces.Zip(edit.Pieces).All(p => p.First.From >= p.Second.From && p.First.From < p.Second.From + 2 * edit.Fps && p.First.To == p.Second.To), $"pieces only got shorter, together by {(edit.Length - plan.Length) / (double)edit.Fps:0.00} s");
        string path = Path.Combine(folder, "quick.mp4");
        var watch = Stopwatch.StartNew();
        quick.Save(plan, path, null, CancellationToken.None);
        Console.WriteLine($"  saved {plan.Seconds:0.0} s in {watch.Elapsed.TotalSeconds:0.00} s ({plan.Seconds / watch.Elapsed.TotalSeconds:0} times real time)");
        ComparePictures("video", Expected(plan), Numbered.Read(path));
        var beeps = Numbered.Beeps(path);
        CompareBeeps("first sound", BeepsOf(plan, 0), beeps, 1000);
        CompareBeeps("second sound", BeepsOf(plan, 0.5), beeps, 2000);
        string[] before = Sums(video), after = Sums(path);
        Say(Expected(plan).Select(n => before[n]).SequenceEqual(after), $"all {after.Length} pictures are identical to the recording, bit by bit");
        // MP4 can hide pictures instead of removing them. Then whoever gets the file could bring back what was cut out.
        int inside = Mp4File.Open(path).Video!.Count;
        Say(inside == plan.Length && new FileInfo(path).Length < plan.Seconds / recording.Seconds * recording.Bytes * 1.3 + 1e6, $"{inside} pictures are in the file, none is hidden");
        Say(quick.Plan(edit.Add(new Caption(0, 0, 50) { Text = "x" })).Reason is not null, "with a caption it says that it is not possible");
    }

    /// <summary>A file as other programs write them: smaller, pictures out of order, an "edit list", mono sound at another rate.</summary>
    private static void Foreign(string video, string folder)
    {
        Console.WriteLine("A file from another program, behind a recording");
        string foreign = Path.Combine(folder, "foreign.mp4");
        Numbered.Decode($"-y -t 20 -i \"{video}\" -vf scale=1280:720 -c:v libx264 -preset veryfast -bf 3 -c:a aac -ar 44100 -ac 1 \"{foreign}\"");
        var index = Mp4File.Open(foreign);
        Say(!index.Video!.InOrder && index.Sound!.Correction < 0 && index.Sound.Scale == 44100, $"it really is different: pictures out of order, sound {index.Sound!.Scale} Hz that begins {-index.Sound.Correction / 1e4:0.0} ms early");
        var (recording, usual) = RecordingFiles.Open(video);
        var (other, otherUsual) = RecordingFiles.Open(foreign);
        Say(Edit.Of(other).Length == 600, $"{Edit.Of(other).Length} pictures in 20 s: none is lost at the end");
        var edit = Edit.Of(recording with { SpeakerFile = null, MicrophoneFile = null, CameraFile = null }, usual).Trim(0, true, -1500).Add(other, otherUsual).Split(500).Split(700).Delete(2).Split(720).Move(3, 1);
        string path = Path.Combine(folder, "joined.mp4");
        Save(edit, path);
        ComparePictures("video", Expected(edit), Numbered.Read(path));
        var beeps = Numbered.Beeps(path);
        CompareBeeps("first sound", BeepsOf(edit, 0), beeps, 1000);
        CompareBeeps("second sound", BeepsOf(edit, 0.5), beeps, 2000);
        Say(new QuickSave().Plan(edit).Reason is not null, $"quick save is refused: {new QuickSave().Plan(edit).Reason}");
        foreach (var (name, arguments) in new[] { ("H.265", "-c:v libx265 -x265-params log-level=error -preset ultrafast -an"), ("no video", "-vn -c:a aac"), ("MP3 sound", "-c:v copy -c:a libmp3lame") })
        {
            string bad = Path.Combine(folder, "bad.mp4");
            Numbered.Decode($"-y -t 1 -i \"{video}\" {arguments} \"{bad}\"");
            string? said = null;
            try { RecordingFiles.Open(bad); } catch (InvalidDataException e) { said = e.Message; }
            Say(said is not null, $"{name}: \"{said}\"");
        }
    }

    private static void Long(string video, string folder)
    {
        Console.WriteLine("Saving a long recording without encoding");
        string all = Path.Combine(folder, "long.mp4");
        Numbered.Decode($"-y -stream_loop 9 -i \"{video}\" -c copy \"{all}\"");
        var watch = Stopwatch.StartNew();
        var (recording, usual) = RecordingFiles.Open(all);
        Console.WriteLine($"  opened {recording.Seconds / 60:0} minutes, {recording.Bytes / 1e9:0.0} GB, in {watch.Elapsed.TotalSeconds:0.0} s");
        var edit = Edit.Of(recording, usual).Split(5000).Split(9000).Delete(1).Trim(0, false, 100);
        var quick = new QuickSave();
        string path = Path.Combine(folder, "long-saved.mp4");
        var plan = quick.Plan(edit).Edit!;
        // Each part of the work alone, to see what takes the time.
        watch.Restart();
        using (var mixer = new Mixer()) { var some = new float[9600]; for (long at = 0; at < plan.SampleOf(plan.Length); at += 4800) mixer.Read(plan, at, some); }
        Console.WriteLine($"  reading and mixing the sound alone: {watch.Elapsed.TotalSeconds:0.0} s");
        watch.Restart();
        quick.Save(plan with { Recordings = [recording with { HasSound = false }] }, path, null, CancellationToken.None);
        Console.WriteLine($"  copying the pictures alone: {watch.Elapsed.TotalSeconds:0.0} s ({recording.Bytes / 1e6 / watch.Elapsed.TotalSeconds:0} MB/s)");
        var used = Process.GetCurrentProcess().TotalProcessorTime;
        watch.Restart();
        quick.Save(plan, path, null, CancellationToken.None);
        double seconds = watch.Elapsed.TotalSeconds;
        Console.WriteLine($"  everything together: {seconds:0.0} s, processor busy for {(Process.GetCurrentProcess().TotalProcessorTime - used).TotalSeconds:0.0} s");
        Say(edit.Seconds / seconds > 25, $"{edit.Seconds / 60:0} minutes in {seconds:0.0} s, {edit.Seconds / seconds:0} times real time: an hour would take {3600 / (edit.Seconds / seconds):0} s");
        File.Delete(all);
        File.Delete(path);
    }

    private static string[] Sums(string path) => System.Text.Encoding.ASCII.GetString(Numbered.Decode($"-i \"{path}\" -map 0:v -fps_mode passthrough -f framemd5 -")).Split('\n').Where(l => l.Length > 0 && l[0] != '#').Select(l => l.Split(',')[^1].Trim()).ToArray();

    private static void Stop(string video, string folder)
    {
        Console.WriteLine("Stopping while saving");
        var (recording, usual) = RecordingFiles.Open(video);
        var edit = Edit.Of(recording, usual);
        string path = Path.Combine(folder, "stopped.mp4");
        foreach (bool fast in new[] { false, true })
        {
            using var stop = new CancellationTokenSource();
            double reached = 0;
            var progress = new Now(value => { reached = value; if (value > 0.2) stop.Cancel(); });
            bool stopped = false;
            try { if (fast) new QuickSave().Save(edit, path, progress, stop.Token); else Exporter.Save(edit, path, 8_000_000, progress, stop.Token); }
            catch (OperationCanceledException) { stopped = true; }
            Say(stopped && !File.Exists(path) && !File.Exists(path + ".part"), $"{(fast ? "quick" : "normal")}: stopped at {reached:P0}, nothing left behind");
        }
    }

    private sealed class Now(Action<double> report) : IProgress<double> { public void Report(double value) => report(value); }
}
