using System.Buffers.Binary;
using System.Text;

namespace Takestead.Core;

/// <summary>
/// A recording is written in small pieces ("fragmented MP4"), each complete in itself, so that a crash or power cut only
/// costs the last moment. Many editors do not like such files. This turns one into an ordinary MP4 without copying it:
/// the sound and picture data stay where they are, and one index for everything is added at the end.
/// </summary>
public static class Mp4Pieces
{
    private sealed class Track
    {
        public required uint Id;
        public required byte[] Box;
        public uint UsualDuration, UsualSize, UsualFlags, Scale;
        public readonly List<uint> Sizes = [], Durations = [];
        public readonly List<int> Shifts = [];
        public readonly List<uint> KeySamples = [];
        public readonly List<(long Offset, uint Samples)> Chunks = [];
        public long Length;

        /// <summary>Browsers write the length of each sample only roughly, but exactly when a piece begins.</summary>
        public void BeginPiece(long time)
        {
            if (Durations.Count == 0) return;
            long last = Durations[^1] + time - Length;
            if (last is <= 0 or > uint.MaxValue) return;
            Durations[^1] = (uint)last;
            Length = time;
        }
    }

    /// <summary>Whether the file is still in pieces, because the program that wrote it never finished it.</summary>
    public static bool IsUnfinished(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return FindHeader(file) is { } header && Find(Read(file, header.Start, header.Size), 8, "mvex") >= 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { return false; }
    }

    /// <returns>The length of the recording, or null when nothing usable is in the file. Then it is left as it was.</returns>
    public static TimeSpan? Finish(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 1 << 16);
        if (FindHeader(file) is not { } header) return null;
        byte[] old = Read(file, header.Start, header.Size);
        int extends = Find(old, 8, "mvex");
        if (extends < 0) return null;

        var tracks = ReadTracks(old, extends);
        long end = header.Start + header.Size;
        while (NextBox(file, end) is { } box)
        {
            if (box.Type == "moof")
            {
                // A piece without all of its data is the one that was being written.
                if (NextBox(file, box.Start + box.Size) is not { Type: "mdat" } data) break;
                AddPiece(Read(file, box.Start, box.Size), tracks, box.Start, data.Start + data.Header, data.Start + data.Size);
                end = data.Start + data.Size;
            }
            else end = box.Start + box.Size;
        }
        if (tracks.All(t => t.Sizes.Count == 0)) return null;

