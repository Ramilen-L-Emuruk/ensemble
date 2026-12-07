using System.Diagnostics;
using Vortice.Direct3D11;

namespace MultiTrackPlayer.Tests.Integration;

/// <summary>
/// テストでピクセルをCPUへ読み戻す直前のGPU完了待ち。本番のデバイス間同期はGPUフェンスを使う。
/// </summary>
internal sealed class GpuReadbackCompletion : IDisposable
{
    private readonly ID3D11DeviceContext _context;
    private readonly ID3D11Query _query;

    public GpuReadbackCompletion(ID3D11Device device, ID3D11DeviceContext context)
    {
        _context = context;
        _query = device.CreateQuery(new QueryDescription(QueryType.Event));
    }

    public void Wait()
    {
        _context.End(_query);
        _context.Flush();
        long started = Stopwatch.GetTimestamp();
        var spin = new SpinWait();
        while (true)
        {
            // S_FALSE も HRESULT の成功値なので、Success だけでは完了と判定できない。
            var result = _context.GetData(_query, IntPtr.Zero, 0, AsyncGetDataFlags.DoNotFlush);
            result.CheckError();
            if (result.Code == 0) return;
            if (Stopwatch.GetElapsedTime(started).TotalSeconds >= 5)
                throw new TimeoutException("共有映像のGPU処理が時間内に完了しなかった");
            spin.SpinOnce();
        }
    }

    public void Dispose() => _query.Dispose();
}
