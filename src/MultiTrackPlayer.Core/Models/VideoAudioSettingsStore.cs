using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MultiTrackPlayer.Core.Models;

public sealed record TrackAudioSettings(double VolumePercent, bool IsMuted, long VolumeVersion = 0, long MuteVersion = 0);

/// <summary>動画の内容SHA-256に音声設定を結び付ける。識別中の編集はファイル版別の一時記録で保護する。</summary>
public sealed class VideoAudioSettingsStore
{
    private sealed record Document(int Version, string Key, Dictionary<int, TrackAudioSettings> Tracks);
    public string DirectoryPath { get; }
    public VideoAudioSettingsStore(string? directory = null) => DirectoryPath = directory ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MultiTrackPlayer", "audio-settings");

    public IReadOnlyDictionary<int, TrackAudioSettings> Load(string hash) => LoadLocked(ContentKey(hash));
    public IReadOnlyDictionary<int, TrackAudioSettings> LoadPending(string stamp) => LoadLocked(PendingKey(stamp));
    public IReadOnlyDictionary<int, TrackAudioSettings> Save(string hash, IReadOnlyDictionary<int, TrackAudioSettings> changes)
        => Write(ContentKey(hash), changes);
    public void SavePending(string stamp, IReadOnlyDictionary<int, TrackAudioSettings> changes) => Write(PendingKey(stamp), changes);

    /// <summary>通常保存のmutexと独立したセッション固有の回復記録。次の読み込みで合成する。</summary>
    public void SaveRecovery(string stamp, string? hash, Guid session, IReadOnlyDictionary<int, TrackAudioSettings> settings)
    {
        Validate(settings);
        string key = hash == null ? PendingKey(stamp) : ContentKey(hash);
        Directory.CreateDirectory(DirectoryPath);
        WriteDocument(Path.Combine(DirectoryPath, key + ".recovery-" + session.ToString("N") + "-" + Guid.NewGuid().ToString("N") + ".json"), key,
            new Dictionary<int, TrackAudioSettings>(settings));
    }

    public void RetirePending(string stamp, IReadOnlyDictionary<int, TrackAudioSettings> saved)
    {
        string key = PendingKey(stamp);
        WithLock(key, () =>
        {
            var pending = Read(key);
            if (Covered(pending, saved))
            {
                File.Delete(GetPath(key));
                foreach (var file in RecoveryPaths(key))
                    if (Covered(ReadDocument(file, key), saved)) File.Delete(file);
            }
            return true;
        });
    }

    private Dictionary<int, TrackAudioSettings> Read(string key)
    {
        var merged = ReadDocument(GetPath(key), key);
        foreach (var file in RecoveryPaths(key)) Merge(merged, ReadDocument(file, key));
        return merged;
    }

    private static Dictionary<int, TrackAudioSettings> ReadDocument(string path, string key)
    {
        byte[] bytes;
        try { bytes = File.ReadAllBytes(path); }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
        var document = JsonSerializer.Deserialize<Document>(bytes);
        if (document == null || document.Version != 1 || document.Key != key || document.Tracks == null)
            throw new InvalidDataException("音声設定の形式または識別子が不正");
        Validate(document.Tracks);
        return document.Tracks;
    }

    private IReadOnlyDictionary<int, TrackAudioSettings> Write(string key, IReadOnlyDictionary<int, TrackAudioSettings> changes)
    {
        Validate(changes);
        return WithLock(key, () =>
        {
            var merged = Read(key);
            Merge(merged, changes);
            Directory.CreateDirectory(DirectoryPath);
            WriteDocument(GetPath(key), key, merged);
            foreach (var file in RecoveryPaths(key))
            {
                // 通常保存中に別セッションが新しい回復記録を置いても、それは消さない。
                // 回復ファイルは保存試行ごとに固有の不変スナップショット。
                if (Covered(ReadDocument(file, key), merged)) File.Delete(file);
            }
            return (IReadOnlyDictionary<int, TrackAudioSettings>)merged;
        });
    }

    private static void WriteDocument(string path, string key, Dictionary<int, TrackAudioSettings> tracks)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(new Document(1, key, tracks)));
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private IEnumerable<string> RecoveryPaths(string key) => Directory.Exists(DirectoryPath)
        ? Directory.GetFiles(DirectoryPath, key + ".recovery-*.json") : [];

    private static bool Covered(IReadOnlyDictionary<int, TrackAudioSettings> pending, IReadOnlyDictionary<int, TrackAudioSettings> saved)
        => pending.All(p => saved.TryGetValue(p.Key, out var s)
            && (p.Value.VolumeVersion == 0 || s.VolumeVersion > p.Value.VolumeVersion || s.VolumeVersion == p.Value.VolumeVersion && s.VolumePercent == p.Value.VolumePercent)
            && (p.Value.MuteVersion == 0 || s.MuteVersion > p.Value.MuteVersion || s.MuteVersion == p.Value.MuteVersion && s.IsMuted == p.Value.IsMuted));

    private static void Merge(Dictionary<int, TrackAudioSettings> target, IReadOnlyDictionary<int, TrackAudioSettings> source)
    {
        foreach (var (number, value) in source)
        {
            if (!target.TryGetValue(number, out var old)) target[number] = value;
            else target[number] = new(value.VolumeVersion > old.VolumeVersion ? value.VolumePercent : old.VolumePercent,
                value.MuteVersion > old.MuteVersion ? value.IsMuted : old.IsMuted,
                Math.Max(value.VolumeVersion, old.VolumeVersion), Math.Max(value.MuteVersion, old.MuteVersion));
        }
    }

    private IReadOnlyDictionary<int, TrackAudioSettings> LoadLocked(string key)
        => WithLock(key, () => Read(key), 100);

    private T WithLock<T>(string key, Func<T> action, int waitMilliseconds = 0)
    {
        string scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(DirectoryPath).ToUpperInvariant() + key)));
        using var mutex = new Mutex(false, "MultiTrackPlayer.AudioSettings." + scope);
        bool owned;
        try { owned = mutex.WaitOne(waitMilliseconds); }
        catch (AbandonedMutexException) { owned = true; }
        if (!owned) throw new IOException("別の操作が音声設定を保存中");
        try { return action(); }
        finally { mutex.ReleaseMutex(); }
    }

    private static void Validate(IReadOnlyDictionary<int, TrackAudioSettings> tracks)
    {
        foreach (var (number, value) in tracks)
            if (number <= 0 || value == null || !double.IsFinite(value.VolumePercent) || value.VolumePercent < 0
                || value.VolumePercent > AudioVolume.MaximumPercent || value.VolumeVersion < 0 || value.MuteVersion < 0)
                throw new InvalidDataException("音声設定のトラック番号・音量・編集番号が不正");
    }
    private string GetPath(string key) => Path.Combine(DirectoryPath, key + ".json");
    private static string ContentKey(string hash)
    {
        if (hash.Length != 64 || !hash.All(Uri.IsHexDigit)) throw new ArgumentException("Invalid SHA-256", nameof(hash));
        return "sha256-" + hash.ToLowerInvariant();
    }
    private static string PendingKey(string stamp) => "pending-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stamp)));
}
