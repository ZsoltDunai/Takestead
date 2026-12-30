using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Takestead.Capture;
using Takestead.Core;
using Takestead.Core.Editing;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Takestead.Editing;

/// <summary>
/// What a timeline shows of a recording: small pictures and how loud it is. Both are read in the background and get
/// complete little by little; the window can already be used meanwhile.
/// </summary>
public sealed class Overview : IDisposable
{
    public const int LevelsPerSecond = 50;
    private const int PictureHeight = 54, MostPictures = 240;

    /// <summary>The loudest value of each fiftieth of a second, 0 to 255. Zero where it was not read yet.</summary>
    public sealed record Curve(string File, byte[] Levels);

    private readonly CancellationTokenSource _stop = new();
    private readonly Task _work;
    private readonly ConcurrentDictionary<long, ImageSource> _pictures = [];
    private long[] _times = [];

    public Recording Recording { get; }
    public IReadOnlyList<Curve> Curves { get; }
    /// <summary>On another thread, a few times a second at most.</summary>
    public event Action? Changed;

    public Overview(Recording recording)
    {
        Recording = recording;
        string?[] files = recording.HasSeparateSound ? [recording.SpeakerFile, recording.MicrophoneFile] : [recording.HasSound ? recording.File : null];
        Curves = [.. files.OfType<string>().Select(f => new Curve(f, new byte[(int)(recording.Seconds * LevelsPerSecond) + 1]))];
        _work = Task.WhenAll([Task.Run(ReadPictures), .. Curves.Select(c => Task.Run(() => ReadCurve(c)))]);
    }

    /// <summary>The small picture that is closest to a time, if there is one already.</summary>
    public ImageSource? PictureAt(double seconds)
    {
        if (_times.Length == 0) return null;
        long time = (long)(seconds * Qpc.TicksPerSecond);
        int i = Array.BinarySearch(_times, time);
        if (i < 0) i = Math.Clamp(~i, 0, _times.Length - 1);
        if (i > 0 && time - _times[i - 1] < _times[i] - time) i--;
        // While they are being read, a neighbour is better than nothing.
        for (int away = 0; away < _times.Length; away++)
        {
            if (i - away >= 0 && _pictures.TryGetValue(_times[i - away], out var before)) return before;
            if (i + away < _times.Length && _pictures.TryGetValue(_times[i + away], out var after)) return after;
        }
        return null;
    }

    private long _told;
    private void Tell(bool now = false)
    {
        long time = Environment.TickCount64;
        if (!now && time - _told < 250) return;
        _told = time;
        Changed?.Invoke();
    }

    private void ReadPictures()
    {
        try
        {
            var index = Mp4File.Open(Recording.File);
            var video = index.Video!;
            // Key pictures only: jumping to them is quick.
            var keys = video.Keys.Select(video.TimeOf).Where(t => t >= 0).Distinct().Order().ToArray();
            if (keys.Length == 0) keys = [0];
            int step = Math.Max(1, (keys.Length + MostPictures - 1) / MostPictures);
            _times = [.. keys.Where((_, i) => i % step == 0)];

            int width = Math.Clamp(PictureHeight * Recording.Width / Recording.Height, 20, 200);
            using var graphics = new GraphicsDevice(Screens.All()[0].Handle);
            using var reader = new VideoReader(graphics, Recording.File, index);
            using var painter = new Painter(graphics, Recording.Width, Recording.Height);
            var description = new Texture2DDescription
            {
                Width = (uint)width, Height = PictureHeight, MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0), BindFlags = BindFlags.RenderTarget,
            };
            using var small = graphics.Device.CreateTexture2D(description);
            using var copy = graphics.Device.CreateTexture2D(description with { Usage = ResourceUsage.Staging, BindFlags = BindFlags.None, CPUAccessFlags = CpuAccessFlags.Read });
            var edit = Edit.Of(Recording);
            foreach (int i in SpreadOut(_times.Length))
            {
                _stop.Token.ThrowIfCancellationRequested();
                reader.Show(_times[i] + 1000);
                painter.Paint(edit, edit.Pieces[0], 0, reader.Picture, null, whole: true);
                painter.ToScreen(small, width, PictureHeight);
                graphics.Context.CopyResource(copy, small);
                var map = graphics.Context.Map(copy, 0, MapMode.Read);
                var picture = BitmapSource.Create(width, PictureHeight, 96, 96, PixelFormats.Bgr32, null, map.DataPointer, (int)map.RowPitch * PictureHeight, (int)map.RowPitch);
                graphics.Context.Unmap(copy, 0);
                picture.Freeze();
                _pictures[_times[i]] = picture;
                Tell();
            }
            Tell(true);
        }
        catch (Exception) { } // the timeline then simply has no pictures; the window itself reports what is wrong with the file
    }

    /// <summary>First a few from everywhere, then the ones in between.</summary>
    internal static IEnumerable<int> SpreadOut(int count)
    {
        int first = 1;
        while (first < count) first *= 2;
        for (int step = first; step >= 1; step /= 2)
            for (int i = step == first ? 0 : step; i < count; i += step == first ? step : 2 * step) yield return i;
    }

    private void ReadCurve(Curve curve)
    {
        try
        {
            using var file = SoundFile.Open(curve.File);
            const int each = AudioFormat.SampleRate / LevelsPerSecond;
            var block = new float[each * 2 * 50];
            for (int at = 0; file is not null && at < curve.Levels.Length; at += 50)
            {
                _stop.Token.ThrowIfCancellationRequested();
                file.Read((long)at * each, block);
                for (int i = 0; i < 50 && at + i < curve.Levels.Length; i++)
                {
                    float most = 0;
                    foreach (float v in block.AsSpan(i * each * 2, each * 2)) most = Math.Max(most, Math.Abs(v));
                    curve.Levels[at + i] = (byte)Math.Min(255, most * 255);
                }
                Tell();
            }
            Tell(true);
        }
        catch (Exception) { }
    }

    /// <summary>For tests.</summary>
    internal Task Work => _work;

    public void Dispose()
    {
        Changed = null;
        _stop.Cancel();
        _work.Wait();
        _stop.Dispose();
    }
}
