using System.Runtime.InteropServices;
using Takestead.Capture;
using Takestead.Core.Editing;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Takestead.Editing;

/// <summary>
/// Shows any place of the result in a window and plays it. The sound is the clock and the picture follows. A few pictures
/// are painted ahead, and while one piece plays, another reader already stands at the beginning of the next: a cut shows
/// no pause. Pictures go to Windows from a thread of their own, so nothing the rest of the window does can hold them up.
/// </summary>
public sealed partial class Player : IDisposable
{
    private const int Ahead = 6;
    private const double PrepareSeconds = 3;

    private sealed record Request(Edit Edit, long Position, bool Whole, Handles? Handles);
    private sealed record Painted(long Position, ID3D11Texture2D Picture, int Width, int Height);

    private readonly GraphicsDevice _graphics;
    private readonly Mixer _mixer = new();
    private readonly bool _silent;
    private readonly Thread _painting, _showing;
    private readonly AutoResetEvent _wakePainter = new(false), _wakeShower = new(false);
    private readonly IDXGISwapChain1 _screen;

    // Only used by the painting thread
    private readonly List<Readers> _readers = [];
    private Painter? _painter;
    private (int Number, long From, Task<Readers> Ready)? _prepared;

    // Shared, under the lock
    private readonly Lock _gate = new();
    private readonly List<Painted> _painted = [];
    private readonly Stack<Painted> _free = [];
    private Request? _request;
    private Edit? _edit;
    private bool _whole, _play, _stop;
    private Handles? _handles;
    private (int Width, int Height) _size;
    private SoundOut? _sound;
    private long _position;

    /// <summary>On another thread: a place that was asked for is shown, or playing ended or failed.</summary>
    public event Action? Changed;
    public Exception? Failure { get; private set; }
    public bool IsPlaying { get { lock (_gate) return _play; } }
    /// <summary>Pictures that came too late to be shown.</summary>
    public long Late { get; private set; }
    /// <summary>For tests: every picture given to Windows, and when.</summary>
    internal Action<long, long>? Trace { get; set; }

    /// <param name="window">Shows the picture. Nothing else may paint in it.</param>
    /// <param name="silent">For tests: plays everything as usual, but nobody hears it.</param>
    public Player(nint window, int width, int height, bool silent = false)
    {
        _silent = silent;
        _size = (Math.Max(2, width), Math.Max(2, height));
        _graphics = new GraphicsDevice(MonitorFromWindow(window, 2));
        try
        {
            using var dxgi = _graphics.Device.QueryInterface<IDXGIDevice1>();
            dxgi.MaximumFrameLatency = 2;
            using var chip = dxgi.GetAdapter();
            using var factory = chip.GetParent<IDXGIFactory2>();
            _screen = factory.CreateSwapChainForHwnd(_graphics.Device, window, new SwapChainDescription1
            {
                Width = (uint)_size.Width, Height = (uint)_size.Height, Format = Format.B8G8R8A8_UNorm, BufferCount = 3, BufferUsage = Usage.RenderTargetOutput,
                SampleDescription = new SampleDescription(1, 0), SwapEffect = SwapEffect.FlipDiscard, Scaling = Scaling.Stretch, AlphaMode = AlphaMode.Ignore,
            });
            factory.MakeWindowAssociation(window, WindowAssociationFlags.IgnoreAll);
        }
        catch { _graphics.Dispose(); throw; }
        _painting = new Thread(() => Guarded(Paint)) { IsBackground = true, Name = "Editor painting", Priority = ThreadPriority.AboveNormal };
        _showing = new Thread(() => Guarded(ShowThem)) { IsBackground = true, Name = "Editor showing", Priority = ThreadPriority.Highest };
        _painting.Start();
        _showing.Start();
    }

    private void Guarded(Action body)
    {
        try { body(); }
        catch (Exception e)
        {
            Failure ??= e;
            lock (_gate) (_play, _stop) = (false, true);
            _wakePainter.Set();
            _wakeShower.Set();
            Changed?.Invoke();
        }
    }

    // For the window

