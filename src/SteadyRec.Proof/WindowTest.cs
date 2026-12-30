using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using SteadyRec.Capture;

namespace SteadyRec.Proof;

/// <summary>
/// Records a window with a known picture (grey, with a coloured block in each corner) while it is resized, moved,
/// minimized and closed, then looks at every picture of the video: all four corners must be there, in the right shape,
/// with clean black bars around them.
/// </summary>
internal static partial class WindowTest
{
    private const int Block = 48;
    private static readonly Color[] Corners = [Color.FromArgb(230, 30, 30), Color.FromArgb(30, 200, 30), Color.FromArgb(40, 60, 230), Color.FromArgb(230, 220, 30)];

    private sealed record Step(string Name, double Aspect, bool Moving);

    public static int Run(string path, bool acrossScreens)
    {
        var other = Screens.All().FirstOrDefault(s => !s.IsPrimary);
        if (acrossScreens && other is null) { Console.WriteLine("Only one screen is connected."); return 1; }
        TestForm form = null!;
        using var shown = new ManualResetEventSlim();
        var ui = new Thread(() =>
        {
            form = new TestForm { Bounds = new Rectangle(60, 60, 803, 601) }; // odd on purpose
            form.Shown += (_, _) => shown.Set();
            Application.Run(form);
        }) { IsBackground = true };
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        shown.Wait();
        Thread.Sleep(300);

        nint handle = form.Invoke(() => form.Handle);
        var steps = new List<(long Clock, Step Step)>();
        var trace = new List<(long Clock, string Text)>();
        PictureSource.Trace = (clock, text) => { lock (trace) trace.Add((clock, text)); };
        // Without the pointer: the user can move it over one of the corners.
        using var recorder = Recorder.Start(new RecorderOptions { Target = new WindowTarget(new WindowInfo(handle, form.Text, "test")), Path = path, ShowPointer = false });

        void Do(string name, double seconds, Action? change, bool moving = false)
        {
            if (change is not null) form.Invoke(change);
            steps.Add((Qpc.Now, new Step(name, form.Invoke(() => form.WindowState == FormWindowState.Minimized ? steps[^1].Step.Aspect : form.Width / (double)form.Height), moving)));
            Thread.Sleep((int)(seconds * 1000));
        }
        void Drag(string name, int steps, Func<int, Rectangle> bounds)
        {
            Do(name, 0, null, moving: true);
            for (int i = 1; i <= steps; i++) { form.Invoke(() => { form.Bounds = bounds(i); form.Refresh(); }); Thread.Sleep(12); }
        }

        Do("as it starts", 1, null);
        if (acrossScreens) Across(other!);
        else
        {
        Do("larger", 1, () => { form.Bounds = new Rectangle(40, 40, 1400, 900); form.Refresh(); });
        Do("small", 1, () => { form.Bounds = new Rectangle(200, 200, 420, 300); form.Refresh(); });
        Do("tall", 1, () => { form.Bounds = new Rectangle(300, 40, 400, 900); form.Refresh(); });
        Do("wide", 1, () => { form.Bounds = new Rectangle(40, 300, 1500, 300); form.Refresh(); });
        Drag("dragging an edge out", 90, i => new Rectangle(40, 60, 400 + i * 12, 300 + i * 7));
        Do("after dragging", 1, null);
        Drag("dragging an edge in", 90, i => new Rectangle(40, 60, 1480 - i * 11, 930 - i * 6));
        Do("after dragging back", 1, null);
        Drag("moving", 60, i => new Rectangle(40 + i * 14, 60 + i * 5, 490, 390));
        Do("after moving", 0.7, null);
        }
        for (int i = 1; i <= (acrossScreens ? 2 : 8); i++)
        {
            Do($"minimized {i}", 0.45, () => ShowWindow(form.Handle, 7)); // without giving the keyboard to another window
            Do($"back again {i}", 0.45, () => ShowWindow(form.Handle, 4)); // paints when it gets round to it, like most programs
        }
        form.Invoke(form.Close);
        void Across(ScreenInfo s)
        {
            // The two can have different scaling; then Windows makes the window larger or smaller on the way.
            int width = Screens.All()[0].Width;
            void Size(string name, int x, int y, int w, int h) => Do(name, 1, () => { form.Bounds = new Rectangle(x, y, w, h); form.Refresh(); });
            Size("jumps to the other screen", s.X + 100, s.Y + 80, 900, 600);
            Size("large there", s.X + 40, s.Y + 40, s.Width - 200, s.Height - 200);
            Size("small there", s.X + 300, s.Y + 200, 500, 400);
            Size("back on the first", 100, 100, 800, 600);
            Drag("dragged to the other", 110, i => new Rectangle(width - 900 + i * 14, 100 + i, form.Width, form.Height));
            Do("after dragging there", 1, null);
            Drag("dragged back", 110, i => new Rectangle(width + 640 - i * 14, 210 - i, form.Width, form.Height));
            Do("after dragging back", 1, null);
            Size("half on each", width - 400, 200, 800, 500);
            Size("whole on the other", s.X + 200, s.Y + 100, 1000, 700);
        }
        for (int i = 0; i < 40 && recorder.EndReason is null && recorder.Failure is null; i++) Thread.Sleep(50);
        var report = recorder.Stop();
        ui.Join();
        if (recorder.Failure is { } failure) { Console.WriteLine($"FAILED: {failure}"); return 1; }
        Console.WriteLine($"{report.Width}x{report.Height}, {report.Seconds:0.0} s, {report.FramesWritten} written, {report.FramesDropped} dropped, {report.FramesSkipped} skipped, {report.SizeChanges} size changes; ended: {recorder.EndReason ?? "no reason"}");
        return Check(path, report, steps.Select(s => ((s.Clock - report.Start) / (double)Qpc.TicksPerSecond, s.Step)).ToList(), trace) && recorder.EndReason is not null ? 0 : 1;
    }

