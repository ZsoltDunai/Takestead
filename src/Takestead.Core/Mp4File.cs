using System.Buffers.Binary;
using System.Text;
using static Takestead.Core.Mp4Pieces;

namespace Takestead.Core;

/// <summary>
/// The index of an ordinary MP4 file: where each picture and each bit of sound is, and when it belongs. Windows' own reader
/// ignores the corrections that other programs store in it, and does not tell where the key pictures are.
/// </summary>
public sealed class Mp4File
{
    private const long TicksPerSecond = 10_000_000;

    public sealed class Track
    {
        public required string Kind { get; init; }
        /// <summary>For example "avc1" for H.264 and "mp4a" for AAC.</summary>
        public required string Format { get; init; }
        /// <summary>Everything a decoder must know. Tracks with the same description can follow each other without encoding.</summary>
        public required byte[] Description { get; init; }
        public required uint Scale { get; init; }
        public required long[] Offsets { get; init; }
        public required int[] Sizes { get; init; }
        /// <summary>In units of <see cref="Scale"/>: when it is decoded, and how much later it is shown.</summary>
        public required long[] Decoded { get; init; }
        public required int[] Shifts { get; init; }
        /// <summary>The numbers of the pictures that do not need an earlier one.</summary>
        public required int[] Keys { get; init; }
        public required long Duration { get; init; }
        /// <summary>What has to be added to every time in the file (100 ns): the correction, called "edit list".</summary>
        public required long Correction { get; init; }
        public required bool IsTurned { get; init; }

        public int Count => Sizes.Length;
        /// <summary>When a picture is shown, in 100 ns.</summary>
        public long TimeOf(int sample) => Ticks(Decoded[sample] + Shifts[sample]) + Correction;
        /// <summary>The end of the picture that is shown last (100 ns). That is not always the one decoded last, but one of the last few.</summary>
        public long Length => Count == 0 ? 0 : Math.Max(0, Ticks(Enumerable.Range(Math.Max(0, Count - 64), Math.Min(Count, 64)).Max(i => Decoded[i] + Shifts[i]) + Duration - Decoded[^1]) + Correction);
        /// <summary>Pictures that depend on later ones cannot be cut off anywhere.</summary>
        public bool InOrder => Shifts.All(s => s == Shifts[0]);
        /// <summary>The number of the picture that is on screen at a time: the last one that is not later. Only when they are <see cref="InOrder"/>.</summary>
        public int ShownAt(long time)
        {
            int low = 0, high = Count - 1;
            while (low < high)
            {
                int middle = (low + high + 1) / 2;
                if (TimeOf(middle) <= time) low = middle; else high = middle - 1;
            }
            return low;
        }
        /// <summary>The part of an H.264 description that a decoder needs ("avcC"), without the head of the box.</summary>
        public required byte[]? H264 { get; init; }
        private long Ticks(long units) => (long)((Int128)units * TicksPerSecond / Scale);
    }

    public required IReadOnlyList<Track> Tracks { get; init; }
    public Track? Video => Tracks.FirstOrDefault(t => t.Kind == "vide");
    public Track? Sound => Tracks.FirstOrDefault(t => t.Kind == "soun");

