using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SteadyRec.Capture;
using SteadyRec.Core;

namespace SteadyRec.App;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }
}

public enum ShortcutUse { Record = 1, Pause = 2 }

/// <summary>One entry in a list. Id is null for "whatever Windows uses".</summary>
public sealed record Choice(string? Id, string Name);

/// <summary>Something that can be recorded, with the name to show for it.</summary>
public sealed record Source(string Name, CaptureTarget Target);

public sealed class ScreenTile(ScreenInfo info, int number) : Observable
{
    private ImageSource? _picture;
    public ScreenInfo Info => info;
    public int Number => number;
    public string Title => $"Screen {number}{(info.IsPrimary ? " (main)" : "")}";
    public string Details => $"{info.Width} × {info.Height}, {info.ScalePercent}%";
    public ImageSource? Picture { get => _picture; set => Set(ref _picture, value); }
}

public sealed class WindowTile(WindowInfo info) : Observable
{
    private ImageSource? _picture;
    public WindowInfo Info => info;
    public string Title => info.Title;
    public string Program => info.Program;
    public ImageSource? Picture { get => _picture; set { if (!Set(ref _picture, value)) return; PictureTime = DateTime.Now; Raise(nameof(Note)); } }
    public DateTime PictureTime { get; set; }
    public bool IsOld { get; set; } = true;
    public string Note => _picture is null ? "No preview" : "";
}

public sealed class MainModel : Observable, IDisposable
{
    private readonly SettingsFile _file;
    private AppSettings _settings;
    private IReadOnlyList<SoundDeviceInfo> _sound = [];
    private IReadOnlyList<CameraInfo> _cameras = [];
    private LevelMeter? _speakerMeter, _microphoneMeter;
    private Recorder? _recorder;
    private readonly Stopwatch _clock = new();
    private bool _loading, _busy, _active;
    private double _speakerLevel, _microphoneLevel;
    private string _status = "", _speakerNote = "", _microphoneNote = "";
    private string? _lastFile;
    private ScreenTile? _screen;
    private WindowTile? _window;
    private ImageSource? _areaPicture;
    private bool _refreshing, _again;
    private int _ticks;
    private CancellationTokenSource? _counting;
    private int _secondsLeft;
    private CaptureTarget? _recordedTarget;
    private bool _askFolder, _showOptions;

    public MainModel(SettingsFile file)
    {
        _file = file;
        _settings = file.Load();
        _askFolder = !file.Exists;
        if (_askFolder) _settings = _settings with { Folder = Folders.Suggest() };
        Reload();
    }

    // Lists

    public IReadOnlyList<ScreenTile> Screens { get; private set; } = [];
    public IReadOnlyList<Choice> Speakers { get; private set; } = [];
    public IReadOnlyList<Choice> Microphones { get; private set; } = [];
    public IReadOnlyList<Choice> Cameras { get; private set; } = [];
    public IReadOnlyList<KeyValuePair<CameraPlace, string>> Places { get; } =
    [
        new(CameraPlace.BottomRight, "Bottom right corner"), new(CameraPlace.BottomLeft, "Bottom left corner"),
        new(CameraPlace.TopRight, "Top right corner"), new(CameraPlace.TopLeft, "Top left corner"),
        new(CameraPlace.SeparateFile, "Its own video file"),
    ];
    public IReadOnlyList<KeyValuePair<VideoQuality, string>> Qualities { get; } =
        [new(VideoQuality.Small, "Small file"), new(VideoQuality.Medium, "Balanced"), new(VideoQuality.High, "Best quality")];
    public IReadOnlyList<KeyValuePair<int, string>> Countdowns { get; } = [new(0, "Start at once"), new(3, "After 3 seconds"), new(5, "After 5 seconds"), new(10, "After 10 seconds")];
    public IReadOnlyList<KeyValuePair<int, string>> Rates { get; } = [new(30, "30 fps"), new(60, "60 fps (smoother)")];

