using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MultiTrackPlayer.Core.Models;

/// <summary>
/// ユーザーが手で追加したチャプターを動画ファイルごとに %APPDATA% へ保存する。
/// 保存先は動画のフルパスから導いたハッシュ名の JSON 1 ファイル。
/// 書き込みは一時ファイル経由で差し替えるため、途中で異常終了しても既存のファイルは壊れない。
/// </summary>
public class UserChapterStore
{
    private static readonly string StorageDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                     "MultiTrackPlayer", "chapters");

    /// <summary>チャプタータイトルとして保存を許す最大文字数。</summary>
    private const int MaxTitleLength = 500;

    public static bool HasSavedChapters(string filePath, string? directory = null) =>
        !IsMigrated(filePath, directory, out _) && (File.Exists(GetJsonPath(filePath, directory)) || File.Exists(GetJsonPathForKey(filePath, directory)));

    private static bool IsMigrated(string filePath, string? directory, out string? revision)
    {
        revision = null;
        try
        {
            var marker = JsonSerializer.Deserialize<MigrationMarker>(File.ReadAllText(GetJsonPath(filePath, directory) + ".migrated"));
            if (marker != null && marker.Hash.Length == 64 && marker.Hash.All(Uri.IsHexDigit)
                && marker.LegacyRevision == LegacyRevision(filePath, directory))
            {
                // 空一覧に対応するのはこのmarkerの旧リビジョン。後から読み直した値を混ぜない。
                revision = marker.LegacyRevision;
                return true;
            }
            return false;
        }
        catch { return false; }
    }

    public static void MarkMigrated(string filePath, string hash, string? expectedRevision, string? directory = null)
    {
        using var mutex = CreateMutex(filePath, directory);
        if (!TryAcquire(mutex)) throw new IOException("別の操作が旧チャプターを保存中");
        try
        {
        if (LegacyRevision(filePath, directory) != expectedRevision) throw new IOException("移行中に旧チャプターが編集された");
        Directory.CreateDirectory(directory ?? StorageDir);
        string marker = GetJsonPath(filePath, directory) + ".migrated";
        string temp = marker + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllText(temp, JsonSerializer.Serialize(new MigrationMarker(hash, expectedRevision))); File.Move(temp, marker, true); }
        finally { TryDelete(temp); }
        }
        finally { mutex.ReleaseMutex(); }
    }

    private static Mutex CreateMutex(string filePath, string? directory) => new(false, "MultiTrackPlayer.LegacyChapters." +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(GetJsonPath(filePath, directory)))));
    private static bool TryAcquire(Mutex mutex)
    {
        try { return mutex.WaitOne(0); }
        catch (AbandonedMutexException) { return true; }
    }

    public static string? GetRevision(string filePath, string? directory = null) => LegacyRevision(filePath, directory);

    public static bool SaveChecked(string filePath, IReadOnlyList<ChapterInfo> chapters, string? expectedRevision,
        string recoveryId, out string? revision, out bool recovered, out string? error, string? directory = null)
    {
        revision = expectedRevision;
        recovered = false;
        error = null;
        using var mutex = CreateMutex(filePath, directory);
        bool owned = TryAcquire(mutex);
        try
        {
            if (owned && LegacyRevision(filePath, directory) == expectedRevision)
            {
                if (!Save(filePath, chapters, out error, directory)) return false;
                revision = LegacyRevision(filePath, directory);
                return true;
            }
            recovered = true;
            string path = Path.Combine(directory ?? StorageDir,
                $"recovery-{Path.GetFileNameWithoutExtension(GetJsonPath(filePath, directory))}-{recoveryId}.json");
            Directory.CreateDirectory(directory ?? StorageDir);
            string json = JsonSerializer.Serialize(chapters.Where(c => c.IsUserDefined).OrderBy(c => c.StartTime)
                .Select(c => new UserChapterEntry { Title = Truncate(c.Title), StartTimeMs = (long)c.StartTime.TotalMilliseconds }),
                new JsonSerializerOptions { WriteIndented = true });
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try { File.WriteAllText(temp, json, Encoding.UTF8); File.Move(temp, path, true); }
            finally { TryDelete(temp); }
            return true;
        }
        catch (Exception ex) { error = ex.Message; return false; }
        finally { if (owned) mutex.ReleaseMutex(); }
    }

    private sealed record MigrationMarker(string Hash, string? LegacyRevision);
    private static string? LegacyRevision(string filePath, string? directory)
    {
        string path = GetJsonPath(filePath, directory);
        if (!File.Exists(path)) path = GetJsonPathForKey(filePath, directory);
        return File.Exists(path) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) : null;
    }

    /// <param name="error">
    /// 読み込めなかった場合にその理由が入る。読み込めた場合・保存ファイルが無い場合は null。
    /// このプロジェクトは依存を持たないためロガーを呼べない。理由は呼び出し側で記録すること。
    /// </param>
    public static IReadOnlyList<ChapterInfo> Load(string filePath, int existingCount, out string? error, string? directory = null)
        => Load(filePath, existingCount, out error, out _, directory);

    public static IReadOnlyList<ChapterInfo> Load(string filePath, int existingCount, out string? error, out string? revision, string? directory = null)
    {
        error = null;
        revision = null;
        if (IsMigrated(filePath, directory, out string? migratedRevision))
        {
            revision = migratedRevision;
            return Array.Empty<ChapterInfo>();
        }
        var path = ResolveExistingPath(filePath, directory);
        if (path == null) return Array.Empty<ChapterInfo>();

        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            revision = Convert.ToHexString(SHA256.HashData(bytes));
            var json = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
            var entries = JsonSerializer.Deserialize<List<UserChapterEntry>>(json)
                          ?? new List<UserChapterEntry>();

            return entries
                // startTimeMs が欠落・型不一致だと System.Text.Json は既定値 0 を割り当てて完走するため、
                // 「先頭に積み上がった複数チャプター」として現れる。負値ともども取り除く
                .Where(e => e.StartTimeMs >= 0)
                .Select((e, i) => new ChapterInfo(
                    existingCount + i,
                    Truncate(e.Title) ?? $"Chapter {existingCount + i + 1}",
                    TimeSpan.FromMilliseconds(e.StartTimeMs),
                    IsUserDefined: true))
                .ToList();
        }
        catch (Exception ex)
        {
            // 壊れたファイルをそのまま残すと、次にユーザーが 1 件追加して保存した時点で
            // ファイル全体が上書きされ、元の内容を永久に失う。退避してから空として扱う
            error = $"{path}: {ex.Message}";
            TryBackupUnreadableFile(path);
            return Array.Empty<ChapterInfo>();
        }
    }

    /// <summary>チャプターを保存する。</summary>
    /// <param name="error">保存できなかった場合にその理由が入る。成功時は null。</param>
    /// <returns>保存できた場合 true。失敗した場合 false（既存のファイルは保持される）。</returns>
    public static bool Save(string filePath, IEnumerable<ChapterInfo> userChapters, out string? error, string? directory = null)
    {
        error = null;
        var entries = userChapters
            .Where(c => c.IsUserDefined)
            .OrderBy(c => c.StartTime)
            .Select(c => new UserChapterEntry
            {
                Title = Truncate(c.Title),
                StartTimeMs = (long)c.StartTime.TotalMilliseconds
            })
            .ToList();

        var path = GetJsonPath(filePath, directory);
        var tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(directory ?? StorageDir);
            var json = JsonSerializer.Serialize(entries, new JsonSerializerOptions { WriteIndented = true });
            // 直接上書きすると、書き込み途中の強制終了・ディスクフルで空や壊れた JSON が残る。
            // 一時ファイルへ書き切ってから差し替えることで、既存ファイルは常に読める状態を保つ
            File.WriteAllText(tempPath, json, Encoding.UTF8);
            if (File.Exists(path)) File.Copy(path, path + ".bak", overwrite: true);
            File.Move(tempPath, path, overwrite: true);
            // 識別失敗・競合時の退避を再び読めるようにする。旧形式の原本も削除しない。
            TryDelete(path + ".migrated");
            return true;
        }
        catch (Exception ex)
        {
            error = $"{path}: {ex.Message}";
            TryDelete(tempPath);
            return false;
        }
    }

    /// <summary>読み込むべき既存ファイルのパスを返す。無ければ null。</summary>
    private static string? ResolveExistingPath(string filePath, string? directory)
    {
        var path = GetJsonPath(filePath, directory);
        if (File.Exists(path)) return path;

        // パス表記の正規化を導入する前のバージョンで保存されたファイルがあれば引き継ぐ
        var legacyPath = GetJsonPathForKey(filePath, directory);
        if (legacyPath == path || !File.Exists(legacyPath)) return null;

        try
        {
            File.Copy(legacyPath, path);
            return path;
        }
        catch
        {
            // 別プロセス／別スレッドが先に移行を終えていた場合は、そちらの結果を使う。
            // 存在しない legacyPath を返すと「読み込み失敗」と誤って記録されてしまう
            return File.Exists(path) ? path : legacyPath;
        }
    }

    private static string GetJsonPath(string filePath, string? directory) => GetJsonPathForKey(NormalizeKey(filePath), directory);

    /// <summary>
    /// 同じ動画を指していても、相対/絶対・大文字小文字の違いで別ファイル扱いになるのを防ぐ。
    /// （D&D・コマンドライン引数・IPC で表記が変わりうる）
    /// </summary>
    private static string NormalizeKey(string filePath)
    {
        try { return Path.GetFullPath(filePath).ToLowerInvariant(); }
        catch { return filePath.ToLowerInvariant(); }
    }

    private static string GetJsonPathForKey(string key, string? directory)
    {
        var hash = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(key))).ToLower();
        return Path.Combine(directory ?? StorageDir, $"{hash}.json");
    }

    private static string? Truncate(string? title)
        => title != null && title.Length > MaxTitleLength ? title[..MaxTitleLength] : title;

    private static void TryBackupUnreadableFile(string path)
    {
        try { File.Move(path, path + ".bak", overwrite: true); }
        catch { /* 退避できなくても再生機能は止めない */ }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { /* 一時ファイルが残っても次回の保存で上書きされる */ }
    }

    private class UserChapterEntry
    {
        [JsonPropertyName("title")]
        public string? Title { get; set; }
        [JsonPropertyName("startTimeMs")]
        public long StartTimeMs { get; set; }
    }
}
