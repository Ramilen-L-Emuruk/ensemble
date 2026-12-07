using MultiTrackPlayer.Core.Models;
using MultiTrackPlayer.Engine.Diagnostics;

namespace MultiTrackPlayer.Engine.Utilities;

/// <summary>ネイティブ処理のunsafeコンテキストから非同期識別を分離し、呼出元の操作スレッドへ戻す。</summary>
internal static class ChapterIdentityJob
{
    public static async Task RunAsync(string path, CancellationToken token, Action<string> apply, string? cacheDirectory = null)
    {
        try
        {
            string hash = await Task.Run(() => ChapterFileIdentity.ResolveAsync(path, cacheDirectory, token), token);
            if (!token.IsCancellationRequested) apply(hash);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { DiagnosticLog.WriteFatal("chapter", $"内容識別・移行に失敗（既存データを保持）: {ex}"); }
    }
}