    /// <exception cref="InvalidDataException">The file is damaged, or not an MP4.</exception>
    public static Mp4File Open(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16);
        for (long at = 0; NextBox(file, at) is { } box; at += box.Size)
        {
            if (box.Type != "moov") continue;
            byte[] movie = Read(file, box.Start, box.Size, 512 << 20);
            try
            {
                if (Find(movie, 8, "mvex") >= 0) throw new InvalidDataException("This recording was never completed.");
                uint scale = U32(movie, Mp4Pieces.Path(movie, 0, "mvhd") is var h && movie[h + 8] == 1 ? h + 28 : h + 20);
                return new Mp4File
                {
                    Tracks = Children(movie, 0, 8).Where(t => TypeAt(movie, t) == "trak").Select(t => ReadTrack(movie, t, Math.Max(1, scale), file.Length)).OfType<Track>().ToList(),
                };
            }
            catch (Exception e) when (e is ArgumentException or IndexOutOfRangeException or OverflowException) { throw new InvalidDataException("The index of this MP4 file is damaged.", e); }
        }
        throw new InvalidDataException("This is not a complete MP4 file.");
    }

    private static Track? ReadTrack(byte[] d, int track, uint movieScale, long fileLength)
    {
        int head = Mp4Pieces.Path(d, track, "tkhd"), media = Mp4Pieces.Path(d, track, "mdia"), info = Mp4Pieces.Path(d, media, "mdhd");
        string kind = Encoding.Latin1.GetString(d, Mp4Pieces.Path(d, media, "hdlr") + 16, 4);
        if (kind is not ("vide" or "soun")) return null;
        bool wide = d[info + 8] == 1;
        uint scale = Math.Max(1, U32(d, info + (wide ? 28 : 20)));
        int tables = Mp4Pieces.Path(d, media, "minf", "stbl"), description = Mp4Pieces.Path(d, tables, "stsd");

        int sizes = Mp4Pieces.Path(d, tables, "stsz"), count = (int)U32(d, sizes + 16);
        uint same = U32(d, sizes + 12);
        if (count < 0 || same == 0 && sizes + 20 + 4L * count > d.Length || same != 0 && (long)same * count > fileLength) throw new InvalidDataException("The index of this MP4 file is damaged.");
        var size = new int[count];
        for (int i = 0; i < count; i++) size[i] = checked((int)(same != 0 ? same : U32(d, sizes + 20 + 4 * i)));

        var decoded = new long[count];
        long time = 0;
        int n = 0;
        foreach (var (run, value) in Rows(d, Mp4Pieces.Path(d, tables, "stts")))
            for (uint i = 0; i < run && n < count; i++) { decoded[n++] = time; time += value; }

        var shifts = new int[count];
        n = 0;
        if (Find(d, 8, "ctts", tables) is >= 0 and var ctts)
            foreach (var (run, value) in Rows(d, ctts))
                for (uint i = 0; i < run && n < count; i++) shifts[n++] = (int)value;

        int stss = Find(d, 8, "stss", tables);
        var keys = stss < 0 ? Enumerable.Range(0, count).ToArray()
            : Enumerable.Range(0, (int)U32(d, stss + 12)).Select(i => (int)U32(d, stss + 16 + 4 * i) - 1).Where(k => k >= 0 && k < count).ToArray();

        return new Track
        {
            Kind = kind, Format = TypeAt(d, description + 16), Description = d.AsSpan(description, (int)U32(d, description)).ToArray(),
            H264 = TypeAt(d, description + 16) == "avc1" && Find(d, 86, "avcC", description + 16) is >= 0 and var h264 ? d.AsSpan(h264 + 8, (int)U32(d, h264) - 8).ToArray() : null,
            Scale = scale, Offsets = Offsets(d, tables, size), Sizes = size, Decoded = decoded, Shifts = shifts, Keys = keys, Duration = time,
            Correction = Correction(d, track, scale, movieScale),
            IsTurned = kind == "vide" && U32(d, head + (d[head + 8] == 1 ? 60 : 48) + 4) != 0, // second number of the matrix
        };
    }

    private static IEnumerable<(uint, uint)> Rows(byte[] d, int box)
    {
        uint count = U32(d, box + 12);
        for (int i = 0; i < count; i++) yield return (U32(d, box + 16 + 8 * i), U32(d, box + 20 + 8 * i));
    }

    private static long[] Offsets(byte[] d, int tables, int[] sizes)
    {
        int small = Find(d, 8, "stco", tables), large = Find(d, 8, "co64", tables), chunks = Mp4Pieces.Path(d, tables, "stsc");
        int places = small >= 0 ? small : large;
        if (places < 0) throw new InvalidDataException("The MP4 file has no places.");
        var offsets = new long[sizes.Length];
        int count = (int)U32(d, places + 12), rows = (int)U32(d, chunks + 12), n = 0;
        for (int chunk = 0, row = 0; chunk < count && n < sizes.Length; chunk++)
        {
            while (row + 1 < rows && U32(d, chunks + 16 + 12 * (row + 1)) <= chunk + 1) row++;
            long at = small >= 0 ? U32(d, places + 16 + 4 * chunk) : I64(d, places + 16 + 8 * chunk);
            for (uint i = U32(d, chunks + 20 + 12 * row); i > 0 && n < sizes.Length; i--) { offsets[n] = at; at += sizes[n++]; }
        }
        return offsets;
    }

    /// <summary>An empty part delays the track; a first part that does not begin at zero means that its beginning is not to be shown.</summary>
    private static long Correction(byte[] d, int track, uint scale, uint movieScale)
    {
        int edits = Find(d, 8, "edts", track);
        if (edits < 0 || Find(d, 8, "elst", edits) is not (>= 0 and var list)) return 0;
        bool wide = d[list + 8] == 1;
        long delay = 0;
        for (int i = 0, at = list + 16; i < U32(d, list + 12); i++, at += wide ? 20 : 12)
        {
            long length = wide ? I64(d, at) : U32(d, at), from = wide ? I64(d, at + 8) : (int)U32(d, at + 4);
            if (from >= 0) return delay - (long)((Int128)from * TicksPerSecond / scale);
            delay += (long)((Int128)length * TicksPerSecond / movieScale);
        }
        return delay;
    }
}
