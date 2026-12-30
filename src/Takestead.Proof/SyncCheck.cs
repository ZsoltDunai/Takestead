using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Takestead.Capture;

namespace Takestead.Proof;

/// <summary>Finds the flashes and beeps in a finished MP4 and compares them with the marker log.</summary>
internal static class SyncCheck
{
    private const int Rate = 48_000;

    public static int Run(string mp4, string log)
    {
        var report = JsonDocument.Parse(File.ReadAllText(Path.ChangeExtension(mp4, ".json"))).RootElement;
        long start = report.GetProperty("Start").GetInt64();
        var pauses = report.GetProperty("Pauses").EnumerateArray()
            .Select(p => (From: Seconds(p.GetProperty("From").GetInt64()), To: Seconds(p.GetProperty("To").GetInt64()))).ToList();
        var lines = File.ReadAllLines(log);
        var square = lines[0].Split("square at ")[1].Split(' ').Select(int.Parse).ToArray();
        var markers = lines.Skip(1).Select(l => l.Split(',').Select(long.Parse).ToArray())
            .Select(m => (Beep: Seconds(m[1] - start), Flash: Seconds(m[2] - start)))
            .Where(m => !pauses.Any(p => m.Beep > p.From - 0.3 && m.Beep < p.To + 0.3)) // cut by a pause
            .Select(m => (Beep: InVideo(m.Beep), Flash: InVideo(m.Flash))).ToList();
        double InVideo(double clock) => clock - pauses.Where(p => p.To <= clock).Sum(p => p.To - p.From);

        // Both decodes are independent of each other.
        var flashesTask = Task.Run(() => FindFlashes(mp4, square));
        var beepsTask = Task.Run(() => FindBeeps(mp4));
        var wavs = Enum.GetNames<SoundKind>().Select(k => Path.ChangeExtension(mp4, k.ToLowerInvariant() + ".wav")).Where(File.Exists)
            .ToDictionary(p => p, p => Task.Run(() => FindBeeps(p)));
        var flashes = flashesTask.Result;
        var beeps = beepsTask.Result;

        var rows = new List<(double Time, double Picture, double Sound)>();
        foreach (var m in markers)
            if (Near(flashes, m.Flash) is { } f && Near(beeps, m.Beep) is { } b)
                rows.Add((m.Beep, (f - m.Flash) * 1000, (b - m.Beep) * 1000));

        File.WriteAllLines(Path.ChangeExtension(mp4, ".sync.csv"),
            ["seconds,picture error ms,sound error ms", .. rows.Select(r => $"{r.Time:0.000},{r.Picture:0.0},{r.Sound:0.0}")]);

        int expected = markers.Count(m => m.Beep > 0.2 && m.Beep < Duration(mp4) - 0.5);
        Console.WriteLine($"{rows.Count} of {expected} markers found in picture and sound");
        if (rows.Count < 4) { Console.WriteLine("Not enough markers to judge."); return 1; }

        int part = Math.Clamp(rows.Count / 5, 2, 30);
        var first = rows.Take(part).ToList();
        var last = rows.TakeLast(part).ToList();
        Console.WriteLine("Error against the reference (ms, median)     start      end   change");
        Print("  picture", r => r.Picture);
        Print("  sound", r => r.Sound);
        double endSync = Print("  sound minus picture", r => r.Sound - r.Picture);
        double worst = rows.Max(r => Math.Abs(r.Sound - r.Picture));
        Console.WriteLine($"  worst single marker, sound minus picture: {worst:0.0} ms");
        foreach (var (path, found) in wavs)
        {
            var errors = markers.Select(m => (m.Beep, At: Near(found.Result, m.Beep))).Where(x => x.At is not null).Select(x => (x.At!.Value - x.Beep) * 1000).ToList();
            Console.WriteLine(errors.Count < 4 ? $"  {Path.GetFileName(path)}: beeps not audible"
                : $"  {Path.GetFileName(path)}: {errors.Count} beeps, start {Median(errors.Take(part)):0.0}, end {Median(errors.TakeLast(part)):0.0} ms");
        }
        bool pass = Math.Abs(endSync) <= 50 && rows.Count >= expected * 0.95;
        Console.WriteLine(pass ? "PASS: sound and picture within 50 ms at the end" : "FAIL");
        return pass ? 0 : 1;

        double Print(string name, Func<(double Time, double Picture, double Sound), double> value)
        {
            double a = Median(first.Select(value)), b = Median(last.Select(value));
            Console.WriteLine($"{name,-40} {a,9:0.0} {b,8:0.0} {b - a,8:0.0}");
            return b;
        }
    }

