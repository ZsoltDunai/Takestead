using SteadyRec.Capture;
using SteadyRec.Core.Editing;

namespace SteadyRec.Editing;

/// <summary>One recording opened for reading: its video and, if there is one, its camera.</summary>
internal sealed class Readers(GraphicsDevice graphics, Recording recording) : IDisposable
{
    public Recording Recording => recording;
    public VideoReader Video { get; } = new(graphics, recording.File);
    public VideoReader? Camera { get; private set; }

    public void Show(long time, bool withCamera)
    {
        Video.Show(time);
        if (!withCamera || recording.CameraFile is not { } file) return;
        Camera ??= new VideoReader(graphics, file);
        Camera.Show(time);
    }

    /// <summary>When a picture is in its recording. A quarter of a picture later: files store times a little rounded.</summary>
    public static long TimeIn(Edit edit, long picture) => edit.TimeOf(picture) + 2_500_000 / edit.Fps;

    public void Dispose() { Video.Dispose(); Camera?.Dispose(); }
}
