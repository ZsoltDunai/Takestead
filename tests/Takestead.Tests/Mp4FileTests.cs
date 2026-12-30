using System.Buffers.Binary;
using System.Text;
using Takestead.Core;
using Xunit;

namespace Takestead.Tests;

public sealed class Mp4FileTests : IDisposable
{
    private readonly string _path = Path.GetTempFileName();
    public void Dispose() => File.Delete(_path);

    private static byte[] Box(string type, params byte[][] parts)
    {
        var all = parts.SelectMany(p => p).ToArray();
        var box = new byte[8 + all.Length];
        BinaryPrimitives.WriteInt32BigEndian(box, box.Length);
        Encoding.ASCII.GetBytes(type, box.AsSpan(4));
        all.CopyTo(box, 8);
        return box;
    }

    private static byte[] Numbers(params int[] values)
    {
        var bytes = new byte[values.Length * 4];
        for (int i = 0; i < values.Length; i++) BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(i * 4), values[i]);
        return bytes;
    }

    private static readonly byte[] H264 = [1, 100, 0, 31, 0xFF, 0xE1, 0, 2, 7, 7, 1, 0, 1, 8];

    /// <summary>Six pictures in two groups of three, as other programs write them, and one empty track.</summary>
    private static byte[] Movie(int[]? shifts = null, int[]? edits = null, int turned = 0)
    {
        byte[] entry = Box("avc1", new byte[78], Box("btrt", Numbers(1, 2, 3)), Box("avcC", H264));
        var tables = new List<byte[]>
        {
            Box("stsd", Numbers(0, 1), entry), Box("stts", Numbers(0, 2, 4, 1000, 2, 500)), Box("stsz", Numbers(0, 0, 6, 10, 11, 12, 13, 14, 15)),
            Box("stsc", Numbers(0, 2, 1, 3, 1, 2, 2, 1)), Box("co64", Numbers(0, 3, 0, 100, 0, 200, 1, 0)), Box("stss", Numbers(0, 2, 1, 4)),
        };
        if (shifts is not null) tables.Add(Box("ctts", Numbers([1 << 24, shifts.Length, .. shifts.SelectMany(s => new[] { 1, s })])));
        byte[] track = Box("trak", Box("tkhd", Numbers([0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0x10000, turned, 0, 0, 0x10000, 0, 0, 0, 0x40000000, 0, 0])),
            edits is null ? [] : Box("edts", Box("elst", Numbers([0, edits.Length / 3, .. edits]))),
            Box("mdia", Box("mdhd", Numbers(0, 0, 0, 30000, 5000, 0)), Box("hdlr", Numbers(0, 0), "vide"u8.ToArray(), new byte[13]), Box("minf", Box("stbl", [.. tables]))));
        byte[] other = Box("trak", Box("tkhd", new byte[84]), Box("mdia", Box("mdhd", Numbers(0, 0, 0, 1, 0, 0)), Box("hdlr", Numbers(0, 0), "text"u8.ToArray(), new byte[13])));
        return [.. Box("ftyp", new byte[8]), .. Box("moov", Box("mvhd", Numbers([0, 0, 0, 600, 0, .. new int[20]])), other, track)];
    }

    private Mp4File.Track Open(byte[] file) { File.WriteAllBytes(_path, file); return Mp4File.Open(_path).Video!; }

    [Fact]
    public void Every_picture_is_found_at_its_place_and_time()
    {
        var video = Open(Movie());
        Assert.Equal([100L, 110, 121, 200, 213, 1L << 32], video.Offsets); // rows of three, two and one; the last lies behind 4 GB
        Assert.Equal([10, 11, 12, 13, 14, 15], video.Sizes);
        Assert.Equal([0L, 1000, 2000, 3000, 4000, 4500], video.Decoded);
        Assert.Equal([0, 3], video.Keys);
        Assert.Equal(("avc1", 5000L, true, false), (video.Format, video.Duration, video.InOrder, video.IsTurned));
        Assert.Equal(1_000_000, video.TimeOf(3));
        Assert.Equal(H264, video.H264);
        Assert.Equal([0, 0, 2, 3, 5], new long[] { -5, 0, 999_999, 1_000_000, long.MaxValue / 2 }.Select(video.ShownAt));
    }

    [Fact]
    public void Corrections_of_other_programs_are_used()
    {
        Assert.Equal(-333_333, Open(Movie(edits: [600, 1000, 0x10000])).Correction);              // the first picture is not to be shown
        Assert.Equal(5_000_000, Open(Movie(edits: [300, -1, 0x10000, 600, 0, 0x10000])).Correction); // begins half a second later
        Assert.Equal(5_000_000 - 333_333, Open(Movie(edits: [300, -1, 0x10000, 600, 1000, 0x10000])).TimeOf(0));
    }

    [Fact]
    public void Pictures_that_need_later_ones_and_turned_videos_are_noticed()
    {
        Assert.False(Open(Movie(shifts: [1000, 3000, 0, 1000, 3000, 0])).InOrder);
        // Decoded at 0, 1000, 2000, 3000, 4000, 4500: the fifth is shown last, at 7000, and lasts as long as the last one (500).
        Assert.Equal(7500 * 10_000_000L / Open(Movie()).Scale, Open(Movie(shifts: [1000, 3000, 0, 1000, 3000, 0])).Length);
        Assert.Equal(5000 * 10_000_000L / Open(Movie()).Scale, Open(Movie()).Length);
        Assert.True(Open(Movie(shifts: [1000, 1000, 1000, 1000, 1000, 1000])).InOrder);
        Assert.True(Open(Movie(turned: 0x10000)).IsTurned);
    }

    [Fact]
    public void Damaged_files_are_refused_and_nothing_else_happens()
    {
        byte[] good = Movie([0, 1, 2, 3, 4, 5], [600, 1000, 0x10000]);
        Assert.Throws<InvalidDataException>(() => Open(good[..^50]));
        Assert.Throws<InvalidDataException>(() => Open([]));
        var random = new Random(3);
        int refused = 0;
        for (int i = 0; i < 4000; i++)
        {
            byte[] bad = [.. good];
            for (int k = random.Next(1, 4); k > 0; k--) bad[random.Next(16, bad.Length)] = (byte)(random.Next(3) switch { 0 => 0xFF, 1 => 0, _ => random.Next(256) });
            try { Open(bad); } catch (InvalidDataException) { refused++; }
        }
        Assert.InRange(refused, 500, 3900);
    }
}
