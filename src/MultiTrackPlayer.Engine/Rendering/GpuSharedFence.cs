using Microsoft.Win32.SafeHandles;
using Vortice.Direct3D11;

namespace MultiTrackPlayer.Engine.Rendering;

/// <summary>別デバイスとのGPU待ち合わせ。Signal/WaitはGPUキューへ積み、CPUを完了待ちで止めない。</summary>
internal sealed class GpuSharedFence : IDisposable
{
    private readonly ID3D11Fence _fence;
    private readonly ID3D11DeviceContext4 _context;
    private readonly SafeFileHandle _handle;
    private ulong _value;

    public GpuSharedFence(ID3D11Device device, ID3D11DeviceContext context)
    {
        using var device5 = device.QueryInterface<ID3D11Device5>();
        _context = context.QueryInterface<ID3D11DeviceContext4>();
        try
        {
            _fence = device5.CreateFence<ID3D11Fence>(0, FenceFlags.Shared);
            // Win32では名前のNULLは無名ハンドルを表す（ラッパ側のstring注釈だけが非null）。
            try { _handle = new SafeFileHandle(_fence.CreateSharedHandle(null, null!), true); }
            catch { _fence.Dispose(); throw; }
        }
        catch { _context.Dispose(); throw; }
    }

    public ID3D11Fence OpenOn(ID3D11Device device)
    {
        using var device5 = device.QueryInterface<ID3D11Device5>();
        return device5.OpenSharedFence<ID3D11Fence>(_handle.DangerousGetHandle());
    }

    public ulong Signal()
    {
        _context.Signal(_fence, ++_value);
        _context.Flush();
        return _value;
    }

    public void Dispose()
    {
        _handle.Dispose();
        _fence.Dispose();
        _context.Dispose();
    }
}
