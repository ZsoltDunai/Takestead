using System.IO;
using System.Windows;
using System.Windows.Threading;
using SteadyRec.Core;
using SteadyRec.Core.Editing;
using SteadyRec.Editing;

namespace SteadyRec.App;

/// <summary>Everything the editor window shows and does, apart from the picture itself and the mouse.</summary>
public sealed class EditorModel : Observable, IDisposable
{
    private static double _pixelsPerSecond = 300e6; // of saving; replaced by what was measured

    private readonly string _project;
    private readonly EditHistory _history;
    private readonly QuickSave _quick = new();
    private readonly Dictionary<string, Overview> _overviews = [];
    private readonly DispatcherTimer _keep = new() { Interval = TimeSpan.FromMilliseconds(700) };
    private bool _changed;

    public Edit Edit => _history.Current;
    /// <summary>The recording that was opened.</summary>
    public string File { get; }
    public string Title => $"SteadyRec editor: {Path.GetFileNameWithoutExtension(File)}";
    /// <summary>The pieces, marks or the selection changed.</summary>
    public event Action? Changed;
    public event Action? OverviewChanged;

    internal EditorModel(string file, string project, Edit edit)
    {
        (File, _project, _history) = (file, project, new(edit));
        _keep.Tick += (_, _) => Keep();
        SelectedPiece = 0;
        AddOverviews();
    }

    // Opening

    /// <param name="find">Asks the user for a recording that is not where it was. Null when they give up.</param>
    /// <exception cref="InvalidDataException">With a message for the user.</exception>
    public static async Task<EditorModel> Open(string file, Func<SavedRecording, string?> find)
    {
        string project = ProjectFile.PathFor(file);
        var (recording, usual) = await Task.Run(() => RecordingFiles.Open(file));
        if (await Task.Run(() => System.IO.File.Exists(project)))
        {
            try
            {
                var saved = await Task.Run(() => ProjectFile.Load(project));
                var all = new List<Recording>();
                foreach (var (known, i) in saved.Recordings.Select((r, i) => (r, i)))
                {
                    // The one that was opened is here, even when its folder was moved.
                    var found = i == 0 ? recording : await Find(known, find);
                    if (i == 0 && !IsSame(known, found!)) throw new InvalidDataException("The saved edit belongs to another recording with the same name.");
                    if (found is null) throw new OperationCanceledException();
                    all.Add(found);
                }
                return new EditorModel(file, project, saved.ToEdit(all));
            }
            catch (InvalidDataException e)
            {
                string old = Path.ChangeExtension(file, ".edit.old.json");
                System.IO.File.Move(project, old, overwrite: true);
                return new EditorModel(file, project, Edit.Of(recording, usual)) { Note = $"{e.Message} A new one was begun; the old one is kept as {Path.GetFileName(old)}." };
            }
        }
        return new EditorModel(file, project, Edit.Of(recording, usual));
    }

    private static bool IsSame(SavedRecording saved, Recording found) => saved.Bytes == found.Bytes && Math.Abs(saved.Seconds - found.Seconds) < 0.1;

    private static async Task<Recording?> Find(SavedRecording known, Func<SavedRecording, string?> ask)
    {
        string? place = known.File;
        while (true)
        {
            if (place is not null && System.IO.File.Exists(place))
                try { if (await Task.Run(() => RecordingFiles.Open(place).Recording) is var found && IsSame(known, found)) return found; }
                catch (InvalidDataException) { }
            if ((place = ask(known)) is null) return null;
        }
    }

    private string _note = "";
    /// <summary>A message for the user.</summary>
    public string Note { get => _note; set => Set(ref _note, value); }

    // The small pictures and sound curves

    public Overview? OverviewOf(int recording) => _overviews.GetValueOrDefault(Edit.Recordings[recording].File);

    private void AddOverviews()
    {
        foreach (var recording in Edit.Recordings)
        {
            if (_overviews.ContainsKey(recording.File)) continue;
            var overview = _overviews[recording.File] = new Overview(recording);
            overview.Changed += () => Application.Current?.Dispatcher.BeginInvoke(DispatcherPriority.Background, () => OverviewChanged?.Invoke());
        }
    }

    // Selection and place

    private int _piece, _mark = -1;
    /// <summary>Number of the selected piece. Something is always selected: a piece, unless it is a mark.</summary>
    public int SelectedPiece { get => _mark >= 0 ? -1 : _piece; set => Select(value, -1); }
    public int SelectedMark { get => _mark; set => Select(_piece, value); }

