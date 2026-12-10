using MultiTrackPlayer.Core.Models;

namespace MultiTrackPlayer.Tests.Chapters;

public sealed class ChapterPlaybackStateTests
{
    private static ChapterInfo Chapter(int index, double seconds, string title)
        => new(index, title, TimeSpan.FromSeconds(seconds), true);

    [Fact]
    public void NoChaptersHasNoDisplayRegion()
        => Assert.Equal(new ChapterPlaybackState(-1, string.Empty), ChapterPlaybackState.Resolve([], TimeSpan.FromMinutes(1)));

    [Theory]
    [InlineData(0, -1, "冒頭")]
    [InlineData(9.999, -1, "冒頭")]
    [InlineData(10, 0, "前半")]
    [InlineData(29.999, 0, "前半")]
    [InlineData(30, 1, "後半")]
    [InlineData(300, 1, "後半")]
    public void ResolvesBeforeFirstBoundaryAndAfterLast(double seconds, int index, string title)
    {
        ChapterInfo[] chapters = [Chapter(0, 10, "前半"), Chapter(1, 30, "後半")];
        Assert.Equal(new ChapterPlaybackState(index, title), ChapterPlaybackState.Resolve(chapters, TimeSpan.FromSeconds(seconds)));
    }

    [Fact]
    public void ChapterStartingAtZeroUsesItsNameImmediately()
        => Assert.Equal("開始", ChapterPlaybackState.Resolve([Chapter(0, 0, "開始")], TimeSpan.Zero).Title);

    [Fact]
    public void SeekingBackwardsUpdatesNameIncludingBeforeFirst()
    {
        ChapterInfo[] chapters = [Chapter(0, 5, "前半"), Chapter(1, 30, "後半")];
        Assert.Equal("後半", ChapterPlaybackState.Resolve(chapters, TimeSpan.FromSeconds(50)).Title);
        Assert.Equal("前半", ChapterPlaybackState.Resolve(chapters, TimeSpan.FromSeconds(20)).Title);
        Assert.Equal("冒頭", ChapterPlaybackState.Resolve(chapters, TimeSpan.Zero).Title);
    }

    [Fact]
    public void RenameDeleteAndVideoChangeCannotKeepPreviousTitle()
    {
        Assert.Equal("旧名", ChapterPlaybackState.Resolve([Chapter(0, 0, "旧名")], TimeSpan.Zero).Title);
        Assert.Equal("新名", ChapterPlaybackState.Resolve([Chapter(0, 0, "新名")], TimeSpan.Zero).Title);
        Assert.Equal("冒頭", ChapterPlaybackState.Resolve([Chapter(0, 20, "次")], TimeSpan.Zero).Title);
        Assert.Empty(ChapterPlaybackState.Resolve([], TimeSpan.Zero).Title);
    }

    [Fact]
    public void SameTimestampUsesLastEntryLikeExistingChapterHighlight()
        => Assert.Equal(new ChapterPlaybackState(1, "後の項目"), ChapterPlaybackState.Resolve(
            [Chapter(0, 5, "前の項目"), Chapter(1, 5, "後の項目")], TimeSpan.FromSeconds(5)));

    [Theory]
    [InlineData("")] [InlineData("  ")]
    public void UnnamedChapterStillHasDisplayRegion(string title)
        => Assert.Equal("Chapter 1", ChapterPlaybackState.Resolve([Chapter(0, 0, title)], TimeSpan.Zero).Title);
}
