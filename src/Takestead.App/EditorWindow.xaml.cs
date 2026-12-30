using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Takestead.Core;
using Takestead.Core.Editing;
using Takestead.Editing;

namespace Takestead.App;

public partial class EditorWindow : Window
{
    public const string FileFilter = "Videos (*.mp4)|*.mp4";
    private const double MarkSeconds = 3;

    private readonly DispatcherTimer _follow = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(30) };
    private readonly string _file;
    private EditorModel? _model;
    private Player? _player;
    private EventWaitHandle? _only;
    private bool _playing, _failedBefore, _closing;

    private static readonly List<EditorWindow> Windows = [];
    /// <summary>The last editor was closed.</summary>
    public static event Action? AllClosed;
    public static bool AnyOpen => Windows.Count > 0;

    /// <summary>Opens a recording, or shows the window that has it open already.</summary>
    public static void Open(string file)
    {
        file = Path.GetFullPath(file);
        if (Windows.FirstOrDefault(w => string.Equals(w._file, file, StringComparison.OrdinalIgnoreCase)) is { } open)
        {
            if (open.WindowState == WindowState.Minimized) open.WindowState = WindowState.Normal;
            if (!Overlay.Behind) open.Activate();
            return;
        }
        var window = new EditorWindow(file);
        Windows.Add(window);
        window.Show();
    }

    private EditorWindow(string file)
    {
        InitializeComponent();
        _file = file;
        if (Overlay.Behind) ShowActivated = false;
        Title = $"Takestead editor: {Path.GetFileNameWithoutExtension(file)}";
        (Width, Height) = (Math.Min(Width, SystemParameters.WorkArea.Width), Math.Min(Height, SystemParameters.WorkArea.Height));
        Loaded += async (_, _) => await Load();
        Place.Ready += BeginShowing;
        Place.Resized += (width, height) => _player?.Resize(width, height);
        Line.Sought += Seek;
        Line.ViewChanged += ShowBar;
        _follow.Tick += (_, _) => { if (_player is { IsPlaying: true } player) { _model!.Position = player.Position; Line.Follow(); } };
        DpiChanged += (_, _) => FitPicture();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        Overlay.KeepBehind(this);
        MainWindow.DarkTitle(this);
    }

    private async Task Load()
    {
        // Two windows, for example of two programs, would overwrite each other's edit.
        string name = "Takestead-edit-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_file.ToUpperInvariant())))[..16];
        _only = new EventWaitHandle(false, EventResetMode.AutoReset, name, out bool first);
        if (!first) { _only.Dispose(); _only = null; Message.Text = $"{Path.GetFileName(_file)} is already open in another editor window."; return; }
        try
        {
            _model = await EditorModel.Open(_file, Find);
        }
        catch (OperationCanceledException) { Close(); return; }
        catch (Exception x)
        {
            string why = x is FileNotFoundException or DirectoryNotFoundException ? "It is not there any more." : x.Message;
            Message.Text = $"{Path.GetFileName(_file)} cannot be opened.\n\n{why}";
            return;
        }
        if (_closing) { _model.Dispose(); return; }
        DataContext = _model;
        Message.Visibility = Visibility.Collapsed;
        Panel.IsEnabled = Tools.IsEnabled = true;
        _model.Changed += Display;
        Line.Model = _model;
        FitPicture();
        BeginShowing();
        TakeKeyboard(Line);
    }

    /// <summary>Not in tests: it would bring the window in front of whatever the user is doing.</summary>
    private static void TakeKeyboard(UIElement element) { if (!Overlay.Behind) element.Focus(); }

    private string? Find(SavedRecording known)
    {
        var dialog = new OpenFileDialog { Title = $"Where is {Path.GetFileName(known.File)}? It belongs to this edit.", Filter = FileFilter, FileName = Path.GetFileName(known.File) };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    // The picture

    private void BeginShowing()
    {
        if (_player is not null || _model is null || Place.Window == 0) return;
        var scale = VisualTreeHelper.GetDpi(Place);
        try { _player = new Player(Place.Window, (int)Math.Round(Place.Width * scale.DpiScaleX), (int)Math.Round(Place.Height * scale.DpiScaleY), silent: Overlay.Behind); }
        catch (Exception x) { _model.Note = $"The picture cannot be shown: {x.Message}"; return; }
        _player.Changed += () => Dispatcher.BeginInvoke(PlayerChanged);
        Display();
    }

    private void PlayerChanged()
    {
        if (_player is not { } player || _model is null) return;
        if (player.Failure is { } failure)
        {
            // For example a graphics driver that was restarted. Once more from the beginning, but not again and again.
            _player = null;
            player.Dispose();
            ShowPlaying(false);
            if (_failedBefore) { _model.Note = $"The picture cannot be shown any more: {failure.Message}"; return; }
            _failedBefore = true;
            BeginShowing();
            return;
        }
        if (player.IsPlaying != _playing)
        {
            ShowPlaying(player.IsPlaying);
            _model.Position = player.Position;
            Display();
        }
    }

    private void ShowPlaying(bool playing)
    {
        _playing = playing;
        _follow.IsEnabled = playing;
        (PlayIcon.Text, PlayText.Text) = playing ? ("\uE769", "Pause") : ("\uE768", "Play");
        System.Windows.Automation.AutomationProperties.SetName((DependencyObject)((FrameworkElement)PlayText.Parent).Parent, PlayText.Text);
    }

    private void FitPicture()
    {
        if (_model is null || Stage.ActualWidth < 10 || Stage.ActualHeight < 10) return;
        var scale = VisualTreeHelper.GetDpi(this);
        double room = Stage.ActualWidth * scale.DpiScaleX, height = Stage.ActualHeight * scale.DpiScaleY;
        double share = Math.Min(room / _model.Edit.Width, height / _model.Edit.Height);
        (Place.Width, Place.Height) = (Math.Max(2, Math.Floor(_model.Edit.Width * share)) / scale.DpiScaleX, Math.Max(2, Math.Floor(_model.Edit.Height * share)) / scale.DpiScaleY);
    }

    private void OnStageSize(object sender, SizeChangedEventArgs e) => FitPicture();

    private void Display()
    {
        if (_model is not { } model || _player is not { } player) return;
        var handles = model.Handles;
        player.Show(model.Edit, model.Position, whole: handles is not null && model.Mark is Zoom or Cover, handles);
    }

    private void Seek(long position)
    {
        if (_model is null) return;
        _model.Position = position;
        if (_player is { IsPlaying: true } player) { player.Show(_model.Edit, position); player.Play(position); }
        else Display();
    }

    private void TogglePlay()
    {
        if (_model is null || _player is not { } player) return;
        if (player.IsPlaying) player.Pause(); else { Display(); player.Play(_model.Position); }
    }

    // Pulling at things in the picture

    private Point InPicture(MouseEventArgs e) { var p = e.GetPosition(Place); return new(p.X / Place.Width, p.Y / Place.Height); }

    private void OnStageDown(object sender, MouseButtonEventArgs e)
    {
        if (_model is null || _playing) return;
        TakeKeyboard(Line);
        if (_model.Press(InPicture(e), 8 / Place.Width, 8 / Place.Height)) Stage.CaptureMouse();
    }

    private void OnStageMove(object sender, MouseEventArgs e)
    {
        if (_model is not { } model) return;
        if (model.IsPulling) { model.Pull(InPicture(e)); return; }
        Stage.Cursor = _playing ? Cursors.Arrow : model.GripAt(InPicture(e), 8 / Place.Width, 8 / Place.Height) switch
        {
            Grip.None => Cursors.Arrow, Grip.Inside => Cursors.SizeAll, Grip.Left or Grip.Right => Cursors.SizeWE, Grip.Top or Grip.Bottom => Cursors.SizeNS,
            Grip.Left | Grip.Top or Grip.Right | Grip.Bottom => Cursors.SizeNWSE, _ => Cursors.SizeNESW,
        };
    }

    private void OnStageUp(object sender, MouseButtonEventArgs e) => Stage.ReleaseMouseCapture();
    private void OnStageLost(object sender, MouseEventArgs e) => _model?.Release();

    // Buttons and keys

    /// <summary>The keyboard goes back to the timeline: otherwise Space would press the same button again.</summary>
    private void OnToolUsed(object sender, RoutedEventArgs e) { if (!CaptionText.IsKeyboardFocused) TakeKeyboard(Line); }

    private void OnPlay(object sender, RoutedEventArgs e) => TogglePlay();
    private void OnSplit(object sender, RoutedEventArgs e) => _model!.Split();
    private void OnDelete(object sender, RoutedEventArgs e) => _model!.Delete();
    private void OnUndo(object sender, RoutedEventArgs e) => _model!.Undo();
    private void OnRedo(object sender, RoutedEventArgs e) => _model!.Redo();
    private void OnUseForAll(object sender, RoutedEventArgs e) => _model!.UseForAll();
    private void OnZoom(object sender, RoutedEventArgs e) => AddMark((r, from, to) => new Zoom(r, from, to), MarkSeconds);
    private void OnCover(object sender, RoutedEventArgs e) => AddMark((r, from, to) => new Cover(r, from, to), null); // the whole rest of the piece: rather too long than too short

    private void OnCaption(object sender, RoutedEventArgs e)
    {
        AddMark((r, from, to) => new Caption(r, from, to) { Text = "Text" }, MarkSeconds);
        TakeKeyboard(CaptionText);
        CaptionText.SelectAll();
    }

    private void AddMark(Func<int, long, long, Mark> make, double? seconds)
    {
        if (_playing) _player!.Pause();
        _model!.AddMark(make, seconds);
    }

    private void OnZoomIn(object sender, RoutedEventArgs e) => Line.ZoomBy(1.6);
    private void OnZoomOut(object sender, RoutedEventArgs e) => Line.ZoomBy(1 / 1.6);

    private void ShowBar()
    {
        var (first, shown, all) = Line.View;
        bool needed = shown < all * 0.999;
        Bar.Visibility = needed ? Visibility.Visible : Visibility.Collapsed;
        if (needed) (Bar.Maximum, Bar.ViewportSize, Bar.LargeChange, Bar.SmallChange, Bar.Value) = (all - shown, shown, shown * 0.8, shown * 0.1, first);
    }

    private void OnBar(object sender, ScrollEventArgs e) => Line.First = e.NewValue;

    private async void OnAdd(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Add a recording", Filter = FileFilter, InitialDirectory = Path.GetDirectoryName(_file) };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var (recording, usual) = await Task.Run(() => RecordingFiles.Open(dialog.FileName));
            _model!.Add(recording, usual);
            _model.Note = "";
        }
        catch (Exception x) { _model!.Note = $"{Path.GetFileName(dialog.FileName)} cannot be added: {x.Message}"; }
    }

    private async void OnSave(object sender, RoutedEventArgs e) => await _model!.Save(_model.NextName);

    private async void OnSaveAs(object sender, RoutedEventArgs e)
    {
        string usual = _model!.NextName;
        var dialog = new SaveFileDialog { Title = "Save as new video", Filter = FileFilter, DefaultExt = ".mp4", InitialDirectory = Path.GetDirectoryName(usual), FileName = Path.GetFileName(usual) };
        if (dialog.ShowDialog(this) == true) await _model.Save(dialog.FileName);
    }

    private void OnCancelSaving(object sender, RoutedEventArgs e) => _model!.CancelSaving();
    private void OnShowSaved(object sender, RoutedEventArgs e) { if (_model!.SavedFile is { } file) Process.Start("explorer.exe", $"/select,\"{file}\"").Dispose(); }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (_model is not { } model || model.IsPulling) return;
        bool control = Keyboard.Modifiers.HasFlag(ModifierKeys.Control), shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        var on = Keyboard.FocusedElement;
        if (control && e.Key == Key.S) { if (model.CanSave) OnSave(this, e); e.Handled = true; return; }
        if (on is TextBoxBase) return; // everything else is typing
        bool takesArrows = on is Slider or ComboBox or ComboBoxItem or ScrollBar;
        e.Handled = true;
        switch (e.Key)
        {
            case Key.Space when on is not (ButtonBase or ComboBox or ComboBoxItem): TogglePlay(); break;
            case Key.Z when control && !shift: model.Undo(); break;
            case Key.Y when control: case Key.Z when control: model.Redo(); break;
            case Key.S when !control: model.Split(); break;
            case Key.Delete: case Key.Back: model.Delete(); break;
            case Key.Left when !takesArrows: Seek(control ? Cut(-1) : model.Position - (shift ? model.Edit.Fps : 1)); break;
            case Key.Right when !takesArrows: Seek(control ? Cut(1) : model.Position + (shift ? model.Edit.Fps : 1)); break;
            case Key.Home when !takesArrows: Seek(0); break;
            case Key.End when !takesArrows: Seek(model.Edit.Length); break;
            case Key.Add or Key.OemPlus when control: Line.ZoomBy(1.6); break;
            case Key.Subtract or Key.OemMinus when control: Line.ZoomBy(1 / 1.6); break;
            case Key.Escape when model.IsMark: model.SelectedMark = -1; break;
            default: e.Handled = false; break;
        }
        if (e.Handled) Line.Follow();
    }

    /// <summary>The next or previous beginning of a piece.</summary>
    private long Cut(int direction)
    {
        var edit = _model!.Edit;
        var cuts = Enumerable.Range(0, edit.Pieces.Count).Select(edit.StartOf).Append(edit.Length - 1);
        return direction > 0 ? cuts.Where(c => c > _model.Position).DefaultIfEmpty(edit.Length - 1).Min() : cuts.Where(c => c < _model.Position).DefaultIfEmpty(0).Max();
    }

    // Closing

    /// <summary>True when the user wants to wait for a video that is being saved.</summary>
    private bool KeepSaving() => _model is { IsSaving: true } && !Overlay.Behind
        && MessageBox.Show(this, "The video is still being saved. Stop saving?", "Takestead editor", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes;

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!_closing && KeepSaving()) { e.Cancel = true; return; }
        _closing = true;
    }

    protected override void OnClosed(EventArgs e)
    {
        _follow.Stop();
        _player?.Dispose();
        _player = null;
        _model?.Dispose();
        _only?.Dispose();
        base.OnClosed(e);
        Windows.Remove(this);
        if (Windows.Count == 0) AllClosed?.Invoke();
    }

    /// <summary>Windows is shutting down: only the edit is kept.</summary>
    public static void CloseAll() { foreach (var window in Windows.ToList()) { window._closing = true; window.Close(); } }
}