    private void Select(int piece, int mark)
    {
        (_piece, _mark) = (Math.Clamp(piece, 0, Edit.Pieces.Count - 1), mark >= 0 && mark < Edit.Marks.Count ? mark : -1);
        _history.Close();
        Refresh();
    }

    private long _position;
    /// <summary>The red line: the picture of the result that is shown.</summary>
    public long Position
    {
        get => _position;
        set { if (Set(ref _position, Math.Clamp(value, 0, Math.Max(0, Edit.Length - 1)))) Raise(nameof(Time)); }
    }

    public string Time => Clock(Position, Edit.Fps);
    public string Length => "of " + Clock(Edit.Length, Edit.Fps);

    public static string Clock(long pictures, int fps)
    {
        long tenths = pictures * 10 / fps;
        string rest = $"{tenths / 600 % 60:00}:{tenths / 10 % 60:00}.{tenths % 10}";
        return tenths >= 36000 ? $"{tenths / 36000}:{rest}" : rest;
    }

    // Changing

    private void Change(Edit next, string? kind = null)
    {
        if (ReferenceEquals(next, Edit)) return;
        _history.Change(next, kind);
        AfterChange();
    }

    private void AfterChange()
    {
        _changed = true;
        _keep.Stop();
        _keep.Start();
        (_piece, _mark) = (Math.Clamp(_piece, 0, Edit.Pieces.Count - 1), _mark < Edit.Marks.Count ? _mark : -1);
        Position = _position;
        AddOverviews();
        Refresh();
        PlanQuick();
    }

    private void Refresh()
    {
        Raise(null); // everything can depend on it
        Changed?.Invoke();
    }

    /// <summary>While the mouse pulls at something: every new state replaces the one before, and all of it is one step to undo.</summary>
    public void Drag(Edit next) => Change(next, "drag");
    public void EndDrag() => _history.Close();

    public bool CanUndo => _history.CanUndo;
    public bool CanRedo => _history.CanRedo;
    public void Undo() { if (!CanUndo) return; _history.Undo(); AfterChange(); }
    public void Redo() { if (!CanRedo) return; _history.Redo(); AfterChange(); }

    public void Split()
    {
        var next = Edit.Split(Position);
        if (ReferenceEquals(next, Edit)) return;
        _mark = -1;
        _piece = next.At(Position).Piece;
        Change(next);
    }

    public bool CanDelete => _mark >= 0 || Edit.Pieces.Count > 1;

    public void Delete()
    {
        if (_mark >= 0) { int mark = _mark; _mark = -1; Change(Edit.Remove(mark)); return; }
        if (Edit.Pieces.Count < 2) return;
        // The line stays at the place where the piece was.
        long start = Edit.StartOf(_piece);
        var next = Edit.Delete(_piece);
        _position = Math.Min(start, next.Length - 1);
        Change(next);
    }

    public void MovePiece(int to)
    {
        int from = _piece;
        long inside = Position - Edit.StartOf(from);
        var next = Edit.Move(from, to);
        if (ReferenceEquals(next, Edit)) return;
        _piece = Math.Clamp(to, 0, Edit.Pieces.Count - 1);
        if (inside >= 0 && inside < next.Pieces[_piece].Length) _position = next.StartOf(_piece) + inside;
        Change(next);
    }

    public void Add(Recording recording, Piece usual)
    {
        var next = Edit.Add(recording, usual);
        (_mark, _piece) = (-1, next.Pieces.Count - 1);
        Change(next);
    }

    /// <summary>A new zoom, caption or box from the red line on, at most to the end of the piece.</summary>
    public void AddMark(Func<int, long, long, Mark> make, double? seconds)
    {
        var (number, picture) = Edit.At(Position);
        var piece = Edit.Pieces[number];
        long to = seconds is { } s ? Math.Min(piece.To, picture + (long)(s * Edit.Fps)) : piece.To;
        long from = seconds is { } shortest ? Math.Max(piece.From, Math.Min(picture, to - (long)(shortest * Edit.Fps / 3))) : picture;
        var next = Edit.Add(make(piece.Recording, from, to));
        _mark = next.Marks.Count - 1;
        Change(next);
    }

    public Mark? Mark => _mark >= 0 ? Edit.Marks[_mark] : null;
    public void SetMark(Mark changed, string? kind = null) { if (_mark >= 0) Change(Edit.With(_mark, changed), kind); }

    // The selected piece, for the panel on the right

