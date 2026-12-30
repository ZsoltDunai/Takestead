using Takestead.Core;
using System.Runtime.InteropServices;
using NAudio.Wave;

namespace Takestead.Capture;

public sealed record RecorderOptions
{
    public required CaptureTarget Target { get; init; }
    public required string Path { get; init; }
    public SoundDeviceInfo? Speaker { get; init; }
    public SoundDeviceInfo? Microphone { get; init; }
    /// <summary>Change along when Windows starts to use another speaker or microphone.</summary>
    public bool FollowSpeaker { get; init; }
    public bool FollowMicrophone { get; init; }
    /// <summary>1 leaves the sound as it is. Separate sound files are not affected.</summary>
    public double SpeakerVolume { get; init; } = 1;
    public double MicrophoneVolume { get; init; } = 1;
    public CameraInfo? Camera { get; init; }
    public CameraPlace CameraPlace { get; init; } = CameraPlace.BottomRight;
    /// <summary>Width of the camera picture as a share of the video's width.</summary>
    public double CameraSize { get; init; } = 0.2;
    public int Fps { get; init; } = 30;
    /// <summary>Whether the mouse pointer is in the video.</summary>
    public bool ShowPointer { get; init; } = true;
    public VideoQuality Quality { get; init; } = VideoQuality.Medium;
    /// <summary>Overrides the quality.</summary>
    public int? VideoBitrate { get; init; }
    public bool HardwareEncoder { get; init; } = true;
    /// <summary>Also save each sound source as its own WAV file, for later editing.</summary>
    public bool SeparateSound { get; init; }
}

public sealed record RecorderReport(
    long Start, double Seconds, string Graphics, string Encoder, int Width, int Height,
    long FramesWritten, long FramesDropped, long FramesSkipped, long ScreenUpdates, int SizeChanges,
    IReadOnlyList<SoundReport> Sound, CameraReport? Camera, IReadOnlyList<PauseReport> Pauses, string? EndReason);

/// <summary>Clock times relative to the start.</summary>
public sealed record PauseReport(long From, long To);

public sealed record CameraReport(string Name, int Width, int Height, double Fps, long Pictures, double AverageDelayMs, string? Failure);

public sealed record SoundReport(string Name, SoundKind Kind, long Packets, int Jumps, double LateMs, double WorstErrorMs, int Changes, string? Failure);

/// <summary>Records a screen, an area or one window, plus optionally a speaker, a microphone and a camera, into one MP4.</summary>
public sealed partial class Recorder : IDisposable
{
    // How long to wait before using a moment of the timeline, so that everything belonging to it has arrived.
    private const long VideoDelay = 50 * Qpc.TicksPerMs;
    private const long SoundDelay = 300 * Qpc.TicksPerMs;
    private const int SoundBlock = 1024; // one AAC frame
    private const int FadeSamples = AudioFormat.SampleRate / 200; // 5 ms, so that a cut does not click

    // Nothing takes this long except a PC that was asleep. Without this, the video would show the last picture all night.
    private const long LongestHalt = 10 * Qpc.TicksPerSecond;

    private readonly RecorderOptions _options;
    private readonly GraphicsDevice _graphics;
    private volatile CaptureTarget _target;
    private volatile PictureSource _picture;
    private PictureSource? _nextPicture;
    private long _earlierUpdates;
    private int _earlierSizeChanges;
    private readonly CanvasRenderer _canvas;
    private readonly Mp4Writer _writer;
    private readonly List<(SoundDevice Device, WaveFileWriter? File)> _sound = [];
    private readonly CameraSource? _camera;
    private readonly CanvasRenderer? _cameraCanvas;
    private readonly Mp4Writer? _cameraWriter;
    private Thread? _videoThread, _soundThread;
    private readonly int _width, _height;
    private readonly float[] _volumes, _volumesUsed;
    private long _start;
    private readonly PauseTimeline _pauses = new(SoundBlock);
    private long _stopAt = long.MaxValue;
    private long _written, _dropped, _skipped;
    private Exception? _failure;

    public Exception? Failure => _failure;

    /// <summary>Set when the recording ended by itself because its window or screen is gone. The file is still good.</summary>
    public string? EndReason { get; private set; }

    /// <summary>Starts recording. Returns once everything runs; that takes a moment, so do not call it from a window's thread.</summary>
    public static Recorder Start(RecorderOptions options)
    {
        var recorder = Prepare(options);
        recorder.Begin();
        return recorder;
    }

    /// <summary>Does everything that takes time, such as switching the camera on, so that <see cref="Begin"/> starts at once.</summary>
    public static Recorder Prepare(RecorderOptions options) => OnWorker(() => new Recorder(options));

