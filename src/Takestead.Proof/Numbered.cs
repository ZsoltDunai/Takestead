using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.Wave;
using Takestead.Capture;

namespace Takestead.Proof;

/// <summary>
/// Videos in which every picture carries its own number, with a white square and a beep at every full second. Reading the
/// numbers back shows exactly which pictures are in a video, and where.
/// </summary>
internal static class Numbered
{
    private const int Cells = 48, Bits = 22;
    public const double BeepSeconds = 0.05;

    /// <param name="separate">Like "Record for editing": PC sound, microphone (another tone, half a second later) and camera as files of their own.</param>
    public static void Make(string path, int fps, double seconds, bool separate, int width = 1920, int height = 1080, uint add = 0)
    {
        using var graphics = new GraphicsDevice(Screens.All()[0].Handle);
        long count = (long)(seconds * fps);
        var speaker = separate ? new WaveFileWriter(Path.ChangeExtension(path, ".speaker.wav"), new WaveFormat(48000, 16, 2)) : null;
        var microphone = separate ? new WaveFileWriter(Path.ChangeExtension(path, ".microphone.wav"), new WaveFormat(48000, 16, 2)) : null;
        var camera = separate ? new Mp4Writer(Path.ChangeExtension(path, ".camera.mp4"), graphics, 960, 540, fps, 3_000_000, true, false) : null;
        using (var writer = new Mp4Writer(path, graphics, width, height, fps, (int)(8_000_000 * Math.Sqrt(fps / 30.0)), hardware: true, withSound: true))
        {
            Write(writer, camera, graphics, width, height, fps, count, add, (first, pcm) =>
            {
                Fill(pcm, first, 1000, 0);
                speaker?.Write(MemoryMarshal.AsBytes(pcm.AsSpan()));
                if (microphone is null) return;
                var other = new short[pcm.Length];
                Fill(other, first, 2000, 0.5);
                microphone.Write(MemoryMarshal.AsBytes(other.AsSpan()));
                for (int i = 0; i < pcm.Length; i++) pcm[i] += other[i];
            });
            writer.Complete();
        }
        camera?.Complete();
        camera?.Dispose();
        speaker?.Dispose();
        microphone?.Dispose();
        Console.WriteLine($"{path}: {count} pictures, {new FileInfo(path).Length / 1e6:0.0} MB");
    }

    private static void Fill(short[] pcm, long first, int tone, double offset)
    {
        for (int i = 0; i < pcm.Length / 2; i++)
        {
            double t = (first + i) / 48000.0 - offset, into = t - Math.Floor(t);
            pcm[i * 2] = pcm[i * 2 + 1] = into < BeepSeconds && t >= 0 ? (short)(12000 * Math.Cos(2 * Math.PI * tone * into)) : (short)0;
        }
    }

    private static unsafe void Write(Mp4Writer writer, Mp4Writer? camera, GraphicsDevice graphics, int width, int height, int fps, long count, uint add, Action<long, short[]> sound)
    {
        using var picture = graphics.CreateNv12Texture(width, height);
        using var small = graphics.CreateNv12Texture(960, 540);
        byte[] large = Background(width, height), little = Background(960, 540);
        long sample = 0;
        for (long n = 0; n < count; n++)
        {
            Stamp(large, width, height, (uint)n + add, n % fps < 3, n);
            fixed (byte* p = large) graphics.UploadNv12(picture, (nint)p, width);
            for (long until = Math.Min(count, n + fps / 2) * 48000 / fps; sample < until; sample += 480)
            {
                var pcm = new short[960];
                sound(sample, pcm);
                writer.WriteSound(sample, pcm);
            }
            while (!writer.WriteFrame(n * 10_000_000 / fps, t => graphics.Context.CopyResource(t, picture))) Thread.Sleep(1);
            if (camera is null) continue;
            Stamp(little, 960, 540, (uint)n + add, false, n);
            fixed (byte* p = little) graphics.UploadNv12(small, (nint)p, 960);
            while (!camera.WriteFrame(n * 10_000_000 / fps, t => graphics.Context.CopyResource(t, small))) Thread.Sleep(1);
        }
    }