    private Piece Piece => Edit.Pieces[_piece];
    private Recording Recording => Edit.Recordings[Piece.Recording];
    private void SetPiece(Func<Piece, Piece> change, string kind) => Change(Edit.With(_piece, change), kind + _piece);

    public bool IsPiece => _mark < 0;
    public string PieceTitle => Edit.Pieces.Count == 1 ? "The whole recording" : $"Piece {_piece + 1} of {Edit.Pieces.Count}";
    public string PieceRange
    {
        get
        {
            long start = Edit.StartOf(_piece);
            string from = Edit.Recordings.Count > 1 ? $"\n{Path.GetFileNameWithoutExtension(Recording.File)}" : "";
            return $"{Clock(start, Edit.Fps)} to {Clock(start + Piece.Length, Edit.Fps)}, {Piece.Length / (double)Edit.Fps:0.0} s long{from}";
        }
    }

    public bool HasOneSound => Recording is { HasSeparateSound: false, HasSound: true };
    public bool HasSpeaker => Recording.SpeakerFile is not null;
    public bool HasMicrophone => Recording.MicrophoneFile is not null;
    public bool HasAnySound => HasOneSound || HasSpeaker || HasMicrophone;
    public bool HasCamera => Recording.CameraFile is not null;
    public string SoundHint => !HasAnySound ? "This recording has no sound." : HasOneSound ? "To set the PC sound and the microphone apart, switch on \"Record for editing\" before recording." : "";
    public int Volume { get => Piece.Volume; set => SetPiece(p => p with { Volume = value }, "volume"); }
    public int SpeakerVolume { get => Piece.SpeakerVolume; set => SetPiece(p => p with { SpeakerVolume = value }, "speaker"); }
    public int MicrophoneVolume { get => Piece.MicrophoneVolume; set => SetPiece(p => p with { MicrophoneVolume = value }, "microphone"); }
    public double FadeIn { get => Piece.FadeInSeconds; set => SetPiece(p => p with { FadeInSeconds = Math.Round(value, 1) }, "fade in"); }
    public double FadeOut { get => Piece.FadeOutSeconds; set => SetPiece(p => p with { FadeOutSeconds = Math.Round(value, 1) }, "fade out"); }
    public bool ShowCamera { get => Piece.ShowCamera; set => SetPiece(p => p with { ShowCamera = value }, "camera on"); }
    public CameraPlace CameraPlace { get => Piece.CameraPlace; set => SetPiece(p => p with { CameraPlace = value }, "camera place"); }
    public int CameraPercent { get => Piece.CameraPercent; set => SetPiece(p => p with { CameraPercent = value }, "camera size"); }
    public IReadOnlyList<KeyValuePair<CameraPlace, string>> Places { get; } =
        [new(CameraPlace.BottomRight, "Bottom right"), new(CameraPlace.BottomLeft, "Bottom left"), new(CameraPlace.TopRight, "Top right"), new(CameraPlace.TopLeft, "Top left")];
    public bool CanUseForAll => Edit.Pieces.Count > 1 && (HasAnySound || HasCamera);
    public void UseForAll() { var like = Piece; Change(Edit.WithAll(p => p.SoundLike(like).CameraLike(like))); }

    // The selected zoom, caption or box

    public bool IsMark => _mark >= 0;
    public bool IsZoom => Mark is Zoom;
    public bool IsCaption => Mark is Caption;
    public bool IsCover => Mark is Cover;
    public string MarkTitle => Mark switch { Zoom => "Zoom", Caption => "Caption", Cover => "Box over something private", _ => "" };
    public string MarkRange
    {
        get
        {
            var places = Edit.Places().Where(p => p.Mark == _mark).ToList();
            return places.Count == 0 ? "Not in the video: the place it belongs to was cut out." : string.Join(", ", places.Take(3).Select(p => $"{Clock(p.From, Edit.Fps)} to {Clock(p.To, Edit.Fps)}"));
        }
    }

    public double Factor { get => (Mark as Zoom)?.Factor ?? 1.6; set { if (Mark is Zoom z) SetMark(z with { Factor = Math.Round(value, 2) }, "factor"); } }
    public string FactorNote => Mark is Zoom { Factor: > 2 } ? "More than 2× looks soft: there are no more details than were recorded." : "";
    public string Text { get => (Mark as Caption)?.Text ?? ""; set { if (Mark is Caption c) SetMark(c with { Text = value }, "text"); } }
    public double TextPercent { get => ((Mark as Caption)?.Size ?? 0.045) * 100; set { if (Mark is Caption c) SetMark(c with { Size = value / 100 }, "text size"); } }