    private static bool Check(string path, RecorderReport report, List<(double Time, Step Step)> steps, List<(long Clock, string Text)> trace)
    {
        int width = report.Width, height = report.Height, n = 0;
        var times = Output("ffprobe", $"-v error -select_streams v -show_entries packet=pts_time -of csv=p=0 \"{path}\"")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(t => double.Parse(t.Trim().TrimEnd(','))).Order().ToList();
        var gaps = times.Zip(times.Skip(1), (a, b) => (At: a, Length: b - a)).OrderByDescending(g => g.Length).Take(3);
        Console.WriteLine($"  longest gaps: {string.Join(", ", gaps.Select(g => $"{g.Length * 1000:0} ms at {g.At:0.00} s"))}");
        using var decoder = Process.Start(new ProcessStartInfo("ffmpeg", $"-v error -i \"{path}\" -fps_mode passthrough -f rawvideo -pix_fmt rgb24 -") { RedirectStandardOutput = true })!;
        var picture = new byte[width * height * 3];
        var results = steps.ToDictionary(s => s.Step.Name, _ => (Good: 0, Bad: 0, Example: ""));
        int unpainted = 0;
        while (decoder.StandardOutput.BaseStream.ReadAtLeast(picture, picture.Length, throwOnEndOfStream: false) == picture.Length)
        {
            double time = times[n++];
            int s = steps.FindLastIndex(x => x.Time <= time + 0.02);
            var step = steps[Math.Max(0, s)].Step;
            // Around a change, either size may be on the screen.
            bool near = steps.Any(x => Math.Abs(x.Time - time) < 0.2);
            string? wrong = Problem(picture, width, height, step.Moving || near ? null : step.Aspect);
            // Windows can show the new size before the program has painted it; then that is what the user saw as well.
            if (wrong is not null && near && !step.Moving && wrong.StartsWith("corner") && Problem(picture, width, height, step.Aspect) == wrong) { unpainted++; wrong = null; }
            foreach (var t in trace.Where(t => wrong is not null && Math.Abs((t.Clock - report.Start) / 1e7 - time) < 0.07)) Console.WriteLine($"    {(t.Clock - report.Start) / 1e7:0.000} {t.Text}");
            var r = results[step.Name];
            results[step.Name] = wrong is null ? r with { Good = r.Good + 1 } : (r.Good, r.Bad + 1, r.Example.Length > 0 ? r.Example : $"at {time:0.00} s: {wrong}");
        }
        decoder.WaitForExit();
        foreach (var (name, r) in results) Console.WriteLine($"  {(r.Bad == 0 && r.Good > 0 ? "ok   " : "WRONG")} {name,-22} {r.Good} good, {r.Bad} bad  {r.Example}");
        Console.WriteLine($"  {n} pictures checked, {unpainted} of them before the test window had painted itself");
        return n >= report.FramesWritten && results.Values.All(r => r.Bad == 0 && r.Good > 0);
    }