    private static byte[] Background(int width, int height)
    {
        var p = new byte[width * height * 3 / 2];
        for (int y = 0; y < height; y++) for (int x = 0; x < width; x++) p[y * width + x] = (byte)(40 + (x + y) * 120 / (width + height));
        for (int y = 0; y < height / 2; y++) for (int x = 0; x < width; x += 2) (p[(height + y) * width + x], p[(height + y) * width + x + 1]) = ((byte)(90 + x * 80 / width), (byte)(100 + y * 100 / height));
        return p;
    }

    private static void Stamp(byte[] p, int width, int height, uint number, bool flash, long n)
    {
        int cell = width / Cells;
        void Box(int x, int y, int w, int h, byte value) { for (int v = y; v < y + h; v++) p.AsSpan(v * width + x, w).Fill(value); }
        for (int i = 0; i < Bits; i++)
        {
            bool one = (number >> i & 1) != 0;
            Box((i * 2 + 1) * cell, cell, cell * 2, cell, one ? (byte)235 : (byte)16);
            Box((i * 2 + 1) * cell, 2 * cell, cell * 2, cell, one ? (byte)16 : (byte)235); // the opposite, to notice mistakes
        }
        Box(width / 2 - height / 8, height / 2 - height / 8, height / 4, height / 4, flash ? (byte)235 : (byte)30);
        // Something that moves, so that there is work to do.
        int bar = (int)(n * 16 % (width - 200));
        Box(0, height - 160, width, 100, 70);
        Box(bar, height - 160, 200, 100, 200);
    }

    /// <summary>The number in every picture of a video, or -1 where it cannot be read.</summary>
    /// <param name="part">Where the numbered picture is in the video. Null: everywhere.</param>
    public static List<long> Read(string path, Rectangle? part = null, int width = 1920, int height = 1080)
    {
        var a = part ?? new Rectangle(0, 0, width, height);
        double cell = a.Width / (double)Cells;
        var bytes = Decode($"-i \"{path}\" -map 0:v -vf format=gray,crop={a.Width}:{(int)(2 * cell)}:{a.X}:{(int)(a.Y + cell)}:exact=1,scale={Cells}:2:flags=area -fps_mode passthrough -f rawvideo -pix_fmt gray -");
        var numbers = new List<long>();
        for (int at = 0; at + Cells * 2 <= bytes.Length; at += Cells * 2)
        {
            long number = 0;
            for (int i = 0; i < Bits && number >= 0; i++)
            {
                int up = bytes[at + i * 2 + 1] + bytes[at + i * 2 + 2], down = bytes[at + Cells + i * 2 + 1] + bytes[at + Cells + i * 2 + 2];
                if (Math.Abs(up - down) < 150) number = -1;
                else if (up > down) number |= 1L << i;
            }
            numbers.Add(number);
        }
        return numbers;
    }

    public static byte[] Decode(string arguments)
    {
        using var p = Process.Start(new ProcessStartInfo("ffmpeg", "-nostdin -v error " + arguments) { RedirectStandardOutput = true, UseShellExecute = false })!;
        using var memory = new MemoryStream();
        p.StandardOutput.BaseStream.CopyTo(memory);
        p.WaitForExit();
        return p.ExitCode == 0 ? memory.ToArray() : throw new InvalidOperationException("ffmpeg could not read the file.");
    }

    /// <summary>Where each beep begins, in seconds, its loudness and its tone.</summary>
    public static List<(double At, double Loud, int Tone)> Beeps(string path)
    {
        var s = MemoryMarshal.Cast<byte, float>(Decode($"-i \"{path}\" -map 0:a -af pan=mono|c0=c0 -ar 48000 -f f32le -")).ToArray();
        var found = new List<(double, double, int)>();
        for (int i = 0, quiet = 48000; i < s.Length; i++)
        {
            if (Math.Abs(s[i]) < 0.02) { quiet++; continue; }
            if (quiet > 4000 && i + 2000 < s.Length)
            {
                double most = 0;
                int crossings = 0;
                for (int k = i + 200; k < i + 1400; k++) { most = Math.Max(most, Math.Abs(s[k])); if (s[k] >= 0 != s[k + 1] >= 0) crossings++; }
                found.Add((i / 48000.0, most, (int)Math.Round(crossings / 2.0 / 1200 * 48000 / 500) * 500));
            }
            quiet = 0;
        }
        return found;
    }
}
