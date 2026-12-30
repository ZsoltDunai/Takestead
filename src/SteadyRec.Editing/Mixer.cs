using SteadyRec.Capture;
using SteadyRec.Core.Editing;

namespace SteadyRec.Editing;

/// <summary>The sound of the result: from the right places, at the chosen volumes, without a click at any cut.</summary>
public sealed class Mixer : IDisposable
{
    private const int Soft = AudioFormat.SampleRate / 200; // 5 ms

    private readonly Dictionary<string, ISoundFile?> _files = [];
    private float[] _one = [];

    /// <summary>Fills <paramref name="stereo"/> with the result from this sample on. After the end there is silence.</summary>
    public void Read(Edit edit, long from, Span<float> stereo)
    {
        stereo.Clear();
        long to = from + stereo.Length / 2, start = 0;
        for (int i = 0; i < edit.Pieces.Count && start < to; i++)
        {
            long end = edit.SampleOf(edit.StartOf(i) + edit.Pieces[i].Length);
            long first = Math.Max(from, start), last = Math.Min(to, end);
            if (first < last) Add(edit, i, first - start, end - start, stereo.Slice((int)(first - from) * 2, (int)(last - first) * 2));
            start = end;
        }
    }

    private void Add(Edit edit, int number, long at, long length, Span<float> stereo)
    {
        var piece = edit.Pieces[number];
        var before = edit.GoesOn(number) ? edit.Pieces[number - 1] : null;
        bool goesOn = edit.Pieces.Count > number + 1 && edit.GoesOn(number + 1);
        if (_one.Length < stereo.Length) _one = new float[stereo.Length];
        var one = _one.AsSpan(0, stereo.Length);
        double fadeIn = piece.FadeInSeconds * AudioFormat.SampleRate, fadeOut = piece.FadeOutSeconds * AudioFormat.SampleRate;
        foreach (var (path, volume, volumeBefore) in SoundsOf(edit.Recordings[piece.Recording], piece, before))
        {
            if (volume == 0 && volumeBefore == 0 || FileOf(path) is not { } file) continue;
            file.Read(edit.SampleOf(piece.From) + at, one);
            for (int i = 0; i < one.Length / 2; i++)
            {
                long place = at + i;
                double level = volume;
                if (place < Soft) level = volumeBefore + (volume - volumeBefore) * place / Soft; // from silence, or from the volume before
                if (!goesOn && length - 1 - place < Soft) level *= (length - 1 - place) / (double)Soft;
                if (place < fadeIn) level *= place / fadeIn;
                if (length - 1 - place < fadeOut) level *= (length - 1 - place) / fadeOut;
                stereo[i * 2] += (float)(one[i * 2] * level);
                stereo[i * 2 + 1] += (float)(one[i * 2 + 1] * level);
            }
        }
    }

    private static IEnumerable<(string Path, double Volume, double Before)> SoundsOf(Recording recording, Piece piece, Piece? before)
    {
        if (!recording.HasSeparateSound) { if (recording.HasSound) yield return (recording.File, piece.Volume / 100.0, (before?.Volume ?? 0) / 100.0); yield break; }
        if (recording.SpeakerFile is { } speaker) yield return (speaker, piece.SpeakerVolume / 100.0, (before?.SpeakerVolume ?? 0) / 100.0);
        if (recording.MicrophoneFile is { } microphone) yield return (microphone, piece.MicrophoneVolume / 100.0, (before?.MicrophoneVolume ?? 0) / 100.0);
    }

    private ISoundFile? FileOf(string path) => _files.TryGetValue(path, out var file) ? file : _files[path] = SoundFile.Open(path);

    /// <summary>The whole numbers that video files and most devices use.</summary>
    public static void ToPcm(ReadOnlySpan<float> from, Span<short> to)
    {
        for (int i = 0; i < from.Length; i++) to[i] = (short)MathF.Round(Math.Clamp(from[i], -1f, 1f) * short.MaxValue);
    }

    public void Dispose() { foreach (var file in _files.Values) file?.Dispose(); }
}
