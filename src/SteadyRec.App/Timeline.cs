using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Input;
using System.Windows.Media;
using SteadyRec.Core.Editing;
using SteadyRec.Editing;

namespace SteadyRec.App;

/// <summary>
/// The rows below the picture: time, pieces, marks and sound. Clicking puts the red line somewhere and selects; dragging the
/// ends of a piece trims it, dragging its middle moves it. All places are pictures of the result.
/// </summary>
public sealed class Timeline : FrameworkElement
{
    private const double Labels = 88, Ruler = 24, PieceHeight = 58, LaneHeight = 26, CurveHeight = 32, Gap = 6, Reach = 7;

    private readonly DrawingVisual _line = new();
    private EditorModel? _model;
    private double _first, _scale; // picture at the left edge; screen units for each picture. 0: everything fits in
    private Hit? _drag;
    private Point _pressed;
    private Edit? _before;
    private bool _moved;
    private int _dropAt = -1;

    private enum Kind { Line, Piece, Mark }
    /// <param name="End">-1: its beginning, 1: its end, 0: the middle.</param>
    private sealed record Hit(Kind Kind, int Number, int End);
    private readonly record struct Chip(int Mark, long From, long To, int Lane);

    /// <summary>The red line was put somewhere by the user.</summary>
    public event Action<long>? Sought;
    public event Action? ViewChanged;

    public Timeline()
    {
        Focusable = true;
        FocusVisualStyle = null;
        ClipToBounds = true;
        AddVisualChild(_line);
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
    }

    protected override int VisualChildrenCount => 1;
    protected override Visual GetVisualChild(int index) => _line;

