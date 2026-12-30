using System.Text.Json;
using Takestead.Core;
using Takestead.Core.Editing;

namespace Takestead.Editing;

/// <summary>Finds out what is in a recording and which files belong to it.</summary>
public static class RecordingFiles
{
    /// <returns>The recording, and how its sound and camera were set when it was made.</returns>
    /// <exception cref="InvalidDataException">With a message for the user.</exception>
    public static (Recording Recording, Piece Usual) Open(string path)
    {
        path = Path.GetFullPath(path);
        if (Mp4Pieces.IsUnfinished(path)) Mp4Pieces.Finish(path);
        var file = Mp4File.Open(path);
        if (file.Video is not { Count: > 0 } video) throw new InvalidDataException("There is no video in this file.");
        if (video.Format is not ("avc1" or "avc3")) throw new InvalidDataException($"The video in this file ({video.Format}) cannot be edited, only H.264.");
        if (video.IsTurned) throw new InvalidDataException("Videos that were filmed upright cannot be edited yet.");
        if (file.Sound is { Count: > 0 } sound && sound.Format != "mp4a") throw new InvalidDataException($"The sound in this file ({sound.Format}) cannot be edited, only AAC.");
        // The same mark stands for MP3 and others: whether Windows can decode it shows only by trying.
        try { using var _ = SoundFile.Open(path); }
        catch (Exception e) when (e is SharpGen.Runtime.SharpGenException or System.Runtime.InteropServices.COMException) { throw new InvalidDataException("The sound in this file cannot be edited, only AAC.", e); }
        var (width, height) = VideoReader.SizeOf(video);
        if (width < 16 || height < 16 || width % 2 != 0 || height % 2 != 0) throw new InvalidDataException($"A video of {width} x {height} cannot be edited.");

        string? Beside(string ending) => Path.ChangeExtension(path, ending) is var other && File.Exists(other) ? other : null;
        var recording = new Recording
        {
            File = path, Bytes = new FileInfo(path).Length, Seconds = video.Length / 1e7, Width = width, Height = height, Fps = Rate(video),
            HasSound = file.Sound is { Count: > 0 }, SpeakerFile = Beside(".speaker.wav"), MicrophoneFile = Beside(".microphone.wav"), CameraFile = Beside(".camera.mp4"),
        };
        return (recording, Usual(Beside(".json")));
    }

    /// <summary>From the usual distance between two pictures: some can be missing, or some programs change the distance.</summary>
    private static double Rate(Mp4File.Track video)
    {
        if (video.Count < 2) return 30;
        var steps = Enumerable.Range(1, Math.Min(video.Count - 1, 5000)).Select(i => video.Decoded[i] - video.Decoded[i - 1]).Order().ToList();
        return video.Scale / (double)Math.Max(1, steps[steps.Count / 2]);
    }

    private static Piece Usual(string? notes)
    {
        var usual = new Piece(0, 0, 0);
        if (notes is null) return usual;
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(notes));
            int Percent(string name, int otherwise, int least, int most) => json.RootElement.TryGetProperty(name, out var v) && v.TryGetDouble(out double d) && double.IsFinite(d) ? Math.Clamp((int)Math.Round(d * 100), least, most) : otherwise;
            var place = json.RootElement.TryGetProperty("CameraPlace", out var p) && p.ValueKind == JsonValueKind.String && Enum.TryParse(p.GetString(), out CameraPlace known) && known != CameraPlace.SeparateFile ? known : usual.CameraPlace;
            return usual with
            {
                SpeakerVolume = Percent("SpeakerVolume", 100, 0, 200), MicrophoneVolume = Percent("MicrophoneVolume", 100, 0, 200),
                CameraPlace = place, CameraPercent = Percent("CameraSize", 20, 10, 50),
            };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { return usual; }
    }
}