    /// <summary>Looks again at what is connected. A chosen device that is missing keeps its setting for when it returns.</summary>
    public void Reload()
    {
        if (IsRecording || _busy) return;
        _loading = true;
        var screens = Capture.Screens.All();
        if (!screens.SequenceEqual(Screens.Select(s => s.Info)))
        {
            Screens = screens.Select((s, i) => new ScreenTile(s, i + 1)).ToList();
            Raise(nameof(Screens));
            _screen = Screens.FirstOrDefault(s => s.Info.DeviceName == _settings.Screen) ?? Screens.FirstOrDefault();
            Raise(nameof(SelectedScreen));
            RaiseTarget();
        }

        _sound = SoundDevice.All();
        _cameras = CameraSource.All();
        Speakers = Choices(SoundKind.Speaker, _settings.Speaker);
        Microphones = Choices(SoundKind.Microphone, _settings.Microphone);
        Cameras = _cameras.Select(c => new Choice(c.Id, c.Name)).ToList();
        foreach (string name in new[] { nameof(Speakers), nameof(Microphones), nameof(Cameras), nameof(Speaker), nameof(Microphone), nameof(Camera), nameof(HasCamera), nameof(CameraHint) })
            Raise(name);
        _loading = false;
        OpenMeters();
        RefreshSpace();
    }

    private List<Choice> Choices(SoundKind kind, string? chosen)
    {
        var devices = _sound.Where(d => d.Kind == kind).ToList();
        string standard = devices.FirstOrDefault(d => d.IsDefault)?.Name ?? "none connected";
        var list = new List<Choice> { new(null, $"Default: {standard}") };
        list.AddRange(devices.Select(d => new Choice(d.Id, d.Name)));
        if (chosen is not null && devices.All(d => d.Id != chosen)) list.Add(new(chosen, "Chosen device (not connected)"));
        return list;
    }

    // Settings

    private void Change(AppSettings settings, [CallerMemberName] string? name = null)
    {
        if (_loading || settings == _settings) return;
        _settings = settings;
        try { _file.Save(settings); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Status = $"The settings could not be saved: {e.Message}"; }
        Raise(name);
        if (name is nameof(SpeakerOn) or nameof(Speaker) or nameof(MicrophoneOn) or nameof(Microphone)) OpenMeters();
        RefreshSpace();
    }

    public ScreenTile? SelectedScreen
    {
        get => _screen;
        set { if (value is not null && Set(ref _screen, value)) Change(_settings with { Screen = value.Info.DeviceName }); }
    }

    // What to record

    public CaptureKind Kind
    {
        get => _settings.Kind;
        set { Change(_settings with { Kind = value }); RaiseTarget(); }
    }
    public bool IsScreen { get => Kind == CaptureKind.Screen; set { if (value) Kind = CaptureKind.Screen; } }
    public bool IsArea { get => Kind == CaptureKind.Area; set { if (value) Kind = CaptureKind.Area; } }
    public bool IsWindow { get => Kind == CaptureKind.Window; set { if (value) Kind = CaptureKind.Window; } }

    public ObservableCollection<WindowTile> Windows { get; } = [];
    public WindowTile? SelectedWindow { get => _window; set { if (Set(ref _window, value)) RaiseTarget(); } }

    public ChosenArea? Area { get => _settings.Area; set { Change(_settings with { Area = value }); AreaPicture = null; RaiseTarget(); } }
    public ImageSource? AreaPicture { get => _areaPicture; private set => Set(ref _areaPicture, value); }
    private ScreenTile? AreaScreen => Screens.FirstOrDefault(s => s.Info.DeviceName == Area?.Screen);
    public bool HasArea => Area is not null;
    public string AreaText => Area is not { } a ? "No area chosen yet." : AreaScreen is not { } s ? "The screen of this area is not connected."
        : AreaOn(a, s).Width + " × " + AreaOn(a, s).Height + (Screens.Count > 1 ? $" on {s.Title}" : " pixels");
    // Exact numbers. They are adjusted to what fits on the screen and to what video can store without scaling.
    private PixelArea ShownArea => Area is not { } a ? default : AreaScreen is { } s ? AreaOn(a, s) : new(a.X, a.Y, a.Width, a.Height);
    public int AreaX { get => ShownArea.X; set => ChangeArea(a => a with { X = value }); }
    public int AreaY { get => ShownArea.Y; set => ChangeArea(a => a with { Y = value }); }
    public int AreaWidth { get => ShownArea.Width; set => ChangeArea(a => a with { Width = value }); }
    public int AreaHeight { get => ShownArea.Height; set => ChangeArea(a => a with { Height = value }); }
    private void ChangeArea(Func<ChosenArea, ChosenArea> change)
    {
        if (Area is not { } old || AreaScreen is not { } screen) return;
        var area = change(old);
        var fit = AreaOn(area, screen);
        area = area with { X = fit.X, Y = fit.Y, Width = fit.Width, Height = fit.Height };
        if (area == old) RaiseTarget(); // shows the usable number again
        else { Area = area; _ = RefreshPictures(); }
    }
    private static PixelArea AreaOn(ChosenArea a, ScreenTile s) => new PixelArea(a.X, a.Y, a.Width, a.Height).FitTo(s.Info.Width, s.Info.Height);

