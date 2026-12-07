using System.Security.Cryptography;
using System.Text.Json;

namespace MultiTrackPlayer.Core.Models;

public sealed record ChapterDocument(IReadOnlyList<ChapterInfo> Chapters, string? Revision);
public sealed record ChapterImportCandidate(string Path, string DisplayName, string Preview);

/// <summary>内容キーのチャプター保存。旧パス形式は読み取り・取り込み用に残す。</summary>
public sealed class ChapterContentStore
{
    private static readonly object SaveLock = new();
    public static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MultiTrackPlayer", "chapters");
    public string DirectoryPath { get; }
    public ChapterContentStore(string? directory = null) => DirectoryPath = directory ?? DefaultDirectory;

    public string GetPath(string hash)
    {
        if (hash.Length != 64 || !hash.All(Uri.IsHexDigit)) throw new ArgumentException("Invalid SHA-256", nameof(hash));
        return Path.Combine(DirectoryPath, $"sha256-{hash.ToLowerInvariant()}.json");
    }

    public ChapterDocument Load(string hash) => Read(GetPath(hash), allowMissing: true, expectedHash: hash);

    public ChapterDocument Read(string path, bool allowMissing = false, string? expectedHash = null)
    {
        if (allowMissing && !File.Exists(path)) return new(Array.Empty<ChapterInfo>(), null);
        byte[] bytes = File.ReadAllBytes(path);
        using var doc = JsonDocument.Parse(bytes.AsSpan().StartsWith(new byte[] { 239, 187, 191 }) ? bytes[3..] : bytes);
        var root = doc.RootElement;
        JsonElement entries;
        if (root.ValueKind == JsonValueKind.Array && expectedHash == null) entries = root;
        else
        {
            if (root.GetProperty("version").GetInt32() != 1) throw new InvalidDataException("未対応のチャプター形式");
            if (expectedHash != null && !string.Equals(root.GetProperty("contentHash").GetString(), expectedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("保存キーと内容識別子が一致しない");
            entries = root.GetProperty("chapters");
        }
        var chapters = new List<ChapterInfo>();
        foreach (var entry in entries.EnumerateArray())
        {
            long ms = entry.GetProperty("startTimeMs").GetInt64();
            if (ms < 0) throw new InvalidDataException("チャプター時刻が負の値");
            string title = entry.GetProperty("title").GetString() ?? "Chapter";
            if (title.Length > 500) title = title[..500];
            chapters.Add(new(chapters.Count, title, TimeSpan.FromMilliseconds(ms), true));
        }
        return new(chapters, Convert.ToHexString(SHA256.HashData(bytes)));
    }

    /// <summary>読込時のリビジョンと一致するときだけ置換し、他セッションの編集を上書きしない。</summary>
    public string Save(string hash, IEnumerable<ChapterInfo> chapters, string? expectedRevision)
    {
        lock (SaveLock)
        {
            using var mutex = new Mutex(false, "MultiTrackPlayer.Chapters." + hash.ToLowerInvariant());
            bool owned;
            try { owned = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { owned = true; }
            if (!owned) throw new IOException("別プロセスがチャプターを保存中");
            try
            {
            string path = GetPath(hash);
            if (Load(hash).Revision != expectedRevision) throw new IOException("別の操作でチャプターが更新されたため保存を中断した");
            Directory.CreateDirectory(DirectoryPath);
            var entries = chapters.Where(c => c.IsUserDefined).OrderBy(c => c.StartTime)
                .Select(c => new { title = c.Title.Length > 500 ? c.Title[..500] : c.Title, startTimeMs = (long)c.StartTime.TotalMilliseconds }).ToArray();
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new { version = 1, contentHash = hash, chapters = entries },
                new JsonSerializerOptions { WriteIndented = true });
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temp, bytes);
                if (File.Exists(path)) File.Copy(path, path + ".bak", true);
                File.Move(temp, path, true);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            return Convert.ToHexString(SHA256.HashData(bytes));
            }
            finally { mutex.ReleaseMutex(); }
        }
    }

    public IReadOnlyList<ChapterImportCandidate> GetImportCandidates()
    {
        if (!Directory.Exists(DirectoryPath)) return Array.Empty<ChapterImportCandidate>();
        var result = new List<ChapterImportCandidate>();
        var sources = ChapterLegacyDiscovery.FindSourcePaths(Path.Combine(DirectoryPath, "..", "logs"), DirectoryPath);
        foreach (string path in Directory.EnumerateFiles(DirectoryPath, "*.json"))
        {
            try
            {
                var chapters = Read(path).Chapters;
                string preview = string.Join(Environment.NewLine, chapters.Select(c => $"{c.StartTime:hh\\:mm\\:ss}  {c.Title}"));
                string name = $"{chapters.Count}件  {chapters.FirstOrDefault()?.Title ?? "（空）"}  [{Path.GetFileNameWithoutExtension(path)}]";
                if (sources.TryGetValue(path, out string? source)) name = $"{Path.GetFileName(source)}  {chapters.Count}件  {chapters.FirstOrDefault()?.Title}";
                result.Add(new(path, name, preview));
            }
            catch { /* 破損ファイルは変更せず、取り込み候補から除外する。 */ }
        }
        return result.OrderBy(c => c.DisplayName).ToArray();
    }

    public static IReadOnlyList<ChapterInfo> Merge(params IEnumerable<ChapterInfo>[] sources) => sources.SelectMany(c => c)
        .Where(c => c.IsUserDefined).DistinctBy(c => (c.StartTime, c.Title)).OrderBy(c => c.StartTime)
        .Select((c, i) => c with { Index = i }).ToArray();

    public static bool Equivalent(IEnumerable<ChapterInfo> first, IEnumerable<ChapterInfo> second) =>
        first.Select(c => (c.StartTime, c.Title)).OrderBy(c => c.StartTime).ThenBy(c => c.Title)
        .SequenceEqual(second.Select(c => (c.StartTime, c.Title)).OrderBy(c => c.StartTime).ThenBy(c => c.Title));
}
