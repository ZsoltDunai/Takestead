using System.Diagnostics;
using System.Windows.Interop;
using System.Windows.Threading;
using SteadyRec.Capture;
using SteadyRec.Core.Editing;
using SteadyRec.Editing;

namespace SteadyRec.Proof;

/// <summary>Plays a video with many cuts in a window behind all others, without sound, and counts what reaches the window.</summary>
internal static class PlayTest
{
    public static int Run(string path, double seconds, double pieceSeconds, bool jumps)
    {
        var (recording, _) = RecordingFiles.Open(path);
        var edit = Edit.Of(recording);
        // Jumps around in the recording: every piece begins somewhere else.
        long length = edit.LengthOf(0), piece = (long)(pieceSeconds * edit.Fps), total = (long)(seconds * edit.Fps);
        var random = new Random(5);
        var pieces = new List<Piece>();
        for (long at = 0; at < total; at += piece) { long from = random.NextInt64(length - piece); pieces.Add(new Piece(0, from, from + piece)); }
        edit = edit with { Pieces = [.. pieces] };

        int result = 1;
        var thread = new Thread(() => result = Show(edit, jumps)) { IsBackground = false };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return result;
    }

    private static bool _jumping;

    /// <summary>What a user does all the time: jumps somewhere else while it plays, and pauses.</summary>
    private static async Task<int> Jump(Player player, Edit edit, Func<long[]> shown)
    {
        _jumping = true;
        var random = new Random(8);
        int lost = 0, ahead = 0;
        for (int i = 0; i < 12; i++)
        {
            if (!player.IsPlaying) player.Play(player.Position);
            await Task.Delay(700 + random.Next(300));
            long to = random.NextInt64(edit.Length - 3 * edit.Fps);
            // As the window does it.
            player.Show(edit, to);
            player.Play(to);
            await Task.Delay(700);
            if (player.Position < to || player.Position > to + 2 * edit.Fps || shown()[^1] < to) lost++;
            int before = shown().Length;
            player.Pause();
            long stopped = player.Position;
            await Task.Delay(400);
            var after = shown()[before..];
            if (after.Any(p => p > stopped + 1) || after.Length == 0 || after[^1] != stopped) ahead++;
        }
        Console.WriteLine($"  {(lost == 0 ? "ok   " : "WRONG")} 12 jumps while playing, {lost} did not arrive");
        Console.WriteLine($"  {(ahead == 0 ? "ok   " : "WRONG")} 12 pauses, {ahead} showed another picture than the one it stopped at");
        _jumping = false;
        return lost + ahead;
    }

    private static int Show(Edit edit, bool jumps)
    {
        var shown = new List<(long Position, long At, double Drift)>();
        Player? player = null;
        var place = new PictureWindow();
        var window = new System.Windows.Window
        {
            Title = "SteadyRec play test", Width = 1000, Height = 620, Left = 80, Top = 80, Content = place, ShowActivated = false, WindowStartupLocation = System.Windows.WindowStartupLocation.Manual,
        };
        window.SourceInitialized += (_, _) => HwndSource.FromHwnd(new WindowInteropHelper(window).Handle)!.AddHook((nint _, int message, nint _, nint lParam, ref bool _) =>
        {
            if (message == 0x0046) unsafe { ((nint*)lParam)[1] = 1; *(uint*)(lParam + 32) = *(uint*)(lParam + 32) & ~0x4u | 0x10; } // stays behind, never active
            return 0;
        });
        var cpu = TimeSpan.Zero;
        var watch = new Stopwatch();
        var began = DateTime.Now;
        place.Resized += (width, height) => player?.Resize(width, height);
        place.Ready += () =>
        {
            var scale = System.Windows.Media.VisualTreeHelper.GetDpi(place);
            player = new Player(place.Window, (int)(place.ActualWidth * scale.DpiScaleX), (int)(place.ActualHeight * scale.DpiScaleY), silent: true);
            player.Trace = (position, time) => { lock (shown) shown.Add((position, time, (position - player.Position) * 1000.0 / edit.Fps)); };
            cpu = Process.GetCurrentProcess().TotalProcessorTime;
            player.Show(edit, 0);
            player.Play(0);
            watch.Start();
            began = DateTime.Now;
        };
        int wrong = 0;
        if (jumps) place.Ready += async () => { wrong = await Jump(player!, edit, () => { lock (shown) return [.. shown.Select(s => s.Position)]; }); player!.Pause(); };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        if (jumps) watch.Start();
        timer.Tick += (_, _) => { if (!_jumping && watch.Elapsed.TotalSeconds > 2 && !player!.IsPlaying) { watch.Stop(); timer.Stop(); window.Close(); } };
        timer.Start();
        window.ShowDialog();
        var used = Process.GetCurrentProcess().TotalProcessorTime - cpu;
        player!.Dispose();
        if (player.Failure is { } failure) { Console.WriteLine($"FAILED: {failure}"); return 1; }

        if (jumps) return wrong == 0 ? 0 : 1;

        shown.RemoveAll(s => s.Position == edit.Length - 1); // shown once more after the end
        var positions = shown.Select(s => s.Position).ToHashSet();
        int missing = (int)edit.Length - 1 - positions.Count;
        bool forward = shown.Zip(shown.Skip(1), (a, b) => b.Position > a.Position).Skip(1).All(x => x);
        var steps = shown.Skip(1).Zip(shown.Skip(2), (a, b) => (b.Position, Ms: (b.At - a.At) / 1e4)).OrderByDescending(g => g.Ms).ToList();
        var cuts = edit.Pieces.Select((_, i) => edit.StartOf(i)).Skip(1).ToHashSet();
        var drift = shown.Skip(5).Select(s => s.Drift).Order().ToList();
        Console.WriteLine($"""
            {edit.Length} pictures at {edit.Fps} per second, {edit.Pieces.Count - 1} cuts, {edit.Seconds:0} s played in {watch.Elapsed.TotalSeconds:0.0} s
              given to Windows {positions.Count}, missing {missing} ({missing * 100.0 / edit.Length:0.00}%), {(forward ? "always forward" : "WRONG ORDER")}
              longest time between two pictures: {string.Join(", ", steps.Take(5).Select(g => $"{g.Ms:0} ms{(cuts.Contains(g.Position) ? " (cut)" : "")}"))}
              cuts: longest {steps.Where(g => cuts.Contains(g.Position)).Select(g => g.Ms).DefaultIfEmpty().Max():0} ms
              picture against sound: usual {drift[drift.Count / 2]:0} ms, 98% from {drift[drift.Count / 100]:0} to {drift[drift.Count * 99 / 100]:0} ms, all from {drift[0]:0} to {drift[^1]:0} ms
              pauses over 100 ms at: {string.Join(", ", steps.Where(g => g.Ms > 100).OrderBy(g => g.Position).Select(g => $"{began.AddSeconds(g.Position / (double)edit.Fps):HH:mm:ss} ({g.Ms:0} ms)"))}
              processor: {used.TotalSeconds / watch.Elapsed.TotalSeconds / Environment.ProcessorCount * 100:0.0}% of the whole computer
            """);
        return forward && missing < edit.Length * 0.005 ? 0 : 1;
    }
}