    /// <summary>Null while something still has to be chosen.</summary>
    public CaptureTarget? Target => Kind switch
    {
        CaptureKind.Area => Area is { } a && AreaScreen is { } s ? new AreaTarget(s.Info, AreaOn(a, s)) : null,
        CaptureKind.Window => _window is null ? null : new WindowTarget(_window.Info),
        _ => _screen is null ? null : new ScreenTarget(_screen.Info),
    };

    private string Missing => Kind switch { CaptureKind.Area => "Choose an area first.", CaptureKind.Window => "Choose an application first.", _ => "No screen was found." };

    private void RaiseTarget()
    {
        foreach (string name in new[] { nameof(Kind), nameof(IsScreen), nameof(IsArea), nameof(IsWindow), nameof(HasArea), nameof(AreaText), nameof(AreaX), nameof(AreaY), nameof(AreaWidth), nameof(AreaHeight), nameof(CanPress) }) Raise(name);
        if (IsIdle && LastFile is null) Status = Target is not null ? "" : Missing;
        RefreshSpace();
    }

    // Devices and the rest

    public bool SpeakerOn { get => _settings.SpeakerOn; set => Change(_settings with { SpeakerOn = value }); }
    public bool MicrophoneOn { get => _settings.MicrophoneOn; set => Change(_settings with { MicrophoneOn = value }); }
    public int SpeakerVolume { get => _settings.SpeakerVolume; set { Change(_settings with { SpeakerVolume = value }); _recorder?.SetVolume(SoundKind.Speaker, value / 100.0); } }
    public int MicrophoneVolume { get => _settings.MicrophoneVolume; set { Change(_settings with { MicrophoneVolume = value }); _recorder?.SetVolume(SoundKind.Microphone, value / 100.0); } }
    public bool CameraOn { get => _settings.CameraOn && HasCamera; set { Change(_settings with { CameraOn = value, Camera = _settings.Camera ?? Camera?.Id }); Raise(nameof(ForEditingHint)); } } // the one shown, even if another is connected later
    public Choice? Speaker { get => Speakers.FirstOrDefault(c => c.Id == _settings.Speaker); set { if (value is not null) Change(_settings with { Speaker = value.Id }); } }
    public Choice? Microphone { get => Microphones.FirstOrDefault(c => c.Id == _settings.Microphone); set { if (value is not null) Change(_settings with { Microphone = value.Id }); } }
    public Choice? Camera
    {
        get => Cameras.FirstOrDefault(c => c.Id == _settings.Camera) ?? Cameras.FirstOrDefault();
        set { if (value is not null) Change(_settings with { Camera = value.Id }); _ = UpdatePreview(); }
    }
    public bool HasCamera => _cameras.Count > 0;
    public string CameraHint => HasCamera ? "The camera is only on while recording or while the preview is shown." : "No camera is connected.";

    // The preview runs until it is switched off, the window disappears or a recording starts.
    private CameraPreview? _preview;
    private bool _previewOn, _previewChanging;
    private ImageSource? _cameraPicture;
    private string _previewNote = "";
    public bool PreviewOn { get => _previewOn; set { if (!Set(ref _previewOn, value)) return; PreviewNote = value ? "Switching the camera on…" : ""; _ = UpdatePreview(); } }
    public ImageSource? CameraPicture { get => _cameraPicture; private set => Set(ref _cameraPicture, value); }
    public string PreviewNote { get => _previewNote; private set => Set(ref _previewNote, value); }