    private static double Seconds(long ticks) => ticks / (double)Qpc.TicksPerSecond;

    private static double? Near(List<double> found, double at)
    {
        double best = found.DefaultIfEmpty(double.MaxValue).MinBy(f => Math.Abs(f - at));
        return Math.Abs(best - at) < 0.5 ? best : null;
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToList();
        return (sorted[(sorted.Count - 1) / 2] + sorted[sorted.Count / 2]) / 2;
    }

    private static double Duration(string mp4) =>
        double.Parse(Text("ffprobe", $"-v error -show_entries format=duration -of csv=p=0 \"{mp4}\"").Trim());

    /// <summary>Times at which the square turned from dark to light.</summary>
    private static List<double> FindFlashes(string mp4, int[] square)
    {
        int inset = square[2] / 4, size = square[2] / 2;
        var times = Text("ffprobe", $"-v error -select_streams v -show_entries packet=pts_time -of csv=p=0 \"{mp4}\"")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(t => double.Parse(t.Trim().TrimEnd(','))).Order().ToList();
        var bytes = Bytes($"-v error -i \"{mp4}\" -map 0:v -vf crop={size}:{size}:{square[0] + inset}:{square[1] + inset},scale=1:1:flags=area,format=gray -fps_mode passthrough -f rawvideo -");
        var found = new List<double>();
        for (int i = 1; i < Math.Min(bytes.Length, times.Count); i++)
            if (bytes[i - 1] < 90 && bytes[i] >= 90) found.Add(times[i]);
        return found;
    }

    /// <summary>Times at which a 1 kHz beep began, found by its strength in 4 ms windows moved by 1 ms.</summary>
    private static List<double> FindBeeps(string file)
    {
        var samples = MemoryMarshal.Cast<byte, float>(Bytes($"-v error -i \"{file}\" -map 0:a -ac 1 -ar {Rate} -f f32le -"));
        const int window = Rate / 250, hop = Rate / 1000;
        var strength = new float[Math.Max(0, (samples.Length - window) / hop)];
        for (int n = 0; n < strength.Length; n++)
        {
            float re = 0, im = 0;
            for (int i = 0; i < window; i++)
            {
                var (sin, cos) = MathF.SinCos(2 * MathF.PI * i / 48); // 1 kHz at 48 kHz repeats every 48 samples
                re += samples[n * hop + i] * cos;
                im += samples[n * hop + i] * sin;
            }
            strength[n] = 2 * MathF.Sqrt(re * re + im * im) / window;
        }

        var found = new List<double>();
        // Windows' volume and sound effects change the recorded level, so judge by the beeps' own loudness:
        // they fill 5% of the time, which puts them at the 97th percentile.
        float half = strength.Length == 0 ? 0 : strength.Order().ElementAt((int)(strength.Length * 0.97)) / 2;
        if (half < 1e-5f) return found;
        for (int n = 20; n + 60 < strength.Length; n++)
        {
            if (strength[n] < half || strength[n - 1] >= half) continue;
            // A real marker is quiet before and stays on for 100 ms.
            if (Average(strength, n - 20, 15) > half / 2 || Average(strength, n + 5, 50) < half) continue;
            found.Add((n * hop + window / 2) / (double)Rate); // the window is half filled when half strength is reached
        }
        return found;
    }

    private static float Average(float[] values, int from, int count) => values.AsSpan(from, count).ToArray().Average();

    private static string Text(string tool, string arguments)
    {
        using var p = Start(tool, arguments);
        string text = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return p.ExitCode == 0 ? text : throw new InvalidOperationException($"{tool} could not read the file.");
    }

    private static byte[] Bytes(string arguments)
    {
        using var p = Start("ffmpeg", "-nostdin " + arguments);
        using var memory = new MemoryStream();
        p.StandardOutput.BaseStream.CopyTo(memory);
        p.WaitForExit();
        return p.ExitCode == 0 ? memory.ToArray() : throw new InvalidOperationException("ffmpeg could not read the file.");
    }

    private static Process Start(string tool, string arguments) =>
        Process.Start(new ProcessStartInfo(tool, arguments) { RedirectStandardOutput = true, UseShellExecute = false })!;
}