    // Windows ties capture objects to the kind of thread that made them. A window's thread is the wrong kind.
    private static T OnWorker<T>(Func<T> action) =>
        Thread.CurrentThread.GetApartmentState() == ApartmentState.MTA ? action() : Task.Run(action).GetAwaiter().GetResult();

    public bool IsPaused => _pauses.IsPaused;

    /// <summary>Leaves out everything until <see cref="Resume"/>. Devices stay open, so going on takes no time.</summary>
    public void Pause() => _pauses.Pause(Qpc.Now - _start);

    public void Resume() => _picture.SetStart(_start + _pauses.Resume(Qpc.Now - _start));

    /// <summary>Sound volume in the video from now on; 1 leaves it as it is.</summary>
    public void SetVolume(SoundKind kind, double volume) => Volatile.Write(ref _volumes[(int)kind], (float)Math.Clamp(volume, 0, 4));

    /// <summary>Goes on with another screen, area or application in the same video, which keeps its size.</summary>
    public void SwitchTo(CaptureTarget target) => OnWorker(() =>
    {
        var next = OpenPicture(target);
        _target = target;
        Interlocked.Exchange(ref _nextPicture, next)?.Dispose();
        return 0;
    });

    private PictureSource OpenPicture(CaptureTarget target)
    {
        if (target is WindowTarget w)
        {
            if (!AppWindows.Exists(w.Window.Handle)) throw new InvalidOperationException($"\"{w.Window.Title}\" is no longer open.");
            AppWindows.Restore(w.Window.Handle);
        }
        var picture = new PictureSource(_graphics, target, _options.Fps, _options.ShowPointer);
        try
        {
            picture.Start();
            long giveUp = Qpc.Now + 3 * Qpc.TicksPerSecond;
            while (!picture.AdvanceTo(Qpc.Now))
            {
                if (Qpc.Now > giveUp) throw new TimeoutException("Windows delivered no picture to record.");
                Thread.Sleep(5);
            }
            return picture;
        }
        catch { picture.Dispose(); throw; }
    }

    private Recorder(RecorderOptions options)
    {
        _options = options;
        _target = options.Target;
        _volumes = [(float)options.SpeakerVolume, (float)options.MicrophoneVolume];
        _volumesUsed = [.. _volumes];
        try
        {
            nint screen = options.Target switch
            {
                ScreenTarget t => t.Screen.Handle,
                AreaTarget t => t.Screen.Handle,
                WindowTarget t => AppWindows.ScreenOf(t.Window.Handle),
                _ => throw new ArgumentException("Unknown target."),
            };
            _graphics = new GraphicsDevice(screen);
            _picture = OpenPicture(options.Target);

            // The video keeps this size, whatever happens to the window or screen from now on.
            (_width, _height) = CanvasFit.CanvasFor(_picture.Area.Width, _picture.Area.Height);
            _canvas = new CanvasRenderer(_graphics, _width, _height);
            int bitrate = options.VideoBitrate ?? VideoSize.Bitrate(options.Quality, _width, _height, options.Fps);
            _writer = new Mp4Writer(options.Path, _graphics, _width, _height, options.Fps, bitrate, options.HardwareEncoder,
                withSound: options.Speaker is not null || options.Microphone is not null);

            foreach (var info in new[] { options.Speaker, options.Microphone })
            {
                if (info is null) continue;
                var file = options.SeparateSound
                    ? new WaveFileWriter(System.IO.Path.ChangeExtension(options.Path, info.Kind.ToString().ToLowerInvariant() + ".wav"),
                        new WaveFormat(AudioFormat.SampleRate, 16, AudioFormat.Channels))
                    : null;
                _sound.Add((new SoundDevice(info, info.Kind == SoundKind.Speaker ? options.FollowSpeaker : options.FollowMicrophone), file));
            }
            if (options.Camera is not null)
            {
                _camera = new CameraSource(_graphics, options.Camera);
                if (options.CameraPlace == CameraPlace.SeparateFile)
                {
                    _cameraCanvas = new CanvasRenderer(_graphics, _camera.Width, _camera.Height, sourceColour: _camera.Colour);
                    _cameraWriter = new Mp4Writer(System.IO.Path.ChangeExtension(options.Path, ".camera.mp4"), _graphics,
                        _camera.Width, _camera.Height, options.Fps, bitrate / 2, options.HardwareEncoder, withSound: false);
                }
                else
                {
                    var corner = CanvasFit.Corner(options.CameraPlace, options.CameraSize, _camera.Width, _camera.Height, _width, _height);
                    _cameraCanvas = new CanvasRenderer(_graphics, _width, _height, corner, _camera.Colour);
                }
                _camera.WaitForFirstPicture(TimeSpan.FromSeconds(8));
            }

            // Drawing the first time makes the graphics driver prepare itself, which can take a few hundred milliseconds.
            using (var scratch = _graphics.CreateNv12Texture(_width, _height))
            {
                _canvas.Draw(_picture.Texture, _picture.Area, scratch);
                if (_cameraWriter is null) _camera?.Draw(Qpc.Now, _cameraCanvas!, scratch);
                _graphics.Context.Flush();
            }
        }
        catch
        {
            Release(); // otherwise the camera would stay on
            throw;
        }
    }