    public EditorModel? Model
    {
        get => _model;
        set
        {
            _model = value;
            if (value is null) return;
            value.Changed += Refresh;
            value.OverviewChanged += InvalidateVisual;
            value.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(EditorModel.Position)) { DrawLine(); (UIElementAutomationPeer.FromElement(this) as Peer)?.Tell(); } };
            Refresh();
        }
    }

    private void Refresh() { InvalidateMeasure(); InvalidateVisual(); DrawLine(); ViewChanged?.Invoke(); }

    // Places

    private double Room => Math.Max(10, ActualWidth - Labels - 12);
    private double Scale => _scale > 0 && _drag is null ? Math.Max(_scale, Fit) : _scale > 0 ? _scale : Fit;
    private double Fit => _fit > 0 ? _fit : Room / Math.Max(1, _model?.Edit.Length ?? 1);
    private double _fit; // stays the same while dragging, so that nothing jumps away under the mouse
    private double X(double picture) => Labels + (picture - First) * Scale;
    private double At(double x) => First + (x - Labels) / Scale;
    /// <summary>What part is shown, for a scroll bar: first picture, how many fit in, and how many there are.</summary>
    public (double First, double Shown, double All) View => _model is null ? (0, 1, 1) : (First, Math.Min(_model.Edit.Length, Room / Scale), _model.Edit.Length);
    public double First
    {
        get => _model is null || _scale <= 0 ? 0 : Math.Clamp(_first, 0, Math.Max(0, _model.Edit.Length - Room / Scale));
        set { if (First == value) return; _first = value; InvalidateVisual(); DrawLine(); ViewChanged?.Invoke(); }
    }

    public void ZoomBy(double factor, double? at = null)
    {
        if (_model is null) return;
        double x = at ?? X(_model.Position), picture = At(x);
        double scale = Math.Clamp(Scale * factor, Fit, 24);
        _scale = scale <= Fit * 1.001 ? 0 : scale;
        _first = picture - (x - Labels) / Scale;
        InvalidateVisual();
        DrawLine();
        ViewChanged?.Invoke();
    }

    /// <summary>Turns the page when the red line leaves it.</summary>
    public void Follow()
    {
        if (_model is null || _scale <= 0 || _drag is not null) return;
        double x = X(_model.Position);
        if (x > ActualWidth - 20 || x < Labels) First = _model.Position - 20 / Scale;
    }

    private List<Chip> Chips()
    {
        var chips = new List<Chip>();
        if (_model is null) return chips;
        var ends = new List<long>();
        foreach (var (mark, from, to) in _model.Edit.Places().OrderBy(p => p.From))
        {
            int lane = ends.FindIndex(end => end <= from);
            if (lane < 0) { lane = ends.Count; ends.Add(0); }
            ends[lane] = to;
            chips.Add(new(mark, from, to, lane));
        }
        return chips;
    }

    private int Lanes => Math.Max(1, Chips().Select(c => c.Lane + 1).DefaultIfEmpty(1).Max());
    private double LanesTop => Ruler + PieceHeight + Gap;
    private double CurvesTop => LanesTop + Lanes * LaneHeight + Gap;
    private bool Apart => _model!.Edit.Recordings.Any(r => r.HasSeparateSound);
    private int CurveRows => _model is null ? 0 : Apart ? 2 : _model.Edit.Recordings.Any(r => r.HasSound) ? 1 : 0;

    protected override Size MeasureOverride(Size available) => new(double.IsFinite(available.Width) ? available.Width : 600, CurvesTop + CurveRows * CurveHeight + 2);
    protected override void OnRenderSizeChanged(SizeChangedInfo info) { base.OnRenderSizeChanged(info); InvalidateVisual(); DrawLine(); ViewChanged?.Invoke(); }

    // Drawing

    private Brush Themed(string name, Brush otherwise) => TryFindResource(name) as Brush ?? otherwise;
    private static Brush Solid(byte r, byte g, byte b, byte a = 255) { var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b)); brush.Freeze(); return brush; }
    private static readonly Brush ZoomBrush = Solid(0x5B, 0x47, 0x86), CaptionBrush = Solid(0x7A, 0x55, 0x24), CoverBrush = Solid(0x8A, 0x2F, 0x3B), Red = Solid(0xF0, 0x4F, 0x43),
        PcBrush = Solid(0x4C, 0x9B, 0x86), VoiceBrush = Solid(0x5F, 0x9F, 0xD0), Dark = Solid(0x20, 0x20, 0x20), Lost = Solid(0x18, 0x18, 0x18, 0xB8);

    private FormattedText Words(string text, double size, Brush brush, double room = 0)
    {
        var words = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        if (room > 0) (words.MaxTextWidth, words.MaxLineCount, words.Trimming) = (room, 1, TextTrimming.CharacterEllipsis);
        return words;
    }

    protected override void OnRender(DrawingContext d)
    {
        d.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize)); // so that the mouse is noticed everywhere
        if (_model is not { } model || ActualWidth < Labels + 40) return;
        var edit = model.Edit;
        Brush text = Themed("TextFillColorPrimaryBrush", Brushes.White), quiet = Themed("TextFillColorSecondaryBrush", Brushes.Gray), accent = Themed("AccentFillColorDefaultBrush", Brushes.DodgerBlue), frame = Themed("ControlStrokeColorDefaultBrush", Brushes.Gray);
        void Label(string name, double middle) { var w = Words(name, 12, quiet, Labels - 8); d.DrawText(w, new(0, middle - w.Height / 2)); }
        Label("Pieces", Ruler + PieceHeight / 2);
        Label("Zoom, text", LanesTop + LaneHeight / 2);
        if (CurveRows > 0) Label(Apart ? "PC sound" : "Sound", CurvesTop + CurveHeight / 2);
        if (CurveRows > 1) Label("Microphone", CurvesTop + CurveHeight * 1.5);

        d.PushClip(new RectangleGeometry(new Rect(Labels - 1, 0, ActualWidth - Labels + 1, ActualHeight)));
        DrawRuler(d, edit, quiet);

        long start = 0;
        for (int i = 0; i < edit.Pieces.Count; i++)
        {
            var piece = edit.Pieces[i];
            double left = X(start), right = X(start + piece.Length);
            if (right > Labels && left < ActualWidth) DrawPiece(d, model, i, start, left, right, accent, frame, text);
            start += piece.Length;
        }

        foreach (var chip in Chips())
        {
            double left = X(chip.From), right = X(chip.To);
            if (right < Labels || left > ActualWidth) continue;
            var mark = edit.Marks[chip.Mark];
            var box = new Rect(left + 0.5, LanesTop + chip.Lane * LaneHeight + 1, Math.Max(3, right - left - 1), LaneHeight - 3);
            bool selected = model.SelectedMark == chip.Mark;
            d.DrawRoundedRectangle(mark switch { Zoom => ZoomBrush, Caption => CaptionBrush, _ => CoverBrush }, selected ? new Pen(accent, 2) : null, box, 4, 4);
            string name = mark switch { Zoom z => $"Zoom {z.Factor:0.0}×", Caption c => c.Text.ReplaceLineEndings(" "), _ => "Box" };
            if (box.Width > 24 && name.Length > 0) { var w = Words(name, 12, Brushes.White, box.Width - 12); d.DrawText(w, new(Math.Max(box.X, Labels) + 6, box.Y + (box.Height - w.Height) / 2)); }
        }

        foreach (var (from, to) in model.Lost) d.DrawRectangle(Lost, new Pen(Red, 1), new Rect(X(from), Ruler, Math.Max(1, X(to) - X(from)), PieceHeight));
        if (_dropAt >= 0) d.DrawRectangle(accent, null, new Rect(X(_dropAt < edit.Pieces.Count ? edit.StartOf(_dropAt) : edit.Length) - 2, Ruler - 2, 4, PieceHeight + 4));
        d.Pop();
    }

    private void DrawRuler(DrawingContext d, Edit edit, Brush quiet)
    {
        double perSecond = Scale * edit.Fps;
        double step = new[] { 0.1, 0.2, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600 }.FirstOrDefault(s => s * perSecond >= 78, 7200);
        var pen = new Pen(quiet, 1);
        for (double s = Math.Floor(First / edit.Fps / step) * step; s * edit.Fps <= Math.Min(edit.Length, At(ActualWidth)) + 0.5; s += step)
        {
            double x = Math.Round(X(s * edit.Fps)) + 0.5;
            d.DrawLine(pen, new(x, Ruler - 5), new(x, Ruler - 1));
            string time = EditorModel.Clock((long)Math.Round(s * edit.Fps), edit.Fps);
            var words = Words(step < 1 ? time : time[..^2], 11, quiet);
            if (x + 3 + words.Width < ActualWidth) d.DrawText(words, new(x + 3, 3));
        }
    }

    private void DrawPiece(DrawingContext d, EditorModel model, int number, long start, double left, double right, Brush accent, Brush frame, Brush text)
    {
        var edit = model.Edit;
        var piece = edit.Pieces[number];
        var overview = model.OverviewOf(piece.Recording);
        var recording = edit.Recordings[piece.Recording];
        var box = new Rect(left + 1, Ruler + 1, Math.Max(2, right - left - 2), PieceHeight - 2);
        var shape = new RectangleGeometry(box, 4, 4);
        d.DrawGeometry(Dark, null, shape);
        d.PushClip(shape);
        double tile = Math.Clamp(PieceHeight * recording.Width / recording.Height, 20, 200);
        for (double x = left + Math.Max(0, Math.Floor((Labels - left) / tile)) * tile; x < Math.Min(right, ActualWidth); x += tile)
            if (overview?.PictureAt((piece.From + (x - left + Math.Min(tile, right - x) / 2) / Scale) / edit.Fps) is { } picture) d.DrawImage(picture, new Rect(x, Ruler, tile, PieceHeight));
        d.Pop();
        bool selected = model.SelectedPiece == number;
        d.DrawGeometry(null, new Pen(selected ? accent : frame, selected ? 2.5 : 1), shape);

        if (overview is null) return;
        foreach (var curve in overview.Curves)
        {
            bool voice = curve.File == recording.MicrophoneFile;
            double volume = (recording.HasSeparateSound ? voice ? piece.MicrophoneVolume : piece.SpeakerVolume : piece.Volume) / 100.0, middle = CurvesTop + CurveHeight * (voice ? 1.5 : 0.5);
            var lines = new StreamGeometry();
            using (var g = lines.Open())
                for (double x = Math.Max(left, Labels) + 1; x < Math.Min(right, ActualWidth) - 1; x += 3)
                {
                    double from = piece.From + (x - left) / Scale, into = (x - left) / Scale / edit.Fps, rest = (right - x) / Scale / edit.Fps;
                    int first = (int)(from / edit.Fps * Overview.LevelsPerSecond), last = (int)((from + 3 / Scale) / edit.Fps * Overview.LevelsPerSecond);
                    int level = 0;
                    for (int i = first; i <= last && i < curve.Levels.Length; i++) level = Math.Max(level, curve.Levels[i]);
                    double loud = level / 255.0 * volume;
                    if (into < piece.FadeInSeconds) loud *= into / piece.FadeInSeconds;
                    if (rest < piece.FadeOutSeconds) loud *= rest / piece.FadeOutSeconds;
                    // By ear, not in proportion: speech is far below the possible maximum.
                    double half = Math.Max(0.5, Math.Sqrt(Math.Min(1, loud)) * (CurveHeight / 2 - 2));
                    g.BeginFigure(new(x, middle - half), false, false);
                    g.LineTo(new(x, middle + half), true, false);
                }
            lines.Freeze();
            d.DrawGeometry(null, new Pen(voice ? VoiceBrush : PcBrush, 2), lines);
        }
    }

    private void DrawLine()
    {
        using var d = _line.RenderOpen();
        if (_model is null) return;
        double x = Math.Round(X(_model.Position));
        if (x < Labels - 1 || x > ActualWidth) return;
        d.DrawRectangle(Red, null, new Rect(x - 1, Ruler - 6, 2, Math.Max(0, ActualHeight - Ruler + 6)));
        var top = new StreamGeometry();
        using (var g = top.Open()) { g.BeginFigure(new(x - 6, Ruler - 12), true, true); g.LineTo(new(x + 6, Ruler - 12), true, false); g.LineTo(new(x, Ruler - 4), true, false); }
        d.DrawGeometry(Red, null, top);
    }

    // The mouse

    private Hit HitAt(Point p)
    {
        if (_model is not { } model || p.X < Labels - Reach) return new(Kind.Line, 0, 0);
        int EndOf(double left, double right) => right - left < 3 * Reach ? p.X > (left + right) / 2 ? 1 : 0 : p.X - left < Reach ? -1 : right - p.X < Reach ? 1 : 0;
        if (p.Y >= Ruler && p.Y < Ruler + PieceHeight)
        {
            long start = 0;
            for (int i = 0; i < model.Edit.Pieces.Count; i++, start += model.Edit.Pieces[i - 1].Length)
                if (X(start) is var left && X(start + model.Edit.Pieces[i].Length) is var right && p.X >= left && p.X < right) return new(Kind.Piece, i, EndOf(left, right));
        }
        else if (p.Y >= LanesTop && p.Y < CurvesTop - Gap)
            foreach (var chip in Chips())
                if (p.Y >= LanesTop + chip.Lane * LaneHeight && p.Y < LanesTop + (chip.Lane + 1) * LaneHeight && X(chip.From) is var left && Math.Max(left + 6, X(chip.To)) is var right && p.X >= left - 2 && p.X < right + 2)
                    return new(Kind.Mark, chip.Mark, EndOf(left, right));
        return new(Kind.Line, 0, 0);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();
        CaptureMouse();
        Press(e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); Pull(e.GetPosition(this)); }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) { base.OnMouseLeftButtonUp(e); Release(); e.Handled = true; }

    internal void Press(Point p)
    {
        if (_model is not { } model) return;
        _pressed = p;
        (_fit, _before, _moved) = (Fit, model.Edit, false);
        _drag = HitAt(_pressed);
        if (_drag.Kind == Kind.Line) Seek(_pressed.X);
        else if (_drag.Kind == Kind.Piece) model.SelectedPiece = _drag.Number;
        else model.SelectedMark = _drag.Number;
    }

    private void Seek(double x) => Sought?.Invoke((long)Math.Clamp(Math.Floor(At(Math.Max(x, Labels))), 0, _model!.Edit.Length - 1));

    internal void Pull(Point p)
    {
        if (_model is not { } model) return;
        if (_drag is not { } drag || _before is not { } before)
        {
            Cursor = HitAt(p) is { Kind: not Kind.Line, End: not 0 } ? Cursors.SizeWE : Cursors.Arrow;
            return;
        }
        if (drag.Kind == Kind.Line) { Seek(p.X); return; }
        if (!_moved && Math.Abs(p.X - _pressed.X) < 4) return;
        _moved = true;
        long by = (long)Math.Round((p.X - _pressed.X) / Scale);
        if (drag.Kind == Kind.Piece && drag.End != 0)
        {
            var next = before.Trim(drag.Number, drag.End > 0, by);
            model.Drag(next);
            // Shows the picture that is now the first or the last.
            Sought?.Invoke(next.StartOf(drag.Number) + (drag.End > 0 ? next.Pieces[drag.Number].Length - 1 : 0));
        }
        else if (drag.Kind == Kind.Piece)
        {
            Cursor = Cursors.SizeAll;
            _dropAt = DropAt(before, At(p.X));
            InvalidateVisual();
        }
        else if (before.Marks[drag.Number] is var mark)
        {
            long length = before.LengthOf(mark.Recording);
            long shift = Math.Clamp(by, -mark.From, length - mark.To);
            model.Drag(before.With(drag.Number, drag.End switch
            {
                < 0 => mark with { From = Math.Clamp(mark.From + by, 0, mark.To - 1) },
                > 0 => mark with { To = Math.Clamp(mark.To + by, mark.From + 1, length) },
                _ => mark with { From = mark.From + shift, To = mark.To + shift },
            }));
        }
    }

    /// <summary>Before which piece something would be put down.</summary>
    private static int DropAt(Edit edit, double picture)
    {
        long start = 0;
        for (int i = 0; i < edit.Pieces.Count; i++)
        {
            if (picture < start + edit.Pieces[i].Length / 2.0) return i;
            start += edit.Pieces[i].Length;
        }
        return edit.Pieces.Count;
    }

    internal void Release()
    {
        if (_drag is not { } drag) return;
        int drop = _dropAt;
        bool moved = _moved;
        Finish();
        if (drag.Kind != Kind.Line && !moved) Seek(_pressed.X);
        if (drag.Kind == Kind.Piece && drag.End == 0 && moved && drop >= 0) _model!.MovePiece(drop > drag.Number ? drop - 1 : drop);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e) { base.OnLostMouseCapture(e); if (_drag is not null) Finish(); }

    private void Finish()
    {
        (_drag, _before, _dropAt, _fit, _moved) = (null, null, -1, 0, false);
        if (IsMouseCaptured) ReleaseMouseCapture();
        Cursor = Cursors.Arrow;
        _model?.EndDrag();
        Refresh();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) ZoomBy(Math.Pow(1.3, e.Delta / 120.0), Math.Max(Labels, e.GetPosition(this).X));
        else if (_scale <= 0) return; // everything is visible: whatever is around it may scroll
        else First -= e.Delta / 120.0 * Room / Scale / 8;
        e.Handled = true;
    }

    // For screen readers

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(Timeline owner) : FrameworkElementAutomationPeer(owner), IRangeValueProvider
    {
        private double _told;
        protected override string GetClassNameCore() => nameof(Timeline);
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Slider;
        protected override bool IsControlElementCore() => true;
        protected override bool IsContentElementCore() => true;
        public override object GetPattern(PatternInterface pattern) => pattern == PatternInterface.RangeValue ? this : base.GetPattern(pattern);
        private double Fps => owner._model?.Edit.Fps ?? 1;
        public bool IsReadOnly => false;
        public double LargeChange => 1;
        public double SmallChange => 1 / Fps;
        public double Minimum => 0;
        public double Maximum => (owner._model?.Edit.Length - 1 ?? 0) / Fps;
        /// <summary>In seconds.</summary>
        public double Value => (owner._model?.Position ?? 0) / Fps;
        public void SetValue(double value) => owner.Sought?.Invoke((long)Math.Round(value * Fps));
        public void Tell()
        {
            if (!ListenerExists(AutomationEvents.PropertyChanged)) return;
            RaisePropertyChangedEvent(RangeValuePatternIdentifiers.ValueProperty, _told, _told = Value);
        }
    }
}
