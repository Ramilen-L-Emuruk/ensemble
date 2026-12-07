using MultiTrackPlayer.Engine.Rendering;

namespace MultiTrackPlayer.Tests.Video;

public sealed class FrameWaitPolicyTests
{
    [Fact]
    public void VisibleWindow_WithoutSignal_RecreatesNativeOutputInsteadOfFallingBack()
    {
        var policy = new FrameWaitPolicy();
        Assert.Equal(FrameWaitOutcome.TimedOut, policy.Observe(false, true, 0));
        Assert.Equal(FrameWaitOutcome.TimedOut, policy.Observe(false, true, 1999));
        Assert.Equal(FrameWaitOutcome.Recreate, policy.Observe(false, true, 2000));
        Assert.Equal(FrameWaitOutcome.TimedOut, policy.Observe(false, true, 2050));
        Assert.Equal(FrameWaitOutcome.Recreate, policy.Observe(false, true, 4000));
    }

    [Fact]
    public void Signal_ResetsFailureWindow()
    {
        var policy = new FrameWaitPolicy();
        policy.Observe(false, true, 0);
        Assert.Equal(FrameWaitOutcome.Ready, policy.Observe(true, true, 1900));
        Assert.Equal(FrameWaitOutcome.TimedOut, policy.Observe(false, true, 4000));
    }

    [Fact]
    public void MinimizedWindow_IsNotFailed_AndGetsFreshGraceWhenRestored()
    {
        var policy = new FrameWaitPolicy();
        policy.Observe(false, true, 0);
        Assert.Equal(FrameWaitOutcome.TimedOut, policy.Observe(false, false, 60000));
        Assert.Equal(FrameWaitOutcome.TimedOut, policy.Observe(false, true, 70000));
        Assert.Equal(FrameWaitOutcome.Recreate, policy.Observe(false, true, 72000));
    }
}
