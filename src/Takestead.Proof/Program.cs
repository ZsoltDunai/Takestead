using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Takestead.Capture;
using Takestead.Core;

namespace Takestead.Proof;

/// <summary>Milestone 0: proves one screen + speaker + microphone into one MP4, and measures it.</summary>
internal static class Program
{
    private const string Usage = """
        Takestead proof

          list                    Show screens, speakers, microphones and cameras
          record [options]        Record until Enter is pressed (or --seconds)
          markers [options]       Show a flashing square and play quiet beeps, for the sync check
          check <mp4> <log>       Compare a recording with the marker log (needs ffmpeg on the PATH)

        record options
          --seconds N             Stop after N seconds
          --out FILE              Default: recordings\<date time>.mp4
          --screen N              Number from "list" (default 1)
          --area X,Y,W,H          Only this part of the screen, in pixels
          --window TEXT           Only the first window with this text in its title
          --speaker N|none        Number from "list" (default: Windows' default speaker)
          --mic N|none            Number from "list" (default: Windows' default microphone)
          --camera N              Also record this camera, number from "list" (default: off)
          --camera-place PLACE    bottom-right (default), bottom-left, top-right, top-left, or file for its own MP4
          --camera-size N         Width in percent of the video (default 20)
          --fps N --mbps N        Default 30, and 8 for Full HD
          --software              Do not use the graphics chip's encoder
          --separate              Also save speaker and microphone as WAV files
          --pause 8+5,20+3        Pause after 8 s for 5 s, and after 20 s for 3 s
          --switch 5=TEXT,9=@1    After 5 s go on with the window TEXT, after 9 s with screen 1
          --no-pointer            Leave the mouse pointer out
          --speaker-volume N      In percent; also --mic-volume
          --break-sound N         After N s, as if the sound devices were unplugged for a moment

        window-test               Checks every picture of a window that is resized, moved and minimized; --out FILE
          --across-screens        Moves it from one screen to the other and back instead
        screens-test              Compares videos of every screen with screenshots; --out FOLDER (it shows your screens)
        numbered                  Makes a video in which every picture carries its number; --fps N --seconds N --separate --out FILE
        play-test FILE            Plays such a video with many cuts in a window and looks for missing pictures; --seconds N --piece N, or --jumps for jumping and pausing
        open-test FILE            Opens the player in many new processes and counts crashes; --times N --together N --recorded --collect
        edit-test PART FILE       Edits a video from "numbered --separate" and checks what was saved; PART: cuts, sound, marks, quick, foreign, long, stop
        big-file                  Checks recordings over 4 GB; --gb N --out FILE
        finish FILE               Repairs a recording that was cut off by a crash

        markers options
          --seconds N --log FILE
          --behind                Behind all other windows; record it with --window "Takestead markers"
        """;

