using System.Numerics;
using MultiTrackPlayer.Engine.Rendering;
using Xunit;

namespace MultiTrackPlayer.Tests;

public class HdrToneMapperTests
{
    [Theory]
    [InlineData(0,0)]
    [InlineData(.5080784,100)]
    [InlineData(.7518271,1000)]
    [InlineData(1,10000)]
    public void PqDecodesAbsoluteLuminance(float encoded,float nits)
        => Assert.InRange(HdrToneMapper.DecodePq(encoded),Math.Max(0,nits-.5f),nits+.5f);

    [Fact]
    public void GrayscaleIsNeutralMonotonicAndBounded()
    {
        float previous=-1;
        for(int i=0;i<=1023;i++)
        {
            Vector3 c=HdrToneMapper.ToSdr(new Vector3(i/1023f));
            Assert.InRange(c.X,0,1);
            Assert.InRange(MathF.Abs(c.X-c.Y),0,.001f);
            Assert.InRange(MathF.Abs(c.X-c.Z),0,.001f);
            Assert.True(c.X>=previous);
            previous=c.X;
        }
        Assert.Equal(Vector3.Zero,HdrToneMapper.ToSdr(Vector3.Zero));
        Assert.InRange(previous,.999f,1);
    }

    [Fact]
    public void WideGamutPrimariesProduceFiniteDisplayValues()
    {
        foreach(var input in new[] {Vector3.UnitX,Vector3.UnitY,Vector3.UnitZ})
        {
            var c=HdrToneMapper.ToSdr(input);
            Assert.InRange(c.X,0,1); Assert.InRange(c.Y,0,1); Assert.InRange(c.Z,0,1);
        }
    }

    [Theory]
    [InlineData(.5080784f, .5822877f)] // 100nit: Hable(1)/Hable(11.2), gamma 2.2
    [InlineData(.7518271f, .9880579f)] // 1000nit
    public void GrayscaleMatchesFilmicReference(float pq, float expected)
        => Assert.InRange(HdrToneMapper.ToSdr(new Vector3(pq)).X, expected-.001f, expected+.001f);

    [Fact]
    public void CpuLookupMatchesFloatPathForColoredInputs()
    {
        foreach(var color in new[] {(0,65535,32768),(40000,30000,20000),(45000,40000,10000)})
        {
            var expected=HdrToneMapper.ToSdr(new Vector3(color.Item1,color.Item2,color.Item3)/65535);
            var actual=HdrToneMapper.ToSdr((ushort)color.Item1,(ushort)color.Item2,(ushort)color.Item3);
            Assert.InRange(Vector3.Distance(expected,actual),0,.001f);
        }
    }
}
