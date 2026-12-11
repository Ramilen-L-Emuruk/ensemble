using System.IO;
using CommunityToolkit.Mvvm.Input;
using MultiTrackPlayer.Core.Models;
using MultiTrackPlayer.Engine.Audio;
using MultiTrackPlayer.Engine.Diagnostics;
using MultiTrackPlayer.Engine.Utilities;

namespace MultiTrackPlayer.UI.ViewModels;

public partial class MainViewModel
{
    private bool _applyingAudioBalance;
    private int _audioBalanceRevision;

    partial void OnCurrentMediaChanged(MediaInfo? value) => AutoBalanceCommand.NotifyCanExecuteChanged();
    private bool CanAutoBalance() => !_isDisposed && CurrentMedia is { AudioTracks.Count: > 0 };

    private void NoteAudioBalanceSettingChange(string? property)
    {
        if (_applyingAudioBalance || property is not (nameof(AudioTrackViewModel.Volume) or
            nameof(AudioTrackViewModel.IsMuted) or nameof(AudioTrackViewModel.IsSolo))) return;
        _audioBalanceRevision++;
        AutoBalanceCommand.Cancel();
    }

    [RelayCommand(CanExecute = nameof(CanAutoBalance), IncludeCancelCommand = true)]
    private async Task AutoBalanceAsync(CancellationToken token)
    {
        var media = CurrentMedia;
        if (media == null) return;
        int revision = _audioBalanceRevision;
        var tracks = AudioTracks.ToArray();
        bool anySolo = tracks.Any(t => t.IsSolo);
        var audible = tracks.ToDictionary(t => t.TrackNumber, t => anySolo ? t.IsSolo : !t.IsMuted);
        ShowOsd("音量を解析中");
        try
        {
            var levels = await Task.Run(() =>
            {
                string stamp = ChapterFileIdentity.GetVersionStamp(media.FilePath);
                var result = AudioBalanceAnalyzer.Analyze(media.FilePath, media.AudioTracks, media.Duration.TotalSeconds, token);
                if (ChapterFileIdentity.GetVersionStamp(media.FilePath) != stamp) throw new IOException("解析中に動画が変更された");
                return result;
            }, token);
            if (token.IsCancellationRequested || _isDisposed || !ReferenceEquals(media, CurrentMedia) || revision != _audioBalanceRevision) return;
            var currentVolumes = tracks.ToDictionary(t => t.TrackNumber, t => t.Volume);
            var plan = AudioBalance.Plan(levels.Select(pair => new AudioBalanceTrack(pair.Key, pair.Value, audible[pair.Key], currentVolumes[pair.Key])));
            _applyingAudioBalance = true;
            try
            {
                foreach (var track in tracks)
                    if (plan.TryGetValue(track.TrackNumber, out double percent)) track.Volume = Math.Round(percent, 1);
            }
            finally { _applyingAudioBalance = false; }
            ShowOsd(plan.Count == 0 ? "調整できる音声が見つかりませんでした" : "各トラックの音量を調整しました");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            DiagnosticLog.WriteFatal("audioBalance", $"音量解析に失敗: {ex}");
            if (!_isDisposed && ReferenceEquals(media, CurrentMedia)) ShowOsd("音量を自動調整できませんでした");
        }
    }
}