    /// <summary>The recording begins now.</summary>
    public void Begin()
    {
        // Slightly ahead, so that all sources are running when position zero comes.
        _start = Qpc.Now + 150 * Qpc.TicksPerMs;
        _picture.SetStart(_start);
        foreach (var (device, _) in _sound) device.Start(_start);
        _videoThread = StartThread("Video", RunVideo);
        _soundThread = StartThread("Sound mixer", RunSound);
    }

    private Thread StartThread(string name, Action body)
    {
        var thread = new Thread(() =>
        {
            try { body(); }
            catch (Exception e)
            {
                Interlocked.CompareExchange(ref _failure, e, null);
                Interlocked.CompareExchange(ref _stopAt, Qpc.Now, long.MaxValue);
            }
        }) { IsBackground = true, Name = name, Priority = ThreadPriority.AboveNormal };
        thread.Start();
        return thread;
    }

    private void RunVideo()
    {
        // The PC and its screen stay on while recording. This ends together with the thread.
        SetThreadExecutionState(0x80000003);
        long period = Qpc.TicksPerSecond / _options.Fps;
        for (long n = 0; ;)
        {
            if (Interlocked.Exchange(ref _nextPicture, null) is { } next)
            {
                var old = _picture;
                next.SetStart(_start + _pauses.LeftOut);
                _picture = next;
                _earlierUpdates += old.FramesReceived;
                _earlierSizeChanges += old.SizeChanges;
                Task.Run(old.Dispose); // takes a moment
            }
            long time = n * Qpc.TicksPerSecond / _options.Fps;
            if (_pauses.ClockAt(time) is not { } clock)
            {
                if (IsOver(Qpc.Now)) return;
                Qpc.SleepUntil(Qpc.Now + period);
                _picture.AdvanceTo(Qpc.Now - VideoDelay); // otherwise old pictures would block the new ones
                continue;
            }
            long moment = _start + clock;
            if (moment >= Interlocked.Read(ref _stopAt)) return;
            Qpc.SleepUntil(moment + VideoDelay);
            if (_pauses.ClockAt(time) != clock) continue; // paused before the first picture
            WasAsleep(moment + VideoDelay);
            if (IsOver(moment)) return;

            // The nearest screen update, not the last one before: otherwise the picture trails the sound by half a frame.
            bool ready = _picture.AdvanceTo(moment + period / 2);
            // Too late to keep up: leave this one out. The previous picture stays visible, so timing is unaffected.
            if (!ready || Qpc.Now - moment - VideoDelay > 2 * period) _skipped++;
            else WritePicture(time, moment);
            n++;
        }
    }

    private void End(string reason, long at)
    {
        if (Interlocked.CompareExchange(ref _stopAt, at, long.MaxValue) == long.MaxValue) EndReason = reason;
    }

    private void WasAsleep(long due) { if (Qpc.Now - due > LongestHalt) End("The PC was asleep.", due); }

    /// <summary>Also ends the recording when there is nothing left to record.</summary>
    private bool IsOver(long moment)
    {
        if (_picture.IsGone && Volatile.Read(ref _nextPicture) is null)
            End(_target is WindowTarget ? "The recorded application was closed." : "The recorded screen was disconnected.", moment);
        return moment >= Interlocked.Read(ref _stopAt);
    }

    private void WritePicture(long time, long moment)
    {
        bool accepted = _writer.WriteFrame(time, target =>
        {
            _canvas.Draw(_picture.Texture, _picture.Area, target);
            if (_cameraWriter is null) _camera?.Draw(moment, _cameraCanvas!, target);
        });
        if (accepted) _written++; else _dropped++;
        if (_camera is { Failure: null }) _cameraWriter?.WriteFrame(time, target => _camera.Draw(moment, _cameraCanvas!, target));
    }

