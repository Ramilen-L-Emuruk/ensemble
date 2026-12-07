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
            string cache = Path.Combine(directory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stamp))) + ".json");
            var entry = JsonSerializer.Deserialize<CacheEntry>(File.ReadAllText(cache));
            return entry != null && entry.Stamp == stamp && IsHash(entry.Hash) && GetStamp(handle) == stamp ? entry.Hash : null;
        }
        catch { return null; }
    }

    public static async Task<string> ResolveAsync(string path, string? cacheDirectory = null, CancellationToken cancellationToken = default)
    {
        await Reader.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            string? stamp = GetStamp(stream.SafeFileHandle);
            string directory = cacheDirectory ?? Path.Combine(ChapterContentStore.DefaultDirectory, "identity-cache");
            string? cachePath = stamp == null ? null : Path.Combine(directory,
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stamp))) + ".json");
            if (cachePath != null)
            {
                try
                {
                    var entry = JsonSerializer.Deserialize<CacheEntry>(await File.ReadAllTextAsync(cachePath, cancellationToken).ConfigureAwait(false));
                    if (entry != null && entry.Stamp == stamp && IsHash(entry.Hash) && GetStamp(stream.SafeFileHandle) == stamp)
                        return entry.Hash;
                }
                catch (OperationCanceledException) { throw; }
                catch { /* キャッシュは再計算できるため読み取り失敗で識別を止めない。 */ }
            }
            cancellationToken.ThrowIfCancellationRequested();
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
                    await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(new CacheEntry(stamp!, hash, path)), cancellationToken).ConfigureAwait(false);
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

    private static bool IsHash(string hash) => hash.Length == 64 && hash.All(Uri.IsHexDigit);
    private sealed record CacheEntry(string Stamp, string Hash, string SourcePath);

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