    [STAThread]
    private static int Main(string[] args)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        try
        {
            switch (args.FirstOrDefault())
            {
                case "list": List(); return 0;
                case "record": return Record(args);
                case "markers": Markers.Run(Number(args, "--seconds", 20), Value(args, "--log") ?? "markers.csv", args.Contains("--behind")); return 0;
                case "window-test": return WindowTest.Run(Value(args, "--out") ?? "window-test.mp4", args.Contains("--across-screens"));
                case "screens-test": return ScreensTest.Run(Value(args, "--out") ?? "screens-test");
                case "numbered": Numbered.Make(Value(args, "--out") ?? "numbered.mp4", (int)Number(args, "--fps", 30), Number(args, "--seconds", 60), args.Contains("--separate")); return 0;
                case "play-test": return PlayTest.Run(args[1], Number(args, "--seconds", 30), Number(args, "--piece", 5), args.Contains("--jumps"));
                case "open-test": return OpenTest.Run(args[1], (int)Number(args, "--times", 100), (int)Number(args, "--together", 4), [.. args.Where(a => a is "--recorded" or "--collect")]);
                case "open-once": return OpenTest.Once(args[1], args.Contains("--recorded"), args.Contains("--collect"));
                case "edit-test" when args.Length >= 3: return EditTest.Run(args[1], args[2], Value(args, "--out") ?? "edit-test");
                case "big-file": return BigFile.Run(Value(args, "--out") ?? "big.mp4", Number(args, "--gb", 4.6));
                case "finish" when args.Length >= 2: Console.WriteLine(Mp4Pieces.Finish(args[1]) is { } length ? $"Repaired, {length.TotalSeconds:0.0} s" : "Nothing to repair"); return 0;
                case "check" when args.Length >= 3: return SyncCheck.Run(args[1], args[2]);
                default: Console.WriteLine(Usage); return args.Length == 0 ? 0 : 2;
            }
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"Failed: {e}");
            return 1;
        }
    }

    private static void List()
    {
        Console.WriteLine("Screens");
        foreach (var (screen, i) in Screens.All().Select((s, i) => (s, i + 1))) Console.WriteLine($"  {i}  {screen}");
        foreach (var kind in Enum.GetValues<SoundKind>())
        {
            Console.WriteLine($"{kind}s");
            foreach (var (device, i) in SoundDevice.All().Where(d => d.Kind == kind).Select((d, i) => (d, i + 1)))
                Console.WriteLine($"  {i}  {device.Name}{(device.IsDefault ? "  default" : "")}");
        }
        Console.WriteLine("Windows");
        foreach (var window in AppWindows.All()) Console.WriteLine($"  {window.Program}: {window.Title}");
        Console.WriteLine("Cameras");
        var cameras = CameraSource.All();
        if (cameras.Count == 0) Console.WriteLine("  none");
        foreach (var (camera, i) in cameras.Select((c, i) => (c, i + 1))) Console.WriteLine($"  {i}  {camera.Name}");
    }

    private static int Record(string[] args)
    {
        string path = Path.GetFullPath(Value(args, "--out") ?? $@"recordings\{DateTime.Now:yyyy-MM-dd HH-mm-ss}.mp4");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var options = new RecorderOptions
        {
            Target = PickTarget(args),
            Path = path,
            Speaker = Pick(SoundKind.Speaker, Value(args, "--speaker")),
            Microphone = Pick(SoundKind.Microphone, Value(args, "--mic")),
            Camera = Value(args, "--camera") is { } camera && camera != "none" ? CameraSource.All()[int.Parse(camera) - 1] : null,
            CameraPlace = Value(args, "--camera-place") switch
            {
                null or "bottom-right" => CameraPlace.BottomRight,
                "bottom-left" => CameraPlace.BottomLeft,
                "top-right" => CameraPlace.TopRight,
                "top-left" => CameraPlace.TopLeft,
                "file" => CameraPlace.SeparateFile,
                var other => throw new ArgumentException($"Unknown camera place \"{other}\"."),
            },
            CameraSize = Number(args, "--camera-size", 20) / 100,
            Fps = (int)Number(args, "--fps", 30),
            VideoBitrate = Value(args, "--mbps") is { } mbps ? (int)(double.Parse(mbps) * 1_000_000) : null,
            HardwareEncoder = !args.Contains("--software"),
            SeparateSound = args.Contains("--separate"),
            ShowPointer = !args.Contains("--no-pointer"),
            SpeakerVolume = Number(args, "--speaker-volume", 100) / 100,
            MicrophoneVolume = Number(args, "--mic-volume", 100) / 100,
            FollowSpeaker = Value(args, "--speaker") is null,
            FollowMicrophone = Value(args, "--mic") is null,
        };

        using var process = Process.GetCurrentProcess();
        using var stop = new ManualResetEventSlim();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Set(); };

        using var recorder = Recorder.Start(options);
        var cpuStart = process.TotalProcessorTime;
        var watch = Stopwatch.StartNew();
        double seconds = Number(args, "--seconds", 0);
        Console.WriteLine($"Recording {options.Target}");
        Console.WriteLine($"  speaker:    {options.Speaker?.Name ?? "off"}");
        Console.WriteLine($"  microphone: {options.Microphone?.Name ?? "off"}");
        Console.WriteLine($"  camera:     {options.Camera?.Name ?? "off"}");
        if (seconds <= 0)
        {
            Console.WriteLine("Press Enter to stop.");
            new Thread(() => { Console.ReadLine(); stop.Set(); }) { IsBackground = true }.Start();
        }
        var pauses = new Queue<(double At, bool Pause)>((Value(args, "--pause") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('+').Select(double.Parse).ToArray()).SelectMany(p => new[] { (p[0], true), (p[0] + p[1], false) }));
        var switches = new Queue<string[]>((Value(args, "--switch") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(s => s.Split('=', 2)));
        double breakAt = Number(args, "--break-sound", double.MaxValue);
        while (!stop.Wait(20) && recorder.Failure is null && recorder.EndReason is null && (seconds <= 0 || watch.Elapsed.TotalSeconds < seconds + 0.2))
        {
            if (pauses.TryPeek(out var next) && watch.Elapsed.TotalSeconds >= next.At)
            {
                pauses.Dequeue();
                if (next.Pause) recorder.Pause(); else recorder.Resume();
            }
            if (switches.TryPeek(out var change) && watch.Elapsed.TotalSeconds >= double.Parse(change[0]))
            {
                switches.Dequeue();
                recorder.SwitchTo(PickTarget(change[1].StartsWith('@') ? ["--screen", change[1][1..]] : ["--window", change[1]]));
            }
            if (watch.Elapsed.TotalSeconds >= breakAt) { recorder.BreakSound(); breakAt = double.MaxValue; }
        }

        process.Refresh();
        double cpu = (process.TotalProcessorTime - cpuStart) / watch.Elapsed / Environment.ProcessorCount * 100;
        long memory = process.WorkingSet64 / 1024 / 1024;
        var report = recorder.Stop();

        Console.WriteLine($"""
            Saved {path}
              {recorder.EndReason ?? "Stopped as asked."}
              {report.Seconds:0.0} s, {report.Width}x{report.Height}, {new FileInfo(path).Length / 1e6:0.0} MB
              graphics:  {report.Graphics}
              encoder:   {report.Encoder}
              pictures:  {report.FramesWritten} written, {report.FramesDropped} dropped, {report.FramesSkipped} skipped, {report.ScreenUpdates} screen updates, {report.SizeChanges} size changes
              pauses:    {report.Pauses.Count}, {report.Pauses.Sum(p => p.To - p.From) / (double)Qpc.TicksPerSecond:0.0} s left out
              processor: {cpu:0.0}% of the whole computer, {memory} MB memory
            """);
        foreach (var s in report.Sound)
            Console.WriteLine($"  {s.Kind.ToString().ToLowerInvariant()}: {s.Packets} packets, {s.Jumps} jumps, {s.Changes} device changes, {s.LateMs:0.0} ms late, worst clock error {s.WorstErrorMs:0.00} ms{(s.Failure is null ? "" : $", FAILED: {s.Failure}")}");
        if (report.Camera is { } c)
            Console.WriteLine($"  camera: {c.Width}x{c.Height} at {c.Fps:0.#} fps, {c.Pictures} pictures, {c.AverageDelayMs:0.0} ms average delay{(c.Failure is null ? "" : $", FAILED: {c.Failure}")}");
        File.WriteAllText(Path.ChangeExtension(path, ".json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));

        if (recorder.Failure is { } failure) { Console.Error.WriteLine($"Stopped early: {failure}"); return 1; }
        return 0;
    }

    private static CaptureTarget PickTarget(string[] args)
    {
        if (Value(args, "--window") is { } text)
            return new WindowTarget(AppWindows.All().FirstOrDefault(w => w.Title.Contains(text, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"No window has \"{text}\" in its title."));
        var screen = Screens.All()[(int)Number(args, "--screen", 1) - 1];
        if (Value(args, "--area")?.Split(',').Select(int.Parse).ToArray() is [var x, var y, var w, var h])
            return new AreaTarget(screen, new PixelArea(x, y, w, h).FitTo(screen.Width, screen.Height));
        return new ScreenTarget(screen);
    }

    private static SoundDeviceInfo? Pick(SoundKind kind, string? choice)
    {
        if (choice == "none") return null;
        var devices = SoundDevice.All().Where(d => d.Kind == kind).ToList();
        return choice is null ? devices.FirstOrDefault(d => d.IsDefault) : devices[int.Parse(choice) - 1];
    }

    private static string? Value(string[] args, string name)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    private static double Number(string[] args, string name, double fallback) =>
        Value(args, name) is { } text ? double.Parse(text) : fallback;
}
