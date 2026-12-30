using System.Runtime.InteropServices;
using SteadyRec.Capture;
using SteadyRec.Core;
using SteadyRec.Core.Editing;

namespace SteadyRec.Editing;

/// <summary>Saves an edit as a new video. The recordings are only read.</summary>
public static partial class Exporter
{
    private const int SoundBlock = AudioFormat.SampleRate / 10;
    private const long SpareBytes = 300L << 20;

    /// <summary>"NAME edited.mp4" next to the recording, with a number when that exists already.</summary>
    public static string NameFor(string recording)
    {
        string folder = Path.GetDirectoryName(Path.GetFullPath(recording))!, name = Path.GetFileNameWithoutExtension(recording) + " edited", path = Path.Combine(folder, name + ".mp4");
        for (int n = 2; File.Exists(path); n++) path = Path.Combine(folder, $"{name} ({n}).mp4");
        return path;
    }

    /// <summary>As much as the recordings have, but at least what is usual for this size: they are encoded a second time.</summary>
    public static int BitrateFor(Edit edit)
    {
        double most = edit.Pieces.Select(p => edit.Recordings[p.Recording]).Distinct().Max(r => r.Bytes * 8 / Math.Max(1, r.Seconds));
        int Usual(VideoQuality quality) => VideoSize.Bitrate(quality, edit.Width, edit.Height, edit.Fps);
        return (int)Math.Clamp(most, Usual(VideoQuality.Medium), Usual(VideoQuality.High));
    }

    /// <summary>Whether saving there would destroy something that belongs to the edit.</summary>
    public static bool IsPartOf(Edit edit, string path) => edit.Recordings.SelectMany(r => new[] { r.File, r.SpeakerFile, r.MicrophoneFile, r.CameraFile })
        .Any(f => f is not null && string.Equals(Path.GetFullPath(f), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase));

    internal static bool HasSound(Edit edit) => edit.Pieces.Any(p => edit.Recordings[p.Recording] is { HasSound: true } or { HasSeparateSound: true });

    /// <summary>With everything drawn into it, and every cut on the exact picture.</summary>
    /// <param name="progress">From 0 to 1.</param>
    public static void Save(Edit edit, string path, int bitrate, IProgress<double>? progress, CancellationToken stop) => Write(edit, path, (long)(edit.Seconds * (bitrate + AudioFormat.Bitrate) / 8), stop, (part, check) =>
    {
        using var graphics = new GraphicsDevice(Screens.All()[0].Handle);
        using var painter = new Painter(graphics, edit.Width, edit.Height);
        using var sound = new Sound(edit);
        var readers = new Readers?[edit.Recordings.Count];
        try
        {
            using var writer = new Mp4Writer(part, graphics, edit.Width, edit.Height, edit.Fps, bitrate, hardware: true, HasSound(edit));
            long position = 0;
            foreach (var piece in edit.Pieces)
                for (long picture = piece.From; picture < piece.To; picture++, position++)
                {
                    check();
                    sound.WriteUpTo(writer, position + edit.Fps / 2);
                    var reader = readers[piece.Recording] ??= new Readers(graphics, edit.Recordings[piece.Recording]);
                    reader.Show(Readers.TimeIn(edit, picture), piece.ShowCamera);
                    painter.Paint(edit, piece, picture, reader.Video.Picture, piece.ShowCamera ? reader.Camera?.Picture : null);
                    while (!writer.WriteFrame(edit.TimeOf(position), target => graphics.Context.CopyResource(target, painter.Canvas))) { check(); Thread.Sleep(1); }
                    if (position % 10 == 0) progress?.Report(position / (double)edit.Length);
                }
            sound.WriteUpTo(writer, edit.Length);
            writer.Complete();
        }
        finally { foreach (var reader in readers) reader?.Dispose(); }
    });

    /// <summary>Hands over the sound a little before the pictures that belong to it: the encoder waits for the one that is behind.</summary>
    internal sealed class Sound(Edit edit) : IDisposable
    {
        private readonly Mixer _mixer = new();
        private readonly bool _any = HasSound(edit);
        private readonly float[] _mixed = new float[SoundBlock * AudioFormat.Channels];
        private readonly short[] _pcm = new short[SoundBlock * AudioFormat.Channels];
        private long _next;

        public void WriteUpTo(Mp4Writer writer, long position)
        {
            if (!_any) return;
            for (long end = edit.SampleOf(Math.Min(position, edit.Length)); _next < end;)
            {
                int count = (int)Math.Min(SoundBlock, end - _next) * AudioFormat.Channels;
                _mixer.Read(edit, _next, _mixed.AsSpan(0, count));
                Mixer.ToPcm(_mixed.AsSpan(0, count), _pcm);
                writer.WriteSound(_next, _pcm.AsSpan(0, count));
                _next += count / AudioFormat.Channels;
            }
        }

        public void Dispose() => _mixer.Dispose();
    }

    /// <summary>The file gets its name only when it is complete. Whatever goes wrong before, nothing is left behind.</summary>
    internal static void Write(Edit edit, string path, long expected, CancellationToken stop, Action<string, Action> body)
    {
        if (IsPartOf(edit, path)) throw new IOException("Recordings are never overwritten. Choose another name.");
        path = Path.GetFullPath(path);
        string part = path + ".part";
        // Better now than after half an hour of work.
        if (File.Exists(path)) using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        string root = Path.GetPathRoot(path)!;
        long next = 0;
        void Check()
        {
            stop.ThrowIfCancellationRequested();
            if (Environment.TickCount64 < next) return;
            next = Environment.TickCount64 + 1000;
            if (Free(path) < SpareBytes / 3) throw new IOException($"There is not enough free space on {root}.");
        }
        if (Free(path) is var free && free < expected + SpareBytes)
            throw new IOException($"The video needs about {(expected + SpareBytes) / 1e9:0.0} GB, but only {free / 1e9:0.0} GB are free on {root}.");
        SetThreadExecutionState(0x80000001); // the PC does not go to sleep, but the screen may
        try
        {
            body(part, Check);
            stop.ThrowIfCancellationRequested();
            File.Move(part, path, overwrite: true);
        }
        finally
        {
            SetThreadExecutionState(0x80000000);
            try { File.Delete(part); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Also for folders on a network. When it cannot be found out, it is not a reason to stop.</summary>
    internal static long Free(string path) => GetDiskFreeSpaceExW(Path.GetDirectoryName(path)!, out long free, 0, 0) ? free : long.MaxValue;

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetDiskFreeSpaceExW(string folder, out long free, nint all, nint total);
    [LibraryImport("kernel32.dll")] private static partial uint SetThreadExecutionState(uint state);
}
