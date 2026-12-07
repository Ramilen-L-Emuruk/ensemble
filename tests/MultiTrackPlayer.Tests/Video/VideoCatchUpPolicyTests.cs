using MultiTrackPlayer.Engine.Video;

namespace MultiTrackPlayer.Tests.Video;

public sealed class VideoCatchUpPolicyTests
{
    [Fact]
    public void LateFrame_WithAlreadyDueSuccessor_IsDropped()
        => Assert.True(VideoCatchUpPolicy.ShouldDrop(2, 7, 1.0 / 60, 2.0167));

    [Theory]
    [InlineData(6.95, 7, 0.0167, 6.97)] // 小さいずれ
    [InlineData(2, 7, 10, 12.0)] // 低fps
    [InlineData(2, 7, 0.0167, 12.0)] // VFRの静止区間
    [InlineData(2, 7, 0.0167, null)] // 最後のフレーム
    [InlineData(2, 7, 0.0167, 2.0)] // 同じPTS
    [InlineData(2, 7, 0.0167, 1.0)] // 逆順PTS
    [InlineData(double.NaN, 7, 0.0167, 3.0)]
    public void FrameWhoseReplacementIsNotDue_IsPreserved(double pts, double clock, double duration, double? next)
        => Assert.False(VideoCatchUpPolicy.ShouldDrop(pts, clock, duration, next));
}
