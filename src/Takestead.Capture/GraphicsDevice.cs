using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics.DirectX.Direct3D11;

namespace Takestead.Capture;

/// <summary>
/// A Direct3D device on the graphics chip that drives the recorded screen. On laptops with two chips,
/// using the other one would force every frame through system memory.
/// </summary>
public sealed partial class GraphicsDevice : IDisposable
{
    public ID3D11Device Device { get; }
    public ID3D11DeviceContext Context { get; }
    public IDirect3DDevice WinRtDevice { get; }
    public string AdapterName { get; }

    public GraphicsDevice(nint monitor)
    {
        using var adapter = FindAdapter(monitor);
        AdapterName = adapter?.Description.Description ?? "default adapter";
        D3D11.D3D11CreateDevice(adapter, adapter is null ? DriverType.Hardware : DriverType.Unknown,
            DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
            [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0],
            out ID3D11Device? device, out ID3D11DeviceContext? context).CheckError();
        Device = device!;
        Context = context!;

        // Media Foundation uses the device from its own threads.
        using (var threads = Device.QueryInterface<ID3D11Multithread>()) threads.SetMultithreadProtected(true);

        using var dxgi = Device.QueryInterface<IDXGIDevice>();
        Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out nint inspectable));
        try { WinRtDevice = WinRT.MarshalInterface<IDirect3DDevice>.FromAbi(inspectable); }
        finally { Marshal.Release(inspectable); }
    }

    private static IDXGIAdapter1? FindAdapter(nint monitor)
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint a = 0; factory.EnumAdapters1(a, out IDXGIAdapter1? adapter).Success; a++)
        {
            for (uint o = 0; adapter!.EnumOutputs(o, out IDXGIOutput? output).Success; o++)
                using (output)
                    if (output!.Description.Monitor == monitor) return adapter;
            adapter.Dispose();
        }
        return null;
    }

    /// <summary>A texture in the colour layout that cameras and video encoders use.</summary>
    public ID3D11Texture2D CreateNv12Texture(int width, int height) => Device.CreateTexture2D(new Texture2DDescription
    {
        Width = (uint)width,
        Height = (uint)height,
        MipLevels = 1,
        ArraySize = 1,
        Format = Format.NV12,
        SampleDescription = new SampleDescription(1, 0),
        BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
    });

    /// <summary>Copies a picture without padding between its rows into a texture from <see cref="CreateNv12Texture"/>.</summary>
    public void UploadNv12(ID3D11Texture2D texture, nint data, int width) =>
        Context.UpdateSubresource(texture, 0, null, data, (uint)width, 0);

    public void Dispose()
    {
        WinRtDevice.Dispose();
        Context.Dispose();
        Device.Dispose();
    }

    [LibraryImport("d3d11.dll")]
    private static partial int CreateDirect3D11DeviceFromDXGIDevice(nint dxgiDevice, out nint graphicsDevice);
}
