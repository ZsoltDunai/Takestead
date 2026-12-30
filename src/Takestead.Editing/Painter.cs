using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Takestead.Capture;
using Takestead.Core;
using Takestead.Core.Editing;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Takestead.Editing;

/// <summary>What the mouse can pull at, drawn over the picture in the window but never saved: a frame, with everything around it darker when asked.</summary>
public sealed record Handles(Share Frame, bool Corners, bool DarkAround);

/// <summary>A decoded picture and how its colours are stored.</summary>
/// <param name="IsOldColour">Not the layout that recordings use (BT.709), but the older one (BT.601).</param>
public sealed record Decoded(ID3D11Texture2D Texture, int Width, int Height, bool IsOldColour = false, bool IsFullRange = false);

/// <summary>
/// Puts one picture of the result together: the recording, enlarged where there is a zoom, boxes, the camera and captions.
/// Playing and saving both use this, so what is seen while editing is what is saved. Everything stays in the colour layout
/// of the video; where nothing is drawn, not a single bit changes.
/// </summary>
public sealed unsafe partial class Painter : IDisposable
{
    private readonly GraphicsDevice _graphics;
    private readonly ID3D11DeviceContext _context;
    private readonly ID3D11VertexShader _corners;
    private readonly ID3D11PixelShader _light, _colour, _solidLight, _solidColour, _wordsLight, _wordsColour, _screen, _plain;
    private readonly ID3D11Buffer _numbers;
    private readonly ID3D11BlendState _over;
    private readonly ID3D11RenderTargetView _lightTarget, _colourTarget;
    private readonly ID3D11ShaderResourceView _lightSource, _colourSource;
    private readonly Dictionary<nint, (ID3D11ShaderResourceView Light, ID3D11ShaderResourceView Colour, ID3D11RenderTargetView? Screen)> _views = [];
    private readonly Dictionary<Caption, Words> _words = [];

    public int Width { get; }
    public int Height { get; }
    /// <summary>The finished picture.</summary>
    public ID3D11Texture2D Canvas { get; }

    public Painter(GraphicsDevice graphics, int width, int height)
    {
        (_graphics, _context, Width, Height) = (graphics, graphics.Context, width, height);
        _corners = Compile("Corners", "vs_5_0", (code, size) => graphics.Device.CreateVertexShader((void*)code, size, null));
        ID3D11PixelShader Pixels(string name) => Compile(name, "ps_5_0", (code, size) => graphics.Device.CreatePixelShader((void*)code, size, null));
        (_light, _colour, _solidLight, _solidColour, _wordsLight, _wordsColour, _screen, _plain) =
            (Pixels("LightOf"), Pixels("ColourOf"), Pixels("SolidLight"), Pixels("SolidColour"), Pixels("WordsLight"), Pixels("WordsColour"), Pixels("OnScreen"), Pixels("Plain"));
        _numbers = graphics.Device.CreateBuffer((uint)sizeof(Numbers), BindFlags.ConstantBuffer);
        _over = graphics.Device.CreateBlendState(new BlendDescription(Blend.One, Blend.InverseSourceAlpha));
        Canvas = graphics.CreateNv12Texture(width, height);
        _lightTarget = graphics.Device.CreateRenderTargetView(Canvas, new RenderTargetViewDescription(RenderTargetViewDimension.Texture2D, Format.R8_UNorm));
        _colourTarget = graphics.Device.CreateRenderTargetView(Canvas, new RenderTargetViewDescription(RenderTargetViewDimension.Texture2D, Format.R8G8_UNorm));
        (_lightSource, _colourSource, _) = ViewsOf(Canvas);
        lock (FirstUse) UseAllOnce();
    }

    private static readonly Lock FirstUse = new();

