using SteadyRec.Core;

namespace SteadyRec.Capture;

/// <summary>What to record.</summary>
public abstract record CaptureTarget;
public sealed record ScreenTarget(ScreenInfo Screen) : CaptureTarget;
/// <param name="Area">Relative to the top left corner of the screen.</param>
public sealed record AreaTarget(ScreenInfo Screen, PixelArea Area) : CaptureTarget;
public sealed record WindowTarget(WindowInfo Window) : CaptureTarget;