    private async Task UpdatePreview()
    {
        if (_previewChanging) return; // the loop below notices the new wish
        _previewChanging = true;
        while (true)
        {
            var wanted = _previewOn ? _cameras.FirstOrDefault(c => c.Id == Camera?.Id) : null;
            if (wanted?.Id == _preview?.Id) break;
            var old = _preview;
            _preview = null;
            CameraPicture = null;
            if (old is not null) await Task.Run(old.Dispose);
            if (wanted is null) continue;
            try { _preview = await Task.Run(() => new CameraPreview(wanted, 320)); }
            catch (Exception) { Set(ref _previewOn, false, nameof(PreviewOn)); PreviewNote = "The camera cannot be used. Another program may be using it."; }
        }
        _previewChanging = false;
    }

    private async Task ClosePreview()
    {
        PreviewOn = false;
        while (_previewChanging) await Task.Delay(20);
    }
    public CameraPlace CameraPlace { get => _settings.CameraPlace; set { Change(_settings with { CameraPlace = value }); Raise(nameof(CameraInCorner)); } }
    public bool CameraInCorner => CameraPlace != CameraPlace.SeparateFile;
    private bool CameraApart => ForEditing || !CameraInCorner;
    public int CameraPercent { get => _settings.CameraPercent; set => Change(_settings with { CameraPercent = value }); }
    public VideoQuality Quality { get => _settings.Quality; set => Change(_settings with { Quality = value }); }
    public int Fps { get => _settings.Fps; set => Change(_settings with { Fps = value }); }
    public bool ShowPointer { get => _settings.ShowPointer; set => Change(_settings with { ShowPointer = value }); }
    public int Countdown { get => _settings.Countdown; set => Change(_settings with { Countdown = value }); }
    public bool ControlBar { get => _settings.ControlBar; set => Change(_settings with { ControlBar = value }); }
    public bool ShowOptions { get => _showOptions; set { if (!Set(ref _showOptions, value)) return; if (value) PreviewOn = false; Raise(nameof(ShowMain)); } }
    public bool ShowMain => !_showOptions && !_askFolder;
    /// <summary>At the very first start.</summary>
    public bool AskFolder { get => _askFolder; private set { if (Set(ref _askFolder, value)) { Raise(nameof(ShowMain)); Raise(nameof(CanPress)); } } }
    public void UseFolder() { AskFolder = false; try { _file.Save(_settings); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Status = $"The settings could not be saved: {e.Message}"; } }
    public string Folder { get => _settings.Folder; set => Change(_settings with { Folder = value }); }
    public bool ForEditing { get => _settings.ForEditing; set { Change(_settings with { ForEditing = value }); Raise(nameof(ForEditingHint)); } }
    public string ForEditingHint => !ForEditing ? "Keeps PC sound, microphone and camera apart, to change them later."
        : CameraOn ? "The camera is not in the video itself. Open it with Edit and save it there to put it in." : "PC sound and microphone are also saved apart, for the editor.";

    // Shortcuts

    private ShortcutUse? _choosing;
    private string _shortcutNote = "";

    public string RecordShortcut => TextOf(ShortcutUse.Record);
    public string PauseShortcut => TextOf(ShortcutUse.Pause);
    public string ShortcutNote { get => _shortcutNote; set => Set(ref _shortcutNote, value); }
    public bool KeepInTray { get => _settings.KeepInTray; set => Change(_settings with { KeepInTray = value }); }

    /// <summary>The one waiting for the user to press its keys.</summary>
    public ShortcutUse? Choosing { get => _choosing; set { if (Set(ref _choosing, value)) RaiseShortcuts(); } }

    public Shortcut? ShortcutFor(ShortcutUse use) => Shortcut.Parse(use == ShortcutUse.Record ? _settings.RecordShortcut : _settings.PauseShortcut);

    public void SetShortcut(ShortcutUse use, Shortcut? shortcut)
    {
        string text = shortcut?.ToString() ?? "";
        Change(use == ShortcutUse.Record ? _settings with { RecordShortcut = text } : _settings with { PauseShortcut = text });
        RaiseShortcuts();
    }

    private string TextOf(ShortcutUse use) => _choosing == use ? "Press the keys…" : ShortcutFor(use)?.ToString() ?? "None";
    private void RaiseShortcuts() { Raise(nameof(RecordShortcut)); Raise(nameof(PauseShortcut)); }

    // Disk space

    public string Space { get; private set; } = "";
    public bool SpaceIsLow { get; private set; }

