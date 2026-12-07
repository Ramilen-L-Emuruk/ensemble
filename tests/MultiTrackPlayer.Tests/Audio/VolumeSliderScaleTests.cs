using MultiTrackPlayer.Core.Models;

namespace MultiTrackPlayer.Tests.Audio;

public sealed class VolumeSliderScaleTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(50, 25)]
    [InlineData(100, 50)]
    [InlineData(550, 75)]
    [InlineData(1000, 100)]
    public void Scale_MapsBothHalves(double percent, double position)
    {
        Assert.Equal(position, AudioVolume.ToSliderPosition(percent), 8);
        Assert.Equal(percent, AudioVolume.FromSliderPosition(position), 8);
    }

    [Fact]
    public void Scale_IsMonotonicAndRoundTrips_ThroughoutVolumeRange()
    {
        double previous = -1;
        for (double volume = 0; volume <= 1000; volume += 0.5)
        {
            double position = AudioVolume.ToSliderPosition(volume);
            Assert.True(position > previous);
            Assert.Equal(volume, AudioVolume.FromSliderPosition(position), 8);
            previous = position;
        }
    }

    [Theory]
    [InlineData(-1, 0, 0)]
    [InlineData(2000, 100, 1000)]
    [InlineData(double.NaN, 0, 0)]
    public void Scale_ClampsInvalidVolume(double volume, double position, double expected)
    {
        Assert.Equal(position, AudioVolume.ToSliderPosition(volume));
        Assert.Equal(expected, AudioVolume.FromSliderPosition(position));
    }

    [Theory]
    [InlineData(-10, 0)]
    [InlineData(120, 1000)]
    [InlineData(double.NaN, 0)]
    public void Scale_ClampsInvalidPosition(double position, double expected) =>
        Assert.Equal(expected, AudioVolume.FromSliderPosition(position));
}
