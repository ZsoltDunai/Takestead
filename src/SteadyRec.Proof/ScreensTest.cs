using System.Diagnostics;
using System.Runtime.InteropServices;
using SteadyRec.Capture;
using SteadyRec.Core;

namespace SteadyRec.Proof;

/// <summary>
/// Records every screen, areas on every screen, and one video that goes from one to the other. The pictures are compared
/// with ordinary screenshots taken at the same moments: right screen, right place to the pixel, not stretched. Nothing
/// is shown for this, and the screenshots stay in memory.
/// </summary>
internal static partial class ScreensTest
{
    private sealed record Shot(string Name, double Time, Grey Picture);

    /// <summary>Only the brightness, one byte for each pixel.</summary>
    private sealed record Grey(byte[] Data, int Width, int Height)
    {
        public byte this[int x, int y] => Data[y * Width + x];
    }

    public static int Run(string folder)
    {
        Directory.CreateDirectory(folder);
        var screens = Screens.All();
        bool good = true;
        for (int i = 0; i < screens.Count; i++)
        {
            var s = screens[i];
            Console.WriteLine($"Screen {i + 1}: {s}");
            good &= Record(Path.Combine(folder, $"screen{i + 1}.mp4"), ($"screen {i + 1}", new ScreenTarget(s)));
            // In the upper left corner, across the middle, and right down to the last pixel.
            PixelArea[] areas = [new(0, 0, 640, 480), new(s.Width / 3, s.Height / 4, 1000, 700), new(s.Width - 802, s.Height - 603, 802, 603)];
            foreach (var (area, n) in areas.Select((a, n) => (a.FitTo(s.Width, s.Height), n + 1)))
                good &= Record(Path.Combine(folder, $"screen{i + 1}-area{n}.mp4"), ($"area {area.Width}x{area.Height} at {area.X},{area.Y}", new AreaTarget(s, area)));
        }
        if (screens.Count > 1)
        {
            Console.WriteLine("One video from screen to screen");
            var (a, b) = (screens[0], screens[1]);
            PixelArea wide = new PixelArea(200, 300, 1200, 400).FitTo(b.Width, b.Height), tall = new PixelArea(300, 100, 500, 800).FitTo(a.Width, a.Height);
            good &= Record(Path.Combine(folder, "from-1.mp4"), ("screen 1", new ScreenTarget(a)), ("screen 2", new ScreenTarget(b)), ("wide area on 2", new AreaTarget(b, wide)), ("tall area on 1", new AreaTarget(a, tall)), ("screen 1 again", new ScreenTarget(a)));
            good &= Record(Path.Combine(folder, "from-2.mp4"), ("screen 2", new ScreenTarget(b)), ("screen 1", new ScreenTarget(a)), ("tall area on 1", new AreaTarget(a, tall)), ("wide area on 2", new AreaTarget(b, wide)));
        }
        Console.WriteLine(good ? "PASS" : "FAIL");
        return good ? 0 : 1;
    }

    private static bool Record(string path, params (string Name, CaptureTarget Target)[] parts)
    {
        var shots = new List<Shot>();
        RecorderReport report;
        using (var recorder = Recorder.Start(new RecorderOptions { Target = parts[0].Target, Path = path, ShowPointer = false }))
        {
            long begun = Qpc.Now;
            foreach (var (name, target) in parts)
            {
                if (target != parts[0].Target || shots.Count > 0) recorder.SwitchTo(target);
                Thread.Sleep(700);
                for (int i = 0; i < 3; i++)
                {
                    long time = Qpc.Now;
                    var picture = Screenshot(target);
                    shots.Add(new(name, (time + Qpc.Now) / 2 - begun, picture));
                    Thread.Sleep(250);
                }
            }
            report = recorder.Stop();
            shots = shots.Select(s => s with { Time = (s.Time + begun - report.Start) / Qpc.TicksPerSecond }).ToList();
        }
        bool good = report.FramesDropped == 0;
        foreach (var part in shots.GroupBy(s => s.Name))
        {
            // Something may move on the screen just then: the best of three moments counts.
            var results = part.Select(s => Compare(path, report, s)).ToList();
            var best = results.MinBy(r => r.Error);
            // When a small area is enlarged, half a pixel of the screen can be a whole one of the video.
            var source = part.First().Picture;
            int half = (int)(Math.Min(report.Width / (double)source.Width, report.Height / (double)source.Height) / 2);
            bool ok = best.Error < 4 && Math.Abs(best.X) <= half && Math.Abs(best.Y) <= half || best.Detail < 3;
            good &= ok;
            Console.WriteLine($"  {(ok ? "ok   " : "WRONG")} {part.Key,-32} video {report.Width}x{report.Height}, differs by {best.Error:0.0} of 255, shifted by {best.X},{best.Y}{(best.Detail < 3 ? "  (nearly empty screen, not much to compare)" : "")}");
        }
        return good;
    }