    private int Bitrate
    {
        get
        {
            // An application can be as large as the screen.
            var (width, height) = Target is AreaTarget t ? (t.Area.Width, t.Area.Height) : _screen is { } s ? (s.Info.Width, s.Info.Height) : (1920, 1080);
            return VideoSize.Bitrate(_settings.Quality, width, height, _settings.Fps);
        }
    }

    private double? FreeGigabytes()
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(_settings.Folder))!).AvailableFreeSpace / 1e9; }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { return null; }
    }

    private void RefreshSpace()
    {
        double perHour = VideoSize.GigabytesPerHour(Bitrate + (CameraOn && CameraApart ? Bitrate / 2 : 0)) + (ForEditing ? 1.4 : 0);
        if (FreeGigabytes() is { } free)
        {
            double hours = Math.Max(0, free - 1) / perHour; // the last gigabyte is left alone
            string time = hours >= 48 ? "more than two days" : hours >= 2 ? $"about {hours:0} hours" : hours >= 1 ? $"about {hours:0.0} hours" : $"about {hours * 60:0} minutes";
            SpaceIsLow = hours < 3;
            Space = $"{free:0} GB free, room for {time}. An hour takes up to {perHour:0.0} GB.";
        }
        else (SpaceIsLow, Space) = (true, "This folder cannot be reached.");
        Raise(nameof(Space));
        Raise(nameof(SpaceIsLow));
    }

    // Sound levels

    public double SpeakerLevel { get => _speakerLevel; private set => Set(ref _speakerLevel, value); }
    public double MicrophoneLevel { get => _microphoneLevel; private set => Set(ref _microphoneLevel, value); }
    public string SpeakerNote { get => _speakerNote; private set => Set(ref _speakerNote, value); }
    public string MicrophoneNote { get => _microphoneNote; private set => Set(ref _microphoneNote, value); }

    private SoundDeviceInfo? Find(SoundKind kind, string? id) =>
        _sound.FirstOrDefault(d => d.Kind == kind && (id is null ? d.IsDefault : d.Id == id));

    /// <summary>
    /// Whether the user is working in this window. The microphone is only listened to then, or while recording: keeping
    /// it open would show it as in use all day and can stop the PC from going to sleep.
    /// </summary>
    public bool Active { set { if (value == _active) return; _active = value; OpenMeters(); } }

    private void OpenMeters()
    {
        _speakerMeter = Open(_speakerMeter, SpeakerOn, Find(SoundKind.Speaker, _settings.Speaker), n => SpeakerNote = n);
        _microphoneMeter = Open(_microphoneMeter, MicrophoneOn && (_active || IsRecording), Find(SoundKind.Microphone, _settings.Microphone), n => MicrophoneNote = n);
    }

    private static LevelMeter? Open(LevelMeter? current, bool on, SoundDeviceInfo? device, Action<string> note)
    {
        if (on && device is not null && current?.DeviceId == device.Id) return current;
        current?.Dispose();
        note(on && device is null ? "This device is not connected, so it will not be recorded." : "");
        if (!on || device is null) return null;
        try { return new LevelMeter(device); }
        catch (Exception) { note("Windows does not allow access to this device."); return null; }
    }

    /// <summary>Called about 15 times per second while the window is open.</summary>
    public void Tick()
    {
        if (_preview?.Take() is { } picture) { CameraPicture = Image(picture); PreviewNote = ""; }
        if (_preview?.Failure is not null) { PreviewOn = false; PreviewNote = "The camera was disconnected."; }
        (SpeakerLevel, SpeakerNote) = Level(_speakerMeter, _speakerLevel, _speakerNote, "The Windows volume is off or very low. The recording will be quiet too.");
        (MicrophoneLevel, MicrophoneNote) = Level(_microphoneMeter, _microphoneLevel, _microphoneNote, "This microphone is muted in Windows.");
        // Applications come and go. This only looks at the list; existing pictures stay.
        if (IsWindow && IsIdle && ++_ticks % 30 == 0) _ = Refresh();
        if (!IsRecording) return;
        Raise(nameof(Time));
        if (!_busy && _recorder!.Failure is { } failure) _ = Stop($"Recording stopped: {failure.Message}");
        else if (!_busy && _recorder!.EndReason is { } ended) _ = Stop($"Saved. {ended}");
        else if (!_busy && FreeGigabytes() < _settings.StopBelowGigabytes) _ = Stop("Saved. The recording ended because the disk is almost full.");
    }

    private static (double, string) Level(LevelMeter? meter, double shown, string note, string warning)
    {
        if (meter is null) return (0, note);
        try { return (Math.Max(meter.Read(), shown - 0.04), meter.IsTurnedDown ? warning : ""); } // falls slowly, so peaks can be seen
        catch (Exception) { return (0, "This device was disconnected."); }
    }

    /// <summary>Pictures for the kind of source that is chosen. Not to be called regularly: Windows can halt the desktop while one is taken.</summary>
    public async Task RefreshPictures()
    {
        foreach (var tile in Windows) if (DateTime.Now - tile.PictureTime > TimeSpan.FromMinutes(1)) tile.IsOld = true;
        await Refresh();
    }

    private async Task Refresh()
    {
        if (_refreshing) { _again = true; return; }
        _refreshing = true;
        try
        {
            do { _again = false; await TakePictures(); } while (_again && IsIdle);
        }
        finally { _refreshing = false; }
    }

    private async Task TakePictures()
    {
        if (IsScreen)
            foreach (var tile in Screens) tile.Picture = Image(await Task.Run(() => Thumbnail.OfScreen(tile.Info, null, 320, 240))) ?? tile.Picture;
        else if (Target is AreaTarget area)
            AreaPicture = Image(await Task.Run(() => Thumbnail.OfScreen(area.Screen, area.Area, 480, 200))) ?? AreaPicture;
        else if (IsWindow) await RefreshWindows();
    }

    private async Task RefreshWindows()
    {
        var found = await Task.Run(AppWindows.All);
        // Tiles stay where they are, so that nothing jumps away under the pointer.
        for (int i = Windows.Count - 1; i >= 0; i--)
        {
            var tile = Windows[i];
            if (found.FirstOrDefault(w => w.Handle == tile.Info.Handle) is not { } now)
            {
                if (tile == _window) SelectedWindow = null;
                Windows.RemoveAt(i);
            }
            else if (now != tile.Info) // another title
            {
                bool selected = tile == _window;
                Windows[i] = new WindowTile(now) { Picture = tile.Picture, PictureTime = tile.PictureTime, IsOld = tile.IsOld };
                if (selected) SelectedWindow = Windows[i];
            }
        }
        foreach (var window in found) if (Windows.All(t => t.Info.Handle != window.Handle)) Windows.Add(new WindowTile(window));
        foreach (var tile in Windows.ToList())
        {
            if (!IsWindow || !IsIdle || !tile.IsOld || AppWindows.IsMinimized(tile.Info.Handle)) continue;
            tile.IsOld = false; // also when it fails, so that it is not tried all the time
            tile.Picture = Image(await Task.Run(() => Thumbnail.OfWindow(tile.Info.Handle, 320, 160))) ?? tile.Picture;
        }
    }

    private static BitmapSource? Image(Picture? p) =>
        p is null ? null : BitmapSource.Create(p.Width, p.Height, 96, 96, PixelFormats.Bgr32, null, p.Pixels, p.Width * 4);

    // Recording

    public bool IsRecording => _recorder is not null;
    public bool IsIdle => !IsRecording && !_busy;
    public bool IsPaused => _recorder?.IsPaused == true;
    public bool CanPause => IsRecording && !_busy;
    public string PauseText => IsPaused ? "Resume" : "Pause";
    public bool CanPress => IsCounting || !_busy && !AskFolder && (IsRecording || Target is not null);
    public string ButtonText => IsCounting ? "Cancel" : _busy ? (IsRecording ? "Saving…" : "Starting…") : IsRecording ? "Stop" : "Record";
    public string Time => _clock.Elapsed.ToString(_clock.Elapsed.TotalHours >= 1 ? @"h\:mm\:ss" : @"mm\:ss");
    public string Status { get => _status; private set => Set(ref _status, value); }
    public bool IsCounting => _counting is not null;
    /// <summary>Until the recording begins; 0 when nothing is counted.</summary>
    public int SecondsLeft { get => _secondsLeft; private set => Set(ref _secondsLeft, value); }
    public void CancelCountdown() => _counting?.Cancel();
    /// <summary>What is being recorded now; can change on the way.</summary>
    public CaptureTarget? RecordedTarget { get => _recordedTarget; private set => Set(ref _recordedTarget, value); }
    public string? LastFile { get => _lastFile; private set => Set(ref _lastFile, value); }

    private void Busy(bool value)
    {
        _busy = value;
        foreach (string name in new[] { nameof(IsRecording), nameof(IsIdle), nameof(CanPress), nameof(ButtonText), nameof(Time), nameof(IsPaused), nameof(CanPause), nameof(PauseText), nameof(IsCounting) }) Raise(name);
    }

    public void TogglePause()
    {
        if (!CanPause) return;
        if (IsPaused) { _recorder!.Resume(); _clock.Start(); Status = ""; }
        else { _recorder!.Pause(); _clock.Stop(); Status = "Paused. Nothing is recorded until you resume."; }
        Raise(nameof(IsPaused));
        Raise(nameof(PauseText));
    }

    public async Task Start()
    {
        Reload();
        if (!IsIdle || AskFolder) return;
        if (Target is not { } target) { Status = Missing; return; }
        if (FreeGigabytes() < _settings.StopBelowGigabytes) { Status = "The disk is almost full. Choose another folder first."; return; }
        Status = "";
        LastFile = null;
        _clock.Reset();
        if (Countdown > 0) _counting = new();
        Busy(true);
        Recorder? recorder = null;
        try
        {
            await ClosePreview();
            Directory.CreateDirectory(Folder);
            var options = new RecorderOptions
            {
                Target = target,
                Path = FileNames.Next(Folder, DateTime.Now),
                Speaker = SpeakerOn ? Find(SoundKind.Speaker, _settings.Speaker) : null,
                Microphone = MicrophoneOn ? Find(SoundKind.Microphone, _settings.Microphone) : null,
                FollowSpeaker = _settings.Speaker is null,
                FollowMicrophone = _settings.Microphone is null,
                SpeakerVolume = SpeakerVolume / 100.0,
                MicrophoneVolume = MicrophoneVolume / 100.0,
                Camera = CameraOn ? _cameras.FirstOrDefault(c => c.Id == Camera?.Id) : null,
                CameraPlace = CameraApart ? CameraPlace.SeparateFile : CameraPlace,
                CameraSize = CameraPercent / 100.0,
                Fps = Fps,
                Quality = Quality,
                ShowPointer = ShowPointer,
                SeparateSound = ForEditing,
            };
            // Everything slow happens during the countdown, so that the recording begins exactly when it ends.
            var ready = Task.Run(() => Recorder.Prepare(options));
            bool go = await CountDown(ready);
            recorder = await ready;
            if (!go)
            {
                await Task.Run(recorder.Dispose);
                recorder = null;
                Status = "Cancelled.";
                return;
            }
            recorder.Begin();
            (_recorder, recorder) = (recorder, null);
            (_lastPath, _lastOptions, _lastPlace) = (options.Path, options, CameraInCorner ? CameraPlace : CameraPlace.BottomRight);
            _clock.Start();
            RecordedTarget = target;
            OpenMeters();
        }
        catch (Exception e) { Status = $"Recording could not start: {e.Message}"; }
        finally
        {
            if (recorder is not null) await Task.Run(recorder.Dispose);
            _counting = null;
            Busy(false);
        }
    }

    /// <summary>False when the user cancelled.</summary>
    private async Task<bool> CountDown(Task ready)
    {
        if (_counting is null) return true;
        try
        {
            for (int left = Countdown; left > 0 && !ready.IsFaulted; left--)
            {
                SecondsLeft = left;
                await Task.Delay(1000, _counting.Token);
            }
            return true;
        }
        catch (TaskCanceledException) { return false; }
        finally { SecondsLeft = 0; _counting = null; Busy(true); }
    }

    /// <summary>What a running recording can go on with.</summary>
    public IReadOnlyList<Source> Sources() =>
    [
        .. Screens.Select(s => new Source(s.Title, new ScreenTarget(s.Info))),
        .. Area is { } a && AreaScreen is { } on ? new[] { new Source("The chosen area", new AreaTarget(on.Info, AreaOn(a, on))) } : [],
        .. AppWindows.All().Select(w => new Source(w.Title, new WindowTarget(w))),
    ];

    /// <summary>Goes on with something else in the same video.</summary>
    public async Task SwitchTo(Source source)
    {
        if (_recorder is not { } recorder || _busy) return;
        try
        {
            await Task.Run(() => recorder.SwitchTo(source.Target));
            if (_recorder != recorder) return;
            RecordedTarget = source.Target;
            Status = $"Now recording: {source.Name}";
        }
        catch (Exception e) { Status = $"That cannot be recorded: {e.Message}"; }
    }

    private RecorderOptions? _lastOptions;
    private CameraPlace _lastPlace; // where the camera would have been, for the editor
    private string? _lastPath;

    /// <summary>For when Windows shuts down: completes the file before returning.</summary>
    public void StopAtOnce()
    {
        if (_recorder is not { } recorder || _busy) return;
        _recorder = null;
        try { recorder.Stop(); }
        catch (Exception) { } // nobody is left to read a message
        finally { recorder.Dispose(); }
    }

    public async Task Stop(string? reason = null)
    {
        if (_recorder is not { } recorder || _busy) return;
        _clock.Stop();
        Busy(true);
        try
        {
            var report = await Task.Run(() => { try { return recorder.Stop(); } finally { recorder.Dispose(); } });
            var lost = report.Sound.Where(s => s.Failure is not null).Select(s => s.Name).Concat(report.Camera is { Failure: not null } c ? [c.Name] : []).ToList();
            Status = reason ?? (lost.Count > 0 ? $"Saved, but this was disconnected on the way: {string.Join(", ", lost)}" : $"Saved: {Path.GetFileName(_lastPath)}");
            LastFile = File.Exists(_lastPath) ? _lastPath : null;
            if (_lastOptions is { } o && (o.SeparateSound || o.Camera is not null && o.CameraPlace == CameraPlace.SeparateFile)) WriteNotes(o, report, _lastPlace);
        }
        catch (Exception e) { Status = $"The recording could not be completed: {e.Message}"; }
        finally { _recorder = null; RecordedTarget = null; Busy(false); RefreshSpace(); OpenMeters(); }
    }

    /// <summary>Tells an editor which files belong together.</summary>
    private static void WriteNotes(RecorderOptions options, RecorderReport report, CameraPlace place)
    {
        string? IfThere(string ending) => Path.ChangeExtension(options.Path, ending) is var path && File.Exists(path) ? Path.GetFileName(path) : null;
        var notes = new
        {
            Version = 1, Video = Path.GetFileName(options.Path), report.Seconds, report.Width, report.Height, options.Fps,
            SpeakerFile = IfThere("speaker.wav"), MicrophoneFile = IfThere("microphone.wav"), CameraFile = IfThere(".camera.mp4"),
            options.SpeakerVolume, options.MicrophoneVolume, CameraPlace = place.ToString(), options.CameraSize,
            Pauses = report.Pauses.Select((p, i) => new
            {
                AtSecond = Math.Round((p.From - report.Pauses.Take(i).Sum(q => q.To - q.From)) / 1e7, 3),
                LeftOutSeconds = Math.Round((p.To - p.From) / 1e7, 3),
            }),
        };
        try { File.WriteAllText(Path.ChangeExtension(options.Path, ".json"), JsonSerializer.Serialize(notes, new JsonSerializerOptions { WriteIndented = true })); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // the recording itself is complete
    }

    /// <summary>Completes recordings that were cut off by a crash or power cut. A file still being written is skipped.</summary>
    public async Task Repair()
    {
        var repaired = await Task.Run(() =>
        {
            var done = new List<string>();
            try
            {
                foreach (var file in new DirectoryInfo(Folder).EnumerateFiles("SteadyRec *.mp4").OrderByDescending(f => f.LastWriteTime).Take(200))
                    try { if (Mp4Pieces.IsUnfinished(file.FullName) && Mp4Pieces.Finish(file.FullName) is not null) done.Add(file.FullName); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
            return done;
        });
        if (repaired.Count == 0 || !IsIdle) return;
        LastFile = repaired[0];
        Status = repaired.Count == 1 ? $"A recording that was cut off has been repaired: {Path.GetFileName(repaired[0])}" : $"{repaired.Count} recordings that were cut off have been repaired.";
    }

    public void Dispose()
    {
        _speakerMeter?.Dispose();
        _microphoneMeter?.Dispose();
        _preview?.Dispose();
        _recorder?.Dispose();
    }
}
