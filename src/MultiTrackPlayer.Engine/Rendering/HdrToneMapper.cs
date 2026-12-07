using System.Numerics;

namespace MultiTrackPlayer.Engine.Rendering;

/// <summary>PQ/BT.2020からSDR/BT.709・gamma 2.2への変換。GPUシェーダーも同じ式を使う。</summary>
public static class HdrToneMapper
{
    private static readonly float[] PqTable = Enumerable.Range(0,65536).Select(i=>DecodePq(i/65535f)).ToArray();
    private static readonly float[] DisplayTable = Enumerable.Range(0,65536).Select(i=>MathF.Pow(i/65535f,1/2.2f)).ToArray();
    private static readonly float HableWhite = Hable(11.2f);

    internal static Vector3 ToSdr(ushort r, ushort g, ushort b) => MapLinear(new Vector3(PqTable[r],PqTable[g],PqTable[b])/100);
    public static float DecodePq(float value)
    {
        float p = MathF.Pow(Math.Clamp(value, 0, 1), 1 / 78.84375f);
        return 10000 * MathF.Pow(MathF.Max(p - .8359375f, 0) / (18.8515625f - 18.6875f * p), 1 / .1593017578125f);
    }

    public static Vector3 ToSdr(Vector3 pq)
    {
        var c = new Vector3(DecodePq(pq.X), DecodePq(pq.Y), DecodePq(pq.Z)) / 100;
        return MapLinear(c);
    }

    private static Vector3 MapLinear(Vector3 c)
    {
        // BT.2020 -> BT.709、線形光。単位は100nit。変換後のRGB各成分をフィルミック曲線で圧縮する。
        c = new Vector3(1.660491f*c.X-.587641f*c.Y-.072850f*c.Z,
            -.124550f*c.X+1.132900f*c.Y-.008349f*c.Z,
            -.018151f*c.X-.100579f*c.Y+1.118730f*c.Z);
        return new Vector3(MapChannel(c.X), MapChannel(c.Y), MapChannel(c.Z));
    }

    private static float MapChannel(float x)
    {
        float mapped = Math.Clamp(Hable(MathF.Max(x,0))/HableWhite,0,1);
        return DisplayTable[(int)(mapped*65535+.5f)];
    }

    // Hable/Uncharted 2曲線。白点11.2、SDR基準100nitはVLC 3.0.24 D3D11経路と同じ規則。
    private static float Hable(float x) => ((x*(.15f*x+.05f)+.004f)/(x*(.15f*x+.5f)+.06f)) - 1f/15;
}
