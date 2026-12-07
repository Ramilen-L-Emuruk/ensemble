using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace MultiTrackPlayer.Engine.Rendering;

/// <summary>デコード側と同じアダプタ上の表示専用デバイス。即時コンテキストは表示スレッドだけが使う。</summary>
internal sealed class GpuPresentationDevice : IDisposable
{
    public ID3D11Device Device { get; }
    public ID3D11DeviceContext Context { get; }

    public GpuPresentationDevice(GpuDeviceContext source)
    {
        using var dxgiDevice = source.Device.QueryInterface<IDXGIDevice>();
        using var adapter = dxgiDevice.GetAdapter();
        D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport,
            new[] { source.Device.FeatureLevel }, out ID3D11Device device, out ID3D11DeviceContext context).CheckError();
        Device = device;
        Context = context;
    }

    public void Dispose()
    {
        Context.Dispose();
        Device.Dispose();
    }
}
