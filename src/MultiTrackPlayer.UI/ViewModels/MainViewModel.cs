using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MultiTrackPlayer.Core.Enums;
using MultiTrackPlayer.Core.Models;
using MultiTrackPlayer.Engine;
using MultiTrackPlayer.Engine.Audio;
using MultiTrackPlayer.Engine.Diagnostics;
using MultiTrackPlayer.Engine.Thumbnails;
using MultiTrackPlayer.UI.Diagnostics;
using MultiTrackPlayer.UI.Settings;

namespace MultiTrackPlayer.UI.ViewModels;

public partial class MainViewModel : ObservableObject, IDisposable
{
    private static readonly string LogDirectory =
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                               "MultiTrackPlayer", "logs");

    public MediaEngine Engine { get; } = new MediaEngine();
    public PlaylistViewModel Playlist { get; } = new PlaylistViewModel();
    public ThumbnailCacheService Thumbnails { get; } = new ThumbnailCacheService();
    public ObservableCollection<AudioTrackViewModel> AudioTracks { get; } = new();
    public ObservableCollection<ChapterViewModel> Chapters { get; } = new();
    public AppSettings Settings { get; } = AppSettings.Load();

    [ObservableProperty] private PlaybackState _playbackState = PlaybackState.Stopped;
    [ObservableProperty] private TimeSpan _position;
    [ObservableProperty] private TimeSpan _duration;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(MediaTitle))] private MediaInfo? _currentMedia;
    public string MediaTitle => CurrentMedia == null ? string.Empty : System.IO.Path.GetFileName(CurrentMedia.FilePath);
    [ObservableProperty] private ThumbnailSheet? _thumbnailSheet;
    [ObservableProperty] private double _playbackSpeed = 1.0;
    [ObservableProperty] private double _masterVolume = AudioVolume.DefaultPercent;
    [ObservableProperty] private string _title = "MultiTrackPlayer";
    [ObservableProperty] private bool _isFullscreen;
    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private bool _isDebugMode;
    [ObservableProperty] private bool _isMasterMuted;
    [ObservableProperty] private string _osdText = string.Empty;
    [ObservableProperty] private bool _isTitleNoticeVisible;
    [ObservableProperty] private string _currentChapterTitle = string.Empty;

    private readonly DispatcherTimer _osdTimer = new() { Interval = TimeSpan.FromSeconds(1.2) };
    private readonly DispatcherTimer _titleNoticeTimer = new() { Interval = TimeSpan.FromSeconds(1.2) };
    // UI スレッドの応答遅れを診断ログへ残す（診断ログが無効の間は何もしない）。
    // ViewModel は UI スレッドで作られるので、ここで掴む Dispatcher が UI スレッドのもの
    private readonly UiResponsivenessProbe _uiResponsivenessProbe = new(Dispatcher.CurrentDispatcher);
    private int _currentChapterIndex = -1;
    private IReadOnlyList<ChapterInfo> _chapterTimeline = Array.Empty<ChapterInfo>();
    // Dispose 後に Dispatcher へ積み残された継続（連続再生の次ファイル送り等）が
    // 破棄済みの Engine を触らないようにするためのガード
    private bool _isDisposed;
    // ファイルを開くたびに進む世代番号。EOF 検出から UI スレッドでの処理までに
    // ユーザーが手動でファイルを切り替えた場合に、古い継続を無効化するために使う
    private int _sessionGeneration;
    private VideoAudioSettingsPersistence? _videoAudioSettings;
    private bool _applyingTrackAudioSettings;
    private readonly DispatcherTimer _audioSettingsTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };

    public MainViewModel()
    {
        _audioSettingsTimer.Tick += (_, _) => { _audioSettingsTimer.Stop(); FlushVideoAudioSettings(); };
        _osdTimer.Tick += (_, _) => { _osdTimer.Stop(); OsdText = string.Empty; };
        _titleNoticeTimer.Tick += (_, _) => { _titleNoticeTimer.Stop(); IsTitleNoticeVisible = false; };
        Engine.PositionChanged += (_, pos) =>
        {
            // 状態タイマーからの通知もUIへ揃え、切替前に積まれた位置は捨てる。
            int generation = Volatile.Read(ref _sessionGeneration);
            var media = Engine.CurrentMedia;
            bool onUiThread = Application.Current.Dispatcher.CheckAccess();
            void Apply()
            {
                if (_isDisposed || generation != _sessionGeneration || media == null || !ReferenceEquals(media, CurrentMedia)) return;
                // キュー待ちの間に停止・シークした場合、古い位置を画面へ戻さない。
                TimeSpan current = onUiThread ? pos : Engine.Position;
                if (!onUiThread && Engine.State == PlaybackState.Stopped && Duration > TimeSpan.Zero && current > Duration)
                    current = Duration;
                Position = current;
                if (Duration > TimeSpan.Zero)
                    PositionRatio = current.TotalSeconds / Duration.TotalSeconds;
                UpdateCurrentChapterHighlight(current);
            }
            if (onUiThread) Apply();
            else Application.Current.Dispatcher.BeginInvoke(Apply);
        };
        // 再生状態はエンジンが唯一の情報源。ここで受けて表示用プロパティへ反映するだけにし、
        // ViewModel 側から直接書き換えないことで「表示は再生中なのに実際は止まっている」類の
        // 食い違いを構造的になくす。状態タイマー（スレッドプール）からも発火するため UI スレッドへ移す
        // 通知の引数ではなく、継続が走る時点の実状態を読み直す。SetState は状態の書き込みを
        // ロック内、通知をロック外で行うため、2 スレッドがほぼ同時に遷移させると
        // 「書き込み順」と「通知順」がずれうる。実値を読めば最終的に必ず正しい値へ収束する
        Engine.StateChanged += (_, _) =>
            Application.Current.Dispatcher.BeginInvoke(() => PlaybackState = Engine.State);
        Engine.PlaybackEnded += (_, _) => OnPlaybackEnded();
        Engine.ChaptersChanged += (_, _) => Application.Current.Dispatcher.BeginInvoke(() =>
        {
            if (!_isDisposed) RefreshChapters();
        });
        // 音声出力が異常停止すると、音が消えるだけでなく audio-master クロックも止まるため
        // 映像まで停止する。原因が分からないままフリーズしたように見えるので必ず画面に出す
        Engine.PlaybackFailed += (_, message) =>
            Application.Current.Dispatcher.BeginInvoke(() =>
            {
                // ウィンドウを閉じた後に積み残された継続で、破棄済みの OSD タイマーを
                // 再始動させない（OnPlaybackEnded と同じ流儀）
                if (_isDisposed) return;
                ShowOsd(message);
            });
        Thumbnails.ThumbnailsReady += (_, update) => Application.Current.Dispatcher.Invoke(() =>
        {
            if (!_isDisposed && update.RequestId == Thumbnails.CurrentRequestId && CurrentMedia?.FilePath == update.FilePath)
                ThumbnailSheet = update.Sheet;
        });
        Engine.StatisticsUpdated += (_, stats) =>
        {
            int total = stats.DroppedFrames + stats.DisplayedFrames;
            double dropRate = total > 0 ? stats.DroppedFrames * 100.0 / total : 0.0;
            // 滞留中はここに出す。エンジンが検出時に出す OSD は一度きりで見逃されうるため、
            // 続いている間ずっと見える場所を 1 つ持たせる（デバッグウィンドウの再生統計）
            string stall = Engine.IsVideoStalled ? "  ※映像が停止しています" : "";
            StatusText = $"表示 {stats.DisplayedFrames} / ドロップ {stats.DroppedFrames} ({dropRate:F1}%)  映像遅延 {stats.VideoLagSec * 1000:F0}ms{stall}";
        };

        // 読み込んだ値はプロパティ経由で入れない。OnIsDebugModeChanged が走って、いま読んだ値を
        // そのまま書き戻すことになる（無駄な書き込みであり、書き込みが失敗する環境では
        // ウィンドウが出る前に保存失敗の案内を出して、誰にも見られないまま消える）。
        // バインドはまだ張られていないので、ここは変更通知を出さなくてよい
        _isDebugMode = Settings.DebugMode;
        if (_isDebugMode) DiagnosticLog.Enable(LogDirectory);
    }

    partial void OnIsDebugModeChanged(bool value)
    {
        if (value) DiagnosticLog.Enable(LogDirectory);
        else DiagnosticLog.Disable();
        Settings.DebugMode = value;
        // 保存できなくても切り替え自体は効いている（次回起動時に元へ戻るだけ）ので、
        // 操作を巻き戻さずに知らせるだけにする
        if (!Settings.Save()) ShowOsd("設定を保存できませんでした");
    }

    /// <summary>現在の各トラックのミュート状態を、このファイルが置かれたフォルダの既定値として保存する。</summary>
    public void SaveCurrentMutesAsDefault()
    {
        // メニューはファイル未読み込みでも選べる。黙って何もしないと故障と区別できない
        if (CurrentMedia == null)
        {
            ShowOsd("ファイルを開いてから実行してください");
            return;
        }

        string directory = System.IO.Path.GetDirectoryName(CurrentMedia.FilePath) ?? string.Empty;
        var mutedTracks = AudioTracks.Where(t => t.IsMuted).Select(t => t.TrackNumber).ToList();
        bool hadPrevious = Settings.DefaultMutedTracksByDirectory.TryGetValue(directory, out var previous);
        Settings.DefaultMutedTracksByDirectory[directory] = mutedTracks;
        // 成否を見ずに「保存した」と記録すると、失敗したときログが嘘をつく
        if (!Settings.Save())
        {
            // 「保存できませんでした」と伝えるなら、メモリ上も元へ戻す。反映したままだと
            // 同じフォルダの別ファイルを開いたときに、保存できなかった値が効いてしまう
            if (hadPrevious) Settings.DefaultMutedTracksByDirectory[directory] = previous!;
            else Settings.DefaultMutedTracksByDirectory.Remove(directory);
            ShowOsd("既定ミュートを保存できませんでした");
            return;
        }
        DiagnosticLog.Write("ui", $"既定ミュート保存 dir={directory} tracks=[{string.Join(",", mutedTracks)}]");
        ShowOsd("既定ミュートを保存しました");
    }

    /// <summary>
    /// 操作しても音が変わらない・位置が進まない縮退の種類。<b>解除の条件が種類ごとに違う</b>ので、
    /// 文面を共有せず個別に決める（<see cref="DegradationMessageFor"/>）。
    /// </summary>
    private enum DegradationCause
    {
        /// <summary>縮退していない。</summary>
        None,
        /// <summary>パイプラインのスレッドが停止しきらず、資源を解放できないまま取り残された（開き直すまで解除されない）。</summary>
        PipelineQuarantined,
        /// <summary>音声出力（WASAPI）が異常停止した（開き直すまで解除されない）。</summary>
        AudioOutputFailed,
        /// <summary>音声出力が一定時間まったく動いていない（<b>出力が戻れば自動で解除される</b>）。</summary>
        AudioStalled
    }

    /// <summary>
    /// 操作しても音が変わらない・位置が進まない縮退の有無と種類。**検出はここだけで行う。**
    /// </summary>
    /// <remarks>
    /// <para>
    /// 検疫中は、停止時に仕掛けたミキサー出力の保留（消音）が解けないまま <c>Play()</c> も拒否される。
    /// 音声出力が異常停止した場合も音は出ず、位置クロックが音声出力基準のため再生も進まない。
    /// この 2 つは <c>Open()</c> でのみ解除される。
    /// </para>
    /// <para>
    /// 3 つ目の <see cref="DegradationCause.AudioStalled"/> は<b>解除の条件が違う</b>。音声出力が動き出せば
    /// 自動的に消える（開き直す必要はない）。<b>この違いがあるから混ぜられる。</b> あれは経過時間による
    /// 判定で「WASAPI が例外で失敗を申告した」より弱い観測なので、開き直すまで残る形で混ぜると、
    /// 誤検出（スリープ復帰・長時間の GC）のたびに正常な再生を開き直させることになる。
    /// 自動で解ける形なら、誤検出しても出力が戻った時点で案内ごと消える。
    /// </para>
    /// <para>
    /// <b><c>IMediaEngine.IsVideoStalled</c>（映像の滞留）はここに混ぜない。</b> この列挙の消費側は
    /// 「その操作が効かない」ことを前提に案内するが、映像が止まっていても音量・ミュート・シーク・
    /// チャプター移動・速度変更はどれも効く。混ぜると効いた操作に「効きません」と言うことになる
    /// （<c>ensemble-review.md</c> §7——消費側の述語をそのまま使う）。映像の滞留はエンジンが検出時に
    /// 出す通知と、デバッグウィンドウの再生統計で扱う。
    /// </para>
    /// <para>
    /// これら以外の「一時的に音が出ない状態」を混ぜないこと。シーク中のミキサー出力の保留は
    /// すぐ解けるので、それを理由に案内すると正常な操作へ誤った警告を出すことになる。
    /// 文面は種類ごとに場面で決める（停止直後と操作時では言うべきことが違う。<see cref="Stop"/> と
    /// <see cref="DegradationMessageFor"/> を参照）。ここで文面まで共有すると、後始末が完了している
    /// 音声出力の失敗に対して「後始末を完了できませんでした」と言うような嘘になる。
    /// </para>
    /// </remarks>
    private DegradationCause CurrentDegradation =>
        Engine.IsPipelineQuarantined ? DegradationCause.PipelineQuarantined
        : Engine.IsAudioOutputFailed ? DegradationCause.AudioOutputFailed
        : Engine.IsAudioStalled ? DegradationCause.AudioStalled
        : DegradationCause.None;

    /// <summary>操作しても音が変わらない・位置が進まない理由。正常なら null。
    /// 再生・シーク・チャプター移動・ミキサー操作で共通の文面を使う
    /// （場面ごとに言い換えても伝わる内容が増えない）。</summary>
    /// <remarks>
    /// <para>
    /// 滞留（<see cref="DegradationCause.AudioStalled"/>）だけ「開き直してください」と言い切らない。
    /// 自動で解除されうる観測なので、断定すると不要な開き直しを促すことになる。
    /// エンジンが検出した瞬間に出す通知（<c>MediaEngine.DetectAudioStall</c>）は事実だけを伝え、
    /// 復旧手段はこちら——実際に操作して無反応だったとき——で案内する。
    /// </para>
    /// <para>
    /// <b><see cref="CurrentDegradation"/> を自分で読まず、判定済みの値を引数で受ける。</b>
    /// あちらは <c>Engine.IsAudioStalled</c> 経由で現在時刻を読むため、呼ぶたびに答えが変わりうる。
    /// 「種類を決める」と「文面を選ぶ」で 2 度評価すると、その間に滞留が解けて種類と文面が
    /// 食い違う（<c>ensemble-review.md</c> §7）。値が安定していた頃のプロパティのまま残すと踏む。
    /// </para>
    /// </remarks>
    private static string? DegradationMessageFor(DegradationCause cause) => cause switch
    {
        DegradationCause.PipelineQuarantined => "前回の停止処理が完了していません。ファイルを開き直してください",
        DegradationCause.AudioOutputFailed => "音声出力が停止しています。ファイルを開き直してください",
        DegradationCause.AudioStalled => "音声出力が応答していません。改善しない場合はファイルを開き直してください",
        _ => null
    };

    /// <summary>
    /// 縮退のため操作が効かない場合に、理由を利用者へ伝える。
    /// </summary>
    /// <remarks>
    /// <para>
    /// エンジンは縮退中の要求を例外ではなく黙って受け流す。<c>Seek</c> は demux スレッドが無ければ
    /// 位置を覚えるだけで（次の再生の開始位置になる）実際には動かない。
    /// <c>SetTrackVolume</c>/<c>SetTrackMute</c> は書き込み自体は成功するが、検疫時の停止が
    /// 仕掛けたミキサー出力の保留（消音）と音声出力の停止のせいで聴感上は何も起きない。
    /// どちらも <see cref="InvokeEngine"/> は成功と判定するため、放っておくと操作が無言で消える。
    /// </para>
    /// <para>
    /// **UI からエンジンを呼ぶ経路を新設したら、ここを通すか否かを必ず判断すること。**
    /// 現在通しているのは 再生 / シーク / チャプター移動 / 再生速度 / トラック音量 /
    /// ミュート・ソロ / マスター音量 / マスターミュート。停止は文面が違うため
    /// <see cref="Stop"/> が自前で案内する。
    /// </para>
    /// <para>OSD は数秒で消えるため、後から報告と突き合わせられるよう操作名をログにも残す。</para>
    /// <para>
    /// 音声出力の失敗に対する免除（<paramref name="worksWhilePaused"/>）を
    /// <see cref="PlaybackState.Paused"/> だけに限る理由。一時停止は「パイプラインが生きていて
    /// （再生中と同じ）、かつ位置クロックの停止に足を取られない（再生中と違う）」状態であり、
    /// シークが着地フレームを見せられると言い切れるのはここだけ。再生中を免除しないのは、
    /// 位置クロックが音声出力基準で止まっていてシークしても位置も映像も進まないため。
    /// </para>
    /// <para>
    /// 「再生中でなければ」と広げてはいけない。<see cref="PlaybackState.Stopped"/> は
    /// EOF 到達（パイプラインは生きている）と明示的な停止（畳み済み）の両方を指し、
    /// <see cref="PlaybackState"/> からは区別できない。畳んだ後の状態で通しても、シークは
    /// 次の再生の開始位置を覚えるだけで、その再生自体がこの案内で塞がれている
    /// （音声出力が死んだままでは開き直すしかない）。つまみと時間表示だけが動いて
    /// 再生できない状態を作るより、開き直しを促す方が利用者の助けになる。
    /// **既知のトレードオフ**: その代償として、EOF 到達で停止した直後に音声出力が死んでいる場合は、
    /// 実際には着地フレームを見せられるシークまで案内で止める。区別するにはエンジン側で
    /// パイプラインの生存を公開する必要があり、ここだけでは直せない。
    /// 検疫中はパイプラインそのものが無いので、免除は一切効かせない。
    /// </para>
    /// <para>
    /// 滞留（<see cref="DegradationCause.AudioStalled"/>）にはこの免除が要らない。あちらは再生中しか
    /// 真にならず、一時停止すれば縮退の判定自体が消えるため、免除する条件がそもそも成立しない。
    /// </para>
    /// </remarks>
    /// <param name="worksWhilePaused">
    /// 一時停止中なら、音声出力が死んでいても意味のある動作になる操作か（シーク・チャプター移動）。
    /// true なら音声出力の失敗については一時停止中に限って案内を省く。パイプラインが生きているので
    /// シーク要求は捨てられず、着地フレームを表示できる（映像側のプリロールは音声の消費に依存しない）。
    /// 一律に止めると動く操作を塞ぐことになる。
    /// </param>
    /// <returns>縮退していて案内した場合 true（呼び出し側は操作を中止してよい）。</returns>
    private bool NotifyIfDegraded(string operationName, bool worksWhilePaused = false)
    {
        // CurrentDegradation を読むのはこの 1 回だけ。以降は判定済みの cause から導く
        var cause = CurrentDegradation;
        if (cause == DegradationCause.None) return false;
        if (cause == DegradationCause.AudioOutputFailed && worksWhilePaused
            && Engine.State == PlaybackState.Paused)
            return false;
        if (DegradationMessageFor(cause) is not string reason) return false;
        DiagnosticLog.Write("ui", $"{operationName} は縮退中のため効かない: {reason}");
        ShowOsd(reason);
        return true;
    }

    private void OnAudioTrackSettingsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        NoteAudioBalanceSettingChange(e.PropertyName);
        if (_applyingTrackAudioSettings) return;
        if(sender is AudioTrackViewModel track && _videoAudioSettings != null)
        {
            if(e.PropertyName == nameof(AudioTrackViewModel.Volume)) _videoAudioSettings.Session.SetVolume(track.TrackNumber,track.Volume);
            else if(e.PropertyName == nameof(AudioTrackViewModel.IsMuted)) _videoAudioSettings.Session.SetMute(track.TrackNumber,track.IsMuted);
            if(e.PropertyName == nameof(AudioTrackViewModel.Volume) || e.PropertyName == nameof(AudioTrackViewModel.IsMuted))
            {
                _audioSettingsTimer.Stop(); _audioSettingsTimer.Start();
            }
        }
        if (e.PropertyName != nameof(AudioTrackViewModel.IsMuted) && e.PropertyName != nameof(AudioTrackViewModel.IsSolo))
            return;
        UpdateSoloMuting();
        // 縮退中は反映しても音が変わらない。無言だと故障と区別できないので理由を伝える。
        // 案内をここに置くのは、UpdateSoloMuting がファイルを開くときにも呼ばれるため
        // （利用者の操作に限って出す）。
        // UpdateSoloMuting が失敗を通知していてもこちらで上書きする。「N 件失敗」だけでは
        // 次に何をすればよいか分からないため、復旧手段の案内を優先する
        NotifyIfDegraded("トラックミュート切替");
    }

    /// <summary>いずれかのトラックがソロ中なら、ソロ対象以外を実効的にミュートしてエンジンへ反映する。</summary>
    private void UpdateSoloMuting()
    {
        bool anySolo = AudioTracks.Any(t => t.IsSolo);
        // 失敗ごとに OSD を出すとトラック数ぶん上書きし合うため、件数だけまとめて 1 回知らせる
        int failed = 0;
        foreach (var t in AudioTracks)
        {
            if (!InvokeEngine("ミュート切替", () => Engine.SetTrackMute(t.TrackNumber, anySolo ? !t.IsSolo : t.IsMuted), notifyUser: false))
                failed++;
        }
        if (failed > 0) ShowOsd($"ミュート切替に {failed} 件失敗しました");
    }

    [ObservableProperty] private double _positionRatio;

    // PositionRatio は再生位置の表示専用。ここからシークを起こすと、シークバー操作 1 回につき
    // 「バインド経由」と「Seeking イベント経由」で 2 回シークが走る（過去に UI が固まる原因になった）。
    // シーク要求は SeekBarControl.Seeking → SeekTo(TimeSpan) の経路に一本化している

    partial void OnMasterVolumeChanged(double value)
    {
        // スライダー操作でマスター音量を変えたら、ミュート状態と実際に聞こえる音を一致させるため自動的に解除する
        if (IsMasterMuted)
        {
            // セッターが同期的に OnIsMasterMutedChanged を呼び、Engine への反映と OSD 表示まで
            // そちらで完結する。ここで続けて OSD を出すと、失敗表示を上書きしてしまう
            IsMasterMuted = false;
            return;
        }
        if (!InvokeEngine("音量変更", () => Engine.SetMasterVolume((float)(value / 100.0)))) return;
        // 縮退中に「音量 80%」と出すと、操作が効いたように見えて実際には何も聞こえない
        if (!NotifyIfDegraded("音量変更")) ShowOsd($"音量 {value:0}%");
    }

    partial void OnIsMasterMutedChanged(bool value)
    {
        if (!InvokeEngine("ミュート切替", () => Engine.SetMasterVolume(value ? 0f : (float)(MasterVolume / 100.0)))) return;
        DiagnosticLog.Write("ui", $"マスターミュート切替 muted={value}");
        if (!NotifyIfDegraded("マスターミュート切替")) ShowOsd(value ? "ミュート" : "ミュート解除");
    }

    [RelayCommand]
    private void ToggleMute() => IsMasterMuted = !IsMasterMuted;

    [RelayCommand]
    private void ResetMasterVolume() => MasterVolume = AudioVolume.UnityPercent;

    /// <summary>
    /// 描画側から報告された映像の不具合を OSD へ出す。<c>Engine.PlaybackFailed</c> の購読と同じく、
    /// ウィンドウを閉じた後に積み残された継続で破棄済みの OSD タイマーを再始動させないよう守る。
    /// </summary>
    public void ReportVideoFailure(object? sender, string message) =>
        Application.Current.Dispatcher.BeginInvoke(() =>
        {
            if (_isDisposed) return;
            ShowOsd(message);
        });

    /// <summary>操作内容を一瞬だけ画面に表示する（何をしたか分かりにくいという声を受けて追加）。</summary>
    public void ShowOsd(string text)
    {
        OsdText = text;
        _osdTimer.Stop();
        _osdTimer.Start();
    }

    /// <summary>単一ファイルを開く操作（ファイルを開くダイアログ・単一ファイルのドラッグ&amp;ドロップ）の入口。
    /// 同じフォルダ内の対応拡張子ファイルを自動的にプレイリストへ読み込むことで、
    /// 明示的にプレイリストを組んでいなくても次の動画へ自動的に進めるようにする。</summary>
    public void OpenFileWithFolderPlaylist(string path)
    {
        string directory = System.IO.Path.GetDirectoryName(path) ?? string.Empty;
        var siblings = System.IO.Directory.Exists(directory)
            ? System.IO.Directory.EnumerateFiles(directory)
                .Where(f => SupportedVideoExtensions.Extensions.Contains(System.IO.Path.GetExtension(f).ToLowerInvariant()))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList()
            : new List<string>();

        Playlist.Clear();
        Playlist.AddFiles(siblings.Count > 0 ? siblings : new[] { path });
        // 列挙結果に開くファイル自身が含まれないことがある（パス表記の違い等）。
        // 含まれないままだとプレイリスト内の位置が確定せず、自動送りの基準が狂う
        if (!Playlist.Files.Contains(path)) Playlist.AddFiles(new[] { path });
        OpenFile(path);
    }

    /// <summary>アプリ未起動の状態から動画ファイルを1件開いて起動する場合の入口。
    /// 同じフォルダの他ファイルは自動追加せず、渡された1件だけのプレイリストにする。</summary>
    public void OpenSingleFile(string path)
    {
        Playlist.Clear();
        Playlist.AddFiles(new[] { path });
        OpenFile(path);
    }

    /// <summary>
    /// ファイルを開いて再生を開始する。破損ファイル・非対応形式・フォルダの誤指定などで
    /// 開けなかった場合は、開きかけの状態を閉じて表示を「何も開いていない」状態へ戻し
    /// （<see cref="ResetMediaState"/>）、ユーザーへ通知して false を返す。
    /// </summary>
    /// <returns>開けた場合 true。</returns>
    public bool OpenFile(string path)
    {
        if (_isDisposed) return false;
        AutoBalanceCommand.Cancel();
        DiagnosticLog.Write("open", $"OpenFile path={System.IO.Path.GetFileName(path)}");
        // 現在地は開く前に移す。開けなかった場合もここに残ることで、「次へ」を押し直したときに
        // 同じファイルを再試行し続けない。ファイルを開く経路はすべてここを通るため、
        // 経路ごとに現在地を動かすことを覚えておく必要がない
        Playlist.SetCursor(path);
        try
        {
            OpenFileCore(path);
            return true;
        }
        catch (Exception ex)
        {
            // ここで受け止めないと、8 つあるファイルオープン経路のいずれからでも
            // 未処理例外としてアプリ全体が落ちる（フォルダを D&D しただけでも起きる）。
            // Engine.Open 自体は自分で巻き戻すが、その後の Play() が失敗した場合は
            // ファイルを開いたままパイプラインだけ止まった状態が残るため明示的に閉じる。
            // 放置すると「画面は未読み込みなのに再生ボタンで前のファイルが鳴り出す」ことになる
            try { Engine.Close(); }
            catch (Exception closeEx) { DiagnosticLog.WriteFatal("error", $"オープン失敗後の後始末で二次例外: {closeEx}"); }
            ResetMediaState();
            DiagnosticLog.WriteFatal("error", $"ファイルを開けなかった path={path}: {ex}");
            MessageBox.Show(
                $"ファイルを開けませんでした。\n\n{System.IO.Path.GetFileName(path)}\n\n{ex.Message}",
                "MultiTrackPlayer", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    /// <summary>
    /// 画面に出しているメディア情報を「何も開いていない」状態へ戻す。
    /// Engine 側は Open/Play の失敗時に自分で巻き戻すため、こちらは表示状態だけを扱う。
    /// </summary>
    private void ResetMediaState()
    {
        AutoBalanceCommand.Cancel();
        EndVideoAudioSettings();
        Thumbnails.Cancel();
        _titleNoticeTimer.Stop();
        IsTitleNoticeVisible = false;
        CurrentMedia = null;
        Duration = TimeSpan.Zero;
        Position = TimeSpan.Zero;
        Title = "MultiTrackPlayer";
        ThumbnailSheet = null;
        AudioTracks.Clear();
        Chapters.Clear();
        _chapterTimeline = Array.Empty<ChapterInfo>();
        _currentChapterIndex = -1;
        CurrentChapterTitle = string.Empty;
        // PositionRatio は表示専用（値の変更からシークは起こらない）。
        // ここを省くとシークバーのつまみだけ前のファイルの位置に残る
        PositionRatio = 0.0;
    }

    /// <summary>
    /// Engine の操作を実行し、例外はユーザーへ通知したうえで握る。
    /// App は DispatcherUnhandledException で e.Handled を立てない方針のため、
    /// UI スレッドから Engine を直接呼ぶ経路でここを通さないと、操作 1 つでアプリ全体が落ちる。
    /// </summary>
    /// <returns>操作が成功した場合 true。</returns>
    /// <param name="notifyUser">false にすると OSD を出さない（呼び出し側でまとめて通知したい場合に使う）。</param>
    private bool InvokeEngine(string operationName, Action action, bool notifyUser = true)
    {
        if (_isDisposed) return false;
        try
        {
            action();
            return true;
        }
        catch (Exception ex)
        {
            DiagnosticLog.WriteFatal("engine", $"{operationName} に失敗: {ex}");
            if (notifyUser) ShowOsd($"{operationName}に失敗しました");
            return false;
        }
    }

    // UI から Engine を呼ぶ経路はすべてここへ集約する。View 側から Engine を直接叩くと、
    // 例外が未処理のまま Dispatcher へ抜けてアプリ全体が落ちる（App は e.Handled を立てない方針）。
    // JumpTo 系・StepBackward は内部で Seek を呼ぶため、シークと同じ失敗経路を持つ点に注意

    /// <summary>指定位置へシークする。UI からのシーク経路はすべてここを通すこと。</summary>
    /// <returns>シークを要求できた場合 true。縮退中は要求せず false を返す。</returns>
    public bool SeekTo(TimeSpan position)
    {
        if (NotifyIfDegraded("シーク", worksWhilePaused: true))
        {
            // シークバーのつまみは指の位置へ楽観的に動いている（SeekBarControl.SeekTo）。
            // 縮退中は位置の通知が二度と来ないため訂正されず、動いたように見えたまま残る
            RestorePositionRatio();
            return false;
        }
        return InvokeEngine("シーク", () => Engine.Seek(position));
    }

    /// <summary>シークバーのつまみを現在位置から描き直す。位置の通知が来ない状況で、
    /// 楽観的に動かした表示を戻すために使う。尺が不明なときに何もしないのも含め、
    /// 算出はコンストラクタの位置通知の購読と同じにそろえる（片方だけ 0 へ倒すと、
    /// 同じ状況でつまみの行き先が経路によって変わる）。</summary>
    private void RestorePositionRatio()
    {
        if (Duration > TimeSpan.Zero) PositionRatio = Position.TotalSeconds / Duration.TotalSeconds;
    }

    /// <summary>トラック個別の音量を反映する。正常時は OSD を出さない（スライダー操作のたびに
    /// 出すと連続して上書きし合う）が、縮退中は音が変わらない理由を伝える。</summary>
    public void SetTrackVolume(int trackNumber, float volume)
    {
        if (!InvokeEngine("音量変更", () => Engine.SetTrackVolume(trackNumber, volume))) return;
        NotifyIfDegraded("トラック音量変更");
    }

    public void AttachVideoOutput(IntPtr hwnd)
        => InvokeEngine("映像出力の接続", () => Engine.AttachVideoOutput(hwnd));

    // チャプター移動は内部で Seek を呼ぶため、縮退中は同じく無言で消える。
    // 呼び出し側は戻り値を見て「次のチャプター」等の OSD を出すので、ここで false を返さないと
    // 移動していないのに移動したように見える

    public bool JumpToNextChapter()
        => !NotifyIfDegraded("次のチャプターへ移動", worksWhilePaused: true)
           && InvokeEngine("次のチャプターへ移動", Engine.JumpToNextChapter);

    public bool JumpToPreviousChapter()
        => !NotifyIfDegraded("前のチャプターへ移動", worksWhilePaused: true)
           && InvokeEngine("前のチャプターへ移動", Engine.JumpToPreviousChapter);

    public bool JumpToChapter(int index)
        => !NotifyIfDegraded("チャプターへ移動", worksWhilePaused: true)
           && InvokeEngine("チャプターへ移動", () => Engine.JumpToChapter(index));

    public bool RemoveUserChapter(ChapterInfo chapter)
        => InvokeEngine("チャプター削除", () => Engine.RemoveUserChapter(chapter));

    private void OpenFileCore(string path)
    {
        EndVideoAudioSettings();
        _sessionGeneration++;
        Engine.Open(path);
        var info = Engine.CurrentMedia!;
        // 音量変更のフックはミュートを解除するため、ファイル切替では表示値だけを更新する。
        // 値が既に既定音量でも、Openで作り直されたミキサーへ必ず反映してから再生を始める。
#pragma warning disable MVVMTK0034 // 生成プロパティのミュート解除フックを意図的に通さない。
        SetProperty(ref _masterVolume, AudioVolume.DefaultPercent, nameof(MasterVolume));
#pragma warning restore MVVMTK0034
        Engine.SetMasterVolume(IsMasterMuted ? 0f : (float)(MasterVolume / AudioVolume.UnityPercent));
        CurrentMedia = info;
        Duration = info.Duration;
        Title = System.IO.Path.GetFileName(path) + " - MultiTrackPlayer";

        ThumbnailSheet = null;
        Thumbnails.RequestForFile(path, info.Duration, info.Width, info.Height);

        string directory = System.IO.Path.GetDirectoryName(path) ?? string.Empty;
        bool hasSavedDefault = Settings.DefaultMutedTracksByDirectory.TryGetValue(directory, out var mutedTracks);

        AudioTracks.Clear();
        foreach (var track in info.AudioTracks)
        {
            var trackVm = new AudioTrackViewModel(track, (n, v) => SetTrackVolume(n, v));
            // このフォルダに保存済みの既定ミュートがあればそれを、無ければトラック1のみ再生する既定値を適用する
            trackVm.IsMuted = hasSavedDefault
                ? mutedTracks!.Contains(trackVm.TrackNumber)
                : trackVm.TrackNumber != 1;
            trackVm.PropertyChanged += OnAudioTrackSettingsChanged;
            AudioTracks.Add(trackVm);
        }
        UpdateSoloMuting();

        try
        {
            var audioSettings=new VideoAudioSettingsPersistence(path,info.AudioTracks.Select(t=>t.TrackNumber),
                hasSavedDefault ? mutedTracks : null);
            _videoAudioSettings=audioSettings;
            ApplyVideoAudioSettings(audioSettings);
            _ = RestoreVideoAudioSettingsAsync(audioSettings);
        }
        catch(Exception ex) { ReportAudioSettingsFailure(ex); }

        RefreshChapters();
        Engine.Play();
        _titleNoticeTimer.Stop();
        IsTitleNoticeVisible = true;
        _titleNoticeTimer.Start();
        _ = Engine.ResolveChapterIdentityAsync();
    }

    private async Task RestoreVideoAudioSettingsAsync(VideoAudioSettingsPersistence settings)
    {
        try
        {
            await settings.ResolveAsync();
        }
        catch(OperationCanceledException) when(settings.IsClosed) { }
        catch(Exception ex)
        {
            DiagnosticLog.WriteFatal("audioSettings",$"動画別音声設定の識別・復元に失敗: {ex}");
            if(!_isDisposed && ReferenceEquals(_videoAudioSettings,settings)) ShowOsd("動画の音声設定を保存・復元できませんでした");
        }
        finally
        {
            // 保存だけが失敗しても、読めた設定と利用者の操作は再生側へ反映する。
            if(!_isDisposed && ReferenceEquals(_videoAudioSettings,settings)) ApplyVideoAudioSettings(settings);
        }
    }

    private void ApplyVideoAudioSettings(VideoAudioSettingsPersistence settings)
    {
        _applyingTrackAudioSettings=true;
        try
        {
            var saved=settings.Session.Snapshot();
            foreach(var track in AudioTracks)
                if(saved.TryGetValue(track.TrackNumber,out var value))
                {
                    track.Volume=value.VolumePercent;
                    track.IsMuted=value.IsMuted;
                }
            UpdateSoloMuting();
        }
        finally { _applyingTrackAudioSettings=false; }
    }

    private void FlushVideoAudioSettings()
    {
        try { _videoAudioSettings?.Flush(); }
        catch(Exception ex) { ReportAudioSettingsFailure(ex); }
    }

    private void EndVideoAudioSettings()
    {
        _audioSettingsTimer.Stop();
        FlushVideoAudioSettings();
        _videoAudioSettings?.EndSession();
        _videoAudioSettings=null;
        foreach(var track in AudioTracks) track.PropertyChanged-=OnAudioTrackSettingsChanged;
    }

    private void ReportAudioSettingsFailure(Exception ex)
    {
        DiagnosticLog.WriteFatal("audioSettings",$"動画別音声設定の保存・読込に失敗: {ex}");
        ShowOsd("動画の音声設定を保存・読込できませんでした");
    }

    /// <summary>シークバーのマーカーを作る。算出（比率・範囲の丸め）は
    /// <see cref="ChapterMarkers"/> にあり、ここは現在のチャプターと尺を渡すだけ。</summary>
    public IReadOnlyList<ChapterMarker> BuildChapterMarkers()
        => ChapterMarkers.Build(Chapters.Select(c => (c.Chapter.StartTime, c.Title)), Duration);

    public void RefreshChapters()
    {
        _chapterTimeline = Engine.GetChapters().ToArray();
        Chapters.Clear();
        foreach (var ch in _chapterTimeline)
            Chapters.Add(new ChapterViewModel(ch));
        _currentChapterIndex = -1;
        // ファイル切替直後は表示用Positionに前動画の位置が残りうるため、エンジンの現位置を使う。
        UpdateCurrentChapterHighlight(Engine.Position);
    }

    /// <summary>
    /// 現在再生位置が属するチャプターの行だけを IsCurrent 切り替えでハイライトする。
    /// PositionChanged は再生中高頻度で発火するため、一覧全体の再構築は避ける。
    /// </summary>
    private void UpdateCurrentChapterHighlight(TimeSpan position)
    {
        var chapter = ChapterPlaybackState.Resolve(_chapterTimeline, position);
        CurrentChapterTitle = chapter.Title;
        int idx = chapter.Index;
        if (idx == _currentChapterIndex) return;
        if (_currentChapterIndex >= 0 && _currentChapterIndex < Chapters.Count)
            Chapters[_currentChapterIndex].IsCurrent = false;
        if (idx >= 0)
            Chapters[idx].IsCurrent = true;
        _currentChapterIndex = idx;
    }

    public void RenameChapter(ChapterViewModel chapter, string newTitle)
    {
        if (!chapter.IsUserDefined || string.IsNullOrWhiteSpace(newTitle)) return;
        if (!InvokeEngine("チャプター名の変更", () => Engine.RenameUserChapter(chapter.Chapter, newTitle))) return;
        RefreshChapters();
    }

    [RelayCommand]
    private void PlayPause()
    {
        // 分岐はエンジンの実状態で判断する（表示用プロパティは通知経由で遅れて追従するため）
        if (Engine.State == PlaybackState.Playing)
        {
            if (!InvokeEngine("一時停止", Engine.Pause)) return;
            ShowOsd("一時停止");
        }
        else
        {
            // 縮退中は Play() が必ず失敗する（検疫中はパイプラインの再構築を拒否し、音声出力が
            // 死んでいる場合は位置クロックが進まない）。InvokeEngine の汎用 OSD
            // （「再生に失敗しました」）だけでは原因も復旧手段も伝わらず、「ボタンを押しても
            // 何も起きない」ように見えるため個別に案内する。
            // OSD の一度きりの通知を見逃した場合でも、操作のたびにここで再案内される
            if (NotifyIfDegraded("再生")) return;
            // Play() はパイプライン構築に失敗すると（自身を巻き戻したうえで）例外を送出する
            if (!InvokeEngine("再生", Engine.Play)) return;
            ShowOsd("再生");
        }
    }

    [RelayCommand]
    private void Stop()
    {
        if (!InvokeEngine("停止", Engine.Stop)) return;
        Position = TimeSpan.Zero;
        UpdateCurrentChapterHighlight(Position);
        // つまみも一緒に戻す。ここを省くと時間表示だけ 0 になり、つまみは停止した位置に
        // 取り残される（次の再生は先頭から始まるので、つまみの位置は嘘になる）。
        // RestorePositionRatio ではなく 0 を直接入れるのは、停止後の行き先が「現在位置」ではなく
        // 常に先頭だから。あちらは尺が不明なら何もしないため、尺を報告しないファイルで
        // つまみだけ取り残される（ResetMediaState が 0 を直接入れているのと同じ理由）
        PositionRatio = 0.0;
        // 縮退している場合に「停止」とだけ出すと正常に停止したように見え、気づく手段が
        // 「もう一度再生を押す」以外になくなる。文面は種類ごとに変える。検疫では音声出力・
        // バッファ・クロックの後始末が省略されている（消音のみ）が、音声出力の失敗では
        // 後始末そのものは完了しているため、同じ文言では嘘になる。
        // 滞留（AudioStalled）は再生中しか真にならないので、ここへ到達した時点で必ず消えている。
        // 既定の「停止」へ落ちるのが正しい（節を足すと到達しない文面が残る）
        ShowOsd(CurrentDegradation switch
        {
            DegradationCause.PipelineQuarantined => "停止（後始末を完了できませんでした。ファイルを開き直してください）",
            DegradationCause.AudioOutputFailed => "停止（音声出力が停止しています。ファイルを開き直してください）",
            _ => "停止"
        });
    }

    [RelayCommand]
    private void StepForward()
    {
        if (Engine.State != PlaybackState.Paused) return;
        if (!InvokeEngine("コマ送り", Engine.StepForward)) return;
        ShowOsd("コマ送り");
    }

    [RelayCommand]
    private void StepBackward()
    {
        if (Engine.State != PlaybackState.Paused) return;
        if (!InvokeEngine("コマ戻し", Engine.StepBackward)) return;
        ShowOsd("コマ戻し");
    }

    public void Skip(double seconds)
    {
        if (!SeekTo(Position + TimeSpan.FromSeconds(seconds))) return;
        ShowOsd(seconds >= 0 ? $"+{seconds:0}秒" : $"{seconds:0}秒");
    }

    public void ChangeSpeed(double delta)
    {
        PlaybackSpeed = Math.Clamp(PlaybackSpeed + delta, 0.1, 2.0);
        if (!InvokeEngine("速度変更", () => Engine.SetPlaybackSpeed(PlaybackSpeed))) return;
        // Engine.SetPlaybackSpeed は状態を見ずに値を書くだけなので、縮退中でも成功して見える。
        // 音も映像も進んでいない状態で「速度 1.25x」と出すと、効いたように誤解させる
        if (!NotifyIfDegraded("速度変更")) ShowOsd($"速度 {PlaybackSpeed:0.00}x");
    }

    public void SetSpeed(double speed)
    {
        PlaybackSpeed = speed;
        if (!InvokeEngine("速度変更", () => Engine.SetPlaybackSpeed(speed))) return;
        if (!NotifyIfDegraded("速度変更")) ShowOsd($"速度 {PlaybackSpeed:0.00}x");
    }

    public void ToggleChapterAtCurrentPosition()
    {
        var near = Engine.FindUserChapterNear(Position, TimeSpan.FromSeconds(0.5));
        if (near != null)
        {
            if (!InvokeEngine("チャプター削除", () => Engine.RemoveUserChapter(near))) return;
            ShowOsd("チャプター削除");
        }
        else
        {
            if (!InvokeEngine("チャプター追加", () => Engine.AddUserChapter(new ChapterInfo(0, $"Chapter {Chapters.Count + 1}", Position, true)))) return;
            ShowOsd("チャプター追加");
        }
        RefreshChapters();
    }

    public void PlayNext()
    {
        var next = Playlist.PeekNext();
        if (next != null) OpenFile(next);
    }

    public void PlayPrevious()
    {
        var prev = Playlist.PeekPrevious();
        if (prev != null) OpenFile(prev);
    }

    // PlaybackEnded はスレッドプールのタイマーから発火する。PlaybackState は DebugWindow が
    // バインドしており、UI スレッド以外から更新するとバインディングが例外を投げてプロセスごと落ちる。
    // 次ファイルの決定も UI 操作と同じスレッドで行いたいので、
    // 分岐ごとではなくメソッド全体を UI スレッドへ移す。
    // 積んだ継続はウィンドウが閉じた後に実行されることがあるため _isDisposed で弾く
    private void OnPlaybackEnded()
    {
        // 継続が実行されるまでの間に手動で別のファイルを開かれると、古いセッション由来の
        // この継続が新しい再生の状態を上書きしてしまう（末尾ファイルの終了直後に別ファイルを
        // 開くと、再生中なのに PlaybackState だけ Stopped に巻き戻る）。
        // 発火時点の世代を捕まえておき、変わっていたら何もしない
        int generation = _sessionGeneration;
        System.Windows.Application.Current.Dispatcher.BeginInvoke(() =>
        {
            if (_isDisposed || generation != _sessionGeneration) return;
            // 自動送りは「意図せず同じ動画が繰り返される」等の問い合わせが出やすい箇所なので、
            // どの位置を基準に何を選んだかを追えるようにしておく
            DiagnosticLog.Write("playlist",
                $"自動送り判定 cursorIndex={Playlist.CursorIndex} fileCount={Playlist.Files.Count} " +
                $"cursorPath={Playlist.CursorPath ?? "(なし)"} hasOrigin={Playlist.HasAdvanceOrigin}");
            // 起点が未確定のまま次送りすると、PeekNext が先頭のファイル
            // （＝いま再生し終えたファイル自身になりうる）を返し、延々と再生を繰り返す。
            // 現在地のファイルをプレイリストから削除した場合は、空いた位置が起点として
            // 残るため、CursorIndex が -1 でも自動送りは続く
            if (!Playlist.HasAdvanceOrigin) return;
            // 次が無い場合（末尾）の停止状態はエンジンが通知するので、ここでは何もしない。
            // 次はあるが開けなかった場合は OpenFile がユーザーへ通知し、現在地は
            // 開けなかったファイルへ移る（「次へ」でその先に進める）
            var next = Playlist.PeekNext();
            DiagnosticLog.Write("playlist", $"自動送り結果 next={next ?? "(なし＝停止)"}");
            if (next != null) OpenFile(next);
        });
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        AutoBalanceCommand.Cancel();
        EndVideoAudioSettings();
        _isDisposed = true;
        // 破棄後にティックが後追いで発生し、閉じたウィンドウのバインド先を触るのを防ぐ
        _osdTimer.Stop();
        _uiResponsivenessProbe.Dispose();
        _titleNoticeTimer.Stop();
        Thumbnails.Cancel();
        // ネイティブ資源の解放を含むため例外を投げうる。ここで漏らすとウィンドウを
        // 閉じている最中にアプリが落ちるので、記録に留めて終了処理は続行する
        try { Engine.Dispose(); }
        catch (Exception ex) { DiagnosticLog.WriteFatal("engine", $"エンジンの破棄に失敗: {ex}"); }
    }
}
