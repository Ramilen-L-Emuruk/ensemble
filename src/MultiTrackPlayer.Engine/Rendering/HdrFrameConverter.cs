using System.Numerics;
using Sdcb.FFmpeg.Raw;
using static Sdcb.FFmpeg.Raw.ffmpeg;

namespace MultiTrackPlayer.Engine.Rendering;

/// <summary>8bitへ量子化する前にPQを変換する、CPU再生・サムネイル共通のSDR変換器。</summary>
internal sealed unsafe class HdrFrameConverter : IDisposable
{
    private SwsContext* _scale;
    private byte[] _rgb = [];

    internal static bool IsPq(AVFrame* frame) => frame->color_trc == AVColorTransferCharacteristic.Smpte2084
        && frame->color_primaries == AVColorPrimaries.Bt2020;

    public void Convert(AVFrame* source, byte* destination, int stride, int width, int height)
    {
        int rowBytes = checked(width * 6);
        int length = checked(rowBytes * height);
        if (_rgb.Length < length) _rgb = new byte[length];
        _scale = sws_getCachedContext(_scale, source->width, source->height, (AVPixelFormat)source->format,
            width, height, AVPixelFormat.Rgb48le, 2, null, null, null);
        if (_scale == null) throw new InvalidOperationException("HDR変換用スケーラーを作成できなかった");
        int* coefficients = sws_getCoefficients(9); // SWS_CS_BT2020
        int result = sws_setColorspaceDetails(_scale, coefficients, source->color_range == AVColorRange.Jpeg ? 1 : 0,
            coefficients, 1, 0, 1 << 16, 1 << 16);
        if (result < 0) throw new InvalidOperationException($"BT.2020の設定に失敗: {result}");
        fixed (byte* rgb = _rgb)
        {
            byte*[] input = [(byte*)source->data[0], (byte*)source->data[1], (byte*)source->data[2], (byte*)source->data[3], null,null,null,null];
            int[] inputStride = [source->linesize[0],source->linesize[1],source->linesize[2],source->linesize[3],0,0,0,0];
            if (sws_scale(_scale,input,inputStride,0,source->height,[rgb,null,null,null,null,null,null,null],[rowBytes,0,0,0,0,0,0,0]) != height)
                throw new InvalidOperationException("HDRフレーム変換が完了しなかった");
            IntPtr rgbAddress=(IntPtr)rgb, destinationAddress=(IntPtr)destination;
            Parallel.For(0,(height+31)/32, block =>
            {
                for(int y=block*32; y<Math.Min(height,(block+1)*32); y++)
                {
                    ushort* row = (ushort*)((byte*)rgbAddress+y*rowBytes);
                    byte* target = (byte*)destinationAddress+y*stride;
                    for (int x=0; x<width; x++)
                    {
                        Vector3 c = HdrToneMapper.ToSdr(row[x*3],row[x*3+1],row[x*3+2]);
                        target[x*4] = (byte)MathF.Round(c.Z*255);
                        target[x*4+1] = (byte)MathF.Round(c.Y*255);
                        target[x*4+2] = (byte)MathF.Round(c.X*255);
                        target[x*4+3] = 255;
                    }
                }
            });
        }
    }

    public void Dispose() { if (_scale != null) { sws_freeContext(_scale); _scale=null; } }
}
