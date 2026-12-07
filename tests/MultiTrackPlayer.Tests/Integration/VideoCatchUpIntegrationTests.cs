namespace MultiTrackPlayer.Tests.Integration;

public sealed class VideoCatchUpIntegrationTests : IClassFixture<TestMediaFixture>
{
    private readonly TestMediaFixture _media;
    public VideoCatchUpIntegrationTests(TestMediaFixture media) => _media = media;

    [Fact]
    public void SingleFrameVideo_PresentsItsOnlyFrameAtEof()
    {
        using var harness = new MediaEngineHarness();
        harness.Engine.Open(_media.SingleFrameVideo);
        harness.Engine.Play();
        var pump = new EnginePump(harness.Engine, harness.Output);
        pump.For(TimeSpan.FromMilliseconds(500));
        Assert.NotEmpty(pump.SeenPts);
        Assert.Equal(TimeSpan.Zero, pump.SeenPts[0]);
    }

    [Fact]
    public void LastFrame_IsPreservedAtEof()
    {
        using var harness = new MediaEngineHarness();
        harness.Engine.Open(_media.SmallGopVideo);
        harness.Engine.Play();
        var pump = new EnginePump(harness.Engine, harness.Output);
        pump.For(TimeSpan.FromSeconds(6.5));
        Assert.NotEmpty(pump.SeenPts);
        Assert.Equal(5.96, pump.SeenPts[^1].TotalSeconds, precision: 3);
    }

    [Fact]
    public void VideoPacketSupplyStops_ButFirstFramesDoNotWaitForAudioEof()
    {
        using var harness = new MediaEngineHarness();
        harness.Engine.Open(_media.ShortVideoWithLongAudio);
        harness.Engine.Play();
        var pump = new EnginePump(harness.Engine, harness.Output);
        pump.For(TimeSpan.FromMilliseconds(600));
        Assert.NotEmpty(pump.SeenPts);
        Assert.True(harness.Engine.Position < TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void AfterVideoConsumptionStops_DecoderCatchesUpToAudio()
    {
        using var harness = new MediaEngineHarness();
        var engine = harness.Engine;
        int dropped = 0;
        engine.StatisticsUpdated += (_, stats) => dropped = stats.DroppedFrames;
        engine.Open(_media.SmallGopVideo);
        engine.Play();
        var before = new EnginePump(engine, harness.Output);
        before.Until(() => before.SeenPts.Count >= 3, "映像が出る");

        // UIが映像を消費できない間も、音声は実時間で進む。リング満杯からの復帰を試す。
        new EnginePump(engine, harness.Output) { PullVideo = false }.For(TimeSpan.FromSeconds(1));
        var after = new EnginePump(engine, harness.Output);
        after.For(TimeSpan.FromMilliseconds(700));

        Assert.True(dropped >= 5, $"追いつきに必要な古いフレームが破棄されていない dropped={dropped}");
        Assert.NotEmpty(after.SeenPts);
        Assert.InRange(engine.Position.TotalSeconds - after.SeenPts[^1].TotalSeconds, -0.1, 0.15);
    }
}
