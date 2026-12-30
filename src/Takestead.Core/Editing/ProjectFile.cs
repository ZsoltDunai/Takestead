using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Takestead.Core.Editing;

/// <summary>A recording as an edit remembers it: enough to notice that it is not the same file any more.</summary>
public sealed record SavedRecording(string File, long Bytes, double Seconds);

/// <summary>An edit as a small file next to the recording. The recordings themselves are only named in it.</summary>
public sealed record ProjectFile
{
    public const int Newest = 1;
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public int Version { get; init; } = Newest;
    public int Fps { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public ImmutableList<SavedRecording> Recordings { get; init; } = [];
    public ImmutableList<Piece> Pieces { get; init; } = [];
    public ImmutableList<Mark> Marks { get; init; } = [];

    public static string PathFor(string recording) => Path.ChangeExtension(recording, ".edit.json");

    public static void Save(string path, Edit edit)
    {
        string folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var project = new ProjectFile
        {
            Fps = edit.Fps, Width = edit.Width, Height = edit.Height, Pieces = edit.Pieces, Marks = edit.Marks,
            Recordings = [.. edit.Recordings.Select(r => new SavedRecording(Path.GetRelativePath(folder, r.File), r.Bytes, r.Seconds))],
        };
        // Written next to it first, so that a crash cannot leave half a file.
        File.WriteAllText(path + ".new", JsonSerializer.Serialize(project, Options));
        File.Move(path + ".new", path, overwrite: true);
    }

    /// <summary>With full paths.</summary>
    /// <exception cref="InvalidDataException">Damaged, or from a newer version.</exception>
    public static ProjectFile Load(string path)
    {
        ProjectFile? project;
        try { project = JsonSerializer.Deserialize<ProjectFile>(File.ReadAllText(path), Options); }
        catch (Exception e) when (e is JsonException or NotSupportedException) { throw new InvalidDataException("The saved edit is damaged.", e); }
        if (project?.Version > Newest) throw new InvalidDataException("The edit was saved by a newer version of Takestead.");
        if (project is not { Fps: > 0 and <= 60, Width: > 0, Height: > 0, Recordings.Count: > 0, Pieces.Count: > 0, Marks: not null } || project.Recordings.Any(r => string.IsNullOrEmpty(r?.File)) || project.Pieces.Contains(null!) || project.Marks.Contains(null!))
            throw new InvalidDataException("The saved edit is damaged.");
        string folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        return project with { Recordings = [.. project.Recordings.Select(r => r with { File = Path.GetFullPath(r.File, folder) })] };
    }

    /// <summary>The edit with the recordings that were found. Whatever does not fit them is left out.</summary>
    public Edit ToEdit(IEnumerable<Recording> recordings)
    {
        var edit = new Edit { Fps = Fps, Width = Width, Height = Height, Recordings = [.. recordings] };
        bool Known(int recording) => recording >= 0 && recording < edit.Recordings.Count;
        foreach (var p in Pieces.Where(p => Known(p.Recording)))
        {
            long length = edit.LengthOf(p.Recording), from = Math.Clamp(p.From, 0, length), to = Math.Clamp(p.To, 0, length);
            if (from < to) edit = edit with { Pieces = edit.Pieces.Add(Checked(p) with { From = from, To = to }) };
        }
        if (edit.Pieces.IsEmpty) throw new InvalidDataException("The saved edit does not fit the recording.");
        foreach (var mark in Marks.Where(m => Known(m.Recording))) edit = edit.Add(mark);
        return edit;
    }

    private static Piece Checked(Piece p) => p with
    {
        Volume = Math.Clamp(p.Volume, 0, 200), SpeakerVolume = Math.Clamp(p.SpeakerVolume, 0, 200), MicrophoneVolume = Math.Clamp(p.MicrophoneVolume, 0, 200),
        FadeInSeconds = double.IsFinite(p.FadeInSeconds) ? Math.Clamp(p.FadeInSeconds, 0, 10) : 0, FadeOutSeconds = double.IsFinite(p.FadeOutSeconds) ? Math.Clamp(p.FadeOutSeconds, 0, 10) : 0,
        CameraPlace = Enum.IsDefined(p.CameraPlace) && p.CameraPlace != CameraPlace.SeparateFile ? p.CameraPlace : CameraPlace.BottomRight,
        CameraPercent = Math.Clamp(p.CameraPercent, 10, 50),
    };
}
