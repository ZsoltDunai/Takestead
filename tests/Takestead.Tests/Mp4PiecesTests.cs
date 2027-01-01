using System.Buffers.Binary;
using System.Text;
using Takestead.Core;
using Xunit;

namespace Takestead.Tests;

public sealed class Mp4PiecesTests : IDisposable
{
    private readonly string _path = Path.GetTempFileName();
    public void Dispose() => File.Delete(_path);

    // Two tracks: pictures (scale 30000) and sound (scale 48000). Each sample is a different text, so mix-ups show.
    private static readonly string[] Pictures = [.. Enumerable.Range(0, 9).Select(i => $"<picture {i}{new string('.', i)}>")];
    private static readonly string[] Sounds = [.. Enumerable.Range(0, 15).Select(i => $"<sound {i}>")];

    [Fact]
    public void A_finished_file_holds_every_sample_at_the_right_place()
    {
        File.WriteAllBytes(_path, Recording(pieces: 3));
        Assert.True(Mp4Pieces.IsUnfinished(_path));
        Assert.Equal(15 * 1024 / 48000.0, Mp4Pieces.Finish(_path)!.Value.TotalSeconds, 3);
        Assert.False(Mp4Pieces.IsUnfinished(_path));

        byte[] file = File.ReadAllBytes(_path);
        Assert.Equal(["ftyp", "mdat", "moov"], Boxes(file, 0, file.Length).Select(b => b.Type));
        Assert.Equal(Pictures, Samples(file, 0));
        Assert.Equal(Sounds, Samples(file, 1));
        Assert.Equal([1u, 4u, 7u], Numbers(file, 0, "stss", 16)); // the first picture of each piece
    }

    [Fact]
    public void Files_from_a_browser_keep_their_samples_and_times()
    {
        File.WriteAllBytes(_path, Recording(pieces: 3, browser: true));
        Assert.Equal(15 * 1024 / 48000.0, Mp4Pieces.Finish(_path)!.Value.TotalSeconds, 3);
        byte[] file = File.ReadAllBytes(_path);
        Assert.Equal(Pictures, Samples(file, 0));
        Assert.Equal(Sounds, Samples(file, 1));
        // Each piece begins 10 later than its samples say: the last one before it lasts longer.
        Assert.Equal([2u, 1000u, 1u, 1010u, 2u, 1000u, 1u, 1010u, 3u, 1000u], Numbers(file, 0, "stts", 16));
    }

    [Fact]
    public void A_piece_that_points_outside_its_data_is_refused_and_the_file_stays()
    {
        byte[] bad = Recording(pieces: 2, browser: true, wrong: 4);
        File.WriteAllBytes(_path, bad);
        Assert.Throws<InvalidDataException>(() => Mp4Pieces.Finish(_path));
        Assert.Equal(bad, File.ReadAllBytes(_path));
    }

    [Theory]
    [InlineData(1)]   // cut inside the last piece's data
    [InlineData(60)]  // most of it is missing
    [InlineData(140)] // cut inside the description of the piece
    public void After_a_crash_everything_but_the_last_piece_is_kept(int missing)
    {
        byte[] whole = Recording(pieces: 3);
        File.WriteAllBytes(_path, whole[..^missing]);
        Assert.Equal(10 * 1024 / 48000.0, Mp4Pieces.Finish(_path)!.Value.TotalSeconds, 3);
        byte[] file = File.ReadAllBytes(_path);
        Assert.Equal(Pictures[..6], Samples(file, 0));
        Assert.Equal(Sounds[..10], Samples(file, 1));
    }

    [Fact]
    public void Other_files_are_left_alone()
    {
        foreach (byte[] content in new[] { [], new byte[5], Encoding.ASCII.GetBytes("This is not a video at all."), Recording(pieces: 0), Recording(pieces: 1)[..^1] })
        {
            File.WriteAllBytes(_path, content);
            Assert.Null(Mp4Pieces.Finish(_path));
            Assert.Equal(content, File.ReadAllBytes(_path));
        }
        File.WriteAllBytes(_path, Recording(pieces: 2));
        Mp4Pieces.Finish(_path);
        byte[] finished = File.ReadAllBytes(_path);
        Assert.Null(Mp4Pieces.Finish(_path)); // a second time changes nothing
        Assert.Equal(finished, File.ReadAllBytes(_path));
    }

    // A small file as Windows writes it, or as browsers do: counted from the start of each piece, with the time it begins