        // First the new index, then one small write that hides the pieces: at every moment the file can be read.
        double seconds = tracks.Max(t => t.Length / (double)t.Scale);
        byte[] index = Index(old, tracks, seconds);
        file.SetLength(end);
        file.Position = end;
        file.Write(index);
        file.Flush(flushToDisk: true);
        var cover = new byte[16]; // everything between the file type and the new index is now one block of data
        BinaryPrimitives.WriteUInt32BigEndian(cover, 1);
        Encoding.ASCII.GetBytes("mdat", cover.AsSpan(4));
        BinaryPrimitives.WriteInt64BigEndian(cover.AsSpan(8), end - header.Start);
        file.Position = header.Start;
        file.Write(cover);
        file.Flush(flushToDisk: true);
        return TimeSpan.FromSeconds(seconds);
    }

    // Reading

    internal readonly record struct Box(long Start, long Size, int Header, string Type);

    /// <summary>Null at the end of the file, or when the next box is not completely there.</summary>
    internal static Box? NextBox(FileStream file, long at)
    {
        Span<byte> head = stackalloc byte[16];
        if (at + 8 > file.Length) return null;
        file.Position = at;
        int read = file.ReadAtLeast(head, 16, throwOnEndOfStream: false);
        long size = BinaryPrimitives.ReadUInt32BigEndian(head);
        int header = 8;
        if (size == 1 && read == 16) (size, header) = (BinaryPrimitives.ReadInt64BigEndian(head[8..]), 16);
        if (size < header || at + size > file.Length) return null;
        return new Box(at, size, header, Encoding.Latin1.GetString(head.Slice(4, 4)));
    }

    private static Box? FindHeader(FileStream file)
    {
        for (long at = 0; NextBox(file, at) is { } box; at += box.Size)
        {
            if (box.Type == "moov") return box;
            if (box.Type is "mdat" or "moof" || at == 0 && box.Type != "ftyp") return null;
        }
        return null;
    }

    internal static byte[] Read(FileStream file, long at, long size, long most = 64 << 20)
    {
        if (size > most) throw new InvalidDataException("This is not a usable MP4 file.");
        var data = new byte[size];
        file.Position = at;
        file.ReadExactly(data);
        return data;
    }

    internal static uint U32(byte[] d, int at) => BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(at));
    internal static long I64(byte[] d, int at) => BinaryPrimitives.ReadInt64BigEndian(d.AsSpan(at));
    internal static string TypeAt(byte[] d, int at) => Encoding.Latin1.GetString(d, at + 4, 4);

    internal static IEnumerable<int> Children(byte[] d, int box, int header)
    {
        int end = box + (int)U32(d, box);
        for (int at = box + header; at + 8 <= end && U32(d, at) >= 8; at += (int)U32(d, at)) yield return at;
    }

    /// <summary>Position of the first box of a type inside the box at the start of <paramref name="d"/>, or -1.</summary>
    internal static int Find(byte[] d, int header, string type, int box = 0) =>
        Children(d, box, header).Where(at => TypeAt(d, at) == type).DefaultIfEmpty(-1).First();

    internal static int Path(byte[] d, int box, params string[] types)
    {
        foreach (string type in types) if ((box = Find(d, 8, type, box)) < 0) throw new InvalidDataException($"The MP4 file has no {type}.");
        return box;
    }

    private static List<Track> ReadTracks(byte[] movie, int extends)
    {
        var tracks = new List<Track>();
        foreach (int at in Children(movie, 0, 8).Where(at => TypeAt(movie, at) == "trak"))
        {
            byte[] box = movie.AsSpan(at, (int)U32(movie, at)).ToArray();
            int head = Path(box, 0, "tkhd"), media = Path(box, 0, "mdia", "mdhd");
            tracks.Add(new Track { Id = U32(box, head + (box[head + 8] == 1 ? 28 : 20)), Scale = Math.Max(1, U32(box, media + (box[media + 8] == 1 ? 28 : 20))), Box = box });
        }
        foreach (int at in Children(movie, extends, 8).Where(at => TypeAt(movie, at) == "trex"))
            if (tracks.Find(t => t.Id == U32(movie, at + 12)) is { } track)
                (track.UsualDuration, track.UsualSize, track.UsualFlags) = (U32(movie, at + 20), U32(movie, at + 24), U32(movie, at + 28));
        return tracks;
    }

    private static void AddPiece(byte[] piece, List<Track> tracks, long pieceStart, long data, long dataEnd)
    {
        long next = data;
        foreach (int part in Children(piece, 0, 8).Where(at => TypeAt(piece, at) == "traf"))
        {
            int head = Path(piece, part, "tfhd"), at = head + 16;
            uint flags = U32(piece, head + 8) & 0xFFFFFF;
            if (tracks.Find(t => t.Id == U32(piece, head + 12)) is not { } track) continue;
            long start = next;
            if ((flags & 1) != 0) { start = I64(piece, at); at += 8; }
            if ((flags & 2) != 0) at += 4;
            uint duration = track.UsualDuration, size = track.UsualSize, kind = track.UsualFlags;
            if ((flags & 8) != 0) { duration = U32(piece, at); at += 4; }
            if ((flags & 16) != 0) { size = U32(piece, at); at += 4; }
            if ((flags & 32) != 0) kind = U32(piece, at);
            if (start < data || start > dataEnd) start = data; // the place it claims cannot be right
            if ((flags & 0x20001) == 0x20000) start = pieceStart; // the way browsers do it
            if (Find(piece, 8, "tfdt", part) is >= 0 and var time) track.BeginPiece(piece[time + 8] == 1 ? I64(piece, time + 12) : U32(piece, time + 12));

            foreach (int run in Children(piece, part, 8).Where(r => TypeAt(piece, r) == "trun"))
            {
                uint has = U32(piece, run + 8) & 0xFFFFFF, count = U32(piece, run + 12), firstKind = kind;
                int p = run + 16;
                long from = next;
                if ((has & 1) != 0) { from = start + (int)U32(piece, p); p += 4; }
                bool first = (has & 4) != 0;
                if (first) { firstKind = U32(piece, p); p += 4; }
                long position = from;
                for (uint i = 0; i < count; i++)
                {
                    uint d = duration, s = size, k = i == 0 && first ? firstKind : kind;
                    int shift = 0;
                    if ((has & 0x100) != 0) { d = U32(piece, p); p += 4; }
                    if ((has & 0x200) != 0) { s = U32(piece, p); p += 4; }
                    if ((has & 0x400) != 0) { k = U32(piece, p); p += 4; }
                    if ((has & 0x800) != 0) { shift = (int)U32(piece, p); p += 4; }
                    if (position < data || position + s > dataEnd) throw new InvalidDataException("A piece of the recording points outside its data.");
                    track.Sizes.Add(s);
                    track.Durations.Add(d);
                    track.Shifts.Add(shift);
                    if ((k & 0x10000) == 0) track.KeySamples.Add((uint)track.Sizes.Count);
                    track.Length += d;
                    position += s;
                }
                if (count > 0) track.Chunks.Add((from, count));
                next = position;
            }
        }
    }

    // Writing

    private static byte[] Index(byte[] old, List<Track> tracks, double seconds)
    {
        int head = Path(old, 0, "mvhd");
        uint scale = U32(old, head + (old[head + 8] == 1 ? 28 : 20));
        long Movie(double s) => (long)Math.Round(s * scale);
        int n = 0;
        return Join("moov", Children(old, 0, 8).Where(at => TypeAt(old, at) != "mvex").Select(at => TypeAt(old, at) switch
        {
            "mvhd" => WithDuration(Slice(old, at), Movie(seconds), durationAt0: 24, durationAt1: 32),
            "trak" => TrackIndex(tracks[n], Movie(tracks[n++].Length / (double)tracks[n - 1].Scale)),
            _ => Slice(old, at),
        }));
    }

    private static byte[] TrackIndex(Track track, long movieDuration)
    {
        byte[] d = track.Box;
        byte[] Rebuild(int box) => Join(TypeAt(d, box), Children(d, box, 8).Select(at => TypeAt(d, at) switch
        {
            "tkhd" => WithDuration(Slice(d, at), movieDuration, durationAt0: 28, durationAt1: 36),
            "mdhd" => WithDuration(Slice(d, at), track.Length, durationAt0: 24, durationAt1: 32),
            "mdia" or "minf" => Rebuild(at),
            "stbl" => Join("stbl", Tables(track, Slice(d, Path(d, at, "stsd")))),
            _ => Slice(d, at),
        }));
        return Rebuild(0);
    }

    private static IEnumerable<byte[]> Tables(Track track, byte[] format)
    {
        yield return format;
        yield return Table("stts", Runs(track.Durations).Select(r => new[] { r.Count, r.Value }));
        if (track.Shifts.Any(s => s != 0))
            yield return Table("ctts", Runs(track.Shifts).Select(r => new[] { r.Count, (uint)r.Value }), version: (byte)(track.Shifts.Any(s => s < 0) ? 1 : 0));
        if (track.KeySamples.Count < track.Sizes.Count) yield return Table("stss", track.KeySamples.Select(k => new[] { k }));
        // Only where the number of samples changes from one chunk to the next.
        yield return Table("stsc", track.Chunks.Select((c, i) => (Chunk: (uint)i + 1, c.Samples))
            .Where((c, i) => i == 0 || track.Chunks[i - 1].Samples != c.Samples).Select(c => new[] { c.Chunk, c.Samples, 1u }));
        yield return Table("stsz", track.Sizes.Select(s => new[] { s }), before: 0);
        yield return Table("co64", track.Chunks.Select(c => new[] { (uint)(c.Offset >> 32), (uint)c.Offset }));
    }

    private static IEnumerable<(uint Count, T Value)> Runs<T>(List<T> values) where T : IEquatable<T>
    {
        for (int i = 0; i < values.Count;)
        {
            int start = i;
            while (i < values.Count && values[i].Equals(values[start])) i++;
            yield return ((uint)(i - start), values[start]);
        }
    }

    private static byte[] Table(string type, IEnumerable<uint[]> rows, byte version = 0, uint? before = null)
    {
        var list = rows.ToList();
        var box = new byte[12 + (before is null ? 0 : 4) + 4 + list.Sum(r => r.Length * 4)];
        int at = 0;
        void Put(uint value) { BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(at), value); at += 4; }
        Put((uint)box.Length);
        Encoding.ASCII.GetBytes(type, box.AsSpan(at)); at += 4;
        Put((uint)version << 24);
        if (before is { } b) Put(b);
        Put((uint)list.Count);
        foreach (var row in list) foreach (uint value in row) Put(value);
        return box;
    }

    private static byte[] Join(string type, IEnumerable<byte[]> children)
    {
        var parts = children.ToList();
        var box = new byte[8 + parts.Sum(p => p.Length)];
        BinaryPrimitives.WriteUInt32BigEndian(box, (uint)box.Length);
        Encoding.ASCII.GetBytes(type, box.AsSpan(4));
        int at = 8;
        foreach (var part in parts) { part.CopyTo(box, at); at += part.Length; }
        return box;
    }

    private static byte[] Slice(byte[] d, int at) => d.AsSpan(at, (int)U32(d, at)).ToArray();

    /// <summary>The short form of these boxes only has room for 32 bits, which a very long recording can exceed.</summary>
    private static byte[] WithDuration(byte[] box, long duration, int durationAt0, int durationAt1)
    {
        if (box[8] == 1) { BinaryPrimitives.WriteInt64BigEndian(box.AsSpan(durationAt1), duration); return box; }
        if (duration <= uint.MaxValue) { BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(durationAt0), (uint)duration); return box; }
        var wide = new byte[box.Length + 12];
        BinaryPrimitives.WriteUInt32BigEndian(wide, (uint)wide.Length);
        box.AsSpan(4, 8).CopyTo(wide.AsSpan(4));
        wide[8] = 1;
        box.AsSpan(12, 4).CopyTo(wide.AsSpan(16));                                        // created
        box.AsSpan(16, 4).CopyTo(wide.AsSpan(24));                                        // changed
        box.AsSpan(20, durationAt0 - 20).CopyTo(wide.AsSpan(28));                         // scale, or track number
        BinaryPrimitives.WriteInt64BigEndian(wide.AsSpan(durationAt1), duration);
        box.AsSpan(durationAt0 + 4).CopyTo(wide.AsSpan(durationAt1 + 8));
        return wide;
    }
}
