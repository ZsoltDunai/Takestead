namespace Takestead.Core;

public enum VideoQuality { Small, Medium, High }

public static class VideoSize
{
    private const int SoundBitrate = 192_000;

    /// <summary>
    /// Bits per second for a sharp screen picture. More pixels or pictures need more, but less than in proportion.
    /// Medium at 1920x1080 and 30 pictures per second is 8 Mbit/s.
    /// </summary>
    public static int Bitrate(VideoQuality quality, int width, int height, int fps)
    {
        double basis = quality switch { VideoQuality.Small => 4_000_000, VideoQuality.High => 16_000_000, _ => 8_000_000 };
        double pixels = width * (double)height / (1920 * 1080);
        return (int)Math.Clamp(basis * Math.Pow(pixels, 0.75) * Math.Pow(fps / 30.0, 0.6), 1_000_000, 80_000_000);
    }

    public static double GigabytesPerHour(int videoBitrate) => (videoBitrate + (double)SoundBitrate) / 8 * 3600 / 1e9;
}

public static class FileNames
{
    /// <summary>A new file name in the folder that does not overwrite anything.</summary>
    public static string Next(string folder, DateTime now)
    {
        string name = $"Takestead {now:yyyy-MM-dd HH-mm-ss}";
        string path = Path.Combine(folder, name + ".mp4");
        for (int n = 2; File.Exists(path); n++) path = Path.Combine(folder, $"{name} ({n}).mp4");
        return path;
    }
}