    private static byte[] Recording(int pieces, bool browser = false, uint wrong = 0)
    {
        var file = new List<byte>();
        file.AddRange(Box("ftyp", Encoding.ASCII.GetBytes("mp42\0\0\0\0")));
        file.AddRange(Box("moov", Full("mvhd", 0, [0, 0, 1000, 0, .. new uint[20]]), Track(1, 30000), Track(2, 48000),
            Box("mvex", Full("trex", 0, [1, 1, 0, 0, 0x10000]), Full("trex", 0, [2, 1, 1024, 0, 0]))));
        for (int p = 0; p < pieces; p++)
        {
            var pictures = Pictures.Skip(p * 3).Take(3).ToList();
            var sounds = Sounds.Skip(p * 5).Take(5).ToList();
            byte[] data = Encoding.ASCII.GetBytes(string.Concat(pictures) + string.Concat(sounds));
            byte[] Head(ulong at) => Box("moof", Full("mfhd", 0, [(uint)p + 1]),
                Box("traf", Full("tfhd", 1, [1, (uint)(at >> 32), (uint)at]),
                    Full("trun", 0x701, [3, 0, .. pictures.SelectMany((s, i) => new[] { 1000u, (uint)s.Length, i == 0 ? 0u : 0x10000u })])),
                Box("traf", Full("tfhd", 1, [2, (uint)(at >> 32), (uint)at]),
                    Full("trun", 0x201, [5, (uint)string.Concat(pictures).Length, .. sounds.Select(s => (uint)s.Length)])));
            byte[] Other(uint data) => Box("moof", Full("mfhd", 0, [(uint)p + 1]),
                Box("traf", Full("tfhd", 0x20000, [1]), Full("tfdt", 0x01000000, [0, (uint)p * 3010]),
                    Full("trun", 0x701, [3, data - wrong, .. pictures.SelectMany((s, i) => new[] { 1000u, (uint)s.Length, i == 0 ? 0u : 0x10000u })])),
                Box("traf", Full("tfhd", 0x20000, [2]), Full("tfdt", 0, [(uint)p * 5 * 1024]),
                    Full("trun", 0x201, [5, data + (uint)string.Concat(pictures).Length, .. sounds.Select(s => (uint)s.Length)])));
            file.AddRange(browser ? Other((uint)Other(0).Length + 8) : Head((ulong)(file.Count + Head(0).Length + 8)));
            file.AddRange(Box("mdat", data));
        }
        return [.. file];
    }

    private static byte[] Track(uint id, uint scale) => Box("trak", Full("tkhd", 0, [0, 0, id, 0, 0, .. new uint[15]]),
        Box("mdia", Full("mdhd", 0, [0, 0, scale, 0, 0]), Box("minf", Box("stbl", Full("stsd", 0, [0]), Full("stts", 0, [0]), Full("stco", 0, [0])))));

    private static byte[] Full(string type, uint flags, uint[] values) => Box(type, [.. new[] { flags }.Concat(values).SelectMany(v => BitConverter.GetBytes(v).Reverse())]);

    private static byte[] Box(string type, params byte[][] parts)
    {
        var box = new byte[8 + parts.Sum(p => p.Length)];
        BinaryPrimitives.WriteInt32BigEndian(box, box.Length);
        Encoding.ASCII.GetBytes(type, box.AsSpan(4));
        int at = 8;
        foreach (var part in parts) { part.CopyTo(box, at); at += part.Length; }
        return box;
    }

    // An independent reader for ordinary files

    private static IEnumerable<(string Type, int Start, int End)> Boxes(byte[] d, int from, int to)
    {
        while (from + 8 <= to)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(from));
            int head = 8;
            if (size == 1) (size, head) = (BinaryPrimitives.ReadInt64BigEndian(d.AsSpan(from + 8)), 16);
            yield return (Encoding.ASCII.GetString(d, from + 4, 4), from + head, (int)(from + size));
            from += (int)size;
        }
    }

    private static List<uint> Numbers(byte[] d, int track, string table, int skip)
    {
        var trak = Boxes(d, 0, d.Length).Where(b => b.Type == "moov").SelectMany(b => Boxes(d, b.Start, b.End)).Where(b => b.Type == "trak").ElementAt(track);
        var at = trak;
        foreach (string type in new[] { "mdia", "minf", "stbl", table }) at = Boxes(d, at.Start, at.End).Single(b => b.Type == type);
        return [.. Enumerable.Range(0, (at.End - at.Start + 8 - skip) / 4).Select(i => BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(at.Start - 8 + skip + i * 4)))];
    }

    private static List<string> Samples(byte[] d, int track)
    {
        var sizes = Numbers(d, track, "stsz", 20);
        var offsets = Numbers(d, track, "co64", 16).Chunk(2).Select(o => (int)o[1]).ToList();
        var perChunk = Numbers(d, track, "stsc", 16).Chunk(3).ToList();
        var samples = new List<string>();
        for (int c = 0; c < offsets.Count; c++)
        {
            int at = offsets[c];
            for (uint n = perChunk.Last(r => r[0] <= c + 1)[1]; n > 0; n--) { samples.Add(Encoding.ASCII.GetString(d, at, (int)sizes[samples.Count])); at += (int)sizes[samples.Count - 1]; }
        }
        Assert.Equal(sizes.Count, samples.Count);
        return samples;
    }
}
