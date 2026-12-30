using Takestead.Core;
using Vortice.DXGI;

namespace Takestead.Capture;

/// <summary>Small live pictures from a camera, to see what it will record. The camera is on as long as this object exists.</summary>
public sealed class CameraPreview : IDisposable
{
    private readonly GraphicsDevice _graphics = new(0);
    private readonly CameraSource _camera;
    private Picture? _latest;

    public string Id { get; }
    public Exception? Failure => _camera.Failure;

    public CameraPreview(CameraInfo info, int width)
    {
        Id = info.Id;
        try
        {
            _camera = new CameraSource(_graphics, info, (camera, picture) =>
            {
                int height = Math.Max(1, width * camera.Height / camera.Width);
                bool hd = camera.Colour is ColorSpaceType.YcbcrFullG22LeftP709 or ColorSpaceType.YcbcrStudioG22LeftP709;
                bool full = camera.Colour is ColorSpaceType.YcbcrFullG22LeftP709 or ColorSpaceType.YcbcrFullG22LeftP601;
                Volatile.Write(ref _latest, new Picture(Nv12.ToBgr(picture, camera.Width, camera.Height, width, height, hd, full), width, height));
            });
        }
        catch { _graphics.Dispose(); throw; }
    }

    /// <summary>The newest picture, once. Null when there is no new one.</summary>
    public Picture? Take() => Interlocked.Exchange(ref _latest, null);

    public void Dispose() { _camera.Dispose(); _graphics.Dispose(); }
}