    private void RunSound()
    {
        if (_sound.Count == 0) return;
        var mix = new float[SoundBlock * AudioFormat.Channels];
        var one = new float[mix.Length];
        var pcm = new short[mix.Length];
        long position = 0;
        for (long block = 0; ; block++)
        {
            long end = _start + AudioFormat.TimeOf((block + 1) * SoundBlock);
            if (end >= Interlocked.Read(ref _stopAt)) return;
            Qpc.SleepUntil(end + SoundDelay);
            WasAsleep(end + SoundDelay);
            if (end >= Interlocked.Read(ref _stopAt)) return;

            bool leftOut = _pauses.IsLeftOut(block), fadeIn = _pauses.IsLeftOut(block - 1), fadeOut = _pauses.IsLeftOut(block + 1);
            Array.Clear(mix);
            foreach (var (device, file) in _sound)
            {
                Array.Clear(one);
                device.Track.MixInto(one); // during a pause too, to throw it away
                if (leftOut) continue;
                if (fadeIn) Fade(one, 0, 1);
                if (fadeOut) Fade(one, one.Length / AudioFormat.Channels - 1, -1);
                if (file is not null)
                {
                    ToPcm(one, pcm);
                    file.Write(MemoryMarshal.AsBytes(pcm.AsSpan()));
                    if (block % 47 == 0) file.Flush(); // about every second, also completes the file for the case of a crash
                }
                ref float used = ref _volumesUsed[(int)device.Kind];
                float volume = Volatile.Read(ref _volumes[(int)device.Kind]);
                for (int i = 0; i < mix.Length; i++) mix[i] += one[i] * (used + (volume - used) * i / mix.Length); // gradually, to avoid clicks
                used = volume;
            }
            if (leftOut) continue;
            ToPcm(mix, pcm);
            _writer.WriteSound(position, pcm);
            position += SoundBlock;
        }
    }

    /// <summary>Silent at <paramref name="edge"/>, full strength a few milliseconds away from it.</summary>
    private static void Fade(float[] samples, int edge, int direction)
    {
        for (int i = 0; i < FadeSamples; i++)
            for (int c = 0; c < AudioFormat.Channels; c++) samples[(edge + i * direction) * AudioFormat.Channels + c] *= i / (float)FadeSamples;
    }

    private static void ToPcm(float[] from, short[] to)
    {
        for (int i = 0; i < from.Length; i++) to[i] = (short)MathF.Round(Math.Clamp(from[i], -1f, 1f) * short.MaxValue);
    }

    /// <summary>Stops, waits for the encoders and completes the file.</summary>
    public RecorderReport Stop() => OnWorker(Finish);

    private RecorderReport Finish()
    {
        Interlocked.CompareExchange(ref _stopAt, Qpc.Now, long.MaxValue);
        _videoThread!.Join();
        _soundThread!.Join();
        double seconds = _pauses.LengthAt(Interlocked.Read(ref _stopAt) - _start) / (double)Qpc.TicksPerSecond;
        _writer.Complete();
        _cameraWriter?.Complete();
        return new RecorderReport(_start, seconds, _graphics.AdapterName, _writer.VideoEncoder, _width, _height,
            _written, _dropped, _skipped, _earlierUpdates + _picture.FramesReceived, _earlierSizeChanges + _picture.SizeChanges,
            _sound.Select(s => new SoundReport(s.Device.Name, s.Device.Kind, s.Device.Track.Packets, s.Device.Track.Jumps,
                s.Device.Track.LateSamples * 1000.0 / AudioFormat.SampleRate, s.Device.Track.WorstErrorMs, s.Device.Changes, s.Device.Failure?.Message)).ToList(),
            _camera is null ? null : new CameraReport(_camera.Name, _camera.Width, _camera.Height, _camera.Fps, _camera.Pictures,
                _camera.AverageDelayMs, _camera.Failure?.Message),
            _pauses.Finished.Select(p => new PauseReport(p.From, p.To)).ToList(), EndReason);
    }

    public void Dispose() => OnWorker(() => { Release(); return 0; });

    private void Release()
    {
        // Parts can be missing when starting failed.
        Interlocked.CompareExchange(ref _stopAt, Qpc.Now, long.MaxValue);
        _videoThread?.Join();
        _soundThread?.Join();
        foreach (var (device, file) in _sound)
        {
            device.Dispose();
            file?.Dispose();
            if (file?.Filename is { } path && _videoThread is null) File.Delete(path); // cancelled before it began
        }
        _camera?.Dispose();
        _picture?.Dispose();
        _nextPicture?.Dispose();
        _cameraCanvas?.Dispose();
        _canvas?.Dispose();
        _cameraWriter?.Dispose();
        _writer?.Dispose();
        _graphics?.Dispose();
    }

    [LibraryImport("kernel32.dll")] private static partial uint SetThreadExecutionState(uint state);

    /// <summary>For tests.</summary>
    internal void BreakSound() { foreach (var (device, _) in _sound) device.Break(); }
}
