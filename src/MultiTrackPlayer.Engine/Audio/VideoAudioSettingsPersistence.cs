using MultiTrackPlayer.Core.Models;
using MultiTrackPlayer.Engine.Utilities;

namespace MultiTrackPlayer.Engine.Audio;

/// <summary>UI操作コンテキスト上で使う動画別設定。編集した動画は切替後も識別を完了して保存する。</summary>
public sealed class VideoAudioSettingsPersistence
{
    private readonly string _path;
    private readonly string _stamp;
    private readonly VideoAudioSettingsStore _store;
    private readonly string? _identityCacheDirectory;
    private readonly CancellationTokenSource _identityCancellation = new();
    private readonly Guid _session = Guid.NewGuid();
    private bool _identityFinished;
    private string? _hash;
    public VideoAudioSettingsSession Session { get; }
    public bool IsClosed { get; private set; }

    public VideoAudioSettingsPersistence(string path, IEnumerable<int> tracks, IReadOnlyCollection<int>? defaultMuted,
        VideoAudioSettingsStore? store = null, string? identityCacheDirectory = null)
    {
        _path = path;
        _stamp = ChapterFileIdentity.GetVersionStamp(path);
        _store = store ?? new VideoAudioSettingsStore();
        _identityCacheDirectory = identityCacheDirectory;
        Session = new VideoAudioSettingsSession(tracks, defaultMuted);
        Session.Restore(_store.LoadPending(_stamp), pending: true);
    }

    public async Task ResolveAsync()
    {
        try
        {
            // キャッシュ済みなら最初の再生出力より前に復元できる。未計算時は全ファイル読み取りをUIから外す。
            string? hash = ChapterFileIdentity.TryGetCachedHash(_path, _identityCacheDirectory);
            if (hash == null)
            {
                hash = await Task.Run(async () =>
                {
                    if (ChapterFileIdentity.GetVersionStamp(_path) != _stamp) throw new IOException("音声設定の識別前に動画が変更された");
                    return await ChapterFileIdentity.ResolveAsync(_path, _identityCacheDirectory, _identityCancellation.Token).ConfigureAwait(false);
                }, _identityCancellation.Token);
            }
            if (ChapterFileIdentity.GetVersionStamp(_path) != _stamp) throw new IOException("音声設定の識別中に動画が変更された");
            Session.Restore(_store.Load(hash));
            _hash = hash;
            Flush();
        }
        finally { _identityFinished = true; _identityCancellation.Dispose(); }
    }

    public void EndSession()
    {
        IsClosed = true;
        // 未編集の旧動画のハッシュ読み取りを止め、現在動画の識別を長時間待たせない。
        if (!Session.HasChanges && !_identityFinished) _identityCancellation.Cancel();
    }

    public void Flush()
    {
        if (!Session.HasChanges) return;
        var settings = Session.Snapshot();
        // 本保存の失敗・識別中の終了でも、次に同じ版のファイルを開けば編集を回復できる。
        try
        {
            _store.SavePending(_stamp, settings);
            if (_hash == null) return;
            var saved = _store.Save(_hash, settings);
            _store.RetirePending(_stamp, saved);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _store.SaveRecovery(_stamp, _hash, _session, settings);
            throw;
        }
    }
}
