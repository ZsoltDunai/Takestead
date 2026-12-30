using System.Runtime.InteropServices;
using SteadyRec.Capture;
using SteadyRec.Core;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Xunit;

namespace SteadyRec.Tests;

/// <summary>Draws known pictures on the real graphics chip and reads the pixels back. Needs a screen, but no camera.</summary>
[Trait("Category", "Hardware")]
public sealed class PictureTests : IDisposable
{
    private const int Width = 1920, Height = 1080, CameraWidth = 1280, CameraHeight = 720;
    private readonly GraphicsDevice _graphics = new(Screens.All()[0].Handle);

    [Fact]
    public unsafe void Camera_picture_lands_in_its_corner_unscrambled_with_the_screen_around_it()
    {
        using var target = _graphics.CreateNv12Texture(Width, Height);
        using var screen = RedScreen();
        using (var canvas = new CanvasRenderer(_graphics, Width, Height)) canvas.Draw(screen, new(0, 0, Width, Height), target);

        // Brightness rises from left to right, colour changes from top to bottom.
        var picture = new byte[CameraWidth * CameraHeight * 3 / 2];
        for (int y = 0; y < CameraHeight; y++)
            for (int x = 0; x < CameraWidth; x++) picture[y * CameraWidth + x] = Brightness(x);
        for (int y = 0; y < CameraHeight / 2; y++)
            for (int x = 0; x < CameraWidth; x += 2)
                (picture[(CameraHeight + y) * CameraWidth + x], picture[(CameraHeight + y) * CameraWidth + x + 1]) = y < CameraHeight / 4 ? ((byte)110, (byte)150) : ((byte)150, (byte)110);
        using var camera = _graphics.CreateNv12Texture(CameraWidth, CameraHeight);
        fixed (byte* data = picture) _graphics.UploadNv12(camera, (nint)data, CameraWidth);

        var corner = CanvasFit.Corner(CameraPlace.BottomRight, 0.2, CameraWidth, CameraHeight, Width, Height);
        using (var canvas = new CanvasRenderer(_graphics, Width, Height, corner, ColorSpaceType.YcbcrStudioG22LeftP709))
            canvas.Draw(camera, new(0, 0, CameraWidth, CameraHeight), target);

        var (luma, chroma) = Read(target);
        for (int y = 1; y < corner.Height - 1; y += 9)
            for (int x = 1; x < corner.Width - 1; x++) // every column: drivers can leave thin stripes
                Close(Brightness(x * CameraWidth / corner.Width), luma(corner.X + x, corner.Y + y), 3, $"camera brightness at {x},{y}");
        Close(110, chroma(corner.X + 100, corner.Y + 40).U, 3, "upper camera colour");
        Close(150, chroma(corner.X + 100, corner.Y + 40).V, 3, "upper camera colour");
        Close(150, chroma(corner.X + 100, corner.Y + 170).U, 3, "lower camera colour");
        Close(110, chroma(corner.X + 100, corner.Y + 170).V, 3, "lower camera colour");

        // Pure red in HD video colours is 63, 102, 240. It must be untouched right up to the camera picture.
        foreach (var (x, y) in new[] { (100, 100), (corner.X - 3, corner.Y + 100), (corner.X + corner.Width + 2, corner.Y + 100),
                                       (corner.X + 100, corner.Y - 3), (corner.X + 100, corner.Y + corner.Height + 2) })
        {
            Close(63, luma(x, y), 2, $"screen at {x},{y}");
            Close(102, chroma(x, y).U, 2, $"screen at {x},{y}");
            Close(240, chroma(x, y).V, 2, $"screen at {x},{y}");
        }
    }

    [Fact]
    public void A_screen_of_another_shape_gets_black_bars_and_is_not_stretched()
    {
        using var target = _graphics.CreateNv12Texture(Width, Height);
        using var screen = RedScreen();
        using var canvas = new CanvasRenderer(_graphics, Width, Height);
        canvas.Draw(screen, new(0, 0, Width, Height), target);   // starts as a full picture...
        canvas.Draw(screen, new(0, 0, 1280, 1024), target);      // ...then the source changes shape during the recording

        var (luma, _) = Read(target);
        var (x, _, w, _) = CanvasFit.Fit(1280, 1024, Width, Height);
        foreach (int y in new[] { 5, 540, 1074 })
        {
            Close(16, luma(x - 4, y), 2, "left bar");
            Close(63, luma(x + 4, y), 2, "picture, left edge");
            Close(63, luma(x + w - 5, y), 2, "picture, right edge");
            Close(16, luma(x + w + 3, y), 2, "right bar");
        }
    }

