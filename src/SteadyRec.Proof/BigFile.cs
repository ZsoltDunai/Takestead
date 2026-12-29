using SteadyRec.Capture;
using System.Diagnostics;

namespace SteadyRec.Proof;

/// <summary>
/// Writes a recording that is larger than 4 GB as fast as the encoder can, with a picture that cannot be compressed, to
/// check that very long recordings are complete. The brightness of the top left corner counts the seconds.
/// </summary>
internal static class BigFile
{
    public static unsafe int Run(string path, double gigabytes)
    {
        const int width = 1920, height = 1080, fps = 60;
        using var graphics = new GraphicsDevice(0);
        var random = new Random(1);
        var pixels = new byte[8][];
        for (int i = 0; i < pixels.Length; i++) random.NextBytes(pixels[i] = new byte[width * height * 3 / 2]);
        var watch = Stopwatch.StartNew();
        using var writer = new Mp4Writer(path, graphics, width, height, fps, 400_000_000, hardware: true, withSound: true);
        long pictures = 0, sound = 0;
        var tone = new short[1024 * AudioFormat.Channels];
        while (new FileInfo(path).Length < gigabytes * 1e9)
        {
            for (int n = 0; n < 60; n++)
            {
                byte[] data = pixels[pictures % pixels.Length];
                byte level = (byte)(20 + pictures / fps % 200);
                for (int y = 0; y < 64; y++) data.AsSpan(y * width, 64).Fill(level);
                bool ok = false;
                while (!ok) { fixed (byte* p = data) { nint at = (nint)p; ok = writer.WriteFrame(pictures * Qpc.TicksPerSecond / fps, t => graphics.UploadNv12(t, at, width)); } if (!ok) Thread.Sleep(1); }
                pictures++;
            }
            for (; AudioFormat.TimeOf(sound) < pictures * Qpc.TicksPerSecond / fps; sound += 1024) writer.WriteSound(sound, tone);
        }
        double wrote = watch.Elapsed.TotalSeconds;
        writer.Complete();
        Console.WriteLine($"{pictures} pictures, {pictures / (double)fps:0} s, {new FileInfo(path).Length / 1e9:0.00} GB, written in {wrote:0} s, completed in {(watch.Elapsed.TotalSeconds - wrote) * 1000:0} ms");
        return 0;
    }
}
