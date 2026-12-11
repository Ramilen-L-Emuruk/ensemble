using MultiTrackPlayer.Core.Models;

namespace MultiTrackPlayer.Tests.Audio;

public sealed class AudioBalanceTests
{
    [Fact]
    public void ActiveMedian_IgnoresSilenceAndSingleTransient_ButKeepsPeak()
    {
        var meter = new AudioLevelAccumulator();
        meter.Add(new float[48000 * 2]);
        var tone = Enumerable.Range(0, 48000 * 2).Select(i => (float)(.1 * Math.Sin(2 * Math.PI * 440 * (i / 2) / 48000))).ToArray();
        tone[100] = 1;
        meter.Add(tone);
        meter.EndSegment();
        var level = meter.Measure();
        Assert.InRange(level.ActiveRms, .069, .072);
        Assert.Equal(1, level.Peak);
        Assert.True(level.ActiveBlocks > 0);
    }

    [Fact]
    public void SilenceAndVeryLowNoise_AreNotAmplified()
    {
        var meter = new AudioLevelAccumulator();
        meter.Add(Enumerable.Repeat(.0001f, 48000 * 2).ToArray());
        meter.EndSegment();
        Assert.Equal(0, meter.Measure().ActiveBlocks);
        Assert.Empty(AudioBalance.Plan(new[] { new AudioBalanceTrack(1, meter.Measure(), true) }));
    }

    [Fact]
    public void DifferentTrackLevels_ProduceDifferentPercentsAndSimilarOutput()
    {
        var plan = AudioBalance.Plan(new[]
        {
            new AudioBalanceTrack(1, new(.02, .08, 10), true),
            new AudioBalanceTrack(2, new(.08, .32, 10), true)
        });
        Assert.True(plan[1] > 100);
        Assert.True(plan[2] < 100);
        Assert.Equal(.02 * plan[1], .08 * plan[2], 6);
    }

    [Fact]
    public void ManyAudibleTracks_ReserveCombinedPeakHeadroom()
    {
        var tracks = Enumerable.Range(1, 8).Select(i => new AudioBalanceTrack(i, new(.1, .8, 20), true)).ToArray();
        var plan = AudioBalance.Plan(tracks);
        Assert.True(tracks.Sum(t => t.Level.Peak * plan[t.TrackNumber] / 100) <= Math.Pow(10, -1d / 20) + 1e-9);
        var single = AudioBalance.Plan(tracks.Select(t => t with { Audible = t.TrackNumber == 1 }));
        Assert.True(single[1] > plan[1]);
    }

    [Fact]
    public void UnchangedTransientTrack_ReservesItsCurrentPeakContribution()
    {
        var meter = new AudioLevelAccumulator();
        var click = new float[38400];
        click[0] = click[1] = .02f;
        meter.Add(click);
        meter.EndSegment();
        Assert.Equal(0, meter.Measure().ActiveBlocks);
        var tracks = new[]
        {
            new AudioBalanceTrack(1, meter.Measure(), true, 1000),
            new AudioBalanceTrack(2, new(.1, .8, 20), true),
            new AudioBalanceTrack(3, new(.1, .8, 20), true)
        };
        var plan = AudioBalance.Plan(tracks);
        Assert.False(plan.ContainsKey(1));
        double combined = meter.Measure().Peak * 10 + .8 * (plan[2] + plan[3]) / 100;
        Assert.True(combined <= Math.Pow(10, -1d / 20) + 1e-9);
    }

    [Fact]
    public void BoostIsBounded_AndInvalidLevelsAreIgnored()
    {
        var plan = AudioBalance.Plan(new[]
        {
            new AudioBalanceTrack(1, new(.001, .002, 5), true),
            new AudioBalanceTrack(2, new(double.NaN, double.NaN, 1), true)
        });
        Assert.InRange(plan[1], 398, 399);
        Assert.False(plan.ContainsKey(2));
    }

    [Theory]
    [InlineData(3)] [InlineData(48)] [InlineData(49)] [InlineData(10000)]
    public void Sampling_IsBoundedAndCoversStartAndEnd(double duration)
    {
        var windows = AudioBalance.SampleWindows(duration);
        Assert.Equal(0, windows[0].Start);
        Assert.Equal(duration, windows[^1].End, 6);
        Assert.InRange(windows.Count, 1, 8);
        Assert.InRange(windows.Sum(w => w.End - w.Start), 0, 48.00001);
        Assert.All(windows, w => Assert.True(w.Start >= 0 && w.End <= duration && w.End > w.Start));
    }
}
