using Takestead.Core;
using Xunit;

namespace Takestead.Tests;

public sealed class SettingsTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("takestead-test").FullName;
    private string FilePath => Path.Combine(_folder, "sub", "settings.json");

    [Fact]
    public void Everything_chosen_is_there_after_a_restart()
    {
        var chosen = new AppSettings
        {
            Kind = CaptureKind.Area, Screen = @"\\.\DISPLAY2", Area = new(@"\\.\DISPLAY1", 10, 20, 640, 480), SpeakerOn = false, Speaker = "a", MicrophoneOn = false, Microphone = "b", CameraOn = true, Camera = "c",
            CameraPlace = CameraPlace.TopLeft, CameraPercent = 35, Fps = 60, Quality = VideoQuality.High, Folder = @"D:\Videos", ForEditing = true,
            SpeakerVolume = 60, MicrophoneVolume = 150, ShowPointer = false, Countdown = 5, ControlBar = false, StopBelowGigabytes = 2,
            RecordShortcut = "F8", PauseShortcut = "", KeepInTray = true,
        };
        new SettingsFile(FilePath).Save(chosen);
        Assert.Equal(chosen, new SettingsFile(FilePath).Load());
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ not json")]
    [InlineData("null")]
    [InlineData("""{ "Kind": 9, "Area": { "Width": -4 }, "Fps": 7, "CameraPercent": 900, "CameraPlace": 99, "Folder": " " }""")]
    public void A_damaged_file_gives_usable_settings(string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, content);
        var settings = new SettingsFile(FilePath).Load();
        Assert.Equal(CaptureKind.Screen, settings.Kind);
        Assert.Null(settings.Area);
        Assert.Equal(30, settings.Fps);
        Assert.InRange(settings.CameraPercent, 10, 50);
        Assert.Equal(CameraPlace.BottomRight, settings.CameraPlace);
        Assert.Equal(new AppSettings().Folder, settings.Folder);
    }

    [Theory]
    [InlineData("""{ "SeparateSound": true, "Fps": 60 }""", true)]
    [InlineData("""{ "SeparateSound": false }""", false)]
    [InlineData("""{ "ForEditing": true }""", true)]
    public void What_version_0_9_called_separate_sound_is_understood(string content, bool expected)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, content);
        var file = new SettingsFile(FilePath);
        Assert.Equal(expected, file.Load().ForEditing);
        file.Save(file.Load() with { ForEditing = false }); // and can be switched off again
        Assert.False(file.Load().ForEditing);
        Assert.DoesNotContain("SeparateSound", File.ReadAllText(FilePath));
    }

    [Fact]
    public void Camera_is_off_until_chosen() => Assert.False(new SettingsFile(FilePath).Load().CameraOn);

    [Fact]
    public void File_names_never_overwrite()
    {
        var now = new DateTime(2026, 12, 27, 9, 5, 3);
        string first = FileNames.Next(_folder, now);
        Assert.Equal("Takestead 2026-12-27 09-05-03.mp4", Path.GetFileName(first));
        File.WriteAllText(first, "");
        Assert.Equal("Takestead 2026-12-27 09-05-03 (2).mp4", Path.GetFileName(FileNames.Next(_folder, now)));
    }

    [Fact]
    public void Size_estimate_matches_the_measured_ten_minute_recording()
    {
        int bitrate = VideoSize.Bitrate(VideoQuality.Medium, 1920, 1080, 30);
        Assert.Equal(8_000_000, bitrate);
        Assert.InRange(VideoSize.GigabytesPerHour(bitrate), 3.5, 3.9); // 612 MB in 10 minutes
        Assert.True(VideoSize.Bitrate(VideoQuality.Medium, 3840, 2160, 60) is > 20_000_000 and < 80_000_000);
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
