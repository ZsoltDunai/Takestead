using System.Text.Json;
using System.Text.Json.Serialization;

namespace Takestead.Core;

public enum CaptureKind { Screen, Area, Window }
public enum CameraPlace { BottomRight, BottomLeft, TopRight, TopLeft, SeparateFile }

/// <summary>Everything the user can choose. A device that is null means "whatever Windows uses by default".</summary>
public sealed record AppSettings
{
    public CaptureKind Kind { get; init; }
    public string? Screen { get; init; }
    public ChosenArea? Area { get; init; }
    public bool SpeakerOn { get; init; } = true;
    public string? Speaker { get; init; }
    public bool MicrophoneOn { get; init; } = true;
    public string? Microphone { get; init; }
    /// <summary>In percent. More than 100 makes quiet sound louder.</summary>
    public int SpeakerVolume { get; init; } = 100;
    public int MicrophoneVolume { get; init; } = 100;
    public bool CameraOn { get; init; }
    public string? Camera { get; init; }
    public CameraPlace CameraPlace { get; init; } = CameraPlace.BottomRight;
    public int CameraPercent { get; init; } = 20;
    public int Fps { get; init; } = 30;
    public VideoQuality Quality { get; init; } = VideoQuality.Medium;
    public bool ShowPointer { get; init; } = true;
    /// <summary>Seconds to get ready before a recording begins.</summary>
    public int Countdown { get; init; }
    /// <summary>A small window with time, pause and stop while recording. It is not in the video.</summary>
    public bool ControlBar { get; init; } = true;
    /// <summary>A recording is completed when less than this is free on the disk.</summary>
    public double StopBelowGigabytes { get; init; } = 0.5;
    public string Folder { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
    /// <summary>Each sound and the camera also become files of their own, so that the editor can still change them.</summary>
    public bool ForEditing { get; init; }
    /// <summary>What version 0.9 called it, when it was only about the sound.</summary>
    [JsonInclude] internal bool SeparateSound { init { if (value) ForEditing = true; } }
    /// <summary>Empty means no shortcut.</summary>
    public string RecordShortcut { get; init; } = "Ctrl+Shift+F9";
    public string PauseShortcut { get; init; } = "Ctrl+Shift+F10";
    /// <summary>Closing the window leaves the program running next to the clock.</summary>
    public bool KeepInTray { get; init; }

    /// <summary>Replaces values that make no sense, for example after the file was edited by hand.</summary>
    public AppSettings Checked()
    {
        var usual = new AppSettings();
        string record = Usable(RecordShortcut, usual.RecordShortcut), pause = Usable(PauseShortcut, usual.PauseShortcut);
        return Limited() with { RecordShortcut = record, PauseShortcut = pause == record ? "" : pause };
    }

    private static string Usable(string? shortcut, string usual) => shortcut == "" ? "" : Shortcut.Parse(shortcut)?.ToString() ?? usual;

    private AppSettings Limited() => this with
    {
        Kind = Enum.IsDefined(Kind) ? Kind : CaptureKind.Screen,
        Area = Area is { Screen: not null, Width: > 0, Height: > 0 } ? Area : null,
        Fps = Fps is 30 or 60 ? Fps : 30,
        CameraPercent = Math.Clamp(CameraPercent, 10, 50),
        SpeakerVolume = Math.Clamp(SpeakerVolume, 0, 200),
        MicrophoneVolume = Math.Clamp(MicrophoneVolume, 0, 200),
        Countdown = Countdown is 0 or 3 or 5 or 10 ? Countdown : 0,
        StopBelowGigabytes = StopBelowGigabytes >= 0.2 ? StopBelowGigabytes : 0.5,
        CameraPlace = Enum.IsDefined(CameraPlace) ? CameraPlace : CameraPlace.BottomRight,
        Quality = Enum.IsDefined(Quality) ? Quality : VideoQuality.Medium,
        Folder = string.IsNullOrWhiteSpace(Folder) ? new AppSettings().Folder : Folder,
    };
}

public static class Folders
{
    /// <summary>
    /// The Videos folder, unless its disk is nearly full and another one has much more room: an hour of video takes
    /// several gigabytes.
    /// </summary>
    public static string Suggest(string videos, IReadOnlyList<(string Root, double FreeGigabytes)> disks)
    {
        double here = disks.FirstOrDefault(d => videos.StartsWith(d.Root, StringComparison.OrdinalIgnoreCase)).FreeGigabytes;
        var best = disks.OrderByDescending(d => d.FreeGigabytes).FirstOrDefault();
        return here < 50 && best.FreeGigabytes > 2 * here ? Path.Combine(best.Root, "Takestead") : videos;
    }

    public static string Suggest() => Suggest(new AppSettings().Folder, DriveInfo.GetDrives()
        .Where(d => d is { DriveType: DriveType.Fixed, IsReady: true }).Select(d => (d.Name, d.AvailableFreeSpace / 1e9)).ToList());
}

public sealed class SettingsFile(string path)
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    /// <summary>In the Windows profile, or next to the program when it is the portable version.</summary>
    public static string DefaultPath => PathFor(AppContext.BaseDirectory);

    public static string PathFor(string programFolder) => File.Exists(Path.Combine(programFolder, "portable.txt"))
        ? Path.Combine(programFolder, "settings.json")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Takestead", "settings.json");

    /// <summary>False when the program runs for the first time.</summary>
    public bool Exists => File.Exists(path);

    /// <summary>A missing or damaged file gives the defaults: the app must always start.</summary>
    public AppSettings Load()
    {
        try { return (JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), Options) ?? new()).Checked(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    public void Save(AppSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Written next to it first, so that a crash cannot leave half a file.
        File.WriteAllText(path + ".new", JsonSerializer.Serialize(settings, Options));
        File.Move(path + ".new", path, overwrite: true);
    }
}