    // Pulling at it in the picture. Places are shares of the picture.

    private Grip _grip;
    private Point _pressed;
    private Mark? _pulled;
    private Share _frame;

    public bool IsPulling => _pulled is not null;

    /// <summary>The frame of the selected mark, when it is at the red line.</summary>
    public Handles? Handles
    {
        get
        {
            var (piece, picture) = Edit.At(Position);
            if (Mark is not { } mark || Edit.Pieces[piece].Recording != mark.Recording || picture < mark.From || picture >= mark.To) return null;
            return mark switch
            {
                Zoom z => new(z.Part, Corners: true, DarkAround: true),
                Cover c => new(c.Area, Corners: true, DarkAround: false),
                Caption c when CaptionPicture.PlaceOf(c, Edit.Width, Edit.Height) is { } place => new(place, Corners: false, DarkAround: false),
                _ => null,
            };
        }
    }

    public Grip GripAt(Point p, double reachX, double reachY)
    {
        if (Handles is not { } handles) return Grip.None;
        var grip = FrameDrag.At(handles.Frame, p.X, p.Y, reachX, reachY);
        return grip == Grip.None || handles.Corners ? grip : Grip.Inside;
    }

    /// <returns>Whether there is something to pull at. Otherwise what lies there is selected first.</returns>
    public bool Press(Point p, double reachX, double reachY)
    {
        if ((_grip = GripAt(p, reachX, reachY)) == Grip.None)
        {
            SelectedMark = MarkAt(p);
            if ((_grip = GripAt(p, reachX, reachY)) == Grip.None) return false;
        }
        (_pressed, _pulled, _frame) = (p, Mark, Handles!.Frame);
        return true;
    }

    public void Pull(Point p)
    {
        double dx = p.X - _pressed.X, dy = p.Y - _pressed.Y;
        if (_pulled is Zoom zoom) Drag(Edit.With(_mark, zoom.On(FrameDrag.SameShape(_frame, _grip, dx, dy, 1 / Zoom.Strongest))));
        if (_pulled is Cover cover) Drag(Edit.With(_mark, cover with { Area = FrameDrag.Free(_frame, _grip, dx, dy, 0.01) }));
        if (_pulled is Caption caption && FrameDrag.Free(_frame, Grip.Inside, dx, dy, 0) is var f) Drag(Edit.With(_mark, caption with { X = f.X + f.Width / 2, Y = f.Y + f.Height / 2 }));
    }

    public void Release() { if (_pulled is null) return; _pulled = null; EndDrag(); }

    /// <summary>The caption or box that lies there, the upper one first.</summary>
    private int MarkAt(Point p)
    {
        var (piece, picture) = Edit.At(Position);
        int recording = Edit.Pieces[piece].Recording;
        bool Here(Share? f) => f is { } a && p.X >= a.X && p.X <= a.Right && p.Y >= a.Y && p.Y <= a.Bottom;
        bool IsThere(Mark m) => m.Recording == recording && m.From <= picture && picture < m.To;
        int caption = Edit.Marks.FindLastIndex(m => m is Caption c && IsThere(m) && Here(CaptionPicture.PlaceOf(c, Edit.Width, Edit.Height)));
        return caption >= 0 ? caption : Edit.Marks.FindLastIndex(m => m is Cover c && IsThere(m) && Here(c.Area.SeenThrough(Edit.ViewAt(recording, picture))));
    }

    // Saving

    private CancellationTokenSource? _saving;
    private Task? _work;
    private double _progress;
    private string _saveStatus = "";
    private string? _savedFile;
    private bool _quickOn;
    private Edit? _planned;
    private string? _noQuick;

    public bool IsSaving => _saving is not null;
    public bool CanSave => !IsSaving && (!QuickOn || _planned is not null);
    public double Progress { get => _progress; private set => Set(ref _progress, value); }
    public string SaveStatus { get => _saveStatus; private set => Set(ref _saveStatus, value); }
    public string? SavedFile { get => _savedFile; private set => Set(ref _savedFile, value); }
    public string SaveInfo
    {
        get
        {
            var edit = QuickOn && _planned is not null ? _planned : Edit;
            double bitrate = QuickOn ? Edit.Recordings.Max(r => r.Bytes * 8 / Math.Max(1, r.Seconds)) : Exporter.BitrateFor(edit) + 192_000, bytes = bitrate * edit.Seconds / 8;
            string size = bytes >= 1e9 ? $"{bytes / 1e9:0.0} GB" : $"{Math.Max(1, bytes / 1e6):0} MB";
            string time = QuickOn ? "Takes a few seconds." : $"Takes about {Words(edit.Length * (double)edit.Width * edit.Height / _pixelsPerSecond)}.";
            return $"{edit.Width} × {edit.Height}, {edit.Fps} fps, at most {size}. {time}\nYour recording is not changed.";
        }
    }

