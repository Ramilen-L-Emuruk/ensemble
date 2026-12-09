using MultiTrackPlayer.Core.Models;

namespace MultiTrackPlayer.Tests.Audio;

public sealed class VideoAudioSettingsTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "ensemble-audio-test-" + Guid.NewGuid().ToString("N"));
    private const string Hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private VideoAudioSettingsStore Store => new(_directory);

    [Fact]
    public void UnsavedVideoUsesFolderMutesOrFirstTrackOnly()
    {
        var normal = new VideoAudioSettingsSession([1, 2, 3], null).Snapshot();
        Assert.False(normal[1].IsMuted); Assert.True(normal[2].IsMuted);
        Assert.All(normal.Values, v => Assert.Equal(100, v.VolumePercent));
        var folder = new VideoAudioSettingsSession([1, 2, 3], [1, 3]).Snapshot();
        Assert.True(folder[1].IsMuted); Assert.False(folder[2].IsMuted);
        Assert.All(new VideoAudioSettingsSession([1, 2], []).Snapshot().Values, v => Assert.False(v.IsMuted));
    }

    [Fact]
    public void SavedVideoOverridesFolderDefaultsAndKeepsAmplification()
    {
        var first = new VideoAudioSettingsSession([1, 2], [2]);
        first.SetVolume(1, 725); first.SetMute(2, false);
        Store.Save(Hash, first.Snapshot());
        var reopened = new VideoAudioSettingsSession([1, 2], [1, 2]);
        reopened.Restore(Store.Load(Hash));
        Assert.Equal(725, reopened.Snapshot()[1].VolumePercent);
        Assert.False(reopened.Snapshot()[1].IsMuted);
        Assert.False(reopened.Snapshot()[2].IsMuted);
        Assert.Empty(Store.Load(new string('b', 64)));
    }

    [Fact]
    public void EditsBeforeIdentityWinWithoutLosingUntouchedSavedFields()
    {
        var current = new VideoAudioSettingsSession([1, 2], null);
        current.SetVolume(1, 350);
        current.Restore(new Dictionary<int, TrackAudioSettings> { [1] = new(50, true, 1, 1), [2] = new(80, false, 1, 1) });
        Assert.Equal(350, current.Snapshot()[1].VolumePercent);
        Assert.True(current.Snapshot()[1].IsMuted);
        Assert.Equal(80, current.Snapshot()[2].VolumePercent);
        Assert.False(current.Snapshot()[2].IsMuted);
    }

    [Fact]
    public void PendingEditsSurviveRestartAndRetireOnlyAfterContentSave()
    {
        var first = new VideoAudioSettingsSession([1, 2], null);
        first.SetVolume(2, 1000);
        Store.SavePending("file-version", first.Snapshot());
        var restarted = new VideoAudioSettingsSession([1, 2], [1]);
        restarted.Restore(Store.LoadPending("file-version"), pending: true);
        Assert.Equal(1000, restarted.Snapshot()[2].VolumePercent);
        Assert.True(restarted.Snapshot()[1].IsMuted); // 未操作の一時記録でフォルダ既定を上書きしない
        Assert.Empty(Store.LoadPending("different-version"));
        var saved = Store.Save(Hash, restarted.Snapshot());
        Store.RetirePending("file-version", saved);
        Assert.Empty(Store.LoadPending("file-version"));
    }

    [Fact]
    public void OlderSessionCannotOverwriteNewerVolumeButCanSaveItsMute()
    {
        var older = new VideoAudioSettingsSession([1], null);
        older.SetVolume(1, 200); older.SetMute(1, true);
        var newer = new VideoAudioSettingsSession([1], null);
        newer.SetVolume(1, 500);
        Store.Save(Hash, newer.Snapshot()); Store.Save(Hash, older.Snapshot());
        var saved = Store.Load(Hash)[1];
        Assert.Equal(500, saved.VolumePercent); Assert.True(saved.IsMuted);
    }

    [Fact]
    public void OlderPendingDoesNotResurrectValuesAfterNewerContentSave()
    {
        var current = new VideoAudioSettingsSession([1], null);
        current.Restore(new Dictionary<int, TrackAudioSettings> { [1] = new(200, false, 1, 0) }, pending: true);
        current.Restore(new Dictionary<int, TrackAudioSettings> { [1] = new(400, true, 2, 2) });
        Assert.Equal(400, current.Snapshot()[1].VolumePercent);
        Assert.True(current.Snapshot()[1].IsMuted);
    }

    [Fact]
    public void RetiringOldSnapshotDoesNotDeleteNewerPendingEdits()
    {
        Store.SavePending("stamp", new Dictionary<int, TrackAudioSettings> { [1] = new(200, false, 1, 0) });
        Store.SavePending("stamp", new Dictionary<int, TrackAudioSettings> { [1] = new(300, false, 2, 0) });
        Store.RetirePending("stamp", new Dictionary<int, TrackAudioSettings> { [1] = new(200, false, 1, 0) });
        Assert.Equal(300, Store.LoadPending("stamp")[1].VolumePercent);
    }

    [Fact]
    public void CorruptContentRemainsIntactWhenSavingFails()
    {
        Directory.CreateDirectory(_directory);
        string path = Path.Combine(_directory, "sha256-" + Hash + ".json");
        File.WriteAllText(path, "broken");
        Assert.ThrowsAny<Exception>(() => Store.Save(Hash, new Dictionary<int, TrackAudioSettings> { [1] = new(200, false, 1, 0) }));
        Assert.Equal("broken", File.ReadAllText(path));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1001)]
    [InlineData(double.NaN)]
    public void InvalidVolumeIsRejected(double value)
        => Assert.Throws<ArgumentOutOfRangeException>(() => new VideoAudioSettingsSession([1], null).SetVolume(1, value));

    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }
}
