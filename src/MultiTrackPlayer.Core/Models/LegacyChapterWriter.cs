namespace MultiTrackPlayer.Core.Models;

/// <summary>読込スナップショットの旧リビジョンを保持し、競合分はセッション専用ファイルへ退避する。</summary>
public sealed class LegacyChapterWriter
{
    private readonly string _path;
    private readonly string? _directory;
    private readonly string _recoveryId = Guid.NewGuid().ToString("N");
    private string? _revision;
    private bool _recovered;
    public LegacyChapterWriter(string path, string? revision, string? directory = null)
    {
        _path = path;
        _revision = revision;
        _directory = directory;
    }
    public bool Save(IReadOnlyList<ChapterInfo> chapters)
    {
        if (!UserChapterStore.SaveChecked(_path, chapters, _revision, _recoveryId, out var revision, out bool recovered, out _, _directory)) return false;
        _revision = revision;
        _recovered |= recovered;
        return true;
    }
    public void MarkMigrated(string hash)
    {
        if (_recovered) return; // 他セッションの旧原本は未移行のまま残し、こちらの内容保存だけを確定する。
        UserChapterStore.MarkMigrated(_path, hash, _revision, _directory);
    }
}
