using SteadyRec.Core;
using Vortice;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace SteadyRec.Capture;

/// <summary>
/// Draws a source of any size onto the fixed-size video canvas: scaled in proportion, centred, black bars where
/// needed, and converted to the NV12 colour layout video encoders want. Runs on the graphics chip.
/// With an area, only that part of the canvas is painted, which puts a camera picture on top of the screen.
/// </summary>
public sealed class CanvasRenderer : IDisposable
{
    private readonly GraphicsDevice _graphics;
    private readonly ID3D11VideoDevice _device;
    private readonly ID3D11VideoContext1 _context;
    private readonly Dictionary<nint, ID3D11VideoProcessorOutputView> _outputs = [];
    private readonly int _width, _height;
    private readonly (int X, int Y, int Width, int Height) _area;
    private readonly ColorSpaceType _colour;
    private ID3D11VideoProcessorEnumerator? _enumerator;
    private ID3D11VideoProcessor? _processor;
    private PixelArea _source;
    private ID3D11Texture2D? _exact;

    public CanvasRenderer(GraphicsDevice graphics, int width, int height,
        (int X, int Y, int Width, int Height)? area = null, ColorSpaceType sourceColour = ColorSpaceType.RgbFullG22NoneP709)
    {
        _graphics = graphics;
        _device = graphics.Device.QueryInterface<ID3D11VideoDevice>();
        _context = graphics.Context.QueryInterface<ID3D11VideoContext1>();
        _width = width;
        _height = height;
        _area = area ?? (0, 0, width, height);
        _colour = sourceColour;
    }

    /// <param name="part">The part of the source to draw.</param>
    public void Draw(ID3D11Texture2D source, PixelArea part, ID3D11Texture2D target)
    {
        // Graphics drivers round an odd beginning to the next even pixel, which would shift the picture by one.
        if ((part.X | part.Y) % 2 != 0) (source, part) = (Exact(source, part), part with { X = 0, Y = 0 });
        if (_processor is null || part != _source) Configure(part);

        if (!_outputs.TryGetValue(target.NativePointer, out var output))
        {
            output = _device.CreateVideoProcessorOutputView(target, _enumerator!, new VideoProcessorOutputViewDescription
            {
                ViewDimension = VideoProcessorOutputViewDimension.Texture2D,
            });
            _outputs[target.NativePointer] = output;
        }

        using var input = _device.CreateVideoProcessorInputView(source, _enumerator!, new VideoProcessorInputViewDescription
        {
            ViewDimension = VideoProcessorInputViewDimension.Texture2D,
        });
        _context.VideoProcessorBlt(_processor!, output, 0, [new VideoProcessorStream { Enable = true, InputSurface = input }]).CheckError();
    }

    private ID3D11Texture2D Exact(ID3D11Texture2D source, PixelArea part)
    {
        var format = source.Description.Format;
        if (_exact?.Description is not { } d || d.Width != part.Width || d.Height != part.Height || d.Format != format)
        {
            _exact?.Dispose();
            _exact = _graphics.Device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)part.Width, Height = (uint)part.Height, MipLevels = 1, ArraySize = 1, Format = format,
                SampleDescription = new SampleDescription(1, 0), BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
            });
        }
        _graphics.Context.CopySubresourceRegion(_exact, 0, 0, 0, 0, source, 0, new Box(part.X, part.Y, 0, part.Right, part.Bottom, 1));
        return _exact;
    }

    private void Configure(PixelArea part)
    {
        Release();
        _source = part;
        part = CanvasFit.WithoutLeftoverPixels(part, _area.Width, _area.Height);

        _enumerator = _device.CreateVideoProcessorEnumerator(new VideoProcessorContentDescription
        {
            InputFrameFormat = VideoFrameFormat.Progressive,
            InputFrameRate = new Rational(60, 1),
            InputWidth = (uint)part.Width,
            InputHeight = (uint)part.Height,
            OutputFrameRate = new Rational(60, 1),
            OutputWidth = (uint)_width,
            OutputHeight = (uint)_height,
            Usage = VideoUsage.PlaybackNormal,
        });
        _processor = _device.CreateVideoProcessor(_enumerator, 0);

        _context.VideoProcessorSetStreamAutoProcessingMode(_processor, 0, false);
        _context.VideoProcessorSetStreamFrameFormat(_processor, 0, VideoFrameFormat.Progressive);
        _context.VideoProcessorSetStreamColorSpace1(_processor, 0, _colour);
        _context.VideoProcessorSetOutputColorSpace1(_processor, ColorSpaceType.YcbcrStudioG22LeftP709);
        _context.VideoProcessorSetStreamSourceRect(_processor, 0, true, new RawRect(part.X, part.Y, part.Right, part.Bottom));
        _context.VideoProcessorSetOutputTargetRect(_processor, true, new RawRect(_area.X, _area.Y, _area.X + _area.Width, _area.Y + _area.Height));
        var (x, y, w, h) = CanvasFit.Fit(part.Width, part.Height, _area.Width, _area.Height);
        (x, y) = (x + _area.X, y + _area.Y);
        _context.VideoProcessorSetStreamDestRect(_processor, 0, true, new RawRect(x, y, x + w, y + h));
    }

    private void Release()
    {
        foreach (var view in _outputs.Values) view.Dispose();
        _outputs.Clear();
        _processor?.Dispose();
        _enumerator?.Dispose();
    }

    public void Dispose()
    {
        Release();
        _exact?.Dispose();
        _context.Dispose();
        _device.Dispose();
    }
}

