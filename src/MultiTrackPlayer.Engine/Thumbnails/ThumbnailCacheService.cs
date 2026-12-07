using MultiTrackPlayer.Core.Models;
using MultiTrackPlayer.Engine.Diagnostics;
using MultiTrackPlayer.Engine.Utilities;

namespace MultiTrackPlayer.Engine.Thumbnails;

public sealed record ThumbnailCacheUpdate(long RequestId, string FilePath, ThumbnailSheet? Sheet);

/// <summary>内容キーの照合と生成を並行し、切替済みファイルの通知を世代で排除する。</summary>
public sealed class ThumbnailCacheService
{
    private const int DefaultTileWidth = 160;
    private readonly string? _cacheDirectory;
    private readonly string? _identityCacheDirectory;
    private CancellationTokenSource? _cts;
    private long _requestId;
    public long CurrentRequestId => Interlocked.Read(ref _requestId);
    public event EventHandler<ThumbnailCacheUpdate>? ThumbnailsReady;

    public ThumbnailCacheService(string? cacheDirectory = null, string? identityCacheDirectory = null)
    {
        _cacheDirectory = cacheDirectory;
        _identityCacheDirectory = identityCacheDirectory;
    }

    public void Cancel()
    {
        _cts?.Cancel();
        Interlocked.Increment(ref _requestId);
    }

    public void RequestForFile(string filePath, TimeSpan duration, int mediaWidth, int mediaHeight)
    {
        DiagnosticLog.Write("thumbnail", $"RequestForFile path={filePath} duration={duration.TotalSeconds:F1} w={mediaWidth} h={mediaHeight}");
        _cts?.Cancel();
        // 実行中の処理が参照するため、切替元のCTSをここでDisposeしない。
        var cts = new CancellationTokenSource();
        _cts = cts;
        long request = Interlocked.Increment(ref _requestId);
        string version;
        try { version = ChapterFileIdentity.GetVersionStamp(filePath); }
        catch (Exception ex)
        {
            DiagnosticLog.Write("thumbnail", $"動画の変更情報を取得できない: {ex.Message}");
            Publish(request, filePath, null, cts.Token);
            return;
        }
        var legacy = ThumbnailCacheStore.Load(filePath, out string? error, _cacheDirectory);
        if (error != null) DiagnosticLog.Write("thumbnail", $"旧キャッシュ読込失敗: {error}");
        if (legacy != null && legacy.SourceDurationSeconds != duration.TotalSeconds) legacy = null;
        if (legacy != null) Publish(request, filePath, legacy, cts.Token);
        if (duration <= TimeSpan.Zero || mediaWidth <= 0 || mediaHeight <= 0)
        {
            Publish(request, filePath, null, cts.Token);
            return;
        }
        _ = Task.Run(() => ResolveAndGenerateAsync(request, filePath, version, duration.TotalSeconds, mediaWidth, mediaHeight, cts.Token));
    }

    private async Task ResolveAndGenerateAsync(long request, string filePath, string version, double duration, int width, int height,
        CancellationToken token)
    {
        using var generationCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        string working = Path.Combine(Path.GetTempPath(), "ensemble-thumbnail-" + Guid.NewGuid().ToString("N") + ".jpg");
        Task<ThumbnailSheet?>? generation = null;
        try
        {
            string? knownHash = ChapterFileIdentity.TryGetCachedHash(filePath, _identityCacheDirectory);
            if (knownHash != null && ChapterFileIdentity.GetVersionStamp(filePath) == version)
            {
                var known = ThumbnailCacheStore.LoadContent(knownHash, out _, _cacheDirectory);
                if (known != null)
                {
                    Publish(request, filePath, known, token);
                    return;
                }
            }
            var identity = knownHash == null ? ChapterFileIdentity.ResolveAsync(filePath, _identityCacheDirectory, token) : Task.FromResult(knownHash);
            // 旧パスの画像と現在動画の内容一致は証明できないため、登録用には必ず現動画から生成する。
            generation = Task.Run(() =>
                {
                    var result = ThumbnailGenerator.Generate(filePath, working, duration, width, height,
                        DefaultTileWidth, generationCancellation.Token,
                        onProgress: partial => Publish(request, filePath, partial, generationCancellation.Token));
                    if (result != null) Publish(request, filePath, result, generationCancellation.Token);
                    return result;
                });
            string hash = await identity.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (ChapterFileIdentity.GetVersionStamp(filePath) != version) throw new IOException("識別待ち中に動画が変更された");
            var cached = ThumbnailCacheStore.LoadContent(hash, out string? error, _cacheDirectory);
            if (error != null) DiagnosticLog.Write("thumbnail", $"内容キャッシュ読込失敗: {error}");
            if (cached != null)
            {
                generationCancellation.Cancel();
                if (generation != null)
                {
                    try { await generation.ConfigureAwait(false); }
                    catch (Exception ex) { DiagnosticLog.Write("thumbnail", $"既存キャッシュ使用、生成終了時: {ex.Message}"); }
                }
                Publish(request, filePath, cached, token);
                return;
            }
            ThumbnailSheet? sheet = await generation.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (sheet == null) throw new IOException("サムネイル生成に失敗した");
            if (ChapterFileIdentity.GetVersionStamp(filePath) != version) throw new IOException("生成中に動画が変更された");
            var saved = ThumbnailCacheStore.SaveContent(sheet, hash, filePath, _cacheDirectory);
            Publish(request, filePath, saved, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                generationCancellation.Cancel();
                if (generation != null)
                {
                    try { await generation.ConfigureAwait(false); }
                    catch (Exception stopped) { DiagnosticLog.Write("thumbnail", $"失敗後の生成終了: {stopped.Message}"); }
                }
                Publish(request, filePath, null, token);
                DiagnosticLog.WriteFatal("thumbnail", $"内容識別・サムネイル保存に失敗（既存キャッシュは保持）: {ex}");
            }
        }
        finally
        {
            generationCancellation.Cancel();
            if (generation != null)
            {
                try { await generation.ConfigureAwait(false); }
                catch (Exception ex) { DiagnosticLog.Write("thumbnail", $"生成終了時: {ex.Message}"); }
            }
            try { File.Delete(working); } catch { }
        }
    }

    private void Publish(long request, string path, ThumbnailSheet? sheet, CancellationToken token)
    {
        if (!token.IsCancellationRequested && request == CurrentRequestId)
            ThumbnailsReady?.Invoke(this, new(request, path, sheet));
    }
}