    /// <summary>Size of the picture in the window, in real pixels.</summary>
    public void Resize(int width, int height)
    {
        lock (_gate)
        {
            if (_size == (width, height) || width < 2 || height < 2) return;
            _size = (width, height);
            if (!_play && _edit is not null) _request ??= new(_edit, _position, _whole, _handles);
        }
        _wakePainter.Set();
    }

    /// <summary>Shows a place, exactly. When asked faster than it can, it leaves out the places in between.</summary>
    /// <param name="whole">Without zooms, for choosing a part of the picture.</param>
    /// <param name="handles">What can be pulled at with the mouse; not while playing.</param>
    public void Show(Edit edit, long position, bool whole = false, Handles? handles = null)
    {
        lock (_gate)
        {
            position = Math.Clamp(position, 0, Math.Max(0, edit.Length - 1));
            // Only other volumes or marks: goes on without a break.
            bool same = _play && _edit is { } now && now.Fps == edit.Fps && now.Pieces.Count == edit.Pieces.Count
                && now.Pieces.Zip(edit.Pieces, (a, b) => a.Recording == b.Recording && a.From == b.From && a.To == b.To).All(x => x);
            (_edit, _whole, _handles) = (edit, whole, handles);
            if (same) return;
            Ask(new(edit, position, whole, handles));
        }
        _wakePainter.Set();
    }

    public void Play(long from)
    {
        lock (_gate)
        {
            if (_edit is not { } edit || _stop) return;
            from = from >= edit.Length - 1 ? 0 : Math.Max(0, from);
            if (_play) Ask(new(edit, from, false, null)); // jumps there
            else (_play, _position, _request) = (true, from, null);
        }
        _wakePainter.Set();
    }

    public void Pause()
    {
        lock (_gate)
        {
            if (!_play || _edit is not { } edit) return;
            long now = PositionNow(edit);
            _play = false;
            Ask(new(edit, now, _whole, _handles));
        }
        _wakePainter.Set();
    }

    /// <summary>What is being heard now, or where it stands.</summary>
    public long Position { get { lock (_gate) return _play && _edit is { } edit ? PositionNow(edit) : _position; } }

    /// <summary>Pictures that were painted ahead are not wanted any more.</summary>
    private void Ask(Request request)
    {
        (_request, _position) = (request, request.Position);
        Clear();
    }

    private long PositionNow(Edit edit) => _request is null && _sound is { } sound ? Math.Clamp(sound.Position * edit.Fps / AudioFormat.SampleRate, 0, Math.Max(0, edit.Length - 1)) : _position;

    // Giving pictures to Windows

    private void ShowThem()
    {
        var size = _size;
        while (true)
        {
            Painted? next = null;
            SoundOut? sound;
            int wait = -1;
            lock (_gate)
            {
                if (_stop) return;
                sound = _play ? _sound : null;
                if (_painted.Count > 0)
                {
                    int index = _painted.Count - 1;
                    if (_play)
                    {
                        // Everything takes about one refresh to get from here to the eye.
                        double due = sound is null ? double.MinValue : (sound.Position + AudioFormat.SampleRate * 0.015) * _edit!.Fps / AudioFormat.SampleRate;
                        index = _painted.FindLastIndex(p => p.Position <= due);
                        if (index < 0) wait = sound is null ? 5 : Math.Clamp((int)((_painted[0].Position - due) * 1000 / _edit!.Fps), 1, 5);
                        // One too many is shown quickly, right after the other; only when it is really behind are pictures left out.
                        else if (index == 1) index = 0;
                    }
                    if (index >= 0)
                    {
                        for (int i = 0; i < index; i++) { if (_play) Late++; _free.Push(_painted[i]); }
                        next = _painted[index];
                        _painted.RemoveRange(0, index + 1);
                    }
                }
                else if (_play) wait = 3;
            }
            if (next is null) { _wakeShower.WaitOne(wait); continue; }
            _wakePainter.Set(); // there is room for another one

            if (size != (next.Width, next.Height))
            {
                size = (next.Width, next.Height);
                _screen.ResizeBuffers(0, (uint)size.Width, (uint)size.Height, Format.Unknown, SwapChainFlags.None).CheckError();
            }
            using (var back = _screen.GetBuffer<ID3D11Texture2D>(0)) _graphics.Context.CopyResource(back, next.Picture);
            _screen.Present(1, PresentFlags.None).CheckError(); // waits only when Windows still has two pictures to show
            Trace?.Invoke(next.Position, Qpc.Now);
            bool playing;
            lock (_gate) { _free.Push(next); playing = _play; }
            if (!playing) Changed?.Invoke();
        }
    }