    private static (double Error, int X, int Y, double Detail) Compare(string path, RecorderReport report, Shot shot)
    {
        var (width, height) = (report.Width, report.Height);
        var bytes = new byte[width * height];
        using (var decoder = Process.Start(new ProcessStartInfo("ffmpeg", $"-nostdin -v error -ss {Math.Max(0, shot.Time):0.000} -i \"{path}\" -frames:v 1 -f rawvideo -pix_fmt gray -") { RedirectStandardOutput = true })!)
        {
            if (decoder.StandardOutput.BaseStream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false) < bytes.Length) return (255, 0, 0, 255);
            decoder.WaitForExit();
        }
        var video = new Grey(bytes, width, height);
        var source = shot.Picture;
        var part = CanvasFit.WithoutLeftoverPixels(new(0, 0, source.Width, source.Height), width, height);
        var (left, top, w, h) = CanvasFit.Fit(part.Width, part.Height, width, height);

        // The bars around it are black.
        for (int y = 0; y < height; y += 7)
            for (int x = 0; x < width; x += 7)
                if ((x < left - 2 || x > left + w + 1 || y < top - 2 || y > top + h + 1) && video[x, y] > 24) return (255, x, y, 255);

        var fitted = Shrink(source, part.Width, part.Height, w, h);
        double sum = 0, squares = 0, n = 0;
        for (int y = 8; y < h - 8; y += 3) for (int x = 8; x < w - 8; x += 3) { double v = fitted[x, y]; sum += v; squares += v * v; n++; }
        double detail = Math.Sqrt(Math.Max(0, squares / n - sum / n * (sum / n)));

        double best = double.MaxValue;
        var at = (X: 0, Y: 0);
        foreach (var (dx, dy) in from dy in Enumerable.Range(-3, 7) from dx in Enumerable.Range(-3, 7) orderby Math.Abs(dx) + Math.Abs(dy) select (dx, dy))
        {
            double error = 0;
            for (int y = 8; y < h - 8; y += 3) for (int x = 8; x < w - 8; x += 3) error += Math.Abs(fitted[x, y] - video[left + x + dx, top + y + dy]);
            if (error / n < best - 1e-9) (best, at) = (error / n, (dx, dy));
        }
        return (best, at.X, at.Y, detail);
    }

    /// <summary>Each new pixel is the average of the old ones it covers, or lies between them when there are more new ones.</summary>
    private static Grey Shrink(Grey from, int partWidth, int partHeight, int width, int height)
    {
        if ((partWidth, partHeight) == (width, height))
        {
            var same = new byte[width * height];
            for (int y = 0; y < height; y++) Array.Copy(from.Data, y * from.Width, same, y * width, width);
            return new(same, width, height);
        }
        var data = new byte[width * height];
        double sx = partWidth / (double)width, sy = partHeight / (double)height;
        if (sx < 1)
        {
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    double u = Math.Clamp((x + 0.5) * sx - 0.5, 0, partWidth - 1.001), v = Math.Clamp((y + 0.5) * sy - 0.5, 0, partHeight - 1.001);
                    int l = (int)u, t = (int)v;
                    data[y * width + x] = (byte)((from[l, t] * (1 - u + l) + from[l + 1, t] * (u - l)) * (1 - v + t) + (from[l, t + 1] * (1 - u + l) + from[l + 1, t + 1] * (u - l)) * (v - t) + 0.5);
                }
            return new(data, width, height);
        }
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                double sum = 0, weight = 0;
                for (int v = (int)(y * sy); v < Math.Min(partHeight, (y + 1) * sy); v++)
                    for (int u = (int)(x * sx); u < Math.Min(partWidth, (x + 1) * sx); u++)
                    {
                        double share = (Math.Min(u + 1, (x + 1) * sx) - Math.Max(u, x * sx)) * (Math.Min(v + 1, (y + 1) * sy) - Math.Max(v, y * sy));
                        sum += from[u, v] * share;
                        weight += share;
                    }
                data[y * width + x] = (byte)(sum / weight + 0.5);
            }
        return new(data, width, height);
    }

    private static unsafe Grey Screenshot(CaptureTarget target)
    {
        var (screen, area) = target switch
        {
            AreaTarget t => (t.Screen, t.Area),
            ScreenTarget t => (t.Screen, new PixelArea(0, 0, t.Screen.Width, t.Screen.Height)),
            _ => throw new ArgumentException("Not a screen."),
        };
        using var picture = new Bitmap(area.Width, area.Height, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
        using (var g = Graphics.FromImage(picture)) g.CopyFromScreen(screen.X + area.X, screen.Y + area.Y, 0, 0, new Size(area.Width, area.Height));
        var data = picture.LockBits(new Rectangle(0, 0, area.Width, area.Height), System.Drawing.Imaging.ImageLockMode.ReadOnly, picture.PixelFormat);
        var grey = new byte[area.Width * area.Height];
        for (int y = 0; y < area.Height; y++)
        {
            byte* row = (byte*)data.Scan0 + y * data.Stride;
            for (int x = 0; x < area.Width; x++) grey[y * area.Width + x] = (byte)(row[x * 4] * 0.0722 + row[x * 4 + 1] * 0.7152 + row[x * 4 + 2] * 0.2126 + 0.5);
        }
        picture.UnlockBits(data);
        return new(grey, area.Width, area.Height);
    }
}