public static class CanvasFit
{
    private const int LongestSide = 4096; // what hardware H.264 encoders accept

    /// <summary>
    /// The video size for a source: the same size where possible, so that nothing is scaled and text stays sharp.
    /// Up to 3 pixels are left out at the right and 1 at the bottom, because video needs whole blocks.
    /// </summary>
    public static (int Width, int Height) CanvasFor(int width, int height)
    {
        double scale = Math.Min(1, LongestSide / (double)Math.Max(width, height));
        return (Math.Max(128, (int)(width * scale) / 4 * 4), Math.Max(128, (int)(height * scale) / 2 * 2));
    }

    /// <summary>Leaves out the few pixels that <see cref="CanvasFor"/> dropped, instead of blurring everything to fit them in.</summary>
    public static PixelArea WithoutLeftoverPixels(PixelArea source, int canvasWidth, int canvasHeight) =>
        source.Width - canvasWidth is >= 0 and < 4 && source.Height - canvasHeight is >= 0 and < 2
            ? source with { Width = canvasWidth, Height = canvasHeight } : source;

    /// <summary>Largest centred rectangle with the source's proportions. Even numbers, as video colour needs.</summary>
    public static (int X, int Y, int Width, int Height) Fit(int sourceWidth, int sourceHeight, int canvasWidth, int canvasHeight)
    {
        double scale = Math.Min((double)canvasWidth / sourceWidth, (double)canvasHeight / sourceHeight);
        int width = Math.Clamp((int)Math.Round(sourceWidth * scale / 2) * 2, 2, canvasWidth);
        int height = Math.Clamp((int)Math.Round(sourceHeight * scale / 2) * 2, 2, canvasHeight);
        return ((canvasWidth - width) / 4 * 2, (canvasHeight - height) / 4 * 2, width, height);
    }

    // Graphics drivers paint part of a picture in blocks. On an Intel HD 530, an area that starts between two blocks
    // begins 2 pixels early and lets a thin stripe of the background through. Video encoders use blocks of 16.
    private const int Block = 16;

    /// <summary>Where a camera picture goes: a share of the canvas width, a small margin from the chosen corner.</summary>
    public static (int X, int Y, int Width, int Height) Corner(
        CameraPlace place, double share, int sourceWidth, int sourceHeight, int canvasWidth, int canvasHeight)
    {
        int margin = Math.Max(Block, canvasWidth / 50 / Block * Block);
        double shape = (double)sourceHeight / sourceWidth;
        double widest = Math.Min(Math.Min(canvasWidth * share, canvasWidth - 2 * margin), (canvasHeight - 2 * margin) / shape);
        int width = Math.Max(Block, (int)widest / Block * Block);
        int height = Math.Max(2, (int)(width * shape / 2) * 2);
        bool right = place is CameraPlace.BottomRight or CameraPlace.TopRight;
        bool bottom = place is CameraPlace.BottomRight or CameraPlace.BottomLeft;
        return (right ? (canvasWidth - margin - width) / Block * Block : margin,
            bottom ? (canvasHeight - margin - height) & ~1 : margin, width, height);
    }
}
