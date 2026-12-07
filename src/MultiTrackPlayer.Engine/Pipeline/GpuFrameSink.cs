using MultiTrackPlayer.Engine.Decoding;
using MultiTrackPlayer.Engine.Diagnostics;
using MultiTrackPlayer.Engine.Rendering;
using MultiTrackPlayer.Engine.Video;
using Sdcb.FFmpeg.Raw;

namespace MultiTrackPlayer.Engine.Pipeline;

/// <summary>
/// GPU ゼロコピー経路の書き込み。HW デコード出力の D3D11 テクスチャを <see cref="GpuFrameConverter"/> で
/// BGRA 共有テクスチャへ GPU 上で色変換して <see cref="GpuVideoFrameRing"/> のスロットへ Blt する。
/// 通常はCPU転送を経ない。PQのGPU色変換が使えなければ、CPUでSDRへ変換してリングへアップロードする。
/// </summary>
internal sealed unsafe class GpuFrameSink : IVideoFrameSink
{
    private readonly VideoDecoder _decoder;
    private readonly GpuVideoFrameRing _ring;
    private readonly GpuFrameConverter _converter;
    private bool _hdrCpuFallback;
    private byte[] _fallbackPixels = [];

    public GpuFrameSink(VideoDecoder decoder, GpuVideoFrameRing ring, GpuFrameConverter converter)
    {
        _decoder = decoder;
        _ring = ring;
        _converter = converter;
    }

    public int BeginWrite(int width, int height, SeekEpoch epoch) => _ring.BeginWrite(width, height, epoch);

    public bool WriteFrame(AVFrame* frame, int slotIndex)
    {
        if (!_decoder.TryGetHwTexture(frame, out IntPtr texturePtr, out int subResource, out var color))
        {
            // IsHardwareAccelerated だが実際には SW フレームが届いた（稀: D3D11 非対応コーデック等）。安全に破棄する。
            DiagnosticLog.Write("gpuConvert",
                $"HW テクスチャ取得失敗 fmt={(AVPixelFormat)frame->format}（GPU 経路に SW フレーム到達。破棄）");
            return false;
        }

        try
        {
            if (color.IsPq2020 && _hdrCpuFallback) return WriteHdrFallback(frame,slotIndex);
            _converter.ConvertInto(texturePtr, subResource, frame->width, frame->height, color, _ring, slotIndex);
            return true;
        }
        catch (Exception ex)
        {
            if (color.IsPq2020)
            {
                _hdrCpuFallback=true;
                DiagnosticLog.Write("gpuConvert",$"HDRのGPU変換を使用できないためCPU変換へ切替: {ex.Message}");
                return WriteHdrFallback(frame,slotIndex);
            }
            // ドライバ都合等で Blt が失敗しても、デコードスレッドを落とさず1フレーム破棄で凌ぐ。
            DiagnosticLog.Write("gpuConvert", $"GPU 変換失敗（1フレーム破棄）: {ex.Message}");
            return false;
        }
    }

    private bool WriteHdrFallback(AVFrame* frame, int slotIndex)
    {
        int stride=checked(frame->width*4);
        int length=checked(stride*frame->height);
        if(_fallbackPixels.Length<length) _fallbackPixels=new byte[length];
        fixed(byte* pixels=_fallbackPixels)
        {
            if(!_decoder.ConvertInto(frame,(IntPtr)pixels,stride,out _,out _)) return false;
            _converter.UploadSdr((IntPtr)pixels,stride,_ring,slotIndex);
        }
        return true;
    }

    public void CommitWrite(int slotIndex, double ptsSeconds) => _ring.CommitWrite(slotIndex, ptsSeconds);

    public void AbortWrite(int slotIndex) => _ring.AbortWrite(slotIndex);

    public void MarkEof() => _ring.MarkEof();
}
