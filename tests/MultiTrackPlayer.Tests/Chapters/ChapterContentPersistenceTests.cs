using MultiTrackPlayer.Core.Models;
using MultiTrackPlayer.Engine.Utilities;

namespace MultiTrackPlayer.Tests.Chapters;

public sealed class ChapterContentPersistenceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "ensemble-chapter-test-" + Guid.NewGuid().ToString("N"));
    private const string Hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private ChapterContentStore Store => new(_directory);
    private static ChapterInfo Chapter(string title = "start", int seconds = 1) => new(0, title, TimeSpan.FromSeconds(seconds), true);

    [Fact]
    public void Migration_PreservesLegacy_AndMarksOnlyAfterSavingContent()
    {
        var original = new[] { Chapter() };
        string? marked = null;
        var session = new ChapterPersistenceSession(true, _ => true, Store, hash =>
        {
            Assert.Single(Store.Load(hash).Chapters);
            marked = hash;
        });
        Assert.Single(session.Resolve(Hash, original));
        Assert.Equal(Hash, marked);
        Assert.Equal("start", Store.Load(Hash).Chapters[0].Title);
        Assert.Equal("start", original[0].Title);
    }

    [Fact]
    public void EditingWhileIdentityPending_PersistsLatestEdit()
    {
        IReadOnlyList<ChapterInfo>? backup = null;
        var session = new ChapterPersistenceSession(true, entries => { backup = entries; return true; }, Store);
        var edited = new[] { Chapter("renamed") };
        session.Save(edited);
        session.Resolve(Hash, edited);
        Assert.Equal("renamed", Assert.Single(backup!).Title);
        Assert.Equal("renamed", Assert.Single(Store.Load(Hash).Chapters).Title);
    }

    [Fact]
    public void DeleteAll_AfterMigration_IsNotResurrectedOnReopen()
    {
        var session = new ChapterPersistenceSession(true, _ => true, Store);
        session.Resolve(Hash, new[] { Chapter() });
        session.Save(Array.Empty<ChapterInfo>());
        var reopened = new ChapterPersistenceSession(false, _ => true, Store);
        Assert.Empty(reopened.Resolve(Hash, Array.Empty<ChapterInfo>()));
    }

    [Fact]
    public void ConflictingLegacyAndContent_AreNotAutomaticallyOverwritten()
    {
        Store.Save(Hash, new[] { Chapter("content") }, null);
        var session = new ChapterPersistenceSession(true, _ => true, Store);
        var result = session.Resolve(Hash, new[] { Chapter("legacy") });
        Assert.Equal("legacy", Assert.Single(result).Title);
        Assert.Equal("content", Assert.Single(Store.Load(Hash).Chapters).Title);
        session.Save(new[] { Chapter("latest") });
        Assert.Equal("content", Assert.Single(Store.Load(Hash).Chapters).Title);
    }

    [Fact]
    public void ExplicitImport_MergesConflictWithoutDroppingEitherSide()
    {
        Store.Save(Hash, new[] { Chapter("content") }, null);
        string source = Path.Combine(_directory, "old.json");
        File.WriteAllText(source, "[{\"title\":\"old\",\"startTimeMs\":2000}]");
        var session = new ChapterPersistenceSession(true, _ => true, Store);
        var current = new[] { Chapter("local") };
        session.Resolve(Hash, current);
        var merged = session.Import(source, current);
        Assert.Equal(3, merged.Count);
        Assert.Equal(3, Store.Load(Hash).Chapters.Count);
        Assert.True(File.Exists(source));
    }

    [Fact]
    public void ConcurrentEdit_IsDetectedAndLatestLocalChangesFallBackToLegacy()
    {
        Store.Save(Hash, new[] { Chapter() }, null);
        IReadOnlyList<ChapterInfo>? backup = null;
        var session = new ChapterPersistenceSession(false, entries => { backup = entries; return true; }, Store);
        session.Resolve(Hash, Array.Empty<ChapterInfo>());
        var before = Store.Load(Hash);
        Store.Save(Hash, new[] { Chapter("another session") }, before.Revision);
        Assert.Throws<IOException>(() => session.Save(new[] { Chapter("local edit") }));
        Assert.Equal("local edit", Assert.Single(backup!).Title);
        Assert.Equal("another session", Assert.Single(Store.Load(Hash).Chapters).Title);
    }

    [Fact]
    public void CorruptContent_IsPreservedAndNotOverwritten()
    {
        Directory.CreateDirectory(_directory);
        string path = Store.GetPath(Hash);
        File.WriteAllText(path, "broken");
        Assert.ThrowsAny<Exception>(() => Store.Save(Hash, new[] { Chapter() }, null));
        Assert.Equal("broken", File.ReadAllText(path));
    }

    [Fact]
    public void WrongContentKey_IsRejected()
    {
        Store.Save(Hash, new[] { Chapter() }, null);
        File.WriteAllText(Store.GetPath(Hash), File.ReadAllText(Store.GetPath(Hash)).Replace(Hash, new string('b', 64)));
        Assert.Throws<InvalidDataException>(() => Store.Load(Hash));
    }

    [Fact]
    public void RepeatedImport_DeduplicatesIdenticalChapters()
    {
        Assert.Single(ChapterContentStore.Merge(new[] { Chapter() }, new[] { Chapter() }));
        Assert.Equal(2, ChapterContentStore.Merge(new[] { Chapter("one") }, new[] { Chapter("two") }).Count);
    }

    [Fact]
    public async Task Identity_RenameAndCopy_KeepKey_ButSameSizeChangeDoesNot()
    {
        Directory.CreateDirectory(_directory);
        string original = Path.Combine(_directory, "original.bin");
        string renamed = Path.Combine(_directory, "renamed.bin");
        string copy = Path.Combine(_directory, "copy.bin");
        string cache = Path.Combine(_directory, "cache");
        await File.WriteAllBytesAsync(original, new byte[] { 1, 2, 3, 4 });
        string hash = await ChapterFileIdentity.ResolveAsync(original, cache);
        File.Move(original, renamed);
        Assert.Equal(hash, await ChapterFileIdentity.ResolveAsync(renamed, cache));
        File.Copy(renamed, copy);
        Assert.Equal(hash, await ChapterFileIdentity.ResolveAsync(copy, cache));
        DateTime writeTime = File.GetLastWriteTimeUtc(copy);
        await File.WriteAllBytesAsync(copy, new byte[] { 4, 3, 2, 1 });
        File.SetLastWriteTimeUtc(copy, writeTime);
        Assert.NotEqual(hash, await ChapterFileIdentity.ResolveAsync(copy, cache));
    }

    [Fact]
    public async Task Identity_Rename_ReusesCachedHash_AndContentEditInvalidatesIt()
    {
        if (!OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(_directory);
        string path = Path.Combine(_directory, "before.bin");
        string renamed = Path.Combine(_directory, "after.bin");
        string cache = Path.Combine(_directory, "identity");
        await File.WriteAllBytesAsync(path, new byte[] { 1, 2, 3, 4 });
        // USNのない環境では高速経路を使わず、既存の全体ハッシュへ戻る。
        if (FileChangeJournal.Capture(path) == null) return;
        string hash = await ChapterFileIdentity.ResolveAsync(path, cache);
        File.Move(path, renamed);
        Assert.Equal(hash, ChapterFileIdentity.TryGetCachedHash(renamed, cache));
        Assert.Equal(hash, await ChapterFileIdentity.ResolveAsync(renamed, cache));
        DateTime write = File.GetLastWriteTimeUtc(renamed);
        await File.WriteAllBytesAsync(renamed, new byte[] { 4, 3, 2, 1 });
        File.SetLastWriteTimeUtc(renamed, write);
        File.Move(renamed, path);
        Assert.Null(ChapterFileIdentity.TryGetCachedHash(path, cache));
        Assert.NotEqual(hash, await ChapterFileIdentity.ResolveAsync(path, cache));
    }

    [Fact]
    public async Task Identity_MissingJournalCheckpoint_DoesNotTrustRename()
    {
        Directory.CreateDirectory(_directory);
        string path = Path.Combine(_directory, "before.bin");
        string renamed = Path.Combine(_directory, "after.bin");
        string cache = Path.Combine(_directory, "identity");
        await File.WriteAllBytesAsync(path, new byte[] { 1, 2, 3 });
        await ChapterFileIdentity.ResolveAsync(path, cache);
        foreach (string file in Directory.GetFiles(cache, "*.json"))
        {
            var entry = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!;
            entry["Checkpoint"] = null;
            File.WriteAllText(file, entry.ToJsonString());
        }
        File.Move(path, renamed);
        Assert.Null(ChapterFileIdentity.TryGetCachedHash(renamed, cache));
    }

    [Fact]
    public async Task Identity_SameVolumeMove_ReusesCache_ButUnknownJournalDoesNot()
    {
        if (!OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(_directory);
        string path = Path.Combine(_directory, "before.bin");
        string folder = Path.Combine(_directory, "moved");
        Directory.CreateDirectory(folder);
        string moved = Path.Combine(folder, "after.bin");
        string cache = Path.Combine(_directory, "identity");
        await File.WriteAllBytesAsync(path, new byte[] { 1, 2, 3 });
        if (FileChangeJournal.Capture(path) == null) return;
        string hash = await ChapterFileIdentity.ResolveAsync(path, cache);
        File.Move(path, moved);
        Assert.Equal(hash, ChapterFileIdentity.TryGetCachedHash(moved, cache));
        foreach (string file in Directory.GetFiles(cache, "*.json"))
        {
            var entry = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!;
            entry["Checkpoint"]!["JournalId"] = 0;
            File.WriteAllText(file, entry.ToJsonString());
        }
        File.Move(moved, path);
        Assert.Null(ChapterFileIdentity.TryGetCachedHash(path, cache));
    }

    [Fact]
    public async Task Identity_Cancellation_DoesNotBlockNextJob()
    {
        Directory.CreateDirectory(_directory);
        string path = Path.Combine(_directory, "video.bin");
        await File.WriteAllBytesAsync(path, new byte[64]);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ChapterFileIdentity.ResolveAsync(path, _directory, cancelled.Token));
        Assert.Equal(64, (await ChapterFileIdentity.ResolveAsync(path, _directory)).Length);
    }

    [Fact]
    public void LegacyLogPaths_AreMatchedByExactOldKey()
    {
        Directory.CreateDirectory(_directory);
        string logs = Path.Combine(_directory, "logs");
        Directory.CreateDirectory(logs);
        string oldPath = Path.Combine(_directory, "old video.mp4");
        string hash = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(
            System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(oldPath).ToLowerInvariant()))).ToLowerInvariant();
        string saved = Path.Combine(_directory, hash + ".json");
        File.WriteAllText(saved, "[]");
        File.WriteAllText(Path.Combine(logs, "session.log"), $"[thumbnail] RequestForFile path={oldPath} duration=123.0");
        Assert.Equal(oldPath, ChapterLegacyDiscovery.FindSourcePaths(logs, _directory)[saved]);
    }

    [Fact]
    public void LegacyMarker_SuppressesMigratedData_ButNeverHidesNewRecoveryEdits()
    {
        string video = Path.Combine(_directory, "video.mp4");
        Assert.True(UserChapterStore.Save(video, new[] { Chapter() }, out _, _directory));
        UserChapterStore.MarkMigrated(video, Hash, UserChapterStore.GetRevision(video, _directory), _directory);
        Assert.False(UserChapterStore.HasSavedChapters(video, _directory));
        Assert.Empty(UserChapterStore.Load(video, 0, out _, _directory));
        // markerの削除に失敗しても、旧データのリビジョン変化で退避編集を検出する。
        string marker = Directory.GetFiles(_directory, "*.migrated").Single();
        string oldMarker = File.ReadAllText(marker);
        Assert.True(UserChapterStore.Save(video, new[] { Chapter("recovered") }, out _, _directory));
        File.WriteAllText(marker, oldMarker);
        Assert.True(UserChapterStore.HasSavedChapters(video, _directory));
        Assert.Equal("recovered", Assert.Single(UserChapterStore.Load(video, 0, out _, _directory)).Title);
        Assert.NotEmpty(Directory.GetFiles(_directory, "*.bak"));
    }

    [Fact]
    public void LegacyRawPathNormalization_KeepsOriginalFile()
    {
        Directory.CreateDirectory(_directory);
        string video = Path.Combine(_directory, "VIDEO.mp4");
        string rawHash = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(video))).ToLowerInvariant();
        string raw = Path.Combine(_directory, rawHash + ".json");
        File.WriteAllText(raw, "[{\"title\":\"original\",\"startTimeMs\":1000}]");
        Assert.Equal("original", Assert.Single(UserChapterStore.Load(video, 0, out _, _directory)).Title);
        Assert.True(File.Exists(raw));
    }

    [Fact]
    public void DeleteWhileIdentityPending_DoesNotRestoreContentChapters()
    {
        Store.Save(Hash, new[] { Chapter() }, null);
        var session = new ChapterPersistenceSession(true, _ => true, Store);
        session.Save(Array.Empty<ChapterInfo>());
        Assert.Empty(session.Resolve(Hash, Array.Empty<ChapterInfo>()));
        Assert.Single(Store.Load(Hash).Chapters); // 原本側も無断で消さず、競合として保持する。
    }

    [Fact]
    public void Migration_DoesNotMarkAnotherSessionsNewRevision()
    {
        string video = Path.Combine(_directory, "video.mp4");
        Assert.True(UserChapterStore.Save(video, new[] { Chapter("A") }, out _, _directory));
        var loaded = UserChapterStore.Load(video, 0, out _, out string? revision, _directory);
        var writer = new LegacyChapterWriter(video, revision, _directory);
        var session = new ChapterPersistenceSession(true, writer.Save, Store, writer.MarkMigrated);
        Assert.True(UserChapterStore.Save(video, new[] { Chapter("B") }, out _, _directory));
        Assert.Throws<IOException>(() => session.Resolve(Hash, loaded));
        Assert.True(UserChapterStore.HasSavedChapters(video, _directory));
        Assert.Equal("B", Assert.Single(UserChapterStore.Load(video, 0, out _, _directory)).Title);
        Assert.Equal("A", Assert.Single(Store.Load(Hash).Chapters).Title);
    }

    [Fact]
    public void ConcurrentLegacyRecovery_UsesSeparateFilesForEachSession()
    {
        string video = Path.Combine(_directory, "video.mp4");
        Assert.True(UserChapterStore.Save(video, new[] { Chapter("initial") }, out _, _directory));
        UserChapterStore.Load(video, 0, out _, out string? revision, _directory);
        var a = new LegacyChapterWriter(video, revision, _directory);
        var b = new LegacyChapterWriter(video, revision, _directory);
        Assert.True(UserChapterStore.Save(video, new[] { Chapter("external edit") }, out _, _directory));
        Assert.True(a.Save(new[] { Chapter("A") }));
        Assert.True(b.Save(new[] { Chapter("B") }));
        Assert.True(b.Save(new[] { Chapter("B latest") }));
        var recoveries = Directory.GetFiles(_directory, "recovery-*.json").Select(p => Store.Read(p).Chapters.Single().Title).ToArray();
        Assert.Equal(2, recoveries.Length);
        Assert.Contains("A", recoveries);
        Assert.Contains("B latest", recoveries);
        Assert.Equal("external edit", Assert.Single(UserChapterStore.Load(video, 0, out _, _directory)).Title);
        Assert.Equal(3, Store.GetImportCandidates().Count);
    }

    [Fact]
    public async Task IdentityJob_FileSwitch_DoesNotApplyCancelledOldResult()
    {
        Directory.CreateDirectory(_directory);
        string oldPath = Path.Combine(_directory, "old.bin");
        string newPath = Path.Combine(_directory, "new.bin");
        await File.WriteAllBytesAsync(oldPath, new byte[8 * 1024 * 1024]);
        await File.WriteAllBytesAsync(newPath, new byte[] { 1, 2 });
        using var oldSession = new CancellationTokenSource();
        bool appliedOld = false, appliedNew = false;
        var oldJob = ChapterIdentityJob.RunAsync(oldPath, oldSession.Token, _ => appliedOld = true, _directory);
        oldSession.Cancel();
        var newJob = ChapterIdentityJob.RunAsync(newPath, CancellationToken.None, _ => appliedNew = true, _directory);
        await Task.WhenAll(oldJob, newJob);
        Assert.False(appliedOld);
        Assert.True(appliedNew);
    }

    [Fact]
    public async Task Identity_CorruptCache_IsRecomputed()
    {
        Directory.CreateDirectory(_directory);
        string video = Path.Combine(_directory, "video.bin");
        string cache = Path.Combine(_directory, "cache");
        await File.WriteAllBytesAsync(video, new byte[] { 1, 2, 3 });
        string hash = await ChapterFileIdentity.ResolveAsync(video, cache);
        if (Directory.Exists(cache))
            foreach (string file in Directory.GetFiles(cache, "*.json")) File.WriteAllText(file, "broken");
        Assert.Equal(hash, await ChapterFileIdentity.ResolveAsync(video, cache));
    }

    [Fact]
    public void MigratedEmptySnapshot_CannotMarkLaterLegacyEdit()
    {
        string video = Path.Combine(_directory, "video.mp4");
        Assert.True(UserChapterStore.Save(video, new[] { Chapter("old") }, out _, _directory));
        string? originalRevision = UserChapterStore.GetRevision(video, _directory);
        UserChapterStore.MarkMigrated(video, Hash, originalRevision, _directory);
        Store.Save(Hash, Array.Empty<ChapterInfo>(), null);
        var snapshot = UserChapterStore.Load(video, 0, out _, out string? loadedRevision, _directory);
        Assert.Empty(snapshot);
        Assert.Equal(originalRevision, loadedRevision);
        Assert.True(UserChapterStore.Save(video, new[] { Chapter("new edit") }, out _, _directory));
        var writer = new LegacyChapterWriter(video, loadedRevision, _directory);
        var session = new ChapterPersistenceSession(false, writer.Save, Store, writer.MarkMigrated);
        Assert.Throws<IOException>(() => session.Resolve(Hash, snapshot));
        Assert.Equal("new edit", Assert.Single(UserChapterStore.Load(video, 0, out _, _directory)).Title);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }
}
