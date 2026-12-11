using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using MultiTrackPlayer.Core.Models;

namespace MultiTrackPlayer.Engine.Utilities;

/// <summary>ハンドルの同一性と変更情報でキャッシュを照合し、内容SHA-256を非同期取得する。</summary>
public static class ChapterFileIdentity
{
    private static readonly SemaphoreSlim Reader = new(1, 1);

    public static string GetVersionStamp(string path)
    {
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return GetStamp(handle) ?? $"{Path.GetFullPath(path)}:{RandomAccess.GetLength(handle)}:{File.GetCreationTimeUtc(path).Ticks}:{File.GetLastWriteTimeUtc(path).Ticks}";
    }

    public static string? TryGetCachedHash(string path, string? cacheDirectory = null)
    {
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            string? stamp = GetStamp(handle);
            if (stamp == null) return null;
            string directory = cacheDirectory ?? Path.Combine(ChapterContentStore.DefaultDirectory, "identity-cache");
            return ReadCached(path, handle, stamp, directory)?.Hash;
        }
        catch { return null; }
    }

    public static async Task<string> ResolveAsync(string path, string? cacheDirectory = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // 別動画の全体ハッシュ計算が走っていても、既知の動画の復元を待たせない。
        string? known = TryGetCachedHash(path, cacheDirectory);
        if (known != null) return known;
        await Reader.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            string? stamp = GetStamp(stream.SafeFileHandle);
            string directory = cacheDirectory ?? Path.Combine(ChapterContentStore.DefaultDirectory, "identity-cache");
            string? cachePath = stamp == null ? null : CachePath(directory, StableStamp(stamp));
            if (cachePath != null)
            {
                try
                {
                    var entry = ReadCached(path, stream.SafeFileHandle, stamp!, directory);
                    if (entry != null)
                        return entry.Hash;
                }
                catch (OperationCanceledException) { throw; }
                catch { /* キャッシュは再計算できるため読み取り失敗で識別を止めない。 */ }
            }
            cancellationToken.ThrowIfCancellationRequested();
            var checkpoint = FileChangeJournal.Capture(path);
            long length = stream.Length;
            DateTime writeTime = File.GetLastWriteTimeUtc(path);
            string hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false)).ToLowerInvariant();
            cancellationToken.ThrowIfCancellationRequested();
            if (stream.Length != length || (stamp != null ? GetStamp(stream.SafeFileHandle) != stamp : File.GetLastWriteTimeUtc(path) != writeTime))
                throw new IOException("識別中に動画が変更された");
            if (cachePath != null)
            {
                string temp = cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    Directory.CreateDirectory(directory);
                    await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(new CacheEntry(stamp!, hash, path, checkpoint)), cancellationToken).ConfigureAwait(false);
                    File.Move(temp, cachePath, true);
                }
                catch (OperationCanceledException) { throw; }
                catch { /* キャッシュを書けなくても計算済みの内容キーは使える。 */ }
                finally { try { File.Delete(temp); } catch { } }
            }
            return hash;
        }
        finally { Reader.Release(); }
    }

    private static bool IsHash(string? hash) => hash?.Length == 64 && hash.All(Uri.IsHexDigit);
    private sealed record CacheEntry(string Stamp, string Hash, string SourcePath, FileChangeJournal.Checkpoint? Checkpoint = null);

    // ChangeTimeは内容更新の検出用に残す。キャッシュの住所だけを改名に不変にする。
    private static string StableStamp(string stamp) => stamp[..stamp.LastIndexOf(':')];
    private static string CachePath(string directory, string key) => Path.Combine(directory,
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".json");

    private static CacheEntry? ReadCached(string path, SafeFileHandle handle, string stamp, string directory)
    {
        string stable = StableStamp(stamp);
        string cachePath = CachePath(directory, stable);
        CacheEntry? entry = null;
        try { entry = JsonSerializer.Deserialize<CacheEntry>(File.ReadAllText(cachePath)); }
        catch { /* 旧キャッシュも変更情報が完全一致する場合は利用できる。 */ }
        if (entry == null)
        {
            try { entry = JsonSerializer.Deserialize<CacheEntry>(File.ReadAllText(CachePath(directory, stamp))); }
            catch { return null; }
        }
        if (entry == null || string.IsNullOrEmpty(entry.Stamp) || !IsHash(entry.Hash)) return null;
        var checkpoint = entry.Stamp != stamp || entry.Checkpoint == null ? FileChangeJournal.Capture(path) : null;
        if (entry.Stamp != stamp)
        {
            if (entry.Checkpoint == null || StableStamp(entry.Stamp) != stable) return null;
            string[] parts = stamp.Split(':');
            if (!ulong.TryParse(parts[1], System.Globalization.NumberStyles.HexNumber, null, out ulong low) ||
                !ulong.TryParse(parts[2], System.Globalization.NumberStyles.HexNumber, null, out ulong high) ||
                !FileChangeJournal.OnlyRenamed(path, low, high, entry.Checkpoint)) return null;
        }
        if (GetStamp(handle) != stamp) return null;
        if (checkpoint != null)
        {
            // 旧形式の完全一致や検証済み改名を、新しい照合開始点へ進める。
            string temp = cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(entry with { Stamp = stamp, SourcePath = path, Checkpoint = checkpoint }));
                File.Move(temp, cachePath, true);
            }
            catch { /* キャッシュ更新失敗でも検証済みのハッシュは使える。 */ }
            finally { try { File.Delete(temp); } catch { } }
        }
        return entry;
    }

    private static string? GetStamp(SafeFileHandle handle)
    {
        if (!OperatingSystem.IsWindows()) return null;
        if (!GetFileInformationByHandleEx(handle, 18, out FileIdInfo id, (uint)Marshal.SizeOf<FileIdInfo>()) ||
            !GetFileInformationByHandleEx(handle, 0, out FileBasicInfo basic, (uint)Marshal.SizeOf<FileBasicInfo>()) ||
            basic.ChangeTime == 0) return null;
        return $"{id.Volume:x16}:{id.Low:x16}:{id.High:x16}:{RandomAccess.GetLength(handle)}:{basic.CreationTime}:{basic.LastWriteTime}:{basic.ChangeTime}";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo { public ulong Volume, Low, High; }
    [StructLayout(LayoutKind.Sequential)]
    private struct FileBasicInfo
    {
        public long CreationTime, LastAccessTime, LastWriteTime, ChangeTime;
        public uint Attributes;
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out FileIdInfo info, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out FileBasicInfo info, uint size);
}
