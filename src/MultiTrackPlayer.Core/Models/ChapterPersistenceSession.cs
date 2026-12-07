namespace MultiTrackPlayer.Core.Models;

/// <summary>呼び出し側の操作スレッドで使用する、1回のオープンに属するチャプター保存状態。</summary>
public sealed class ChapterPersistenceSession
{
    private readonly ChapterContentStore _store;
    private readonly Func<IReadOnlyList<ChapterInfo>, bool> _saveLegacy;
    private readonly bool _hadLegacy;
    private readonly Action<string>? _markMigrated;
    private bool _edited;
    private string? _hash, _revision, _pendingHash;

    public ChapterPersistenceSession(bool hadLegacy, Func<IReadOnlyList<ChapterInfo>, bool> saveLegacy, ChapterContentStore? store = null, Action<string>? markMigrated = null)
    {
        _hadLegacy = hadLegacy;
        _saveLegacy = saveLegacy;
        _store = store ?? new();
        _markMigrated = markMigrated;
    }

    public IReadOnlyList<ChapterInfo> Resolve(string hash, IReadOnlyList<ChapterInfo> current)
    {
        _pendingHash = hash;
        var saved = _store.Load(hash);
        if (saved.Revision != null && (_hadLegacy || _edited) && !ChapterContentStore.Equivalent(current, saved.Chapters))
            return current; // 競合は取り込み操作で明示的に統合する。両方の原本を保持する。
        var selected = saved.Revision != null && !_edited ? saved.Chapters : current;
        string revision = saved.Revision ?? _store.Save(hash, selected, null);
        _markMigrated?.Invoke(hash);
        _hash = hash;
        _revision = revision;
        _pendingHash = null;
        return selected;
    }

    public void Save(IReadOnlyList<ChapterInfo> chapters)
    {
        _edited = true;
        try
        {
            if (_hash != null)
            {
                _revision = _store.Save(_hash, chapters, _revision);
                return;
            }
        }
        catch
        {
            _pendingHash = _hash;
            _hash = null;
            _saveLegacy(chapters);
            throw;
        }
        if (!_saveLegacy(chapters)) throw new IOException("旧形式へのチャプター保存に失敗した");
    }

    public IReadOnlyList<ChapterInfo> Import(string sourcePath, IReadOnlyList<ChapterInfo> current)
    {
        var imported = _store.Read(sourcePath).Chapters;
        string? target = _hash ?? _pendingHash;
        if (target == null)
        {
            var merged = ChapterContentStore.Merge(current, imported);
            Save(merged);
            return merged;
        }
        var saved = _store.Load(target);
        var result = ChapterContentStore.Merge(current, saved.Chapters, imported);
        _revision = _store.Save(target, result, saved.Revision);
        _markMigrated?.Invoke(target);
        _hash = target;
        _pendingHash = null;
        _edited = true;
        return result;
    }
}