    [Theory]
    [InlineData(640, 270), InlineData(641, 270), InlineData(640, 271), InlineData(853, 361), InlineData(1118, 477), InlineData(1119, 478)]
    public unsafe void An_area_begins_at_exactly_the_chosen_pixel(int left, int top)
    {
        // Grey blocks of 3 x 3 pixels, each with its own brightness, so that no shift can hide.
        const int width = 800, height = 600;
        var random = new Random(1);
        var blocks = new byte[Width / 3 + 1, Height / 3 + 1];
        for (int y = 0; y <= Height / 3; y++) for (int x = 0; x <= Width / 3; x++) blocks[x, y] = (byte)random.Next(256);
        var pixels = new uint[Width * Height];
        for (int y = 0; y < Height; y++) for (int x = 0; x < Width; x++) pixels[y * Width + x] = 0xFF000000 | blocks[x / 3, y / 3] * 0x010101u;
        using var screen = Texture(pixels);
        using var target = _graphics.CreateNv12Texture(width, height);
        using var canvas = new CanvasRenderer(_graphics, width, height);
        canvas.Draw(screen, new(left, top, width, height), target);

        var (luma, _) = Read(target, height);
        var errors = new Dictionary<(int, int), double>();
        for (int dy = -2; dy <= 2; dy++)
            for (int dx = -2; dx <= 2; dx++)
            {
                double sum = 0, n = 0;
                for (int y = 4; y < height - 4; y += 5) for (int x = 4; x < width - 4; x += 5, n++) sum += Math.Abs(16 + blocks[(left + x + dx) / 3, (top + y + dy) / 3] * 219 / 255.0 - luma(x, y));
                errors[(dx, dy)] = sum / n;
            }
        var best = errors.MinBy(e => e.Value);
        Assert.True(best.Key == (0, 0) && best.Value < 1.5, $"best at {best.Key} with {best.Value:0.0}, at the right place {errors[(0, 0)]:0.0}");
    }

    private static byte Brightness(int x) => (byte)(20 + x * 200 / CameraWidth);

    private static void Close(int expected, int actual, int tolerance, string what) =>
        Assert.True(Math.Abs(expected - actual) <= tolerance, $"{what}: expected {expected}, got {actual}");

    private ID3D11Texture2D RedScreen()
    {
        var pixels = new uint[Width * Height];
        Array.Fill(pixels, 0xFFFF0000);
        return Texture(pixels);
    }

    private unsafe ID3D11Texture2D Texture(uint[] pixels)
    {
        var texture = _graphics.Device.CreateTexture2D(new Texture2DDescription
        {
            Width = Width, Height = Height, MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0), BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
        });
        fixed (uint* data = pixels) _graphics.Context.UpdateSubresource(texture, 0, null, (nint)data, Width * 4, 0);
        return texture;
    }

    private (Func<int, int, int> Luma, Func<int, int, (int U, int V)> Chroma) Read(ID3D11Texture2D texture, int height = Height)
    {
        var description = texture.Description;
        description.Usage = ResourceUsage.Staging;
        description.BindFlags = BindFlags.None;
        description.CPUAccessFlags = CpuAccessFlags.Read;
        using var copy = _graphics.Device.CreateTexture2D(description);
        _graphics.Context.CopyResource(copy, texture);
        var map = _graphics.Context.Map(copy, 0, MapMode.Read);
        int pitch = (int)map.RowPitch;
        var bytes = new byte[pitch * height * 3 / 2];
        Marshal.Copy(map.DataPointer, bytes, 0, bytes.Length);
        _graphics.Context.Unmap(copy, 0);
        return ((x, y) => bytes[y * pitch + x],
            (x, y) => (bytes[(height + y / 2) * pitch + (x & ~1)], bytes[(height + y / 2) * pitch + (x & ~1) + 1]));
    }

    public void Dispose() => _graphics.Dispose();
}
