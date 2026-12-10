namespace MultiTrackPlayer.Core.Models;

/// <summary>開始時刻順の一覧から、再生位置が属する行と表示名を求める。</summary>
public readonly record struct ChapterPlaybackState(int Index, string Title)
{
    public static ChapterPlaybackState Resolve(IReadOnlyList<ChapterInfo> chapters, TimeSpan position)
    {
        int index = -1;
        for (int i = 0; i < chapters.Count; i++)
        {
            if (chapters[i].StartTime > position) break;
            index = i;
        }
        if (index < 0) return new(-1, chapters.Count > 0 ? "冒頭" : string.Empty);
        string title = chapters[index].Title;
        return new(index, string.IsNullOrWhiteSpace(title) ? $"Chapter {index + 1}" : title);
    }
}
