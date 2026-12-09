using MultiTrackPlayer.Core.Models;
using MultiTrackPlayer.Engine.Audio;
using MultiTrackPlayer.Engine.Utilities;
using System.Security.Cryptography;
using System.Text;

namespace MultiTrackPlayer.Tests.Audio;

public sealed class VideoAudioSettingsPersistenceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ensemble-audio-identity-" + Guid.NewGuid().ToString("N"));
    private VideoAudioSettingsStore Store => new(Path.Combine(_root, "settings"));
    private VideoAudioSettingsPersistence Open(string path) => new(path, [1, 2], [2], Store, Path.Combine(_root, "identity"));
    private string Create(string name, byte content)
    {
        Directory.CreateDirectory(_root);
        string path = Path.Combine(_root, name); File.WriteAllBytes(path, Enumerable.Repeat(content, 4096).ToArray()); return path;
    }

    [Fact]
    public async Task RenameAndCopyKeepSettingsWhileDifferentContentsDoNot()
    {
        string path = Create("original.bin", 1);
        var first = Open(path); await first.ResolveAsync();
        first.Session.SetVolume(1, 450); first.Session.SetMute(2, false); first.Flush();
        string moved = Path.Combine(_root, "renamed.bin"); File.Move(path, moved);
        var renamed = Open(moved); await renamed.ResolveAsync();
        Assert.Equal(450, renamed.Session.Snapshot()[1].VolumePercent);
        Assert.False(renamed.Session.Snapshot()[2].IsMuted);
        string copied = Path.Combine(_root, "copy.bin"); File.Copy(moved, copied);
        var copy = Open(copied); await copy.ResolveAsync();
        Assert.Equal(450, copy.Session.Snapshot()[1].VolumePercent);
        var different = Open(Create("different.bin", 2)); await different.ResolveAsync();
        Assert.Equal(100, different.Session.Snapshot()[1].VolumePercent);
        Assert.True(different.Session.Snapshot()[2].IsMuted);
    }

    [Fact]
    public async Task OlderIdentityCompletionCannotUndoNewerEdits()
    {
        string path = Create("video.bin", 3);
        var older = Open(path); older.Session.SetVolume(1, 200); older.Flush();
        var newer = Open(path); newer.Session.SetVolume(1, 600); await newer.ResolveAsync();
        await older.ResolveAsync();
        var reopened = Open(path); await reopened.ResolveAsync();
        Assert.Equal(600, reopened.Session.Snapshot()[1].VolumePercent);
    }

    [Fact]
    public async Task CloseBeforeIdentityKeepsPendingEditsForReopen()
    {
        string path = Create("video.bin", 4);
        var first = Open(path); first.Session.SetVolume(2, 700); first.Flush();
        var reopened = Open(path);
        Assert.Equal(700, reopened.Session.Snapshot()[2].VolumePercent);
        await reopened.ResolveAsync();
        var last = Open(path); await last.ResolveAsync();
        Assert.Equal(700, last.Session.Snapshot()[2].VolumePercent);
    }

    [Fact]
    public async Task ReplacedFileDoesNotReceiveOriginalPendingEdits()
    {
        string path = Create("video.bin", 5);
        var original = Open(path); original.Session.SetVolume(1, 900); original.Flush();
        File.Delete(path); Create("video.bin", 6);
        await Assert.ThrowsAsync<IOException>(() => original.ResolveAsync());
        original.Flush();
        var replacement = Open(path); await replacement.ResolveAsync();
        Assert.Equal(100, replacement.Session.Snapshot()[1].VolumePercent);
    }

    [Fact]
    public async Task LeavingUneditedVideoCancelsUnstartedIdentityWork()
    {
        var settings = Open(Create("video.bin", 7)); settings.EndSession();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => settings.ResolveAsync());
    }

    [Fact]
    public async Task LeavingEditedVideoStillFinishesItsOwnSave()
    {
        string path = Create("video.bin", 8);
        var settings = Open(path); settings.Session.SetVolume(1, 300); settings.Flush(); settings.EndSession();
        await settings.ResolveAsync();
        var reopened = Open(path); await reopened.ResolveAsync();
        Assert.Equal(300, reopened.Session.Snapshot()[1].VolumePercent);
    }

    [Fact]
    public async Task CachedIdentityRestoresSynchronouslyAndUneditedOpenDoesNotSaveDefaults()
    {
        string path = Create("video.bin", 9);
        var settings = Open(path); await settings.ResolveAsync();
        Assert.False(Directory.Exists(Store.DirectoryPath));
        settings.Session.SetVolume(1, 250); settings.Flush();
        var reopened = Open(path); var restoration = reopened.ResolveAsync();
        if (OperatingSystem.IsWindows()) Assert.True(restoration.IsCompletedSuccessfully);
        await restoration;
        Assert.Equal(250, reopened.Session.Snapshot()[1].VolumePercent);
        Assert.False(reopened.Session.HasChanges);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FinalFlushContentionKeepsEditsInIndependentRecovery(bool resolved)
    {
        string path = Create("video.bin", 10);
        var settings = Open(path);
        if (resolved) await settings.ResolveAsync();
        settings.Session.SetVolume(1, 810);
        string stamp = ChapterFileIdentity.GetVersionStamp(path);
        string key = "pending-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stamp)));
        string scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(Store.DirectoryPath).ToUpperInvariant() + key)));
        using var release = new ManualResetEventSlim();
        var locked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = Task.Factory.StartNew(() =>
        {
            using var mutex = new Mutex(false, "MultiTrackPlayer.AudioSettings." + scope);
            mutex.WaitOne(); locked.SetResult();
            try { release.Wait(); }
            finally { mutex.ReleaseMutex(); }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            await locked.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Throws<IOException>(() => settings.Flush());
            settings.EndSession();
            Assert.NotEmpty(Directory.GetFiles(Store.DirectoryPath, "*.recovery-*.json"));
        }
        finally { release.Set(); await holder.WaitAsync(TimeSpan.FromSeconds(5)); }
        var reopened = Open(path); await reopened.ResolveAsync();
        Assert.Equal(810, reopened.Session.Snapshot()[1].VolumePercent);
        settings.Flush();
        Assert.Empty(Directory.GetFiles(Store.DirectoryPath, "*.recovery-*.json"));
    }

    [Fact]
    public async Task LoadDoesNotObserveHalfConsolidatedRecoveryRecords()
    {
        const string hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        Store.Save(hash, new Dictionary<int, TrackAudioSettings> { [1] = new(100, false, 1, 0) });
        Store.SaveRecovery("stamp", hash, Guid.NewGuid(), new Dictionary<int, TrackAudioSettings> { [1] = new(810, false, 2, 0) });
        string key = "sha256-" + hash;
        string scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(Store.DirectoryPath).ToUpperInvariant() + key)));
        using var release = new ManualResetEventSlim();
        var locked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = Task.Factory.StartNew(() =>
        {
            using var mutex = new Mutex(false, "MultiTrackPlayer.AudioSettings." + scope);
            mutex.WaitOne(); locked.SetResult();
            try { release.Wait(); } finally { mutex.ReleaseMutex(); }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            await locked.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Throws<IOException>(() => Store.Load(hash));
        }
        finally { release.Set(); await holder.WaitAsync(TimeSpan.FromSeconds(5)); }
        Assert.Equal(810, Store.Load(hash)[1].VolumePercent);
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
