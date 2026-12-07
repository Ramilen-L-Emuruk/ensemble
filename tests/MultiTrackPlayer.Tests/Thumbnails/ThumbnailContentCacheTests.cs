using MultiTrackPlayer.Core.Models;

namespace MultiTrackPlayer.Tests.Thumbnails;

public sealed class ThumbnailContentCacheTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "ensemble-thumb-test-" + Guid.NewGuid().ToString("N"));
    private const string Hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private ThumbnailSheet Source(string? path = null)
    {
        Directory.CreateDirectory(_directory);
        path ??= Path.Combine(_directory, "generated.jpg");
        File.WriteAllBytes(path, new byte[] { 1, 2, 3, 4 });
        return new(path, 1, 1, 160, 90, 1, 1, 10) { IsComplete = true };
    }

    [Fact]
    public void ContentCache_UsesSameKeyAfterSourceRename()
    {
        var source = Source();
        var saved = ThumbnailCacheStore.SaveContent(source, Hash, directory: _directory);
        File.Move(source.SheetPath, Path.Combine(_directory, "renamed.jpg"));
        var loaded = ThumbnailCacheStore.LoadContent(Hash.ToUpperInvariant(), out var error, _directory);
        Assert.Null(error);
        Assert.NotNull(loaded);
        Assert.Equal(saved.SheetPath, loaded.SheetPath);
        Assert.True(loaded.IsComplete);
    }

    [Fact]
    public void DifferentContent_DoesNotReuseOldCache()
    {
        var source = Source();
        ThumbnailCacheStore.SaveContent(source, Hash, directory: _directory);
        Assert.Null(ThumbnailCacheStore.LoadContent(new string('b', 64), out _, _directory));
    }

    [Fact]
    public void LegacyMigration_PreservesOriginal_AndStopsUncheckedPathReuse()
    {
        string video = Path.Combine(_directory, "video.mp4");
        var paths = ThumbnailCacheStore.GetCachePaths(video, _directory);
        var source = Source(paths.JpgPath);
        ThumbnailCacheStore.SaveIndex(source, directory: _directory);
        Assert.NotNull(ThumbnailCacheStore.Load(video, out _, _directory));
        ThumbnailCacheStore.SaveContent(source, Hash, video, _directory);
        Assert.True(File.Exists(paths.JpgPath));
        Assert.True(File.Exists(paths.JsonPath));
        Assert.Null(ThumbnailCacheStore.Load(video, out _, _directory));
        Assert.NotNull(ThumbnailCacheStore.LoadContent(Hash, out _, _directory));
    }

    [Fact]
    public void ImageIndexMismatch_IsRejectedAndRegenerated()
    {
        var saved = ThumbnailCacheStore.SaveContent(Source(), Hash, directory: _directory);
        File.WriteAllBytes(saved.SheetPath, new byte[] { 9 });
        Assert.Null(ThumbnailCacheStore.LoadContent(Hash, out var error, _directory));
        Assert.NotNull(error);
        ThumbnailCacheStore.SaveContent(Source(), Hash, directory: _directory);
        Assert.NotNull(ThumbnailCacheStore.LoadContent(Hash, out _, _directory));
    }

    [Fact]
    public void IncompleteSheet_IsNotPersisted()
    {
        Assert.Throws<InvalidDataException>(() => ThumbnailCacheStore.SaveContent(Source() with { IsComplete = false }, Hash, directory: _directory));
        Assert.Null(ThumbnailCacheStore.LoadContent(Hash, out _, _directory));
    }

    [Fact]
    public void InvalidIndex_IsRejected()
    {
        var saved = ThumbnailCacheStore.SaveContent(Source(), Hash, directory: _directory);
        string path = Path.ChangeExtension(saved.SheetPath, ".json");
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"columns\":1", "\"columns\":0"));
        Assert.Null(ThumbnailCacheStore.LoadContent(Hash, out var error, _directory));
        Assert.NotNull(error);
    }

    [Fact]
    public void PreviousToneMappingCache_IsRegeneratedWithoutDeletingSource()
    {
        var saved=ThumbnailCacheStore.SaveContent(Source(),Hash,directory:_directory);
        string index=Path.ChangeExtension(saved.SheetPath,".json");
        File.WriteAllText(index,File.ReadAllText(index).Replace("\"colorConversionVersion\":2","\"colorConversionVersion\":1"));
        Assert.Null(ThumbnailCacheStore.LoadContent(Hash,out _,_directory));
        Assert.True(File.Exists(saved.SheetPath));
        ThumbnailCacheStore.SaveContent(Source(),Hash,directory:_directory);
        Assert.NotNull(ThumbnailCacheStore.LoadContent(Hash,out _,_directory));
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }
}
