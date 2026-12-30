using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Takestead.Capture;

namespace Takestead.Proof;

/// <summary>
/// Shows a square that turns white and plays a quiet 1 kHz beep at the same moment, about every two seconds. Writes down
/// when each really happened, as reported by the sound card's clock and the desktop compositor. The recorder knows
/// nothing about this, so it is an independent reference.
/// </summary>
internal static partial class Markers
{
    public const int Size = 160;
    public const double Interval = 1.93; // not a whole number of video pictures, so rounding averages out
    private const double BeepSeconds = 0.1;
    private const float Loudness = 0.02f;
    private const float LoudnessWhenMuted = 0.5f; // nobody hears it, but the recording gets enough to measure

    /// <param name="behind">Behind all other windows, for recording it as an application without disturbing anyone.</param>
    public static void Run(double seconds, string log, bool behind)
    {
        var area = Screen.PrimaryScreen!.WorkingArea;
        using var form = new MarkerForm { Bounds = new Rectangle(area.Right - Size, area.Bottom - Size, Size, Size), TopMost = !behind };
        if (behind) form.Load += (_, _) => SetWindowPos(form.Handle, 1, 0, 0, 0, 0, 0x13); // bottom; keep place, size and focus
        var flashes = new Dictionary<int, long>();
        var beeps = new Dictionary<int, long>();
        var worker = new Thread(() =>
        {
            try { Play(form, seconds, beeps, flashes); }
            finally { form.BeginInvoke(form.Close); }
        }) { IsBackground = true, Priority = ThreadPriority.Highest };
        form.Shown += (_, _) => worker.Start();
        Application.Run(form);
        worker.Join();

        var lines = beeps.Where(b => flashes.ContainsKey(b.Key)).OrderBy(b => b.Key).Select(b => $"{b.Key},{b.Value},{flashes[b.Key]}");
        File.WriteAllLines(log, [$"# marker,beep,flash (100 ns clock); square at {form.Left} {form.Top} {Size}", .. lines]);
        Console.WriteLine($"{beeps.Count} markers written to {log}");
    }

    private static unsafe void Play(MarkerForm form, double seconds, Dictionary<int, long> beeps, Dictionary<int, long> flashes)
    {
        const int rate = 48_000;
        using var devices = new MMDeviceEnumerator();
        using var device = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        using var client = device.CreateAudioClient();
        client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality,
            100 * Qpc.TicksPerMs, 0, WaveFormat.CreateIeeeFloatWaveFormat(rate, 2), Guid.Empty);
        using var render = client.AudioRenderClient;
        using var clock = client.AudioClockClient;
        int size = client.BufferSize;
        long written = 0, total = (long)(seconds * rate);
        int next = 0;
        bool lit = false;
        client.Start();

        while (written < total)
        {
            int free = size - client.CurrentPadding;
            if (free > 0)
            {
                float loudness = device.AudioEndpointVolume.Mute ? LoudnessWhenMuted : Loudness;
                var data = new Span<float>((void*)render.GetBuffer(free), free * 2);
                for (int i = 0; i < free; i++, written++)
                {
                    double inMarker = written / (double)rate % Interval - Interval / 2; // first one after a second
                    float value = inMarker is >= 0 and < BeepSeconds ? loudness * MathF.Sin((float)(2 * Math.PI * 1000 * inMarker)) : 0;
                    data[i * 2] = data[i * 2 + 1] = value;
                }
                render.ReleaseBuffer(free, AudioClientBufferFlags.None);
            }

            // When does the next beep leave the speaker?
            clock.GetPosition(out ulong position, out ulong at);
            double played = position / (double)clock.Frequency;
            double beepAt = next * Interval + Interval / 2;
            long beepClock = (long)at + (long)((beepAt - played) * Qpc.TicksPerSecond);
            if (played > 0 && !lit && beepClock - Qpc.Now < 20 * Qpc.TicksPerMs)
            {
                // The estimate is from just before the beep, so it is accurate.
                beeps[next] = beepClock;
                Qpc.SleepUntil(beepClock - 8 * Qpc.TicksPerMs); // painting takes about half a screen refresh
                flashes[next] = form.Turn(Color.White);
                lit = true;
            }
            else if (lit && Qpc.Now > beepClock + (long)(0.3 * Qpc.TicksPerSecond))
            {
                form.Turn(Color.Black);
                lit = false;
                next++;
            }
            Thread.Sleep(2);
        }
        client.Stop();
    }

    private sealed class MarkerForm : Form
    {
        public MarkerForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Text = "Takestead markers"; // can also be recorded as an application
            BackColor = Color.Black;
        }

        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams { get { var p = base.CreateParams; p.ExStyle |= 0x08000000; return p; } } // never takes the keyboard

        /// <summary>Paints and returns the clock time at which the desktop compositor had shown it.</summary>
        public long Turn(Color color) => Invoke(() =>
        {
            BackColor = color;
            Refresh();
            GdiFlush();
            DwmFlush();
            return Qpc.Now;
        });
    }

    [LibraryImport("dwmapi.dll")] private static partial int DwmFlush();
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [LibraryImport("gdi32.dll")] private static partial int GdiFlush();
}
