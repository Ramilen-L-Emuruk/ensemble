using MultiTrackPlayer.Engine.Audio;

namespace MultiTrackPlayer.Tests.Audio;

public sealed class MultiTrackMixerVolumeTests
{
    [Theory]
    [InlineData(1f, 0.02f)]
    [InlineData(2f, 0.04f)]
    [InlineData(10f, 0.2f)]
    [InlineData(100f, 0.2f)]
    [InlineData(0f, 0f)]
    [InlineData(-1f, 0f)]
    public void Read_AppliesMasterGain_UpToTenTimes(float gain, float expected)
    {
        var mixer = new MultiTrackMixer();
        var track = new AudioTrackState();
        mixer.AddTrack(track);
        mixer.SetMasterVolume(gain);
        Assert.Equal(expected, ReadFrame(mixer, track, 0.02f)[0], 6);
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NegativeInfinity)]
    public void Read_InvalidGain_ProducesFiniteSilence(float gain)
    {
        var mixer = new MultiTrackMixer();
        var track = new AudioTrackState();
        mixer.AddTrack(track);
        mixer.SetMasterVolume(gain);
        Assert.Equal(0f, ReadFrame(mixer, track, 0.02f)[0]);
    }

    [Fact]
    public void Read_BoostedOutput_RemainsWithinPcmRange()
    {
        var mixer = new MultiTrackMixer();
        var track = new AudioTrackState();
        mixer.AddTrack(track);
        mixer.SetMasterVolume(10f);
        var output = ReadFrame(mixer, track, 0.5f);
        Assert.Equal(1f, output[0]);
        Assert.Equal(-1f, output[1]);
    }

    [Fact]
    public void SetMasterVolume_ReturningToDefault_RemovesPreviousBoost()
    {
        var mixer = new MultiTrackMixer();
        var track = new AudioTrackState();
        mixer.AddTrack(track);
        mixer.SetMasterVolume(10f);
        Assert.Equal(0.2f, ReadFrame(mixer, track, 0.02f)[0], 6);
        mixer.SetMasterVolume((float)(MultiTrackPlayer.Core.Models.AudioVolume.DefaultPercent / 100.0));
        Assert.Equal(0.02f, ReadFrame(mixer, track, 0.02f)[0], 6);
    }

    [Fact]
    public void Read_TrackBoost_DoesNotBoostOtherTrack()
    {
        var mixer = new MultiTrackMixer();
        var boosted = new AudioTrackState { Volume = 10f };
        var other = new AudioTrackState();
        mixer.AddTrack(boosted);
        mixer.AddTrack(other);
        var otherBytes = new byte[2 * sizeof(float)];
        Buffer.BlockCopy(new[] { 0.03f, -0.03f }, 0, otherBytes, 0, otherBytes.Length);
        other.Buffer.AddSamples(otherBytes, 0, otherBytes.Length);

        var output = ReadFrame(mixer, boosted, 0.02f);
        Assert.Equal(0.23f, output[0], 6);
        Assert.Equal(-0.23f, output[1], 6);
    }

    [Fact]
    public void Read_TrackAndMasterBoost_MultiplyTogether()
    {
        var mixer = new MultiTrackMixer();
        var track = new AudioTrackState { Volume = 10f };
        mixer.AddTrack(track);
        mixer.SetMasterVolume(10f);
        var output = ReadFrame(mixer, track, 0.001f);
        Assert.Equal(0.1f, output[0], 6);
        Assert.Equal(-0.1f, output[1], 6);
    }

    private static float[] ReadFrame(MultiTrackMixer mixer, AudioTrackState track, float sample)
    {
        var samples = new[] { sample, -sample };
        var bytes = new byte[2 * sizeof(float)];
        Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
        track.Buffer.AddSamples(bytes, 0, bytes.Length);
        Assert.Equal(bytes.Length, mixer.Read(bytes, 0, bytes.Length));
        Buffer.BlockCopy(bytes, 0, samples, 0, bytes.Length);
        return samples;
    }
}