    // Painting

    private void Paint()
    {
        try
        {
            while (true)
            {
                Request? request;
                bool play;
                StopSound(); // first: until then the place that was asked for counts, not what is still being heard
                lock (_gate)
                {
                    if (_stop) return;
                    (request, _request, play) = (_request, null, _play);
                    if (request is not null && play) _position = request.Position; // goes on from there
                }
                if (play) PlayOn();
                else if (request is not null)
                {
                    var painted = PaintOne(request.Edit, request.Position, request.Whole, request.Handles);
                    lock (_gate) { Clear(); _painted.Add(painted); }
                    _wakeShower.Set();
                }
                else _wakePainter.WaitOne();
            }
        }
        finally
        {
            StopSound();
            Adopt();
            foreach (var readers in _readers) readers.Dispose();
            _painter?.Dispose();
        }
    }

    private void StopSound()
    {
        _sound?.Dispose();
        lock (_gate) _sound = null;
    }

    private void Clear() { foreach (var painted in _painted) _free.Push(painted); _painted.Clear(); }

    /// <summary>Returns when something else is asked for, or at the end.</summary>
    private void PlayOn()
    {
        Edit edit;
        long next;
        lock (_gate) { (edit, next) = (_edit!, _position); Clear(); }
        long first = next;
        _ = timeBeginPeriod(1); // otherwise a short sleep can take two refreshes of the screen
        try
        {
            // The first pictures are ready before the sound begins.
            for (int i = 0; i < 3 && next < edit.Length; i++) AddPainted(edit, next++);
            var sound = new SoundOut(edit.SampleOf(first), (from, stereo) => _mixer.Read(Volatile.Read(ref _edit)!, from, stereo), _silent);
            lock (_gate) _sound = sound;
            Changed?.Invoke();
            while (true)
            {
                int waiting;
                lock (_gate)
                {
                    if (_stop || !_play || _request is not null) return;
                    (edit, waiting) = (_edit!, _painted.Count);
                }
                long now = sound.Position * edit.Fps / AudioFormat.SampleRate;
                if (now >= edit.Length)
                {
                    lock (_gate) if (_play && _request is null) (_play, _position, _request) = (false, edit.Length - 1, new(edit, edit.Length - 1, _whole, _handles));
                    return;
                }
                Prepare(edit, now);
                if (next < now) { Late += now - next; next = now; } // too slow: leaves pictures out, but never falls behind the sound
                if (waiting >= Ahead || next >= edit.Length) { _wakePainter.WaitOne(10); continue; }
                AddPainted(edit, next++);
            }
        }
        finally { _ = timeEndPeriod(1); }
    }

    private void AddPainted(Edit edit, long position)
    {
        var painted = PaintOne(edit, position, whole: false, null);
        lock (_gate) if (_play && _request is null) _painted.Add(painted); else _free.Push(painted); // something else was asked for meanwhile
        _wakeShower.Set();
    }

    /// <summary>Opens the next piece early, on another thread.</summary>
    private void Prepare(Edit edit, long now)
    {
        var (piece, picture) = edit.At(now);
        int next = piece + 1;
        if (next >= edit.Pieces.Count || edit.GoesOn(next) || edit.Pieces[piece].To - picture > PrepareSeconds * edit.Fps) return;
        if (_prepared is { } p && p.Number == next && p.From == edit.StartOf(next) || _adopted == edit.StartOf(next)) return;
        Adopt();
        var wanted = edit.Pieces[next];
        var busy = _readers.LastOrDefault();
        var readers = _readers.FirstOrDefault(r => r != busy && r.Recording.File == edit.Recordings[wanted.Recording].File);
        if (readers is not null) _readers.Remove(readers);
        long time = Readers.TimeIn(edit, wanted.From);
        // A thread of its own: on a busy PC, ordinary tasks wait too long for their turn.
        var ready = new TaskCompletionSource<Readers>();
        new Thread(() =>
        {
            try
            {
                readers ??= new Readers(_graphics, edit.Recordings[wanted.Recording]);
                readers.Show(time, wanted.ShowCamera);
                ready.SetResult(readers);
            }
            catch (Exception e) { readers?.Dispose(); ready.SetException(e); }
        }) { IsBackground = true, Name = "Editor next piece", Priority = ThreadPriority.AboveNormal }.Start();
        _prepared = (next, edit.StartOf(next), ready.Task);
    }