    private static string Words(double seconds) => seconds < 1.5 ? "a second" : seconds < 90 ? $"{Math.Round(seconds)} seconds" : $"{Math.Round(seconds / 60)} minutes";

    public bool QuickOn { get => _quickOn; set { if (Set(ref _quickOn, value)) { PlanQuick(); Refresh(); } } }
    /// <summary>What the quick save would leave out, in the result.</summary>
    public IReadOnlyList<(long From, long To)> Lost => QuickOn && _planned is not null ? [.. Edit.LostIn(_planned)] : [];
    public string QuickNote
    {
        get
        {
            if (!QuickOn) return "";
            if (_noQuick is not null) return $"Not possible here: {_noQuick}.";
            if (_planned is null) return "";
            double lost = (Edit.Length - _planned.Length) / (double)Edit.Fps;
            return lost == 0 ? "Every cut stays exactly where it is." : $"{Lost.Count} {(Lost.Count == 1 ? "piece begins" : "pieces begin")} later, together {lost:0.0} s less. The timeline shows where.";
        }
    }

    private async void PlanQuick()
    {
        if (!_quickOn) { (_planned, _noQuick) = (null, null); return; }
        var edit = Edit;
        (Edit? Edit, string? Reason) plan;
        try { plan = await Task.Run(() => _quick.Plan(edit)); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { plan = (null, e.Message.TrimEnd('.')); }
        if (!ReferenceEquals(edit, Edit) || !_quickOn) return;
        (_planned, _noQuick) = plan;
        Refresh();
    }

    public string NextName => Exporter.NameFor(File);

    /// <summary>Goes on while the user keeps editing: it saves what is there now.</summary>
    public async Task Save(string path)
    {
        if (!CanSave) return;
        var (edit, quick) = (QuickOn ? _planned! : Edit, QuickOn);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        using var stop = _saving = new CancellationTokenSource();
        (Progress, SavedFile, SaveStatus) = (0, null, "Saving…");
        SavingChanged();
        var progress = new Progress<double>(value =>
        {
            if (_saving != stop) return;
            Progress = value;
            double left = value > 0.02 ? watch.Elapsed.TotalSeconds * (1 - value) / value : 0;
            SaveStatus = left > 0 ? $"Saving, {value:P0}. About {Words(left)} left." : "Saving…";
        });
        try
        {
            await (_work = Task.Run(() => { if (quick) _quick.Save(edit, path, progress, stop.Token); else Exporter.Save(edit, path, Exporter.BitrateFor(edit), progress, stop.Token); }));
            if (!quick && edit.Seconds > 5) _pixelsPerSecond = edit.Length * (double)edit.Width * edit.Height / watch.Elapsed.TotalSeconds;
            SavedFile = path;
            SaveStatus = $"Saved: {Path.GetFileName(path)}, {new FileInfo(path).Length / 1e6:0.#} MB, in {Words(watch.Elapsed.TotalSeconds)}.";
        }
        catch (OperationCanceledException) { SaveStatus = "Cancelled. Nothing was saved."; }
        catch (Exception e) { SaveStatus = $"The video could not be saved: {e.Message}"; }
        finally { _saving = null; SavingChanged(); }
    }

    private void SavingChanged() { foreach (string name in new[] { nameof(IsSaving), nameof(CanSave), nameof(SaveInfo) }) Raise(name); }

    public void CancelSaving() => _saving?.Cancel();

    /// <summary>The edit itself is kept all the time, in a small file next to the recording.</summary>
    private void Keep()
    {
        _keep.Stop();
        if (!_changed) return;
        try { ProjectFile.Save(_project, Edit); _changed = false; if (Note.StartsWith("The edit cannot")) Note = ""; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Note = $"The edit cannot be kept next to the recording: {e.Message}"; }
    }

    public void Dispose()
    {
        Keep();
        CancelSaving();
        // The program may end right after this, but not before the unfinished file is gone.
        try { _work?.Wait(TimeSpan.FromSeconds(10)); } catch (AggregateException) { }
        foreach (var overview in _overviews.Values) overview.Dispose();
    }
}