    private static string Output(string program, string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true })!;
        string text = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return text;
    }

    private static string? Problem(byte[] p, int width, int height, double? aspect)
    {
        (int R, int G, int B) At(int x, int y) { int i = (y * width + x) * 3; return (p[i], p[i + 1], p[i + 2]); }
        bool Lit(int x, int y) { var c = At(x, y); return Math.Max(c.R, Math.Max(c.G, c.B)) > 60; }
        int left = 0, right = width - 1, top = 0, bottom = height - 1;
        bool Column(int x) { for (int y = 0; y < height; y += 2) if (Lit(x, y)) return true; return false; }
        bool Row(int y) { for (int x = 0; x < width; x += 2) if (Lit(x, y)) return true; return false; }
        while (left < right && !Column(left)) left++;
        while (right > left && !Column(right)) right--;
        while (top < bottom && !Row(top)) top++;
        while (bottom > top && !Row(bottom)) bottom--;
        int w = right - left + 1, h = bottom - top + 1;
        if (w < 40 || h < 40) return "nothing to see";
        if (Math.Abs(left - (width - 1 - right)) > 6 || Math.Abs(top - (height - 1 - bottom)) > 6) return $"not centred: {left} {top} {w}x{h}";
        if (aspect is { } a && Math.Abs(w / (double)h / a - 1) > 0.04) return $"wrong shape: {w}x{h} instead of {a:0.00}:1";
        const int inside = 5;
        (int X, int Y)[] places = [(left + inside, top + inside), (right - inside, top + inside), (left + inside, bottom - inside), (right - inside, bottom - inside)];
        for (int i = 0; i < 4; i++)
        {
            var (r, g, b) = At(places[i].X, places[i].Y);
            if (Math.Abs(r - Corners[i].R) + Math.Abs(g - Corners[i].G) + Math.Abs(b - Corners[i].B) > 120) return $"corner {i + 1} is {r},{g},{b} in {w}x{h}";
        }
        for (int i = 1; i < 10; i++)
        {
            var (r, g, b) = At(left + w * i / 10, top + h / 2);
            if (Math.Abs(r - 128) + Math.Abs(g - 128) + Math.Abs(b - 128) > 60 && h > 3 * Block) return $"middle is {r},{g},{b}";
        }
        return null;
    }

    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool ShowWindow(nint window, int command);

    private sealed class TestForm : Form
    {
        public TestForm()
        {
            Text = "SteadyRec window test";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.FromArgb(128, 128, 128);
            DoubleBuffered = ResizeRedraw = true;
        }

        // Behind all other windows, so that it does not get in the user's way. Recording works there just as well.
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0046) unsafe { ((nint*)m.LParam)[1] = 1; uint* flags = (uint*)(m.LParam + 32); *flags = (*flags & ~0x4u) | 0x10; } // WM_WINDOWPOSCHANGING: bottom, not active
            base.WndProc(ref m);
        }

        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams { get { var p = base.CreateParams; p.ExStyle |= 0x08000000; return p; } } // never takes the keyboard

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.None;
            (int X, int Y)[] places = [(0, 0), (ClientSize.Width - Block, 0), (0, ClientSize.Height - Block), (ClientSize.Width - Block, ClientSize.Height - Block)];
            for (int i = 0; i < 4; i++) { using var brush = new SolidBrush(Corners[i]); e.Graphics.FillRectangle(brush, places[i].X, places[i].Y, Block, Block); }
        }
    }
}