    private long _adopted = -1;

    /// <summary>What was opened early becomes one of the usual ones.</summary>
    private void Adopt()
    {
        if (_prepared is not { } p) return;
        (_prepared, _adopted) = (null, p.From);
        try { _readers.Insert(0, p.Ready.Result); } catch (AggregateException) { } // the same will be reported when it is needed
    }

    /// <summary>The last one in the list is the one in use.</summary>
    private Readers ReadersFor(Edit edit, int number, long position, long time)
    {
        var recording = edit.Recordings[edit.Pieces[number].Recording];
        if (_prepared is { } p && (number != p.Number - 1 || position >= p.From)) Adopt();
        if (position < _adopted) _adopted = -1;
        var best = _readers.Where(r => r.Recording.File == recording.File).OrderByDescending(r => r.Video.IsNear(time)).ThenByDescending(r => r.Video.Time).FirstOrDefault();
        if (best is null)
        {
            best = new Readers(_graphics, recording);
            for (; _readers.Count > 5; _readers.RemoveAt(0))
            {
                _painter?.Forget(_readers[0].Video.Picture);
                if (_readers[0].Camera is { } camera) _painter?.Forget(camera.Picture);
                _readers[0].Dispose();
            }
        }
        else _readers.Remove(best);
        _readers.Add(best);
        return best;
    }

    private Painted PaintOne(Edit edit, long position, bool whole, Handles? handles)
    {
        int width, height;
        Painted? target = null;
        var useless = new List<Painted>();
        lock (_gate)
        {
            (width, height) = _size;
            while (target is null && _free.TryPop(out var free)) if ((free.Width, free.Height) == (width, height)) target = free; else useless.Add(free);
        }
        foreach (var old in useless) { _painter?.Forget(old.Picture); old.Picture.Dispose(); }
        if (_painter is null || (_painter.Width, _painter.Height) != (edit.Width, edit.Height)) { _painter?.Dispose(); _painter = new Painter(_graphics, edit.Width, edit.Height); }

        var (number, picture) = edit.At(position);
        var piece = edit.Pieces[number];
        long time = Readers.TimeIn(edit, picture);
        var readers = ReadersFor(edit, number, position, time);
        readers.Show(time, piece.ShowCamera);
        _painter.Paint(edit, piece, picture, readers.Video.Picture, piece.ShowCamera ? readers.Camera?.Picture : null, whole);

        target = (target ?? new Painted(0, _graphics.Device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0), BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
        }), width, height)) with { Position = position };
        _painter.ToScreen(target.Picture, width, height, handles);
        _graphics.Context.Flush();
        return target;
    }

    public void Dispose()
    {
        lock (_gate) (_stop, _play) = (true, false);
        _wakePainter.Set();
        _wakeShower.Set();
        _painting.Join();
        _showing.Join();
        foreach (var painted in _painted.Concat(_free)) painted.Picture.Dispose();
        _mixer.Dispose();
        _screen.Dispose();
        _graphics.Dispose();
        _wakePainter.Dispose();
        _wakeShower.Dispose();
    }

    [LibraryImport("user32.dll")] private static partial nint MonitorFromWindow(nint window, uint otherwise);
    [LibraryImport("winmm.dll")] private static partial uint timeBeginPeriod(uint milliseconds);
    [LibraryImport("winmm.dll")] private static partial uint timeEndPeriod(uint milliseconds);
}
