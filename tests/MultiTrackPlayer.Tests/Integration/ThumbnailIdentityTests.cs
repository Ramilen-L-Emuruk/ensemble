using MultiTrackPlayer.Core.Models;
using MultiTrackPlayer.Engine.Thumbnails;
using MultiTrackPlayer.Engine.Utilities;

namespace MultiTrackPlayer.Tests.Integration;

[Collection(ProcessWideStateCollection.Name)]
public sealed class ThumbnailIdentityTests : IClassFixture<TestMediaFixture>, IDisposable
{
    private readonly TestMediaFixture _media;
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "ensemble-thumb-integration-" + Guid.NewGuid().ToString("N"));
    public ThumbnailIdentityTests(TestMediaFixture media) => _media = media;

    [Fact]
    public async Task SamePathSameDurationLegacyImage_IsRegeneratedBeforeContentRegistration()
    {
        Directory.CreateDirectory(_directory);
        string cache = Path.Combine(_directory, "cache");
        string identity = Path.Combine(_directory, "identity");
        Directory.CreateDirectory(cache);
        var paths = ThumbnailCacheStore.GetCachePaths(_media.SmallGopVideo, cache);
        byte[] unrelated = { 1, 2, 3, 4 };
        File.WriteAllBytes(paths.JpgPath, unrelated);
        var old = new ThumbnailSheet(paths.JpgPath, 1, 1, 160, 90, 1, 1, 6) { IsComplete = true };
        ThumbnailCacheStore.SaveIndex(old, directory: cache);
        var service = new ThumbnailCacheService(cache, identity);
        var complete = new TaskCompletionSource<ThumbnailSheet>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.ThumbnailsReady += (_, update) =>
        {
            if (update.Sheet is { IsComplete: true } sheet && Path.GetFileName(sheet.SheetPath).StartsWith("sha256-")) complete.TrySetResult(sheet);
        };
        try
        {
            service.RequestForFile(_media.SmallGopVideo, TimeSpan.FromSeconds(6), 320, 180);
            var saved = await complete.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.False(File.ReadAllBytes(saved.SheetPath).SequenceEqual(unrelated));
            Assert.True(File.Exists(paths.JpgPath));
            Assert.Null(ThumbnailCacheStore.Load(_media.SmallGopVideo, out _, cache));
            string hash = await ChapterFileIdentity.ResolveAsync(_media.SmallGopVideo, identity);
            Assert.NotNull(ThumbnailCacheStore.LoadContent(hash, out _, cache));
        }
        finally { service.Cancel(); }
    }

    public void Dispose()
    {
        // ワーカー終了直後の一時画像削除と競合しても、テスト自身のディレクトリだけを扱う。
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }
}
