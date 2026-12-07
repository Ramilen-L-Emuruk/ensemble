using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MultiTrackPlayer.Core.Models;

/// <summary>
/// シークバーサムネイルのスプライトシートを %APPDATA%\MultiTrackPlayer\thumbnails に永続化する。
/// 内容SHA-256を主キーとし、旧パスMD5は既存キャッシュの取り込みに使う。
/// 合計サイズが上限を超えたら、最終アクセスが古いものから削除する（LRU）。
/// </summary>
public static class ThumbnailCacheStore
{
    private const long MaxTotalCacheBytes = 500L * 1024 * 1024;

    private static readonly string StorageDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                     "MultiTrackPlayer", "thumbnails");

    public static (string JpgPath, string JsonPath) GetCachePaths(string filePath, string? directory = null)
    {
        var hash = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(filePath))).ToLower();
        return (Path.Combine(directory ?? StorageDir, $"{hash}.jpg"), Path.Combine(directory ?? StorageDir, $"{hash}.json"));
    }

    public static (string JpgPath, string JsonPath) GetContentPaths(string hash, string? directory = null)
    {
        if (hash.Length != 64 || !hash.All(Uri.IsHexDigit)) throw new ArgumentException("Invalid SHA-256", nameof(hash));
        string path = Path.Combine(directory ?? StorageDir, "sha256-" + hash.ToLowerInvariant());
        return (path + ".jpg", path + ".json");
    }

    public static ThumbnailSheet? LoadContent(string hash, out string? error, string? directory = null)
    {
        var paths = GetContentPaths(hash, directory);
        return LoadPair(paths.JpgPath, paths.JsonPath, hash.ToLowerInvariant(), out error);
    }

    public static void EnsureStorageDir() => Directory.CreateDirectory(StorageDir);

    /// <summary>キャッシュを読み込む。読めなければ null を返す（呼び出し側が作り直す）。</summary>
    /// <param name="error">読み込みに失敗した理由。キャッシュが無い場合は null（異常ではない）。
    /// このプロジェクトの Core は診断ログへ依存しないため、記録は呼び出し側に委ねる。</param>
    public static ThumbnailSheet? Load(string filePath, out string? error, string? directory = null)
    {
        var (jpgPath, jsonPath) = GetCachePaths(filePath, directory);
        return LoadPair(jpgPath, jsonPath, null, out error);
    }

    private static ThumbnailSheet? LoadPair(string jpgPath, string jsonPath, string? hash, out string? error)
    {
        error = null;
        if (!File.Exists(jpgPath) || !File.Exists(jsonPath)) return null;

        try
        {
            var json = File.ReadAllText(jsonPath, Encoding.UTF8);
            var entry = JsonSerializer.Deserialize<ThumbnailSheetEntry>(json);
            if (entry?.ColorConversionVersion != 2) return null;
            if (hash == null && entry?.Retired == true) return null;
            // 移行済みの旧パスキャッシュは、内容キーが検証されるまで再使用しない。
            if (entry?.ContentHash != hash) return null;
            if (entry?.ImageHash != null && !string.Equals(entry.ImageHash,
                Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(jpgPath))), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("サムネイル画像とインデックスが一致しない");
            if (entry == null)
            {
                // 中身が JSON の null だと例外は飛ばない。理由を返さないと
                // キャッシュ未生成と区別できず、記録が残らない
                error = "キャッシュインデックスの中身が空";
                return null;
            }
            if (entry.Columns <= 0 || entry.Rows <= 0 || entry.TileWidth <= 0 || entry.TileHeight <= 0 || entry.Count <= 0 ||
                entry.Count > (long)entry.Columns * entry.Rows || !double.IsFinite(entry.SampleIntervalSeconds) || entry.SampleIntervalSeconds <= 0 ||
                !double.IsFinite(entry.SourceDurationSeconds) || entry.SourceDurationSeconds <= 0 || (hash != null && entry.ImageHash == null))
                throw new InvalidDataException("サムネイルのインデックスが不正");

            Touch(jpgPath, jsonPath);
            return new ThumbnailSheet(jpgPath, entry.Columns, entry.Rows, entry.TileWidth,
                entry.TileHeight, entry.Count, entry.SampleIntervalSeconds, entry.SourceDurationSeconds) { IsComplete = true };
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }

    /// <summary>ジェネレーターが JPEG 本体を書き終えた後、インデックスJSONを保存してキャッシュ上限を適用する。</summary>
    public static void SaveIndex(ThumbnailSheet sheet, string? contentHash = null, string? directory = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(sheet.SheetPath)!);
        var jsonPath = Path.ChangeExtension(sheet.SheetPath, ".json");
        var entry = new ThumbnailSheetEntry
        {
            ColorConversionVersion = 2,
            ContentHash = contentHash,
            ImageHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(sheet.SheetPath))),
            Columns = sheet.Columns,
            Rows = sheet.Rows,
            TileWidth = sheet.TileWidth,
            TileHeight = sheet.TileHeight,
            Count = sheet.Count,
            SampleIntervalSeconds = sheet.SampleIntervalSeconds,
            SourceDurationSeconds = sheet.SourceDurationSeconds
        };
        string temp = jsonPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllText(temp, JsonSerializer.Serialize(entry), Encoding.UTF8); File.Move(temp, jsonPath, true); }
        finally { try { File.Delete(temp); } catch { } }

        EvictIfOverBudget(directory);
    }

    public static ThumbnailSheet SaveContent(ThumbnailSheet source, string hash, string? legacyFilePath = null, string? directory = null)
    {
        if (!source.IsComplete) throw new InvalidDataException("未完成のサムネイルは内容キャッシュに登録しない");
        hash = hash.ToLowerInvariant();
        var paths = GetContentPaths(hash, directory);
        Directory.CreateDirectory(Path.GetDirectoryName(paths.JpgPath)!);
        using var mutex = new Mutex(false, "MultiTrackPlayer.Thumbnail." + hash.ToLowerInvariant());
        bool owned;
        try { owned = mutex.WaitOne(0); }
        catch (AbandonedMutexException) { owned = true; }
        if (!owned) throw new IOException("別プロセスがサムネイルを保存中");
        try
        {
            var existing = LoadContent(hash, out _, directory);
            var result = source with { SheetPath = paths.JpgPath, IsComplete = true };
            if (existing == null)
            {
                string temp = paths.JpgPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try { File.Copy(source.SheetPath, temp); File.Move(temp, paths.JpgPath, true); }
                finally { try { File.Delete(temp); } catch { } }
                SaveIndex(result, hash, directory);
            }
            else result = existing;
            if (legacyFilePath != null)
            {
                var legacyPaths = GetCachePaths(legacyFilePath, directory);
                // 旧画像との一致は保証しない。原本は残し、未検証のパスキャッシュとしての利用だけを終了する。
                try
                {
                    if (File.Exists(legacyPaths.JsonPath))
                    {
                        var legacy = JsonSerializer.Deserialize<ThumbnailSheetEntry>(File.ReadAllText(legacyPaths.JsonPath, Encoding.UTF8));
                        if (legacy != null)
                        {
                            legacy.Retired = true;
                            string temp = legacyPaths.JsonPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                            try { File.WriteAllText(temp, JsonSerializer.Serialize(legacy), Encoding.UTF8); File.Move(temp, legacyPaths.JsonPath, true); }
                            finally { try { File.Delete(temp); } catch { } }
                        }
                    }
                }
                catch { /* 内容キャッシュは保存済み。旧キャッシュの利用終了記録の失敗で無効にしない。 */ }
            }
            return result;
        }
        finally { mutex.ReleaseMutex(); }
    }

    private static void Touch(string jpgPath, string jsonPath)
    {
        try
        {
            var now = DateTime.UtcNow;
            File.SetLastWriteTimeUtc(jpgPath, now);
            File.SetLastWriteTimeUtc(jsonPath, now);
        }
        catch
        {
            // 最終アクセス更新の失敗はLRU精度が落ちるだけで致命的ではないため無視する
        }
    }

    private static void EvictIfOverBudget(string? directory = null)
    {
        directory ??= StorageDir;
        if (!Directory.Exists(directory)) return;

        var jpgFiles = new DirectoryInfo(directory).GetFiles("*.jpg");
        long total = jpgFiles.Sum(f => f.Length);
        if (total <= MaxTotalCacheBytes) return;

        foreach (var file in jpgFiles.OrderBy(f => f.LastWriteTimeUtc))
        {
            if (total <= MaxTotalCacheBytes) break;
            var jsonPath = Path.ChangeExtension(file.FullName, ".json");
            try
            {
                total -= file.Length;
                file.Delete();
                if (File.Exists(jsonPath)) File.Delete(jsonPath);
            }
            catch
            {
                // 削除に失敗した1件はスキップして次の候補へ進む
            }
        }
    }

    private class ThumbnailSheetEntry
    {
        [JsonPropertyName("colorConversionVersion")]
        public int ColorConversionVersion { get; set; }
        [JsonPropertyName("retired")]
        public bool Retired { get; set; }
        [JsonPropertyName("contentHash")]
        public string? ContentHash { get; set; }
        [JsonPropertyName("imageHash")]
        public string? ImageHash { get; set; }
        [JsonPropertyName("columns")]
        public int Columns { get; set; }
        [JsonPropertyName("rows")]
        public int Rows { get; set; }
        [JsonPropertyName("tileWidth")]
        public int TileWidth { get; set; }
        [JsonPropertyName("tileHeight")]
        public int TileHeight { get; set; }
        [JsonPropertyName("count")]
        public int Count { get; set; }
        [JsonPropertyName("sampleIntervalSeconds")]
        public double SampleIntervalSeconds { get; set; }
        [JsonPropertyName("sourceDurationSeconds")]
        public double SourceDurationSeconds { get; set; }
    }
}
