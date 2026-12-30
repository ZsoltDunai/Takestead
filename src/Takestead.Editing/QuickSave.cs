using Takestead.Capture;
using Takestead.Core;
using Takestead.Core.Editing;

namespace Takestead.Editing;

/// <summary>
/// Saves in seconds, by copying the pictures instead of encoding them again. That only works from a key picture on, so
/// pieces begin up to two seconds later. Only the sound is encoded again.
/// </summary>
public sealed class QuickSave
{
    private readonly Dictionary<string, Mp4File.Track?> _known = [];

    private Mp4File.Track? VideoOf(string file)
    {
        lock (_known) return _known.TryGetValue(file, out var track) ? track : _known[file] = Mp4File.Open(file).Video;
    }

    /// <returns>What would be saved, or why it cannot be done, in words for the user.</returns>
    public (Edit? Edit, string? Reason) Plan(Edit edit)
    {
        if (edit.NoQuickSave() is { } reason) return (null, reason);
        byte[]? description = null;
        var keys = new List<IReadOnlyList<long>>();
        var used = edit.Pieces.Select(p => p.Recording).ToHashSet();
        for (int i = 0; i < edit.Recordings.Count; i++)
        {
            if (!used.Contains(i)) { keys.Add([]); continue; }
            var recording = edit.Recordings[i];
            if (VideoOf(recording.File) is not { H264: { } h264, InOrder: true } track) return (null, "this kind of video cannot be cut without encoding");
            if ((recording.Width, recording.Height) != (edit.Width, edit.Height) || description is not null && !description.AsSpan().SequenceEqual(h264)) return (null, "the recordings are of different kinds");
            description = h264;
            keys.Add(KeysOf(edit, track));
        }
        return edit.ForQuickSave(keys) is { } quick ? (quick, null) : (null, "no piece is long enough");
    }

    /// <summary>The numbers of the pictures at which a key picture is on screen.</summary>
    private static List<long> KeysOf(Edit edit, Mp4File.Track track)
    {
        var numbers = new List<long>(track.Keys.Length);
        long early = Readers.TimeIn(edit, 0);
        foreach (int key in track.Keys)
        {
            long number = (long)Int128.Max(0, ((Int128)(track.TimeOf(key) - early) * edit.Fps + 9_999_999) / 10_000_000);
            if (track.ShownAt(Readers.TimeIn(edit, number)) == key && (numbers.Count == 0 || numbers[^1] < number)) numbers.Add(number);
        }
        return numbers;
    }

    /// <param name="edit">From <see cref="Plan"/>.</param>
    public void Save(Edit edit, string path, IProgress<double>? progress, CancellationToken stop)
    {
        long bytes = edit.Pieces.Sum(p => (long)(edit.Recordings[p.Recording] is var r ? r.Bytes * (p.Length / (double)edit.Fps) / Math.Max(1, r.Seconds) : 0));
        Exporter.Write(edit, path, bytes, stop, (part, check) =>
        {
            var tracks = edit.Recordings.Select((r, i) => edit.Pieces.Any(p => p.Recording == i) ? VideoOf(r.File) : null).ToList();
            var files = new FileStream?[tracks.Count];
            using var sound = new Exporter.Sound(edit);
            try
            {
                using var writer = new Mp4Writer(part, tracks.First(t => t is not null)!, edit.Width, edit.Height, edit.Fps, (int)Math.Clamp(bytes * 8 / Math.Max(1, edit.Seconds), 100_000, 200_000_000), Exporter.HasSound(edit));
                var data = Array.Empty<byte>();
                long start = 0;
                int last = -1;
                for (int i = 0; i < edit.Pieces.Count; i++)
                {
                    var piece = edit.Pieces[i];
                    var track = tracks[piece.Recording]!;
                    // In large portions: a hard disk is slow at going back and forth.
                    var file = files[piece.Recording] ??= new FileStream(edit.Recordings[piece.Recording].File, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 8 << 20);
                    long begin = edit.TimeOf(start), shift = begin - edit.TimeOf(piece.From), end = edit.TimeOf(start + piece.Length);
                    int first = edit.GoesOn(i) ? last + 1 : track.ShownAt(Readers.TimeIn(edit, piece.From));
                    last = track.ShownAt(Readers.TimeIn(edit, piece.To - 1));
                    long Time(int n) => Math.Clamp(track.TimeOf(n) + shift, begin, end);
                    int nextKey = Array.BinarySearch(track.Keys, first) is var k && k < 0 ? ~k : k;
                    for (int n = first; n <= last; n++)
                    {
                        if (n % 16 == 0)
                        {
                            check();
                            long position = start + Math.Max(0, track.TimeOf(n) - edit.TimeOf(piece.From)) * edit.Fps / Qpc.TicksPerSecond;
                            sound.WriteUpTo(writer, position + edit.Fps);
                            progress?.Report(position / (double)edit.Length);
                        }
                        int size = track.Sizes[n];
                        if (data.Length < size) data = new byte[size * 2];
                        file.Position = track.Offsets[n];
                        file.ReadExactly(data, 0, size);
                        bool isKey = nextKey < track.Keys.Length && track.Keys[nextKey] == n;
                        if (isKey) nextKey++;
                        long time = Time(n);
                        writer.WriteCompressed(time, Math.Max(1, (n == last ? end : Time(n + 1)) - time), isKey, data.AsSpan(0, size));
                    }
                    start += piece.Length;
                }
                sound.WriteUpTo(writer, edit.Length);
                writer.Complete();
            }
            finally { foreach (var file in files) file?.Dispose(); }
        });
    }
}