    /// <summary>
    /// A graphics driver finishes a program only when it is used for the first time. Intel's crashed, and the whole editor
    /// with it, when two devices did that at the same moment: the player and the small pictures of the timeline.
    /// So every painter uses all of its programs once, alone, before it is used. "open-test" checks it.
    /// </summary>
    private void UseAllOnce()
    {
        using var video = _graphics.CreateNv12Texture(16, 16);
        using var window = _graphics.Device.CreateTexture2D(new Texture2DDescription
        {
            Width = 16, Height = 16, MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0), BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
        });
        using var letters = _graphics.Device.CreateShaderResourceView(window);
        var picture = new Decoded(video, 16, 16, IsOldColour: true);
        Draw(picture, Share.All, 0, 0, Width, Height);
        Solid(0, 0, Width, Height);
        Letters(letters, new Words(null, 0, 0, 16, 16));
        ToScreen(window, 16, 16, new Handles(new Share(0.25, 0.25, 0.5, 0.5), Corners: true, DarkAround: true));
        Forget(picture);
        Forget(window);

        using var done = _graphics.Device.CreateQuery(new QueryDescription(QueryType.Event));
        _context.End(done);
        _context.Flush();
        while (true)
        {
            var result = _context.GetData(done, 0, 0, AsyncGetDataFlags.None);
            result.CheckError();
            if (result.Code == 0) return;
            Thread.Sleep(1);
        }
    }

    /// <param name="whole">Without the zoom, for choosing a part of the picture.</param>
    public void Paint(Edit edit, Piece piece, long picture, Decoded recording, Decoded? camera, bool whole = false)
    {
        var view = whole ? Share.All : edit.ViewAt(piece.Recording, picture);
        var (x, y, w, h) = CanvasFit.Fit(recording.Width, recording.Height, Width, Height);
        bool exact = (recording.Width, recording.Height) == (Width, Height) && !recording.IsOldColour && !recording.IsFullRange;
        if (exact && view == Share.All) _context.CopyResource(Canvas, recording.Texture);
        else
        {
            if ((w, h) != (Width, Height)) Solid(0, 0, Width, Height);
            Draw(recording, view, x, y, w, h);
        }

        foreach (var cover in edit.MarksAt<Cover>(piece.Recording, picture))
        {
            // Outwards to whole pairs of pixels, and a little more, so that nothing shines through at the edges.
            var area = cover.Area.SeenThrough(view);
            int left = Even(Math.Floor(x + area.X * w) - 2), top = Even(Math.Floor(y + area.Y * h) - 2), right = Even(Math.Ceiling(x + area.Right * w) + 3), bottom = Even(Math.Ceiling(y + area.Bottom * h) + 3);
            (left, top, right, bottom) = (Math.Max(left, x), Math.Max(top, y), Math.Min(right, x + w), Math.Min(bottom, y + h));
            if (right > left && bottom > top) Solid(left, top, right - left, bottom - top);
        }

        if (camera is not null && piece.ShowCamera)
        {
            var corner = CanvasFit.Corner(piece.CameraPlace, piece.CameraPercent / 100.0, camera.Width, camera.Height, Width, Height);
            Draw(camera, Share.All, corner.X, corner.Y, corner.Width, corner.Height);
        }

        foreach (var caption in edit.MarksAt<Caption>(piece.Recording, picture))
            if (WordsOf(caption) is { Picture: { } letters } words) Letters(letters, words);
        _context.ClearState();
    }

    /// <summary>The finished picture in the colours and the size of a window.</summary>
    public void ToScreen(ID3D11Texture2D target, int width, int height, Handles? handles = null)
    {
        if (!_views.TryGetValue(target.NativePointer, out var views)) _views[target.NativePointer] = views = (null!, null!, _graphics.Device.CreateRenderTargetView(target));
        Begin(views.Screen!, width, height, _screen, _lightSource, _colourSource);
        Send(new Numbers { Place = new(-1, 1, 1, -1), Part = new(0, 0, Width, Height), Size = new(Width, Height, Width / (float)width, Height / (float)height) });
        _context.Draw(4, 0);
        if (handles is not null) DrawHandles(views.Screen!, width, height, handles);
        _context.ClearState();
    }

    private void DrawHandles(ID3D11RenderTargetView target, int width, int height, Handles handles)
    {
        Begin(target, width, height, _plain, null, null);
        _context.OMSetBlendState(_over);
        int left = (int)Math.Round(handles.Frame.X * width), top = (int)Math.Round(handles.Frame.Y * height), right = (int)Math.Round(handles.Frame.Right * width), bottom = (int)Math.Round(handles.Frame.Bottom * height);
        void Box(int l, int t, int r, int b, Vector4 colour)
        {
            (l, t, r, b) = (Math.Clamp(l, 0, width), Math.Clamp(t, 0, height), Math.Clamp(r, 0, width), Math.Clamp(b, 0, height));
            if (r <= l || b <= t) return;
            Send(new Numbers { Place = new(l * 2f / width - 1, 1 - t * 2f / height, r * 2f / width - 1, 1 - b * 2f / height), Extra = colour });
            _context.Draw(4, 0);
        }
        Vector4 dark = new(0, 0, 0, 0.55f), line = new(0x76 / 255f, 0xB9 / 255f, 0xED / 255f, 1), edge = new(0, 0, 0, 1);
        if (handles.DarkAround) { Box(0, 0, width, top, dark); Box(0, bottom, width, height, dark); Box(0, top, left, bottom, dark); Box(right, top, width, bottom, dark); }
        const int thick = 2;
        Box(left, top, right, top + thick, line); Box(left, bottom - thick, right, bottom, line); Box(left, top, left + thick, bottom, line); Box(right - thick, top, right, bottom, line);
        if (!handles.Corners) return;
        foreach (int x in new[] { left, right })
            foreach (int y in new[] { top, bottom }) { Box(x - 6, y - 6, x + 6, y + 6, edge); Box(x - 5, y - 5, x + 5, y + 5, line); }
    }

    /// <summary>Forgets a target of <see cref="ToScreen"/>.</summary>
    public void Forget(ID3D11Texture2D target) { if (_views.Remove(target.NativePointer, out var views)) views.Screen?.Dispose(); }

    private static int Even(double value) => (int)Math.Floor(value / 2) * 2;

    private Vector4 Place(int x, int y, int w, int h) => new(x * 2f / Width - 1, 1 - y * 2f / Height, (x + w) * 2f / Width - 1, 1 - (y + h) * 2f / Height);

    private void Draw(Decoded source, Share part, int x, int y, int w, int h)
    {
        var (light, colour, _) = ViewsOf(source.Texture);
        float left = (float)(part.X * source.Width), top = (float)(part.Y * source.Height), right = (float)(part.Right * source.Width), bottom = (float)(part.Bottom * source.Height);
        var (row0, row1, row2) = Conversion(source.IsOldColour, source.IsFullRange);
        var numbers = new Numbers
        {
            Place = Place(x, y, w, h), Part = new(left, top, right, bottom), Size = new(source.Width, source.Height, (right - left) / w, (bottom - top) / h),
            Row0 = row0, Row1 = row1, Row2 = row2, Extra = new(source.IsOldColour || source.IsFullRange ? 1 : 0, 0, 0, 0),
        };
        Begin(_lightTarget, Width, Height, _light, light, colour);
        Send(numbers);
        _context.Draw(4, 0);
        Begin(_colourTarget, Width / 2, Height / 2, _colour, light, colour);
        Send(numbers);
        _context.Draw(4, 0);
    }

    private void Solid(int x, int y, int w, int h)
    {
        var numbers = new Numbers { Place = Place(x, y, w, h), Extra = new(16 / 255f, 128 / 255f, 128 / 255f, 0) };
        Begin(_lightTarget, Width, Height, _solidLight, null, null);
        Send(numbers);
        _context.Draw(4, 0);
        Begin(_colourTarget, Width / 2, Height / 2, _solidColour, null, null);
        Send(numbers);
        _context.Draw(4, 0);
    }

    private void Letters(ID3D11ShaderResourceView letters, Words words)
    {
        var numbers = new Numbers { Place = Place(words.X, words.Y, words.Width, words.Height), Part = new(0, 0, words.Width, words.Height), Size = new(words.Width, words.Height, 1, 1) };
        Begin(_lightTarget, Width, Height, _wordsLight, letters, null);
        _context.OMSetBlendState(_over);
        Send(numbers);
        _context.Draw(4, 0);
        Begin(_colourTarget, Width / 2, Height / 2, _wordsColour, letters, null);
        _context.OMSetBlendState(_over);
        Send(numbers);
        _context.Draw(4, 0);
    }

    private void Begin(ID3D11RenderTargetView target, int width, int height, ID3D11PixelShader shader, ID3D11ShaderResourceView? first, ID3D11ShaderResourceView? second)
    {
        _context.ClearState();
        _context.OMSetRenderTargets(target);
        _context.RSSetViewport(0, 0, width, height);
        _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
        _context.VSSetShader(_corners);
        _context.PSSetShader(shader);
        _context.VSSetConstantBuffer(0, _numbers);
        _context.PSSetConstantBuffer(0, _numbers);
        if (first is not null) _context.PSSetShaderResource(0, first);
        if (second is not null) _context.PSSetShaderResource(1, second);
    }

    private void Send(in Numbers numbers) => _context.UpdateSubresource(numbers, _numbers);

    private (ID3D11ShaderResourceView Light, ID3D11ShaderResourceView Colour, ID3D11RenderTargetView? Screen) ViewsOf(ID3D11Texture2D nv12)
    {
        if (_views.TryGetValue(nv12.NativePointer, out var views)) return views;
        return _views[nv12.NativePointer] = (
            _graphics.Device.CreateShaderResourceView(nv12, new ShaderResourceViewDescription(ShaderResourceViewDimension.Texture2D, Format.R8_UNorm, 0, 1)),
            _graphics.Device.CreateShaderResourceView(nv12, new ShaderResourceViewDescription(ShaderResourceViewDimension.Texture2D, Format.R8G8_UNorm, 0, 1)), null);
    }

    /// <summary>From another colour layout to the one of the result, as three rows for brightness, blue and red.</summary>
    private static (Vector4, Vector4, Vector4) Conversion(bool old, bool full)
    {
        // To plain numbers first: brightness 0 to 1, colours -0.5 to 0.5.
        double lightScale = full ? 1 : 255 / 219.0, lightZero = full ? 0 : -16 / 219.0, colourScale = full ? 1 : 255 / 224.0, colourZero = -128 / 255.0 * colourScale;
        // The older layout (BT.601) as a mixture of the newer (BT.709).
        double[,] m = old ? new[,] { { 1, -0.118188, -0.212685 }, { 0, 1.01864, 0.114618 }, { 0, 0.075049, 1.02533 } } : new double[,] { { 1, 0, 0 }, { 0, 1, 0 }, { 0, 0, 1 } };
        Vector4 Row(int i, double scale, double zero) => new((float)(m[i, 0] * lightScale * scale), (float)(m[i, 1] * colourScale * scale), (float)(m[i, 2] * colourScale * scale),
            (float)((m[i, 0] * lightZero + (m[i, 1] + m[i, 2]) * colourZero) * scale + zero));
        return (Row(0, 219 / 255.0, 16 / 255.0), Row(1, 224 / 255.0, 128 / 255.0), Row(2, 224 / 255.0, 128 / 255.0));
    }

    // Captions are drawn once and kept until too many are there.

    private sealed record Words(ID3D11ShaderResourceView? Picture, int X, int Y, int Width, int Height);

    private Words WordsOf(Caption caption)
    {
        var key = caption with { Recording = 0, From = 0, To = 1 };
        if (_words.TryGetValue(key, out var known)) return known;
        if (_words.Count > 60) ForgetWords();
        var drawn = CaptionPicture.Draw(caption, Width, Height);
        if (drawn is null) return _words[key] = new(null, 0, 0, 0, 0);
        fixed (byte* pixels = drawn.Pixels)
        {
            using var texture = _graphics.Device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)drawn.Width, Height = (uint)drawn.Height, MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0), BindFlags = BindFlags.ShaderResource,
            });
            _context.UpdateSubresource(texture, 0, null, (nint)pixels, (uint)drawn.Width * 4, 0);
            return _words[key] = new(_graphics.Device.CreateShaderResourceView(texture), drawn.X, drawn.Y, drawn.Width, drawn.Height);
        }
    }

    private void ForgetWords()
    {
        foreach (var words in _words.Values) words.Picture?.Dispose();
        _words.Clear();
    }

    public void Dispose()
    {
        ForgetWords();
        foreach (var (light, colour, screen) in _views.Values) { light?.Dispose(); colour?.Dispose(); screen?.Dispose(); }
        foreach (IDisposable item in new IDisposable[] { _lightTarget, _colourTarget, Canvas, _over, _numbers, _corners, _light, _colour, _solidLight, _solidColour, _wordsLight, _wordsColour, _screen, _plain }) item.Dispose();
    }

    /// <summary>A recording that is no longer used.</summary>
    public void Forget(Decoded picture) { if (_views.Remove(picture.Texture.NativePointer, out var views)) { views.Light.Dispose(); views.Colour.Dispose(); } }

    // The small programs that run on the graphics chip

    [StructLayout(LayoutKind.Sequential)]
    private struct Numbers { public Vector4 Place, Part, Size, Row0, Row1, Row2, Extra; }

    private static readonly Dictionary<string, byte[]> Compiled = [];

    private static T Compile<T>(string name, string kind, Func<nint, SharpGen.Runtime.PointerUSize, T> create)
    {
        byte[]? code;
        lock (Compiled)
            if (!Compiled.TryGetValue(name, out code))
            {
                byte[] source = Encoding.ASCII.GetBytes(Programs), entry = Encoding.ASCII.GetBytes(name + '\0'), target = Encoding.ASCII.GetBytes(kind + '\0');
                nint blob, errors;
                int result;
                fixed (byte* s = source, e = entry, t = target) result = D3DCompile(s, source.Length, 0, 0, 0, e, t, 1 << 15, 0, &blob, &errors); // highest optimization
                if (result < 0) throw new InvalidOperationException($"The graphics program {name} is wrong: {(errors == 0 ? "" : Encoding.ASCII.GetString(Take(errors)))}");
                if (errors != 0) Marshal.Release(errors);
                Compiled[name] = code = Take(blob);
            }
        fixed (byte* c = code) return create((nint)c, (uint)code.Length);
    }

    /// <summary>The content of what the compiler returns (ID3DBlob), which is then released.</summary>
    private static byte[] Take(nint blob)
    {
        var table = *(nint**)blob;
        nint data = ((delegate* unmanaged[Stdcall]<nint, nint>)table[3])(blob), size = ((delegate* unmanaged[Stdcall]<nint, nint>)table[4])(blob);
        var bytes = new ReadOnlySpan<byte>((void*)data, (int)size).ToArray();
        Marshal.Release(blob);
        return bytes;
    }

    [LibraryImport("d3dcompiler_47.dll")]
    private static partial int D3DCompile(byte* source, nint length, nint name, nint defines, nint include, byte* entry, byte* target, uint flags, uint moreFlags, nint* code, nint* errors);

    // Video keeps one colour value for each block of 2 x 2 pixels; it belongs to the middle of the block's left side.
    private const string Programs = """
        cbuffer Numbers : register(b0) { float4 Place, Part, Size, Row0, Row1, Row2, Extra; };
        Texture2D<float> Light : register(t0);
        Texture2D<float2> Colour : register(t1);
        Texture2D<float4> Letters : register(t0);

        struct Pixel { float4 At : SV_Position; float2 From : TEXCOORD0; };

        Pixel Corners(uint i : SV_VertexID)
        {
            float2 corner = float2(i & 1, i >> 1);
            Pixel p;
            p.At = float4(lerp(Place.xy, Place.zw, corner), 0, 1);
            p.From = lerp(Part.xy, Part.zw, corner);
            return p;
        }

        // Sharp enlarging (Catmull-Rom).
        float4 Weights(float t)
        {
            float t2 = t * t, t3 = t2 * t;
            return float4(-0.5 * t3 + t2 - 0.5 * t, 1.5 * t3 - 2.5 * t2 + 1, -1.5 * t3 + 2 * t2 + 0.5 * t, 0.5 * t3 - 0.5 * t2);
        }

        #define READ(NAME, TYPE, FROM) \
        TYPE NAME(float2 p, float2 size, float2 scale) \
        { \
            int2 last = int2(size) - 1; \
            TYPE sum = 0; \
            if (max(scale.x, scale.y) <= 1.0001) \
            { \
                float2 q = p - 0.5, whole = floor(q); \
                float4 x = Weights(q.x - whole.x), y = Weights(q.y - whole.y); \
                [unroll] for (int j = 0; j < 4; j++) \
                    [unroll] for (int i = 0; i < 4; i++) \
                        sum += FROM.Load(int3(clamp(int2(whole) + int2(i - 1, j - 1), 0, last), 0)) * x[i] * y[j]; \
                return sum; \
            } \
            float2 half_ = max(scale, 1) / 2, a = p - half_, b = p + half_; \
            float all = 0; \
            for (int v = (int)floor(a.y); v < b.y; v++) \
                for (int u = (int)floor(a.x); u < b.x; u++) \
                { \
                    float2 part = min(float2(u, v) + 1, b) - max(float2(u, v), a); \
                    float weight = part.x * part.y; \
                    sum += FROM.Load(int3(clamp(int2(u, v), 0, last), 0)) * weight; \
                    all += weight; \
                } \
            return sum / all; \
        }
        READ(ReadLight, float, Light)
        READ(ReadColour, float2, Colour)

        float2 InColour(float2 p) { return float2(p.x / 2 + 0.25, p.y / 2); }

        float4 LightOf(Pixel p) : SV_Target
        {
            float light = ReadLight(p.From, Size.xy, Size.zw);
            if (Extra.x != 0) light = dot(Row0, float4(light, ReadColour(InColour(p.From), Size.xy / 2, Size.zw / 2), 1));
            return light;
        }

        float4 ColourOf(Pixel p) : SV_Target
        {
            float2 from = p.From - float2(Size.z / 2, 0);
            float2 colour = ReadColour(InColour(from), Size.xy / 2, Size.zw);
            if (Extra.x != 0)
            {
                float4 all = float4(ReadLight(from, Size.xy, Size.zw), colour, 1);
                colour = float2(dot(Row1, all), dot(Row2, all));
            }
            return float4(colour, 0, 1);
        }

        float4 SolidLight(Pixel p) : SV_Target { return Extra.x; }
        float4 SolidColour(Pixel p) : SV_Target { return float4(Extra.yz, 0, 1); }

        // Letters are already multiplied by how opaque they are.
        float4 WordsLight(Pixel p) : SV_Target
        {
            float4 c = Letters.Load(int3(p.From, 0));
            return float4((16 * c.a + 219 * dot(c.rgb, float3(0.2126, 0.7152, 0.0722))) / 255, 0, 0, c.a);
        }

        float4 WordsColour(Pixel p) : SV_Target
        {
            int2 at = int2(p.From - 0.5);
            float4 c = (Letters.Load(int3(at, 0)) + Letters.Load(int3(at + int2(1, 0), 0)) + Letters.Load(int3(at + int2(0, 1), 0)) + Letters.Load(int3(at + int2(1, 1), 0))) / 4;
            float light = dot(c.rgb, float3(0.2126, 0.7152, 0.0722));
            return float4((128 * c.a + 224 * (c.b - light) / 1.8556) / 255, (128 * c.a + 224 * (c.r - light) / 1.5748) / 255, 0, c.a);
        }

        float4 Plain(Pixel p) : SV_Target { return float4(Extra.rgb * Extra.a, Extra.a); }

        float4 OnScreen(Pixel p) : SV_Target
        {
            float light = (ReadLight(p.From, Size.xy, Size.zw) * 255 - 16) / 219;
            float2 colour = (ReadColour(InColour(p.From), Size.xy / 2, Size.zw / 2) * 255 - 128) / 224;
            return float4(light + 1.5748 * colour.y, light - 0.1873 * colour.x - 0.4681 * colour.y, light + 1.8556 * colour.x, 1);
        }
        """;
}
