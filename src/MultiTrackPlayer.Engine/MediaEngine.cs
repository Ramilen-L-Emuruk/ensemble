using MultiTrackPlayer.Core.Enums;
using MultiTrackPlayer.Core.Interfaces;
using MultiTrackPlayer.Core.Models;
using MultiTrackPlayer.Engine.Audio;
using MultiTrackPlayer.Engine.Decoding;
using MultiTrackPlayer.Engine.Diagnostics;
using MultiTrackPlayer.Engine.Pipeline;
using MultiTrackPlayer.Engine.Rendering;
using MultiTrackPlayer.Engine.Sync;
using MultiTrackPlayer.Engine.Utilities;
using MultiTrackPlayer.Engine.Video;
using NAudio.Wave;
using Sdcb.FFmpeg.Raw;
using static Sdcb.FFmpeg.Raw.ffmpeg;
using System.Diagnostics;
using System.Runtime.InteropServices;
using CorePlaybackState = MultiTrackPlayer.Core.Enums.PlaybackState;

namespace MultiTrackPlayer.Engine;

public unsafe class MediaEngine : IMediaEngine
{
    private AVFormatContext* _fmtCtx;
    // 描画・デコードで共有する自前 D3D11 デバイス。初回 Open 時に一度だけ遅延生成し、ファイル切替では作り直さない。
    // GPU 無し環境等で生成に失敗した場合は null のままとし、VideoDecoder は従来の FFmpeg 自前生成経路へフォールバックする。
    private GpuDeviceContext? _gpuDevice;
    private bool _gpuDeviceInitAttempted;
    /// <summary>
    /// 共有 HW デバイスコンテキストの生成を試したか。<b>成否に関わらず立つ</b>。
    /// 理由は <see cref="EnsureSharedHwDeviceCtx"/>。
    /// </summary>
    private bool _sharedHwDeviceCtxInitAttempted;
    // FFmpeg の HW デバイスコンテキスト（D3D11VA）。共有 D3D11 デバイスと同様に初回 Open 時に一度だけ生成して使い回す。
    // ファイル切替のたびに av_hwdevice_ctx_init/uninit を繰り返すとネイティブヒープを破損させ連続 D&D でクラッシュしたため、
    // 1つを全 VideoDecoder が av_buffer_ref で参照共有する。GPU 無し環境等では null のままとしフォールバックする。
    private AVBufferRef* _sharedHwDeviceCtx;
    private VideoDecoder? _videoDecoder;
    // 検疫時は Clear ではなく「空インスタンスへの差し替え」で旧実体を残す必要があるため readonly にしない。
    // 取り残されたデコード／demux スレッドは、コンストラクタで受け取った同一インスタンスを持ち続けており、
    // Clear するとそのスレッドのインデックスアクセスと競合する
    private List<AudioDecoder> _audioDecoders = new();
    private List<AudioTrackState> _audioStates = new();
    private Dictionary<int, int> _audioStreamToTrack = new();
    // volatile: 書き換えるのは UI スレッド（ファイル切替・破棄）だが、OnRead のフックは音声
    // レンダースレッドからこの値を読んで「今のパイプラインのミキサーか」を判定する。
    // 片側だけ Volatile.Read で読んでも書き込み側と対にならないので、フィールドごと揃える
    private volatile MultiTrackMixer? _mixer;
    // volatile: 書き換えるのは UI スレッド（ファイル切替・破棄）だが、停止通知のハンドラは
    // 音声出力の内部スレッドからこの値を読んで「今のパイプラインの出力か」を判定する。
    // すぐ上の _mixer と同じ形で、片側だけ Volatile.Read で読んでも書き込み側と対にならないため
    // フィールドごと揃える。**古い値が見えると、本物の異常停止を「旧出力からの通知」と
    // 誤判定して記録も通知も落とす**（判定の詳細は OnAudioOutputStopped）
    private volatile IAudioOutput? _audioOutput;

    /// <summary>
    /// 音声出力を作る手立て。既定は WASAPI で、<b>差し替えるのはテストだけ</b>。
    /// 実デバイスを持たない出力を挿せば、パイプライン全体を <c>dotnet test</c> の中で動かせる。
    /// </summary>
    private readonly Func<int, IAudioOutput> _audioOutputFactory;

    /// <summary>
    /// <see cref="_audioOutput"/> の停止通知に掛けている購読。解除するために覚えている。
    /// </summary>
    /// <remarks>
    /// <b>ラムダで購読するのは、送り主を実装に委ねないため。</b> イベントの <c>sender</c> は
    /// 発火する側が決める値で、こちらからは正しさを確かめようがない。代わりに
    /// <see cref="SetupAudio"/> が作った実体をラムダで捕まえて
    /// <see cref="OnAudioOutputStopped"/> へ渡せば、<b>比較する相手は常に自分が掴んだ参照</b>に
    /// なり、実装側の約束に依存しなくなる。
    /// <para>
    /// <see cref="_audioOutput"/> と対で設定・破棄する（<see cref="SetupAudio"/> と
    /// <see cref="DisposeDecoders"/> の 2 箇所だけ）。片方だけ残すと購読が外れない。
    /// </para>
    /// </remarks>
    private EventHandler<StoppedEventArgs>? _audioOutputStoppedHandler;

    /// <summary>
    /// UI が設定したマスター音量。ファイルを開くたびに MultiTrackMixer を作り直すため、ここで
    /// 保持して SetupAudio で再適用しないと既定値（1.0）へ黙って戻る。ミュート中に別のファイルを
    /// 開くと「ミュート表示のまま音が全開で鳴る」ことになる。
    /// </summary>
    private float _masterVolume = MultiTrackMixer.DefaultMasterVolume;

    // ffplay 型パイプライン: demux/デコードは各専用スレッドが担当し、AVFormatContext は DemuxThread が唯一専有する
    private VideoPacketQueue? _videoQueue;
    private AudioPacketQueue? _audioQueue;
    // 映像フレームリング（読み出し側の共通契約）。HW デコード時は GPU ゼロコピー版、そうでなければ CPU 版。
    private IVideoFrameRing? _videoRing;
    // GPU 経路でのみ生成される色変換器（enumerator/processor を所有）。CPU 経路では null。
    private GpuFrameConverter? _videoConverter;
    private DemuxThread? _demuxThread;
    private VideoDecodeThread? _videoDecodeThread;
    private AudioDecodeThread? _audioDecodeThread;
    private Thread? _demuxThreadHandle;
    private Thread? _videoDecodeThreadHandle;
    private Thread? _audioDecodeThreadHandle;
    // パイプラインの世代。停止待ちがタイムアウトしたデコードスレッドが後から自力回復して
    // プリロール完了を通知してくると、そのコールバックは MediaEngine の「現在の」フィールドを
    // 触るため、新しいパイプラインの音声出力保留を実プリロール完了前に解除してしまう
    //（早送り・A-V ズレの再発）。各スレッドは構築時の世代を握り、一致しない通知は捨てる
    private volatile int _pipelineGeneration;
    // リングの Flush の呼び出し規約違反を記録したか。WriteFatal は数百ms ブロックするため
    // 毎シーク記録すると症状が「固まる」から「毎回のシークが遅れる」へ化けて診断しづらくなる。
    // パイプラインを作り直すたびにリセットする（DemuxThread 側の _flushViolationLogged と対称）
    private bool _ringFlushViolationLogged;
    private Timer? _statusTimer;
    private volatile bool _playbackEndedFired;

    // 案Y: 映像を子ウィンドウのスワップチェーンへ vsync Present する vout（GPU デコード経路のときのみ稼働）。
    // 稼働中は UI の CompositionTarget.Rendering プルを使わず、専用スレッドが vsync（waitable）ごとに提示する。
    private IntPtr _videoOutputHwnd;
    private SwapChainVideoPresenter? _swapPresenter;
    private VideoViewport _videoViewport = VideoViewport.Fit;
    public void SetVideoViewport(VideoViewport viewport) => Volatile.Write(ref _videoViewport,viewport);
    private Thread? _voutThreadHandle;
    private volatile bool _voutRunning;
    // vout スレッドの世代。_voutRunning はインスタンス共有の単一フィールドなので、停止待ちが
    // タイムアウトした旧 vout スレッドが Present から抜けたときに、新セッションが立てた
    // _voutRunning=true を自分への継続指示と誤認して旧スワップチェーンへ Present し続けてしまう
    //（同一 HWND を 2 つのスワップチェーンが二重駆動する）。各スレッドは開始時の世代を覚え、
    // 一致しなくなったら自分が過去の世代だと判断して抜ける
    private volatile int _voutGeneration;

    // 映像提示を畳んだときにユーザーへ出す文面。デバイス喪失とそれ以外を必ず区別する。
    //
    // vout を畳むと _swapPresenter が null になり IsVideoOutputActive が false へ落ちるため、
    // UI 側は自動的に CompositionTarget.Rendering の pull 経路（D3DImagePresenter）へ切り替わる。
    // swapchain だけが壊れてデバイスは生きている場合、この切り替えで映像は復活しうる。
    // 一方デバイス自体が失われている場合は pull 経路でも表示できない。
    // 「停止しました」と一律に案内すると前者で実態と食い違うので、文面を分ける
    private const string DeviceLostMessage =
        "映像デバイスが失われたため映像を表示できません（ファイルを開き直してください）";
    private const string VideoOutputFellBackMessage =
        "高速表示に問題が発生したため通常表示に切り替えました";
    private long _lastVoutPull;

    // Paused 中に表示するフレーム（Step/Seek で更新）。Playing 中は使わず TryLeaseDue を直接使う
    private readonly object _heldFrameLock = new();
    private VideoFrameLease? _heldLease;
    private bool _heldFrameConsumed = true;

    // audio-master クロック: mixer が書いたサンプル軸のセグメントマップ + WASAPI 実位置の写像
    private readonly PlaybackClock _clock = new(AudioDecoder.OutSampleRate);
    private IPlaybackPositionSource? _positionSource;
    private double _pendingAnchorTarget;
    private int _awaitingAnchor;

    // シーク後の音声・映像プリロール完了の両方を待つゲート（早送りバグの根治。詳細は Seek() 参照）。
    // ミキサー出力保留の反映まで担わせている（ApplyMixerHold の説明を参照）
    private readonly PrerollGate _prerollGate;

    private MediaInfo? _currentMedia;
    // SetState 以外からも素の読み取りが多数あるため volatile にする（書き込みは _stateLock で直列化）
    private volatile CorePlaybackState _state = CorePlaybackState.Stopped;
    private readonly object _stateLock = new();
    // 停止時に読み取り位置を巻き戻せなかった（スレッドが止まりきらなかった）ことを覚えておく。
    // このまま次の再生に入ると、実際の内容は停止位置からなのに表示だけ 0 秒から進んでしまう
    private bool _rewindSkipped;

    // 停止待ちがタイムアウトし、パイプラインのスレッドがまだ生きている可能性がある状態。
    // このとき AVFormatContext・デコーダ・キュー・リング・変換器はそのスレッドが触りうるため、
    // 解放も再構築もしてはならない（解放すればネイティブヒープが壊れ、再構築すれば同じ
    // AVFormatContext を 2 つの demux スレッドが読むことになる）。解除はファイルを開き直したときのみ。
    private bool _threadsAbandoned;
    // 上記のため解放できなかったオブジェクトの置き場。参照を持ち続けることでファイナライザ
    //（Vortice の COM ラッパー等）経由の解放も起きないようにする。意図的なリーク
    private readonly List<object> _quarantined = new();
    // demux の I/O を中断するための門。ファイルごとに 1 つ作る
    private IoInterruptGate? _ioGate;

    /// <summary>本番用。音声出力は WASAPI 共有モードを使う。</summary>
    public MediaEngine() : this(static latencyMs => new WasapiAudioOutput(latencyMs))
    {
    }

    /// <summary>
    /// 音声出力の生成を差し替えられる形。<b>テスト専用。</b>
    /// </summary>
    /// <param name="audioOutputFactory">
    /// 要求レイテンシ（ミリ秒）を受けて音声出力を作る。<see cref="SetupAudio"/> がファイルを
    /// 開くたびに呼ぶため、<b>呼ばれるたび新しいインスタンスを返すこと</b>——使い回すと、
    /// 検疫（スレッドが停止しなかったときに旧一式を解放せず残す経路）を通った後で
    /// 前のファイルの出力が次のファイルと共有され、破棄済みのものを触りうる。
    /// </param>
    /// <param name="timings">
    /// 滞留検出の閾値と猶予。<c>null</c> なら本番の値（<see cref="DefaultStallTimings"/>）。
    /// <b>短くするのはテストだけ。</b> 本番の値は実時間で 3〜5 秒あり、そのまま待つと
    /// テスト全体の所要時間が桁で変わる。
    /// </param>
    internal MediaEngine(Func<int, IAudioOutput> audioOutputFactory, StallTimings? timings = null)
    {
        _audioOutputFactory = audioOutputFactory;
        _prerollGate = new PrerollGate(ApplyMixerHold);
        _timings = timings ?? DefaultStallTimings;
        _audioStallDetector = new StallDetector(_timings.AudioThresholdMs);
        _videoStallDetector = new StallDetector(_timings.VideoThresholdMs);
        _clockStallDetector = new StallDetector(_timings.ClockThresholdMs);
    }

    /// <summary>
    /// 本番の滞留検出のタイミング。
    /// </summary>
    /// <remarks>
    /// <b>値とその根拠は下の各定数の doc が単一の情報源。</b> ここはそれを束ねるだけ
    /// （<see cref="StallTimings"/> 側にも書き写さない）。
    /// </remarks>
    private static StallTimings DefaultStallTimings => new(
        AudioThresholdMs: AudioStallThresholdMs,
        VideoThresholdMs: VideoStallNotifyThresholdMs,
        ClockThresholdMs: ClockStallThresholdMs,
        PrerollGraceMs: PrerollGraceMs);

    /// <summary>
    /// このエンジンが使う滞留検出のタイミング。<b>記録の文面もここから組む</b>——
    /// 定数を直接埋め込むと、差し替えられたときに<b>実際に使った閾値と食い違う</b>。
    /// </summary>
    private readonly StallTimings _timings;

    /// <summary>
    /// ミキサーの実音声出力の保留を反映する。<b><see cref="PrerollGate"/> のロック内から呼ばれる</b>ため、
    /// 別のロックを取る処理・ブロックしうる処理（診断ログのファイル I/O を含む）をここへ足さないこと。
    /// 記録は呼び出し側（<see cref="Seek"/> / 各プリロール完了通知）で行う。
    /// </summary>
    private void ApplyMixerHold(bool hold)
    {
        MultiTrackMixer? mixer = _mixer;
        if (mixer != null) mixer.HoldOutput = hold;
    }

    /// <summary>
    /// <c>av_read_frame</c> / <c>avformat_seek_file</c> の I/O を中断させるための門。
    /// これが無いと、遅いストレージ（OneDrive のプレースホルダ・ネットワーク共有・スピンアップ中の
    /// 外付けドライブ）で demux スレッドが数十秒戻らず、停止待ちが必ずタイムアウトする。
    /// コールバックはネイティブ側が関数ポインタで保持するため、対応する AVFormatContext が生きている間は
    /// このインスタンスを GC から守る必要がある（解放できなかった場合は検疫して永久に保持する）。
    /// </summary>
    private sealed class IoInterruptGate
    {
        public volatile bool Abort;
        public AVIOInterruptCB_callback? Callback;
    }
    private double _playbackSpeed = 1.0;
    private List<ChapterInfo> _chapters = new();
    private ChapterPersistenceSession? _chapterSession;
    private CancellationTokenSource? _chapterIdentityCancellation;
    public event EventHandler? ChaptersChanged;
    // 映像の1フレーム時間（秒）: due 判定・プリロール猶予・フレームドロップ閾値に使用
    private double _videoFrameDuration = 1.0 / 30.0;
    // フレームドロップ統計（100フレームごとに StatisticsUpdated イベントで通知）
    private int _droppedFrames;
    private int _displayedFrames;

    public MediaInfo? CurrentMedia => _currentMedia;
    /// <summary>現在の再生状態。UI 側はこの値を唯一の情報源として表示すること。</summary>
    /// <remarks>読み取りは volatile で足りる。書き込みだけ <c>_stateLock</c> で直列化している。</remarks>
    public CorePlaybackState State => _state;

    /// <summary>
    /// パイプラインのスレッドが停止しきらず、ネイティブ資源を解放できないまま取り残された状態。
    /// この間は再生を再開できない（同じ AVFormatContext を 2 つの demux スレッドが読むのを避けるため）。
    /// ファイルを開き直すと解除される。表示側はこれを見て復旧手段を案内すること。
    /// </summary>
    public bool IsPipelineQuarantined => _threadsAbandoned;

    /// <summary>
    /// 音声出力（WASAPI）が異常停止した状態。この間は再生を再開できない（音声出力を基準に
    /// 再生位置クロックを進めているため、再開しても位置と映像が進まない）。ファイルを開き直すと
    /// 解除される。OSD の一度きりの通知は見逃されうるので、表示側が操作のたびに再案内できるよう
    /// 状態としても残す。
    /// </summary>
    public bool IsAudioOutputFailed => _audioOutputFailed;

    private volatile bool _audioOutputFailed;

    /// <summary>
    /// vout が異常終了した時刻。この直後は滞留検出の<b>通知</b>を控える
    /// （<see cref="VoutFailureQuietMs"/>）。
    /// </summary>
    /// <remarks>
    /// vout は停止時に「映像デバイスが失われたため…（ファイルを開き直してください）」という
    /// <b>原因が特定できて行動もはっきりした案内</b>を出す。その直後に滞留検出が
    /// 「映像が更新されていません」を重ねても、同じ 1 つの事故に対して説明が二重に出るだけで
    /// 利用者の役には立たない。
    /// <para>
    /// <b>時刻で持つ理由。</b> 「vout が落ちた」を固定フラグにすると、停止理由に
    /// <b>GPU から CPU 経路へのフォールバック</b>（デバイスは生きており、映像は <c>TryGetFrame</c>
    /// 経由で出続ける）が含まれるため、復帰後に起きた<b>無関係な別の停止</b>の通知まで永久に消える。
    /// 逆に「1 枚提示できたら解除」にすると、<c>TryLeaseDue</c> は <c>SlotSequencer</c> の状態機械
    /// だけを見る純ロジックで GPU に触らないため、デバイス喪失後もリング内の既デコード済みフレームを
    /// リースできてしまい、実際には描画できていないのに解除してしまう。
    /// <b>どちらの述語も事実からずれる</b>ので、素直に「案内を出した直後か」を時刻で見る
    /// （<c>ensemble-review.md</c> §7）。
    /// </para>
    /// <para>
    /// <b>記録（<c>WriteFatal</c>）は抑えない。</b>「vout の停止後、実際に映像が止まっていた」という
    /// 事実は事後調査でこそ効く（音声側の <see cref="_audioOutputFailed"/> と同じ判断）。
    /// </para>
    /// </remarks>
    private long _lastVoutFailureTicks;

    /// <summary>
    /// vout の異常終了を案内した後、滞留の通知を控える時間。OSD の表示は 1.2 秒で消えるので、
    /// 同じ事故の説明が続けて出ないだけの長さがあれば足りる。長く取ると、この間に起きた
    /// 別の停止を取りこぼす。
    /// </summary>
    private const int VoutFailureQuietMs = 5000;

    /// <summary>
    /// 音声出力（ミキサーの <c>Read</c>）が閾値を超えて動いていない状態。<see cref="IsAudioOutputFailed"/>
    /// と違い、出力が戻れば自動で解除される（ファイルを開き直す必要はない）。
    /// </summary>
    /// <remarks>
    /// 再生中に限って真になる。一時停止中は <c>Read</c> が止まるのが正常なので、状態を条件に含めないと
    /// 一時停止しているだけで滞留と申告してしまう。判定は <see cref="DetectAudioStall"/> と同じ述語
    /// （<c>StallDetector</c> が唯一の定義元）を使う。
    /// </remarks>
    public bool IsAudioStalled =>
        _state == CorePlaybackState.Playing && _audioStallDetector.IsStalled(Environment.TickCount64);

    /// <summary>
    /// 映像フレームが閾値を超えて提示されていない状態。<see cref="IsAudioStalled"/> と同じく、
    /// フレームが出るようになれば自動で解除される（ファイルを開き直す必要はない）。
    /// </summary>
    /// <remarks>
    /// 判定は <see cref="DetectVideoStall"/> と同じ述語（<see cref="CanObserveVideoStall"/> と
    /// <c>StallDetector</c>）を使う。映像を持たないファイル・一時停止中は真にならない。
    /// </remarks>
    public bool IsVideoStalled => IsVideoStalledNow(_videoRing, Environment.TickCount64);

    public double PlaybackSpeed => _playbackSpeed;

    public TimeSpan Position
    {
        get
        {
            // 停止中に受けたシーク位置はクロックへ反映されない（Stop がクロックを 0 へ戻すため。
            // 検疫時はクロックの後始末ごと省略されるが、そのときは Seek が保持自体を断る）。
            // ここで返さないと、時間表示が 0 のままつまみだけ動いた状態になり、さらに現在位置を
            // 起点にする操作（JumpToNextChapter・Skip・チャプター追加）が先頭を基準にしてしまう
            if (PendingStartPosition is TimeSpan pending) return pending;
            if (_audioOutput == null) return TimeSpan.Zero;
            return TimeSpan.FromSeconds(GetMasterClockSeconds());
        }
    }

    private double GetMasterClockSeconds()
        => _positionSource == null ? 0.0 : _clock.PositionAt(_positionSource.GetPositionFrames());

    /// <summary>
    /// <see cref="PendingStartPosition"/> の「保持していない」を表す番兵。
    /// <see cref="TimeSpan"/>? は複数ワードのため、状態タイマー（スレッドプール）から
    /// <see cref="Position"/> を読まれたときに裂けた値を見せうる。<c>SeekEpoch</c> と同じ流儀で
    /// Ticks の <see cref="long"/> ＋番兵にし、<see cref="Volatile"/> で読み書きする。
    /// </summary>
    private const long NoPendingStart = -1;
    private long _pendingStartTicks = NoPendingStart;

    /// <summary>
    /// 停止中（パイプラインを畳んだ後）に受けたシーク位置。次の再生の開始位置になる。
    /// 設定は <see cref="Seek"/>、消費は <see cref="Play"/>、破棄は <see cref="Stop"/>。
    /// </summary>
    private TimeSpan? PendingStartPosition => ToPendingStart(Volatile.Read(ref _pendingStartTicks));

    private static TimeSpan? ToPendingStart(long ticks)
        => ticks == NoPendingStart ? null : TimeSpan.FromTicks(ticks);

    private void SetPendingStartPosition(TimeSpan? position)
        => Volatile.Write(ref _pendingStartTicks, position?.Ticks ?? NoPendingStart);

    /// <summary>保持している開始位置を取り出して同時に消す。</summary>
    private TimeSpan? TakePendingStartPosition()
        => ToPendingStart(Interlocked.Exchange(ref _pendingStartTicks, NoPendingStart));

    /// <summary>
    /// 再生状態が変化したときに発火する。UI スレッド以外（再生完了検出は状態タイマー＝
    /// スレッドプール）からも発火するため、購読側でディスパッチャへ移すこと。
    /// </summary>
    public event EventHandler<CorePlaybackState>? StateChanged;

    /// <summary>
    /// 再生状態を変更する。状態の変更はすべてこのメソッドを通すこと。
    /// UI 側が独自に状態を持って二重管理すると、「表示は再生中なのに実際は止まっている」類の
    /// 不整合が生まれるため、変化を必ず外へ通知する。
    /// </summary>
    private void SetState(CorePlaybackState next)
    {
        lock (_stateLock)
        {
            if (_state == next) return;
            _state = next;
        }
        DiagnosticLog.Write("engine", $"状態遷移 -> {next}");
        StateChanged?.Invoke(this, next);
    }

    public event EventHandler<TimeSpan>? PositionChanged;
    public event EventHandler? PlaybackEnded;
    public event EventHandler<PlaybackStatistics>? StatisticsUpdated;

    /// <summary>
    /// 再生を継続できない異常が起きたことを知らせる。UI スレッド以外からも発火するため、
    /// 購読側でディスパッチャへ移すこと。引数はそのままユーザーへ提示できる文面。
    /// </summary>
    public event EventHandler<string>? PlaybackFailed;
    public event EventHandler? VideoRingRebuilt;

    /// <summary>動画ファイルを開き、トラック・チャプター情報の構築と音声出力の準備までを行う。</summary>
    /// <exception cref="Exception">
    /// ファイルオープン・ストリーム解析・デコーダ初期化・音声出力初期化のいずれかが失敗した場合。
    /// FFmpeg / NAudio 由来の例外がそのまま伝播することがあるため型は限定されない。
    /// 失敗した場合、このインスタンスはファイルを開く前の状態へ巻き戻される。
    /// </exception>
    public void Open(string filePath)
    {
        Close();

        fixed (AVFormatContext** fmtCtxPtr = &_fmtCtx)
        {
            int ret = avformat_open_input(fmtCtxPtr, filePath, null, null);
            if (ret < 0)
            {
                string err = FFmpegError.Describe(ret);
                DiagnosticLog.Write("error", $"ファイルオープン失敗 path={filePath} ret={ret} ({err})");
                throw new InvalidOperationException($"Cannot open file: {filePath} (ret={ret}: {err})");
            }
        }

        // ここから先は新しい AVFormatContext。前のファイルで取り残したスレッドが触るのは
        // 検疫した（解放していない）古いコンテキストだけなので、検疫状態を解除して再生可能に戻す
        _threadsAbandoned = false;
        InstallIoInterruptGate();

        try
        {
            LoadStreamsAndSetupAudio(filePath);
        }
        catch
        {
            // 途中まで構築したデコーダ・フォーマットコンテキストを残すと、次の Open や Dispose が
            // 中途半端な状態を触ることになる。呼び出し元へ投げ直す前に完全に巻き戻す。
            // 巻き戻し中の二次例外で本来の原因が消えないよう、そちらは捕まえて記録するに留める
            try { DisposeDecoders(); }
            catch (Exception cleanupEx)
            {
                DiagnosticLog.WriteFatal("error", $"ファイルオープン失敗後の巻き戻しで二次例外: {cleanupEx}");
            }
            throw;
        }
    }

    /// <summary>
    /// 開いているファイルを閉じ、デコーダ・音声出力・フォーマットコンテキストを解放して
    /// 「何も開いていない」状態へ戻す。オープンの途中で失敗した場合の後始末にも使う。
    /// </summary>
    public void Close()
    {
        _chapterSession = null;
        _chapterIdentityCancellation?.Cancel();
        _chapterIdentityCancellation?.Dispose();
        _chapterIdentityCancellation = null;
        Stop();
        DisposeDecoders();
    }

    private void LoadStreamsAndSetupAudio(string filePath)
    {
        // 情報が不完全でも再生自体は試みる価値があるため続行するが、後段の症状（トラックが出ない・
        // 尺が 0 になる等）の原因になるので記録は残す
        int infoRet = avformat_find_stream_info(_fmtCtx, null);
        if (infoRet < 0)
            DiagnosticLog.Write("error",
                $"ストリーム情報の取得に失敗（得られた情報のまま続行） path={filePath} ret={infoRet} ({FFmpegError.Describe(infoRet)})");

        var audioTracks = new List<AudioTrackInfo>();
        var chapters = new List<ChapterInfo>();

        // moov/trak/udta/name ボックスから OBS 等が書き込むトラック名を取得
        var mp4TrackNames = Mp4TrackNameReader.Read(filePath);

        for (int i = 0; i < (int)_fmtCtx->nb_streams; i++)
        {
            var stream = _fmtCtx->streams[i];
            if (stream->codecpar->codec_type == AVMediaType.Video && _videoDecoder == null)
            {
                _videoDecoder = new VideoDecoder(stream, EnsureSharedHwDeviceCtx());
            }
            else if (stream->codecpar->codec_type == AVMediaType.Audio)
            {
                var decoder = new AudioDecoder(stream);
                _audioDecoders.Add(decoder);
                _audioStreamToTrack[stream->index] = _audioDecoders.Count - 1;

                var langTag = av_dict_get(stream->metadata, "language", null, 0);
                string lang = langTag != null ? Marshal.PtrToStringUTF8((IntPtr)langTag->value) ?? string.Empty : "";
                if (lang == "und") lang = string.Empty;

                // 1. moov/trak/udta/name ボックス（OBS 等が書き込む）を最優先
                mp4TrackNames.TryGetValue(stream->id, out string? udataName);

                // 2. FFmpeg stream metadata の title タグ
                var titleTag = av_dict_get(stream->metadata, "title", null, 0);
                string metaTitle = titleTag != null ? Marshal.PtrToStringUTF8((IntPtr)titleTag->value) ?? string.Empty : string.Empty;

                // 3. handler_name（汎用名は除外）
                var handlerTag = av_dict_get(stream->metadata, "handler_name", null, 0);
                string handlerName = handlerTag != null ? Marshal.PtrToStringUTF8((IntPtr)handlerTag->value) ?? string.Empty : string.Empty;
                if (handlerName is "SoundHandler" or "AudioHandler" or "Sound Media Handler")
                    handlerName = string.Empty;

                int ch = stream->codecpar->ch_layout.nb_channels;
                int sr = stream->codecpar->sample_rate;
                string codecName = avcodec_get_name(stream->codecpar->codec_id);
                string name = !string.IsNullOrEmpty(udataName) ? udataName!
                    : !string.IsNullOrEmpty(metaTitle) ? metaTitle
                    : !string.IsNullOrEmpty(handlerName) ? handlerName
                    : $"{codecName} {ch}ch {sr / 1000}kHz";

                audioTracks.Add(new AudioTrackInfo(
                    stream->index,
                    _audioDecoders.Count,
                    name, lang,
                    avcodec_get_name(stream->codecpar->codec_id),
                    stream->codecpar->ch_layout.nb_channels,
                    stream->codecpar->sample_rate));
            }
        }

        for (int i = 0; i < (int)_fmtCtx->nb_chapters; i++)
        {
            var ch = _fmtCtx->chapters[i];
            var titleTag = av_dict_get(ch->metadata, "title", null, 0);
            string title = titleTag != null ? Marshal.PtrToStringUTF8((IntPtr)titleTag->value) ?? string.Empty : $"Chapter {i + 1}";
            double startSec = ch->start * av_q2d(ch->time_base);
            chapters.Add(new ChapterInfo(i, title, TimeSpan.FromSeconds(startSec), IsUserDefined: false));
        }

        var userChapters = UserChapterStore.Load(filePath, chapters.Count, out string? chapterLoadError, out string? legacyRevision);
        bool hadLegacyChapters = UserChapterStore.HasSavedChapters(filePath);
        var legacyWriter = new LegacyChapterWriter(filePath, legacyRevision);
        _chapterSession = new ChapterPersistenceSession(hadLegacyChapters, legacyWriter.Save, markMigrated: legacyWriter.MarkMigrated);
        _chapterIdentityCancellation = new CancellationTokenSource();
        if (chapterLoadError != null)
            DiagnosticLog.WriteFatal("chapter", $"保存済みチャプターを読めなかった（.bak へ退避した）: {chapterLoadError}");
        chapters.AddRange(userChapters);
        chapters = chapters.OrderBy(c => c.StartTime).ToList();
        _chapters = chapters.Select((c, idx) => c with { Index = idx }).ToList();

        double durationSec = ResolveDurationSeconds();
        var videoStream = _videoDecoder != null ? _fmtCtx->streams[_videoDecoder.StreamIndex] : null;

        if (videoStream != null)
        {
            double fps = av_q2d(videoStream->avg_frame_rate);
            _videoFrameDuration = fps > 0 ? 1.0 / fps : 1.0 / 30.0;
        }

        _currentMedia = new MediaInfo
        {
            FilePath = filePath,
            Duration = TimeSpan.FromSeconds(durationSec),
            Width = videoStream != null ? videoStream->codecpar->width : 0,
            Height = videoStream != null ? videoStream->codecpar->height : 0,
            HasHdr = videoStream != null && videoStream->codecpar->color_trc == AVColorTransferCharacteristic.Smpte2084
                && videoStream->codecpar->color_primaries == AVColorPrimaries.Bt2020,
            VideoStreamIndex = _videoDecoder?.StreamIndex ?? -1,
            AudioTracks = audioTracks,
            Chapters = _chapters
        };

        SetupAudio();
    }

    /// <summary>
    /// 共有 D3D11 デバイスを初回のみ遅延生成し、その注入用生ポインタを返す。生成に失敗した場合や
    /// GPU 無し環境では <see cref="IntPtr.Zero"/> を返し、VideoDecoder 側は従来の FFmpeg 自前生成経路へフォールバックする。
    /// </summary>
    private IntPtr EnsureGpuDevicePointer()
    {
        if (!_gpuDeviceInitAttempted)
        {
            _gpuDeviceInitAttempted = true;
            try
            {
                _gpuDevice = new GpuDeviceContext();
            }
            catch (Exception ex)
            {
                _gpuDevice = null;
                // ex.Message ではなく ex を載せる。**この経路が GPU 縮退の唯一の手掛かり**で、
                // どの呼び出しで失敗したか・内部の HRESULT が分からないと切り分けられない
                DiagnosticLog.Write("gpuDevice",
                    $"自前 D3D11 デバイス生成に失敗（従来の FFmpeg 自前生成経路へフォールバック）: {ex}");
            }
        }
        return _gpuDevice?.NativeDevicePointer ?? IntPtr.Zero;
    }

    /// <summary>
    /// 共有 HW デバイスコンテキスト（FFmpeg D3D11VA）を初回のみ生成して返す。共有 D3D11 デバイスと同じく使い回すことで、
    /// ファイル切替のたびに <c>av_hwdevice_ctx_init</c>/<c>uninit</c> を繰り返してネイティブヒープを破損させる問題
    /// （連続 D&amp;D クラッシュ）を防ぐ。GPU 無し環境や生成失敗時は null を返し、VideoDecoder 側が従来の FFmpeg 自前生成経路へフォールバックする。
    /// </summary>
    /// <remarks>
    /// <b>失敗も「試した」として覚える。</b> <see cref="_gpuDevice"/> 側の
    /// <see cref="_gpuDeviceInitAttempted"/> と同じ形。成功したかどうか（<c>null</c> か）だけで
    /// 判定すると、一度失敗した環境では<b>ファイルを開くたびに生成をやり直す</b>ことになり、
    /// このメソッドが防ぐはずの「<c>av_hwdevice_ctx_init</c>/<c>uninit</c> の繰り返し」を
    /// 自分で再現してしまう。
    /// </remarks>
    private AVBufferRef* EnsureSharedHwDeviceCtx()
    {
        if (_sharedHwDeviceCtxInitAttempted) return _sharedHwDeviceCtx;
        _sharedHwDeviceCtxInitAttempted = true;

        IntPtr devicePtr = EnsureGpuDevicePointer();
        if (devicePtr == IntPtr.Zero)
        {
            // **こちらは危険ではない。** GPU が無ければ VideoDecoder の後退先
            // （av_hwdevice_ctx_create）も毎回すぐ失敗し、ネイティブの HW デバイスは
            // 1 つも作られない。つまり「ファイルごとに作り直す」危険は起きない
            NoteSharedHwDeviceUnavailable(
                "共有 D3D11 デバイスを作れなかった。以降このエンジンは SW デコードのみで動作する");
            return null;
        }

        _sharedHwDeviceCtx = HardwareAccel.CreateD3D11VAContextFromDevice(devicePtr);
        if (_sharedHwDeviceCtx == null)
        {
            // **こちらが危険な方。** GPU はあるので VideoDecoder の後退先が実際に成功し、
            // ファイルを開くたびにネイティブの HW デバイスが作られては壊される
            NoteSharedHwDeviceUnavailable(
                "共有 D3D11 デバイスはあるが D3D11VA コンテキストを作れなかった。"
                + "以降このエンジンでは HW デコードのデバイスをファイルごとに作り直す"
                + "（連続したファイル切替でネイティブヒープを壊す既知の経路）");
        }
        return _sharedHwDeviceCtx;
    }

    /// <summary>
    /// このエンジンが共有 HW デバイスコンテキストの<b>生成に成功したか</b>。<b>テストの確認用</b>。
    /// </summary>
    /// <remarks>
    /// <b>統合テストが「共有コンテキストが作られたか」を確かめるために要る。</b> これが無いと、
    /// GPU はあるが <c>av_hwdevice_ctx_init</c> だけ失敗する環境で、テストが静かに
    /// ファイルごとの自前生成へ落ちたまま緑になる——<b>検証したい箇所を一度も通らずに通過する</b>。
    /// <para>
    /// <b>「いま開いているファイルが HW デコードで動いているか」ではない。</b> それが確定するのは
    /// <see cref="VideoDecoder"/> 側の 3 段（コーデックが D3D11VA に対応しているか・
    /// <c>av_buffer_ref</c> が成功したか・<c>get_format</c> が実際に HW 形式を選んだか）を
    /// 経た後で、ここはその<b>手前のエンジン単位の生成成否</b>しか見ていない。
    /// <b>「HW デコードで再生中」の判定にそのまま転用しないこと</b>——D3D11VA 非対応の
    /// コーデックでも真のままになる。名前を <c>…Created</c> にしてあるのはそのため。
    /// </para>
    /// </remarks>
    internal bool IsSharedHwDeviceContextCreated => _sharedHwDeviceCtx != null;

    /// <summary>
    /// 共有 HW デバイスコンテキストを諦めたことを、<b>常に残る側へ</b>記録する。
    /// </summary>
    /// <remarks>
    /// デバッグログ側に書くと既定運用では痕跡が 1 行も残らず、事後に「なぜ共有経路から
    /// 外れていたのか」を追えない。
    /// <para>
    /// <b>文面は呼び出し元が組み立てる。</b> 諦めた理由によって<b>危険度が違う</b>ためで、
    /// ここで一律の警告を付け足すと、<b>危険が起きない経路にも危険の警告が出る</b>
    /// （実際に一度そう書いて指摘された。GPU が無い環境では後退先も何も生成しないので、
    /// 「ファイルごとに作り直す」危険は起きない）。区別は <see cref="EnsureSharedHwDeviceCtx"/>。
    /// </para>
    /// <para>
    /// <b>ここに記録用の抑制フラグは要らない。</b> 呼び出し元が<b>試行そのものを 1 回に
    /// 絞っている</b>ため、このメソッドはエンジンにつき最大 1 回しか呼ばれない。
    /// <b>抑えるべきは記録ではなく危険な操作の方</b>——記録だけを絞ると「1 度だけ報告して、
    /// あとは無言で繰り返す」形になる（これも一度そう書いて指摘された）。
    /// <b>呼び出し元を増やすなら、この前提が崩れていないか確かめること。</b>
    /// </para>
    /// </remarks>
    private void NoteSharedHwDeviceUnavailable(string message)
        => DiagnosticLog.WriteFatal("gpuDevice", message);

    /// <summary>
    /// このメディアの尺（秒）を決める。コンテナが答えなければストリーム側から補完し、
    /// それでも取れなければ 0（不明）を返す。
    /// </summary>
    /// <remarks>
    /// <b>コンテナ申告をそのまま信じてはいけない。</b> 尺を持たない形式・ヘッダ無しの VBR・
    /// 生ストリームでは <c>AV_NOPTS_VALUE</c> か 0 が返る。前者を秒へ直すと <c>TimeSpan</c> の
    /// 範囲外になって<b>ファイルが開けなくなり</b>、後者は<b>シークバーのつまみが動かず、
    /// シークの目標も常に 0 になる</b>（クランプの上限が尺）。判定は
    /// <see cref="MediaDurationResolver"/>（純ロジック・テスト済み）に任せ、ここは値の取り出しと
    /// 記録だけを行う。
    /// </remarks>
    private double ResolveDurationSeconds()
    {
        // AV_NOPTS_VALUE は long.MinValue。このコードベースでは PTS 側（AudioDecoder.GetPtsSeconds 等）で
        // 同じ番兵を検査しているが、尺だけ素通りしていた
        double containerSeconds = _fmtCtx->duration == long.MinValue
            ? double.NaN
            : _fmtCtx->duration / (double)AV_TIME_BASE;

        var streamSeconds = new List<double>((int)_fmtCtx->nb_streams);
        for (int i = 0; i < (int)_fmtCtx->nb_streams; i++)
        {
            var stream = _fmtCtx->streams[i];
            streamSeconds.Add(stream->duration == long.MinValue
                ? double.NaN
                : stream->duration * av_q2d(stream->time_base));
        }

        var resolved = MediaDurationResolver.Resolve(containerSeconds, streamSeconds);
        switch (resolved.Source)
        {
            case DurationSource.Streams:
                // 補完できたので利用者から見た挙動は正常。診断ログにとどめる
                DiagnosticLog.Write("engine",
                    $"コンテナが尺を申告しなかったのでストリームから補完した duration={resolved.Seconds:F3}s");
                break;
            case DurationSource.Unknown:
                // シークバーのつまみが動かず、シークもできない状態になる。利用者には
                // 「操作しても何も起きない」としか見えないので、既定運用でも記録を残す。
                //
                // 記録はスレッドプールへ逃がす。理由と代償は WriteFatalDeferred の doc が
                // 単一の情報源（Open は UI スレッドで同期実行されるので、尺が取れないファイルが
                // プレイリストに続くと自動送りのたびに待ち時間が積み上がる）。
                // 記録が失われる窓は、Open が一度きりの同期呼び出しなので「開いた直後に
                // アプリを閉じた場合」だけ（周期的に呼ばれる経路より窓は狭い）
                DiagnosticLog.WriteFatalDeferred("engine",
                    "尺を取得できなかった（コンテナもストリームも申告なし）。"
                    + "シークバーの表示とシークが機能しない");
                break;
        }
        return resolved.Seconds;
    }

    private void SetupAudio()
    {
        _mixer = new MultiTrackMixer();
        _audioStates.Clear();
        foreach (var _ in _audioDecoders)
        {
            var state = new AudioTrackState();
            _audioStates.Add(state);
            _mixer.AddTrack(state);
        }

        int audioLatencyMs = 100;
        try
        {
            _audioOutput = _audioOutputFactory(audioLatencyMs);
            _audioOutput.Init(_mixer);
        }
        catch (Exception ex)
        {
            // 既定の出力デバイスなし・Windows Audio サービス停止・RDP で音声リダイレクト無効、
            // といった環境で失敗する。再生位置クロックが音声出力を基準にしている都合上、
            // 音声なしでの再生は現状成立しないため、ここで意味のあるメッセージにして中断する
            DiagnosticLog.Write("error", $"音声出力デバイスの初期化に失敗: {ex}");
            // **ここで投げさせない。** 破棄が失敗しても、下の「意味のあるメッセージ」を
            // 呼び出し元へ届けるのが本題。すり替わると利用者に出る理由が変わる
            DisposeAudioOutputSafely("音声出力の初期化に失敗した後の破棄");
            _audioOutput = null;
            throw new InvalidOperationException(
                "音声出力デバイスを初期化できませんでした。既定の再生デバイスが利用可能か確認してください。", ex);
        }

        // Read() で例外が起きると WASAPI はそのまま停止する。購読していないと、音が消えて
        // クロックも進まなくなった（＝映像まで止まった）理由が何ひとつ残らない。
        // **掴んだ実体をラムダで捕まえる**（理由は _audioOutputStoppedHandler の注記）
        IAudioOutput output = _audioOutput;
        _audioOutputStoppedHandler = (_, e) => OnAudioOutputStopped(output, e);
        output.PlaybackStopped += _audioOutputStoppedHandler;
        // 新しい音声出力を用意できたので、前のファイルで起きた異常停止の状態は解除する
        _audioOutputFailed = false;

        // ミキサーは作り直したばかりで既定音量のため、UI が設定済みの値を再適用する
        _mixer.SetMasterVolume(_masterVolume);

        _clock.Reset();
        _positionSource = new WasapiPositionSource(
            _audioOutput, _audioOutput.OutputWaveFormat, AudioDecoder.OutSampleRate,
            () => _clock.WriteCursor, audioLatencyMs / 1000.0);

        _mixer.OnAudioWritten = frames =>
        {
            if (Interlocked.Exchange(ref _awaitingAnchor, 0) == 1)
            {
                _clock.AnchorAt(_clock.WriteCursor, _pendingAnchorTarget);
                // **位置が進み始めるのを期待し始めるのはここ。** シーク要求時に置いた基準のままにすると、
                // 着地までに閾値を超えた場合（大容量・ネットワーク越し・ロング GOP）に
                // 「着地して正常に再開した瞬間」を滞留と誤報告する。着地後も実ハードウェア位置が
                // 新セグメントへ入るまでは PositionAt が定数を返すため、活動の記録も遅れる
                // 理由の文面は fatal.log に出るので、内部の比喩（錨・着地）を使わない
                PrimeClockStallDetector(Environment.TickCount64, "シーク後の位置確定");
                DiagnosticLog.Write("clock", $"anchor 確定 cursor={_clock.WriteCursor} pts={_pendingAnchorTarget:F3}");
            }
            _clock.OnAudioWritten(frames);
        };
        _mixer.OnSilenceWritten = frames => _clock.OnSilenceWritten(frames);
    }

    public void Play()
    {
        if (_fmtCtx == null) return;
        if (_state == CorePlaybackState.Playing) return;
        bool wasStopped = _state == CorePlaybackState.Stopped;
        long playTicks = Environment.TickCount64;
        // 一時停止中はミキサーの Read が止まるため、Playing へ入る前に滞留判定の基準を置き直す。
        // 省くと、一時停止していた時間がそのまま経過時間になり復帰直後に必ず誤検出する。
        // **SetState より前に置く。** 後ろに置くと、その数命令の間に状態タイマーが割り込んだとき
        // 「Playing だが基準は一時停止前のまま」を観測して誤報告しうる（Playing へ入る経路が
        // 増えたときはそちらでも同じ順序を守ること。現状 SetState(Playing) はここだけ）
        // Prime は報告済みの滞留を捨てるため、戻り値を見て打ち切りを記録する
        //（捨てた事実を残さないと、記録の「滞留だけがある」状態の意味が定まらない）
        if (_audioStallDetector.Prime(playTicks) is long audioStalledMs)
            RecordStallAbandoned("audio", "音声出力の Read", "再生の再開", audioStalledMs);
        if (_videoStallDetector.Prime(playTicks) is long videoStalledMs)
            RecordStallAbandoned("video", "映像フレームの提示", "再生の再開", videoStalledMs);
        PrimeClockStallDetector(playTicks, "再生の再開");
        // 猶予を置くのは「新しい待ちが始まるとき」だけ。既に待っている最中の再開で置き直すと、
        // 固まって困った利用者が一時停止→再生を押し直すたびに猶予が延び、
        // **最も拾いたい障害（待ちが永久に解けない）が永久に黙る**。
        // 停止からの再生は下の wasStopped 分岐が Seek を通り、そちらで置き直される。
        //
        // **この締切の消費者は 2 つあるので、両方の待ちを見る**（IsWithinSeekGrace の remarks 参照）。
        // プリロールゲートだけを見ると穴が開く。**2 つの待ちは同時に解けない**——
        // OnAudioPrerollReady は NotifyAudioReady（ゲートの解決）と RequestAnchor（錨の要求）を
        // 同じ呼び出しで行うが、錨が実際に確定するのは次のミキサー Pull（WASAPI の Read）を
        // 待ってから。一時停止中は Read が来ないので、ゲートが解決済みでもクロックの着地待ちは残る。
        // その隙間で再生を押されると猶予が延び続ける。
        // 音声トラックを持たないファイルではこの差が開きやすい（BeginSeek(hasAudio: false) が
        // 音声待ちを即座に済ませるため）が、**音声ありでも起きる。特殊対応ではない**
        if (!_prerollGate.IsWaitingForPreroll && !_clock.IsSeekPending)
            Volatile.Write(ref _prerollGraceUntilTicks, playTicks + _timings.PrerollGraceMs);
        SetState(CorePlaybackState.Playing);
        _playbackEndedFired = false;
        _lastVideoStallLogTicks = playTicks;
        _lastPullTimestamp = Stopwatch.GetTimestamp();
        DiagnosticLog.Write("engine", $"Play wasStopped={wasStopped}");
        ReleaseHeldFrame();
        // EOF に到達した状態から再生を押された場合、demux は最後まで読み終えて待機しているだけなので、
        // 先頭へ巻き戻さないと何も起きない（「最後まで見た動画をもう一度再生できない」）
        // 保留中のシーク要求があるなら、EofReached がまだ true でも「終端から再開」ではない
        // （ユーザーがシークした直後に再生を押した場合。ここを見落とすと先頭へ強制的に戻してしまう）
        bool restartFromEof = _demuxThread?.EofReached == true && IsSettledAfterSeek();
        // パイプラインがまだ無い＝本当に停止状態からの新規開始。EOF で Stopped になった場合は
        // パイプラインが生きたまま残る（CheckPlaybackEnded は畳まない）ので区別できる
        bool pipelineWasFresh = _demuxThread == null;
        // 停止中に受けたシーク位置はこの再生で使い切る。持ち越すと、次に停止して再生したときに
        // 覚えのない位置から始まる
        TimeSpan? pendingStart = TakePendingStartPosition();
        // 保持位置が設定されるのは demux スレッドが居ないとき（＝Stopped）だけなので、
        // 一時停止からの再開でこれが残っているのは呼び出し規約違反。ここで捨てているため、
        // 記録しないと「覚えたはずの位置が使われない」という無言の食い違いになる
        if (!wasStopped && pendingStart is not null)
            DiagnosticLog.WriteFatal("engine",
                $"一時停止からの再開に開始位置の保持が残っていた（破棄する） pending={pendingStart.Value.TotalSeconds:F3}");
        try
        {
            EnsurePipelineStarted();
            if (wasStopped)
            {
                // 新規再生の開始点で提示統計をリセットし、この再生1本ごとのドロップ率を UI に表示する（性能検証・実運用の可視性）。
                _droppedFrames = 0;
                _displayedFrames = 0;
                // どの開始位置にするかの判断は Core 側の純ロジックへ出してテストしてある
                // （組み合わせの取り違えが「もう一度再生できない」等に直結するため）
                var start = PlaybackStartDecision.Decide(
                    wasStopped, pipelineWasFresh, restartFromEof, _rewindSkipped, pendingStart);
                switch (start.Action)
                {
                    case PlaybackStartAction.SeekTo:
                        // Seek は着地後の最初の音声サンプル投入時に錨を要求するため、こちらでは要求しない。
                        // 終端で音声出力を止めている間に実ハードウェア位置と書込カーソルが乖離し、
                        // 位置ソースが実クロックからフォールバック（外挿）へ切り替わっていることがある。
                        // Seek が先に表示用のガード（BeginSeek）を立てるので、その後で内部カウンタを戻す
                        Seek(start.Target);
                        _positionSource?.Reset();
                        _rewindSkipped = false;
                        break;
                    case PlaybackStartAction.AnchorAtStart:
                        RequestAnchor(0.0);
                        break;
                }
            }
            // 音声出力の開始に失敗すると audio-master クロックが進まず再生が成立しないため、
            // ここも巻き戻しの対象に含める（呼び出し元は「失敗＝再生していない」と扱うため）
            _audioOutput?.Play();
        }
        catch
        {
            // ここで巻き戻さないと _state=Playing・_demuxThread が非 null のまま残り、
            // 以後 Play() は先頭の早期 return で、EnsurePipelineStarted は再入ガードで
            // それぞれ素通りしてしまい、アプリを再起動するまで再生できなくなる。
            //
            // **後始末は Stop() と同じものを通す。** 音声出力の停止・バッファ・クロック・
            // 位置ソース・巻き戻しは HandleTeardownResult に集約してあり、両方の経路が
            // そこを通る（以前はここが 4 つ漏らしていた。それらはファイルを開くたびに 1 度だけ
            // 作られる資源なので、漏らすと次の再生へ汚れたまま持ち越される）。
            //
            // **1 つだけ Stop() と逆向きにする**——開始位置の保持。Stop() は捨てるが
            // （「停止したら次は先頭から」の意味）、こちらは戻す（下記の該当箇所）。
            // 失敗は利用者の意図を打ち消さない
            SetState(CorePlaybackState.Stopped);
            // 既に検疫済み（＝EnsurePipelineStarted が構築を拒否した）なら畳むものは無い。
            // 再実行しても no-op だが「停止待ちが完了しなかった」ログが二重に出て調査を誤導する
            if (!_threadsAbandoned)
            {
                bool allThreadsStopped = TeardownPipeline();
                // 開始位置の決定で Seek() を通っていれば、プリロール待ちと保留が立ったまま残る。
                // Stop() と同じく 1 回で確定させる（検疫へ倒れたときは消音のため立てたまま）。
                // ここを省くと、取り残されたデコードスレッドが同じ世代の完了通知を後から出して
                // 保留を解き、停止したはずの旧ファイルの音が漏れる
                _prerollGate.Reset(hold: !allThreadsStopped);
                HandleTeardownResult(allThreadsStopped, "再生開始の失敗");
            }
            // 停止状態へ戻したので、利用者が選んだ開始位置も戻す（消費したままにすると、
            // 再生を押し直したときに黙って先頭から始まる）。Stop() は通っていないので残る
            SetPendingStartPosition(pendingStart);
            throw;
        }
    }

    public void Pause()
    {
        if (_state != CorePlaybackState.Playing) return;
        // ネイティブ呼び出しを先に済ませてから状態を確定する。逆順にすると、失敗して例外が出たときに
        // 呼び出し元は「失敗＝状態は変わっていない」と扱うのに、Engine 内部だけ Paused へ進んでしまう
        _audioOutput?.Pause();
        SetState(CorePlaybackState.Paused);
        DiagnosticLog.Write("engine", $"Pause pos={Position.TotalSeconds:F3}");
    }

    public void Stop()
    {
        // 停止は「次の再生は先頭から」を意味する（下で RewindToStart までかける）ので、
        // 停止中のシークで覚えた開始位置はここで捨てる。Close() 経由のファイル切替も通る
        SetPendingStartPosition(null);
        ReleaseHeldFrame();
        bool allThreadsStopped = TeardownPipeline();
        SetState(CorePlaybackState.Stopped);
        _playbackEndedFired = false;
        // シーク中断のまま Stop された場合に保留状態が次の Play() へ持ち越されないようにする。
        // ミキサー出力の保留もここで確定させる。検疫時は消音のため立てたまま残す（下の分岐の説明を参照）。
        // 「解除してから分岐で立て直す」形にしないこと。取り残されたスレッドは旧ファイルの音声を
        // 供給し続けているため、その隙間にミキサーの Read が走ると一瞬だけ実出力へ漏れる。
        // 以降 Seek() までは、遅れて届いたプリロール完了通知は世代違いで捨てられ保留へ触れない
        _prerollGate.Reset(hold: !allThreadsStopped);

        // 音声側の後始末（音声出力の停止・バッファ・クロック・位置ソース）と読み取り位置の
        // 巻き戻しは HandleTeardownResult に集約してある。**Play() の失敗経路と同じものを通す**
        HandleTeardownResult(allThreadsStopped, "停止");
    }

    /// <summary>
    /// パイプラインを畳んだ後の共通の後始末。<b><see cref="Stop"/> と <see cref="Play"/> の失敗経路の
    /// 両方から呼ぶこと。</b>片方だけ丁寧に扱うと、次の再生が汚れた状態から始まる。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>ここに集約している理由</b>: これらの資源は<b>ファイルを開くたびに 1 度だけ</b>作られる
    /// （<see cref="SetupAudio"/> は <see cref="Open"/> から呼ばれ、
    /// <see cref="EnsurePipelineStarted"/> は通らない）。つまり<b>パイプラインを作り直しても
    /// 初期化されない</b>ので、畳んだ側で戻さないと汚れたまま次の再生へ持ち越される。
    /// 呼び出し経路ごとに書くと片方が漏れる——実際に <c>Play()</c> の失敗経路が
    /// 「<c>Stop()</c> と同じ扱いにする」と宣言しながら 4 つを漏らしていた。
    /// </para>
    /// <para>
    /// <b>呼ぶ前に <c>_prerollGate.Reset(hold: !allThreadsStopped)</c> を済ませておくこと。</b>
    /// ミキサー出力の保留はあちらで確定させる（ここで重ねて書かない。同じ状態を 2 箇所から
    /// 書くと、片方だけを直したときに食い違う）。
    /// </para>
    /// <para>
    /// <paramref name="caller"/> は記録に載せる呼び出し元の名前。<b>省略できない。</b>
    /// 同じ文言が 2 つの経路から出るため、無いと <c>fatal.log</c> を読む人が
    /// 「利用者が停止した」のか「再生の開始に失敗した」のかを行だけでは判別できない。
    /// </para>
    /// <para>
    /// <b>検疫時（<paramref name="allThreadsStopped"/> が偽）は音声側を触らない。</b>
    /// 取り残されたスレッドが <c>_audioOutput</c>（WASAPI 実装は内部で COM を掴む）や
    /// 各トラックのバッファをまだ
    /// 触っている可能性があり、<c>IAudioClient</c> は並行アクセスに耐えない——ここで
    /// <c>Stop()</c> すると状態タイマーの <c>GetPosition()</c> と競合してプロセスが落ちうる。
    /// 消音は上記の保留（マネージドな <c>volatile bool</c> 1 つ）だけで済ませる。
    /// これらの資源は <see cref="DisposeDecoders"/> が検疫し、解放しないまま次のファイルへ
    /// 引き継がない。
    /// </para>
    /// </remarks>
    private void HandleTeardownResult(bool allThreadsStopped, string caller)
    {
        // demux スレッドがまだ生きている可能性がある間に AVFormatContext を触ると、
        // av_read_frame と競合してネイティブヒープを壊す。その場合は巻き戻しを諦めるが、
        // 読み取り位置が不明なまま次の再生に入ると表示位置がずれるため覚えておく
        if (allThreadsStopped)
        {
            // パイプラインは畳み終わっていて後戻りできない。音声デバイス側の停止に失敗しても
            // 停止状態として扱い、記録だけ残す。**呼び出し元を載せる**——「利用者が停止した」のと
            // 「再生の開始に失敗した直後」では、デバイスの前提が違う（後者は一度も正常に
            // 開始していない可能性がある）。切り分けの手掛かりになる
            try { _audioOutput?.Stop(); }
            catch (Exception ex)
            {
                DiagnosticLog.WriteFatal("engine", $"{caller}の後始末（音声出力の停止に失敗）: {ex}");
            }
            foreach (var s in _audioStates) s.Buffer.ClearBuffer();
            // クロックを戻さないと、シークの途中で失敗した場合に _seekPending が立ったまま残り、
            // PositionAt がシーク目標を返し続ける（位置表示が凍る）
            _clock.Reset();
            _positionSource?.Reset();

            // 巻き戻しそのものが失敗することもある（シーク不可のストリーム・壊れたインデックス）。
            // 成否を見ずに false を立てると、読み取り位置は動いていないのに「先頭にある」と
            // 記録され、次の再生が錨だけ張って「表示は 0:00 なのに停止位置の続きが流れる」になる
            _rewindSkipped = !RewindToStart(caller);
        }
        else
        {
            _rewindSkipped = true;
            // **列挙は if 分岐の中身と揃えること。** 省略したものを 1 つ書き落とすと、
            // 記録を読んだ人が「あれはリセットされたのか」を取り違える
            DiagnosticLog.WriteFatal("engine",
                $"{caller}の後始末: 停止待ちが完了しなかったため、音声出力・バッファ・クロック・"
                + "位置ソースの後始末と読み取り位置の巻き戻しを省略した（ミキサー出力の保留で消音）");
        }
    }

    /// <summary>
    /// コンテナの読み取り位置を先頭へ戻す。停止後に再生すると次の DemuxThread は
    /// この位置から読み始めるため、ここで巻き戻さないと「表示は 0:00 なのに
    /// 停止した位置の続きが流れる」「EOF 後に停止しても再生し直せない」ことになる。
    /// パイプラインを畳んだ後（demux スレッドが居ない状態）でのみ呼ぶこと。
    /// </summary>
    /// <returns>
    /// 読み取り位置が先頭にあると言える場合 true。呼び出し元はこれを <c>_rewindSkipped</c> へ
    /// 反映すること。失敗を無視して「戻した」ことにすると、上記の食い違いが痕跡なく起きる。
    /// </returns>
    private bool RewindToStart(string caller)
    {
        // ファイルが無ければ戻すものも無い。次に開くファイルは先頭から読み始まる
        if (_fmtCtx == null) return true;
        int ret = avformat_seek_file(_fmtCtx, -1, long.MinValue, 0, 0, (int)AVSEEK_FLAG.Backward);
        if (ret < 0)
        {
            // **既定運用にも残す。** 失敗すると「表示は 0:00 なのに停止位置の続きが流れる」に
            // 直結する（この doc の説明どおり）。診断ログ側に置くと、デバッグモードを
            // 有効にしていない環境では症状だけが見えて決定的な証拠が残らない。
            //
            // **ただし委譲する。** ここは Stop() から来るが、その Stop() は Close() 経由で
            // Open() の先頭からも呼ばれる——つまり**ファイルを開くたびに通る**。
            // 同期で書くと UI スレッドがプロセス間ミューテックス待ち（最大 500ms）を背負う。
            // **失敗が繰り返されるファイル**（シーク不可のストリーム・壊れたインデックス）では
            // それが開くたびに乗り、自動送りでは待ち時間が積み上がる。
            //（avformat_seek_file がその種のストリームで必ず失敗するかは未検証。ここで要るのは
            //   「繰り返されうる」までで、頻度の上限が利用者の操作でなく再生の進行で決まる点）。
            // ResolveDurationSeconds の DurationSource.Unknown が同じ理由で同じ逃がし方をしている。
            //
            // **代償**: Close() は Dispose() からも呼ばれるので、アプリ終了と重なるとこの行は
            // 失われうる（スレッドプールの完了をプロセス終了は待たない）。受け入れる——
            // 旧実装は既定運用でこの失敗を**一度も**記録していなかったので後退ではないし、
            // 終了時の記録は「次の再生」の調査には使えない
            DiagnosticLog.WriteFatalDeferred("engine",
                $"{caller}の後始末: 読み取り位置の巻き戻しに失敗 ret={ret} ({FFmpegError.Describe(ret)})");
            return false;
        }
        return true;
    }

    /// <summary>
    /// 指定位置へシークする。<b>UI スレッドから同期的に呼ぶこと</b>。
    ///
    /// <para>
    /// <b>再生中以外</b>（一時停止中、および EOF 到達で停止したがパイプラインは生きている状態）では、
    /// 着地フレームを 1 枚表示するために最大 500ms 呼び出しスレッドをブロックする。シークバーの
    /// ドラッグは移動ごとにここを通るため、着地が遅い状況ではスクラブの反応が鈍くなる
    /// （スクラブ位置のフレームを見せるための意図的な待機。詳細は
    /// <see cref="TryHoldNextFrame"/> の remarks 参照）。
    /// </para>
    /// <para>
    /// <b>パイプラインを畳んだ後</b>（明示的に停止した状態）では、シークを実行せず位置だけを覚え、
    /// 次の <see cref="Play"/> の開始位置にする。<see cref="Position"/> は覚えた位置を返し、
    /// <see cref="PositionChanged"/> も発火するので、表示は実際の挙動に一致する。
    /// ただし<b>検疫中</b>（<see cref="IsPipelineQuarantined"/>）は次の再生自体が成立しないため、
    /// 覚えずに無視する。
    /// </para>
    /// </summary>
    public void Seek(TimeSpan position)
    {
        if (_fmtCtx == null)
        {
            DiagnosticLog.Write("engine", $"ファイル未オープンのためシーク要求を無視 target={position.TotalSeconds:F3} state={_state}");
            return;
        }

        // 目標を [0, duration) にクランプ（スキップ連打で負値や duration 超えの目標が来る）
        double durationSec = _currentMedia?.Duration.TotalSeconds ?? 0.0;
        double target = Math.Clamp(position.TotalSeconds, 0.0, Math.Max(0.0, durationSec - 0.1));

        // demux スレッドが動いていない状態でシーク本体を走らせると、HoldOutput だけ立てて
        // 解除側（プリロール完了通知）が永久に来ず、以後の再生が音も映像も出なくなる。
        // かつて要求を捨てていたが、シークバーのつまみは指の位置へ楽観的に動いているため
        // 「動いたように見えて何も起きない」状態になっていた。次の再生の開始位置として覚える
        var demuxThread = _demuxThread;
        if (demuxThread == null)
        {
            // 検疫中は「次の再生」自体が成立しない（EnsurePipelineStarted が構築を拒む）。
            // 覚えても使われない位置を表示へ反映すると、再生できるかのように見える。
            // UI 側も NotifyIfDegraded で弾いているが、エンジンを直接呼ぶ経路が
            // 増えたときのために、約束できないことはここでも引き受けない
            if (_threadsAbandoned)
            {
                DiagnosticLog.Write("engine",
                    $"検疫中のためシーク要求を無視 target={target:F3} state={_state}");
                return;
            }

            var pending = TimeSpan.FromSeconds(target);
            SetPendingStartPosition(pending);
            DiagnosticLog.Write("engine",
                $"停止中のシークを次の再生の開始位置として保持 target={target:F3} state={_state}");
            // 表示（時間・つまみ・チャプターの現在位置）を保持位置へそろえる。停止中は状態タイマーが
            // 止まっているので、ここで通知しないと時間表示だけ 0 のまま取り残される
            PositionChanged?.Invoke(this, pending);
            return;
        }

        DiagnosticLog.Write("engine", $"Seek 要求 raw={position.TotalSeconds:F3} target={target:F3} state={_state}");

        _clock.BeginSeek(target);
        // 保持フレームを手放してよいのは、それを表示に使っていない再生中だけ。
        // 再生中は vout / TryGetFrame が due なフレームを直接リースするので _heldLease は不要。
        //
        // それ以外（一時停止中・EOF 到達で Stopped へ落ちたがパイプラインは生きている状態）では
        // vout がこのリースを表示に使っている。ここで先に手放すと「表示すべきスロットが無い」状態に
        // なり、着地までが暗転として見える（FlipDiscard なので前フレームの再提示もできず、黒で
        // 塗らなければ 2 枚のバックバッファが交互に出てちらつく）。入れ替えは TryHoldNextFrame が
        // 「新しいリースを掴んでから旧リースを返す」順で行う。
        //
        // 判定は必ず消費側（VideoOutputLoop の Playing 以外の分岐が _heldLease を読む）と同じ条件に
        // そろえること。ここを「一時停止中だけ」と書くと、EOF で Stopped に落ちた状態のシークが
        // 「手放すが掴まない」経路に入り、Play を押すまで永久に暗転する
        if (_state == CorePlaybackState.Playing) ReleaseHeldFrame();
        // 映像プリロール（キーフレーム→目標地点の破棄デコード）は実時間がかかることがある。
        // 音声だけ先にプリロールを終えて実時間で再生を始めるとクロックが映像を置き去りにし、
        // 映像が追いつこうとして大量ドロップ（早送りに見える）が発生する。
        // 音声・映像の両方のプリロールが完了するまでミキサーの実音声出力を保留する。
        //
        // **これは下のバッファ破棄より先に行うこと。** 逆順にすると、空にしてから保留を立てる
        // までの隙間に音声デコードスレッドがシーク前のサンプルを書き足し、それをミキサーが
        // 保留前の状態で出力しうる（シーク直前の音が一瞬鳴る）。この窓は数命令ぶんだが、
        // UI スレッドがそこでプリエンプトされれば任意に広がる。
        //
        // BeginSeek はこのシークの世代が採番される前に呼ぶ（ここではまだ採番されていない）。
        // ゲートは一旦「待つ世代なし」になり、前のシークの完了通知を落とす。デコードスレッド側の
        // 照合（自分のプリロール世代 == キューの現在世代）は、demux が実際にシークして Flush する
        // まで古い世代のまま素通りするため、受け取る側でも世代を見ないとこの窓を塞げない。
        // 待つ世代は RequestSeek が採番と同時に確定させる（PrerollGate の説明を参照）。
        //
        // 保留の書き込みもゲートのロック内で行われる（判定と反映を分けると、次のシークが立てた保留を
        // 旧シークの解除が上書きしうる）。待つ相手がいない場合は保留しないので戻り値は false になる
        bool held = _prerollGate.BeginSeek(hasVideo: _videoDecoder != null, hasAudio: _audioDecoders.Count > 0);
        DiagnosticLog.Write("gate", $"HoldOutput 設定={held} target={target:F3} videoQueueEpoch={_videoQueue?.Epoch.Value ?? -1} audioQueueEpoch={_audioQueue?.Epoch.Value ?? -1}");

        // ミキサーに残る旧位置の音声を即座に破棄する（シーク中に古い音が鳴り続けるのを防ぐ）。
        // クロックの錨は AudioDecodeThread が新サンプルを投入する瞬間に要求される（早期消費バグの根治）。
        //
        // これは副作用として AudioDecodeThread の充填ゲート（残量 1 秒で待つ）の解放も兼ねている。
        // 一時停止中と音声出力の異常停止後はミキサーの Read が呼ばれず、ゲートは自力ではほどけない。
        // ここを RequestSeek より後ろへ動かす・条件付きにするなら、Flush 番兵の処理が遅れることを
        // 承知のうえで行うこと（あちらにも世代不一致での脱出を用意してあるので単独では固まらない）
        foreach (var s in _audioStates) s.Buffer.ClearBuffer();

        // このシークで採番された世代。以前は「リングの現在世代 + 1」と予測していたが、
        // リングの Flush 回数に依存する予測だったため、シーク前の残骸フレームを掴んでしまっていた
        SeekEpoch epoch = demuxThread.RequestSeek(target);
        _playbackEndedFired = false;
        long seekTicks = Environment.TickCount64;
        // シーク直後はフレームが来るまで間があく。基準を置き直さないとその間を滞留と数える
        if (_videoStallDetector.Prime(seekTicks) is long videoStalledMs)
            RecordStallAbandoned("video", "映像フレームの提示", "シーク", videoStalledMs);
        PrimeClockStallDetector(seekTicks, "シーク");
        _lastVideoStallLogTicks = seekTicks;
        // プリロール待ちを正常と見なす猶予の起点。シークは（保留が解けていなくても）
        // BeginSeek で待ちを作り直すので、ここは無条件に置き直してよい。
        // 一方 Play() は待ち中なら置き直さない（理由はあちらのコメント）
        Volatile.Write(ref _prerollGraceUntilTicks, seekTicks + _timings.PrerollGraceMs);
        _lastPullTimestamp = Stopwatch.GetTimestamp();

        // 再生中以外のシークは、着地後の最初のフレームを即座に1枚だけ表示する。
        // 待つのは「このシークの世代」のフレームだけ（等値判定）。
        // 上の手放し条件と同じ「Playing 以外」でそろえる（片方だけ Paused 限定にすると
        // EOF 停止中に「手放すが掴まない」状態になり永久に暗転する）。
        // 完全に停止している場合はこのメソッド冒頭で早期 return しているのでここへは来ない
        if (_state != CorePlaybackState.Playing)
            TryHoldNextFrame(TimeSpan.FromMilliseconds(500), epoch);
    }

    /// <summary>次に実音声が mixer へ書かれた瞬間、その書込カーソル位置を srcPts=target としてクロックを起点合わせする。</summary>
    private void RequestAnchor(double targetSeconds)
    {
        _pendingAnchorTarget = targetSeconds;
        Interlocked.Exchange(ref _awaitingAnchor, 1);
        DiagnosticLog.Write("clock", $"anchor 要求 target={targetSeconds:F3}");
    }

    /// <summary>
    /// 音声プリロール完了時（AudioDecodeThread からのコールバック）。錨の要求と準備完了の両方を行う。
    /// 古い世代の通知では錨も要求しない（要求すると、既に次のシークへ進んでいるのに旧シークの
    /// 目標でクロックを起点合わせしてしまう）。正しい世代の通知が後から来て改めて要求する。
    /// </summary>
    private void OnAudioPrerollReady(int generation, SeekEpoch epoch, double targetSeconds)
    {
        if (!IsCurrentPipeline(generation, "audioPreroll")) return;
        PrerollNotifyResult result = _prerollGate.NotifyAudioReady(epoch);
        if (result == PrerollNotifyResult.Stale)
        {
            LogStalePreroll("audioPreroll", epoch, $" target={targetSeconds:F3}");
            return;
        }
        RequestAnchor(targetSeconds);
        DiagnosticLog.Write("gate", $"audioPrerollReady=true epoch={epoch} target={targetSeconds:F3} result={result}");
    }

    /// <summary>映像プリロール完了時（VideoDecodeThread からのコールバック）。</summary>
    private void OnVideoPrerollReady(int generation, SeekEpoch epoch)
    {
        if (!IsCurrentPipeline(generation, "videoPreroll")) return;
        PrerollNotifyResult result = _prerollGate.NotifyVideoReady(epoch);
        if (result == PrerollNotifyResult.Stale)
        {
            LogStalePreroll("videoPreroll", epoch, "");
            return;
        }
        DiagnosticLog.Write("gate", $"videoPrerollReady=true epoch={epoch} result={result}");
    }

    /// <summary>
    /// 世代違いで捨てたプリロール完了通知を記録する。
    /// <para>
    /// <b>ここを <c>WriteFatal</c>（常に記録される側）へ引き上げないこと。</b> シークが完了前に
    /// 次のシークへ飲み込まれるのは連打時の正常な挙動で、規約違反ではない。<c>WriteFatal</c> は
    /// プロセス間ミューテックス待ちで数百 ms ブロックするため、連打のたびに呼ぶと
    /// 「シークが引っかかる」という別の症状を自分で作ることになる
    ///（<c>DemuxThread._flushViolationLogged</c> のコメントと同じ理由）。
    /// </para>
    /// <para>
    /// 「待機中」は判定に使った値ではなく読み直した現在値。この間に次のシークが入れば表示だけずれる
    /// （診断用途のみで判定には影響しない）。
    /// </para>
    /// </summary>
    private void LogStalePreroll(string what, SeekEpoch epoch, string extra)
    {
        string awaited = _prerollGate.AwaitedEpoch?.ToString() ?? "未採番";
        DiagnosticLog.Write("gate", $"{what} の通知を破棄（epoch={epoch} 待機中={awaited}）{extra}");
    }

    /// <summary>
    /// 音声トラックが切り離されたことをユーザーへ伝える。記録だけでは「なぜか一部のトラックだけ
    /// 無音になった」ことが伝わらないため通知する。
    /// 停止待ちがタイムアウトして検疫された旧スレッドが後から通知してくることがあるので、
    /// プリロール完了通知と同じく現行パイプラインの世代でなければ捨てる（捨てないと、無関係な
    /// 新しいファイルの再生中に前のファイルの障害が表示される）。
    /// トラック番号は UI と同じ 1 起点にそろえる（SetTrackVolume の基準）。
    /// </summary>
    private void OnAudioTrackAbandoned(int generation, int trackIndex)
    {
        if (!IsCurrentPipeline(generation, "音声トラック切り離し")) return;
        PlaybackFailed?.Invoke(this,
            $"音声トラック {trackIndex + 1} を再生できないため切り離しました（このトラックは無音になります）");
    }

    /// <summary>
    /// デコードスレッドからの通知が現在のパイプライン世代のものか。停止待ちがタイムアウトした
    /// 旧スレッドが後から自力回復して通知してきた場合、それを現在のプリロールゲート・ミキサーへ
    /// 適用すると、新しいパイプラインの実プリロール完了前に音声出力保留が解除される
    /// （早送り・A-V ズレの再発）。世代が違う通知はここで捨てる。
    /// </summary>
    private bool IsCurrentPipeline(int generation, string what)
    {
        if (generation == _pipelineGeneration) return true;
        DiagnosticLog.Write("gate",
            $"{what} の通知を破棄（generation={generation} 現在={_pipelineGeneration}）");
        return false;
    }

    public void SetPlaybackSpeed(double speed)
    {
        double clamped = Math.Clamp(speed, 0.1, 4.0);
        _playbackSpeed = clamped;
        foreach (var d in _audioDecoders)
            d.PlaybackSpeed = clamped;

        // 境界 = 現在の書込カーソル + バッファ残量。バッファ内の旧速度 PCM が掃けた地点から新レートを適用する
        long boundary = _clock.WriteCursor + EstimateBufferedFramesAheadOfCursor();
        _clock.SetSpeedAt(boundary, clamped);
    }

    private long EstimateBufferedFramesAheadOfCursor()
    {
        // DetectVideoStall と同じくローカルへ捕捉してから使う。現状の呼び出し元（SetPlaybackSpeed）と
        // null 化する側（DisposeDecoders。Close() とファイルを開く経路からしか呼ばれない）はどちらも
        // UI スレッドなので競合しないが、フィールドを 2 度読む形は、別スレッドから呼ばれる経路が
        // 増えた瞬間に null 参照へ化ける。
        // なお _mixer は TeardownPipeline では null にならない（Stop→Play の再生サイクルでは
        // 作り直されず生き続ける）。あちらで null 化される _videoRing とは寿命が違う
        var mixer = _mixer;
        if (_audioStates.Count == 0 || mixer == null) return 0;
        int blockAlign = mixer.WaveFormat.BlockAlign;
        int maxBufferedBytes = _audioStates.Max(s => s.Buffer.BufferedBytes);
        return maxBufferedBytes / blockAlign;
    }

    public void StepForward()
    {
        if (_state != CorePlaybackState.Paused) return;
        // 旧フレームは手放さずに次を探す（Seek と同じ理由。入れ替えは TryHoldNextFrame が行う）
        TryHoldNextFrame(TimeSpan.FromMilliseconds(500), _videoRing?.CurrentEpoch ?? SeekEpoch.Initial);
    }

    public void StepBackward()
    {
        if (_state != CorePlaybackState.Paused) return;
        // Position（音声クロック基準）ではなく現在表示中フレームの実PTSを基準にする。
        // StepForward は音声クロックを進めないため、Position を使うと数コマ進めた直後の
        // 戻しが「一時停止した瞬間の位置」まで戻ってしまう不具合があった
        var currentPts = _heldLease?.Pts ?? Position;
        var target = currentPts - TimeSpan.FromSeconds(_videoFrameDuration);
        if (target < TimeSpan.Zero) target = TimeSpan.Zero;
        Seek(target); // Paused 中なので Seek 内部で held フレームも更新される
    }

    /// <summary>
    /// 現在位置に表示すべき新しいフレームがあればリースして返す。Playing 中はクロック位置に対して
    /// due なフレームをその場でリースする。Paused 中は Step/Seek で更新された保持フレームを一度だけ返す。
    /// </summary>
    public VideoFrameLease? TryGetFrame(TimeSpan position)
    {
        if (_videoRing == null) return null;

        if (_state == CorePlaybackState.Playing)
        {
            // 提示できたかに関わらず、問いかけが来たこと自体をここで記録する
            Volatile.Write(ref _lastVideoPullTicks, Environment.TickCount64);
            long pullNow = Stopwatch.GetTimestamp();
            double gapSincePrevPullMs = _lastPullTimestamp == 0
                ? 0.0
                : (pullNow - _lastPullTimestamp) * 1000.0 / Stopwatch.Frequency;
            _lastPullTimestamp = pullNow;

            bool got = _videoRing.TryLeaseDue(position.TotalSeconds, _videoFrameDuration, out var lease, out int dropped);
            // vout 側と同じく、ドロップの記録（同期のファイル書き込み）より前に置いてリセットとの入れ違いの窓を狭める
            if (got && lease != null) _videoLagMonitor.NotePresented(lease.Pts.TotalSeconds);
            Interlocked.Add(ref _droppedFrames, dropped);
            if (dropped > 0)
            {
                DiagnosticLog.Write("videoDrop",
                    $"dropped={dropped} gapSincePrevPullMs={gapSincePrevPullMs:F1} frameDurationMs={_videoFrameDuration * 1000.0:F1} clock={position.TotalSeconds:F3} ring={_videoRing.DescribeSlots()}");
            }
            if (!got || lease == null) return null;

            _displayedFrames++;
            _lastVideoLagSec = lease.Pts.TotalSeconds - position.TotalSeconds;
            _videoStallDetector.NoteActivity(Environment.TickCount64);
            return lease;
        }

        if (_heldLease is { } held && !_heldFrameConsumed)
        {
            _heldFrameConsumed = true;
            return held;
        }
        return null;
    }

    public void ReturnFrame(VideoFrameLease lease)
    {
        // Paused 中に保持しているフレーム（_heldLease）だけは Step/Seek/Play で入れ替えるまで手放さない。
        // それ以外は必ず返却する。以前は「Playing 中のみ返却」だったため、TryGetFrame と
        // ReturnFrame の間に Pause 等の状態遷移が挟まるとリースが漏れ、4スロット枯渇で映像が止まった
        if (_heldLease != null && lease.SlotIndex == _heldLease.SlotIndex) return;
        _videoRing?.ReturnLease(lease.SlotIndex);
    }

    private void ReleaseHeldFrame()
    {
        lock (_heldFrameLock)
        {
            if (_heldLease is { } held) _videoRing?.ReturnLease(held.SlotIndex);
            _heldLease = null;
            _heldFrameConsumed = true;
        }
    }

    /// <param name="epoch">
    /// 欲しいフレームのシーク世代。等値で判定するため、シーク前の残骸フレームを掴まない。
    /// </param>
    /// <remarks>
    /// <b>呼び出しは UI スレッドから同期的に行うこと。</b>この待機は最大 <paramref name="timeout"/> ぶん
    /// 呼び出しスレッドをブロックする。等値で待つため、待機中に別のシークが割り込んで世代が
    /// 追い越されると空振りする。現在は <see cref="Seek"/>・<see cref="StepForward"/>・
    /// <see cref="StepBackward"/> のすべてが UI スレッド上の同期呼び出しで、この待機中に
    /// メッセージポンプが回らないため追い越しは構造的に発生しない。つまりこのメソッドは
    /// 並行呼び出しに耐性があるのではなく、<b>並行呼び出しされないことに依存している</b>。
    /// 将来シークを非同期化・再入可能化する場合はここの前提が崩れる。
    ///
    /// <para>
    /// 保持フレームの入れ替えは<b>新しいリースを掴んでから旧リースを返す</b>順で行う。逆順にすると
    /// <c>_heldLease</c> が一瞬 null になり、それを見た vout が表示対象を失って暗転する。
    /// 掴めなかった場合は旧フレームを保持したままにする（黒を出すより古い絵を残す方がまし）。
    /// </para>
    /// </remarks>
    private void TryHoldNextFrame(TimeSpan timeout, SeekEpoch epoch)
    {
        // Seek / PublishSeekTarget と同じくローカルへ捕捉してから使う（フィールドを複数回
        // 参照するとティアダウンとの競合に対する露出面が増える）
        var ring = _videoRing;
        if (ring == null) return;
        if (!ring.TryLeaseOldest(timeout, epoch, out var lease) || lease == null)
        {
            // 一時停止中のシーク・コマ送りで「映像が更新されないが原因が分からない」状態を
            // 追えるようにする（プリロールが timeout に間に合わなかった場合もここを通る）。
            // DescribeSlots はリングのロックを取って文字列を組み立てるため、
            // ログ無効時に引数として評価されないよう Enabled で囲む
            if (DiagnosticLog.Enabled)
                DiagnosticLog.Write("video",
                    $"表示用フレームの取得が空振り epoch={epoch} timeoutMs={timeout.TotalMilliseconds:F0} " +
                    $"slots={ring.DescribeSlots()}");
            // 旧フレームは保持したまま抜ける。位置表示だけが新しい位置になって絵が古いままという
            // 食い違いは残るが、暗転させて何も見えなくするより追いやすい
            return;
        }

        // 先に新しいリースを見えるようにしてから旧リースを返す（順序が逆だと 1 フレーム暗転する）
        lock (_heldFrameLock)
        {
            var previous = _heldLease;
            _heldLease = lease;
            _heldFrameConsumed = false;
            if (previous != null) ring.ReturnLease(previous.SlotIndex);
        }
        PositionChanged?.Invoke(this, lease.Pts);
    }

    public void SetTrackVolume(int trackNumber, float volume)
    {
        int idx = trackNumber - 1;
        if (idx >= 0 && idx < _audioStates.Count)
            _audioStates[idx].Volume = AudioVolume.ClampGain(volume);
    }

    public void SetTrackMute(int trackNumber, bool muted)
    {
        int idx = trackNumber - 1;
        DiagnosticLog.Write("engine", $"SetTrackMute track={trackNumber} muted={muted} state={_state}");
        if (idx >= 0 && idx < _audioStates.Count)
            _audioStates[idx].IsMuted = muted;
    }

    public void SetMasterVolume(float volume)
    {
        // ファイル切替でミキサーを作り直しても復元できるよう、要求値を保持しておく
        _masterVolume = AudioVolume.ClampGain(volume);
        _mixer?.SetMasterVolume(_masterVolume);
    }

    /// <summary>
    /// 音声出力の再生が止まったときに呼ばれる。Stop()/Dispose() による正常停止では Exception が
    /// null になるため、異常停止だけを記録・通知する。ここで止まると音声が出なくなるだけでなく、
    /// audio-master クロックが進まなくなるので再生位置の表示と映像まで止まる。
    /// </summary>
    /// <param name="source">
    /// この通知を出した音声出力。<b>購読時に掴んだ実体をラムダで渡している</b>ので、
    /// イベントの <c>sender</c>（実装が決める値）とは別物。
    /// </param>
    private void OnAudioOutputStopped(IAudioOutput source, StoppedEventArgs e)
    {
        // 出力はこのイベントを内部スレッドから非同期に発火する（WASAPI では NAudio が）。
        // 購読解除と入れ違った旧出力（ファイル切替・検疫の直後）からの通知で、新しいファイルの
        // 再生中に誤った失敗表示を出さないためのガード。
        //
        // **<paramref name="source"/> は自分が購読したときに掴んだ実体**で、イベントの
        // sender ではない（購読側がラムダで捕まえている。理由は _audioOutputStoppedHandler の注記）。
        // したがってここで不一致になるのは**旧出力からの通知が届いた場合だけ**——
        // 実装が sender に何を載せるかには左右されない。
        //
        // 記録がデバッグログ側で足りるのはそのため。ここは異常ではなく、ファイル切替の
        // たびに起こりうる正常な競合。**この分岐にテストが無いのも同じ理由**
        //（NAudio がデリゲート一覧を取り込んだ後に購読解除が走る競合でしか起きず、
        //   同期的に発火させても購読が外れているので届かない）
        if (!ReferenceEquals(source, _audioOutput))
        {
            // **「もう関係ない」と「記録しなくてよい」は別。** 旧出力の停止が例外を伴っていた場合、
            // その例外の詳細は**どこにも残っていない唯一の一次情報**。新しい出力が同じ原因
            // （デバイス喪失など）にまだ遭遇していない・そもそも作られなかった（SetupAudio が
            // 失敗した）場合、これを詳細ログへ流すと既定運用では痕跡が 1 行も残らない。
            // 記録は常に残す側へ、ただし**失敗状態も利用者への通知もしない**——扱っているのは
            // 既に捨てた出力で、いま再生しているものの状態ではない
            if (e.Exception != null)
                DiagnosticLog.WriteFatal("audio",
                    "停止通知が購読解除と入れ違った旧い音声出力から届いた"
                    + $"（いまの再生には反映しない）: {e.Exception}");
            else
                DiagnosticLog.Write("audio",
                    "停止通知が購読解除と入れ違った旧い音声出力から届いたため無視した（例外なし）");
            return;
        }
        if (e.Exception == null) return;
        _audioOutputFailed = true;
        DiagnosticLog.WriteFatal("audio",
            $"音声出力が異常停止した（以降 音声・再生位置ともに進まない）: {e.Exception}");
        PlaybackFailed?.Invoke(this, "音声出力が停止しました。ファイルを開き直してください。");
    }

    public IReadOnlyList<ChapterInfo> GetChapters() => _chapters;

    /// <summary>UIの操作スレッドから呼び、識別完了後も同じコンテキストで編集・保存先切替を直列化する。</summary>
    public Task ResolveChapterIdentityAsync()
    {
        var session = _chapterSession;
        var media = _currentMedia;
        if (session == null || media == null || _chapterIdentityCancellation == null) return Task.CompletedTask;
        var token = _chapterIdentityCancellation.Token;
        return ChapterIdentityJob.RunAsync(media.FilePath, token, hash =>
        {
            if (token.IsCancellationRequested || !ReferenceEquals(session, _chapterSession)) return;
            var user = session.Resolve(hash, _chapters.Where(c => c.IsUserDefined).ToArray());
            ReplaceUserChapters(user);
            DiagnosticLog.Write("chapter", "内容キーによるチャプター識別完了");
        });
    }

    public void ImportUserChapters(string sourcePath)
    {
        if (_chapterSession == null) throw new InvalidOperationException("動画を開いてください");
        var merged = _chapterSession.Import(sourcePath, _chapters.Where(c => c.IsUserDefined).ToArray());
        ReplaceUserChapters(merged);
    }

    private void ReplaceUserChapters(IReadOnlyList<ChapterInfo> user)
    {
        _chapters = _chapters.Where(c => !c.IsUserDefined).Concat(user).OrderBy(c => c.StartTime)
            .Select((c, i) => c with { Index = i }).ToList();
        ChaptersChanged?.Invoke(this, EventArgs.Empty);
    }

    public void JumpToChapter(int index)
    {
        if (index < 0 || index >= _chapters.Count) return;
        Seek(_chapters[index].StartTime);
    }

    public void JumpToPreviousChapter()
    {
        var pos = Position;
        var prev = _chapters.LastOrDefault(c => c.StartTime < pos - TimeSpan.FromSeconds(1));
        if (prev != null) Seek(prev.StartTime);
    }

    public void JumpToNextChapter()
    {
        var pos = Position;
        var next = _chapters.FirstOrDefault(c => c.StartTime > pos);
        if (next != null) Seek(next.StartTime);
    }

    public void AddUserChapter(ChapterInfo chapter)
    {
        _chapters.Add(chapter);
        _chapters = _chapters.OrderBy(c => c.StartTime).Select((c, i) => c with { Index = i }).ToList();
        SaveUserChapters();
    }

    public void RemoveUserChapter(ChapterInfo chapter)
    {
        _chapters.Remove(chapter);
        _chapters = _chapters.Select((c, i) => c with { Index = i }).ToList();
        SaveUserChapters();
    }

    // 保存に失敗しても再生は続けるが、無言だと「編集したのに次回消えている」原因が追えない。
    // デバッグモードが無効でも残るよう WriteFatal で記録する
    private void SaveUserChapters()
    {
        if (_currentMedia == null) return;
        try { _chapterSession?.Save(_chapters.Where(c => c.IsUserDefined).ToArray()); }
        catch (Exception ex) { DiagnosticLog.WriteFatal("chapter", $"チャプターの保存に失敗（編集内容と旧形式を保持）: {ex}"); }
    }

    public ChapterInfo? FindUserChapterNear(TimeSpan position, TimeSpan tolerance)
        => _chapters.FirstOrDefault(c =>
            c.IsUserDefined &&
            Math.Abs((c.StartTime - position).TotalSeconds) <= tolerance.TotalSeconds);

    public void RenameUserChapter(ChapterInfo chapter, string newTitle)
    {
        if (!chapter.IsUserDefined) return;
        var idx = _chapters.IndexOf(chapter);
        if (idx < 0) return;
        _chapters[idx] = chapter with { Title = newTitle };
        SaveUserChapters();
    }

    // ── パイプライン構築・分解 ──

    private void EnsurePipelineStarted()
    {
        if (_demuxThread != null) return; // 既に構築済み
        if (_fmtCtx == null) return;
        if (_threadsAbandoned)
        {
            // 前のパイプラインのスレッドが止まりきっていない。ここで新しい DemuxThread を作ると
            // 同一の AVFormatContext を 2 つのスレッドが読み、av_read_frame の競合でネイティブヒープが
            // 壊れる。ファイルを開き直すまで再生を再開しない（落とさずに縮退させる）
            DiagnosticLog.WriteFatal("engine",
                "前回のパイプラインが停止しきっていないため再生を再開しない（ファイルを開き直すこと）");
            throw new InvalidOperationException(
                "前回の停止処理が完了していないため再生できません。ファイルを開き直してください。");
        }
        // 停止時に立てた I/O 中断フラグを下ろす。下ろさないと av_read_frame が即エラーを返し、
        // 開始直後に EOF と誤認される
        if (_ioGate != null) _ioGate.Abort = false;

        int videoStreamIndex = _videoDecoder?.StreamIndex ?? -1;
        int trackCount = Math.Max(1, _audioDecoders.Count);

        _videoQueue = new VideoPacketQueue(maxCount: 512, maxBytes: 40 * 1024 * 1024);
        _audioQueue = new AudioPacketQueue(maxCount: 256 * trackCount, maxBytes: 4 * 1024 * 1024 * trackCount);

        // HW デコード（D3D11VA）かつ VideoProcessor が使える環境なら GPU ゼロコピー経路、
        // そうでなければ従来の CPU（sws_scale）経路のリング・書き込み戦略（sink）を構築する。
        IVideoFrameSink? videoSink = BuildVideoRingAndSink();
        // リングを作り直すと GPU 共有テクスチャのハンドルが 4 枚とも変わる。ハンドルをキーに
        // キャッシュしている描画側（D3DImagePresenter）へ、破棄・再取得の合図を送る。
        // CurrentMedia の変化を代わりに使うと、同じファイルの停止→再生では発火せず取りこぼす
        VideoRingRebuilt?.Invoke(this, EventArgs.Empty);

        // onSeekEpochIssued は RequestSeek が世代を採番するのと同じロック内で呼ばれる。
        // これにより「待つ世代」の確定が、その世代のプリロール完了通知より必ず先に起きる
        _demuxThread = new DemuxThread(
            _fmtCtx, videoStreamIndex, _audioStreamToTrack,
            _videoQueue, _audioQueue, PublishSeekTarget,
            onSeekEpochIssued: _prerollGate.IssueEpoch);

        // 作りたてのパイプラインは待つものが無い。停止を経ずにここへ来る経路が増えても、
        // 前のファイルのシークで倒したままのゲートを引き継がないようにする
        _prerollGate.Reset(hold: false);

        // このパイプラインの世代。取り残された旧スレッドの遅延通知を弾くために使う
        int pipelineGeneration = ++_pipelineGeneration;
        // リング・キューは新規生成されて世代が Initial に戻るため、違反記録の抑制も解除する
        _ringFlushViolationLogged = false;

        if (_videoDecoder != null && videoSink != null)
            _videoDecodeThread = new VideoDecodeThread(
                _videoDecoder, _videoQueue, videoSink,
                () => _demuxThread!.PtsSyncOffset, _videoFrameDuration,
                onFirstFrameAfterFlush: epoch => OnVideoPrerollReady(pipelineGeneration, epoch),
                getPlaybackClock: () => _state == CorePlaybackState.Playing
                    && !_prerollGate.IsWaitingForPreroll && !_clock.IsSeekPending
                    && pipelineGeneration == _pipelineGeneration ? GetMasterClockSeconds() : null,
                onLateFrameDropped: () => Interlocked.Increment(ref _droppedFrames));

        _audioDecodeThread = new AudioDecodeThread(
            _audioDecoders, _audioStates, _audioQueue, () => _demuxThread!.PtsSyncOffset,
            onFirstSamplesAfterFlush: (epoch, target) => OnAudioPrerollReady(pipelineGeneration, epoch, target),
            onTrackAbandoned: trackIndex => OnAudioTrackAbandoned(pipelineGeneration, trackIndex));

        if (_mixer != null)
        {
            var audioThread = _audioDecodeThread;
            var mixer = _mixer;
            _mixer.OnRead = () =>
            {
                // 検疫で取り残された旧ミキサーは、破棄されない旧音声出力から Read され続けることが
                // ある。その Read を「音声出力は生きている」と数えると、新しいパイプラインの滞留を
                // 見逃す（OnAudioOutputStopped が sender を照合しているのと同じ理由）。
                // _mixer は volatile 宣言済みなので、ここは素の読みでよい
                if (ReferenceEquals(_mixer, mixer))
                    _audioStallDetector.NoteActivity(Environment.TickCount64);
                audioThread.Wake();
            };
        }

        // GPUフェンスの接続はデコード開始前に完了させる。先にReadyになったフレームを無同期で読まない。
        StartVideoOutputIfPossible();
        _demuxThreadHandle = StartBackgroundThread(_demuxThread.Run);
        if (_videoDecodeThread != null)
            _videoDecodeThreadHandle = StartBackgroundThread(_videoDecodeThread.Run);
        _audioDecodeThreadHandle = StartBackgroundThread(_audioDecodeThread.Run);
        if (_statusTimer == null)
        {
            // **周回ガードはタイマーと対で作る。** エンジンのフィールドに持たせると寿命がずれて
            // 2 方向に壊れる（TickGate の remarks に機構を書いてある）
            var gate = new TickGate(StatusTickSustainedSkipThreshold, StatusTickIntermittentSkipThreshold);
            _statusTimer = new Timer(_ => StatusTick(gate), null, StatusTickIntervalMs, StatusTickIntervalMs);
        }

    }

    /// <summary>
    /// 映像デコーダの HW/SW 実効性に応じて、フレームリング（<see cref="_videoRing"/>）と書き込み戦略（sink）を構築する。
    /// HW デコード（D3D11VA）かつ VideoProcessor 利用可なら GPU ゼロコピー経路、そうでなければ CPU（sws_scale）経路。
    /// 映像ストリームが無い場合は null を返す（リングも作らない）。
    /// </summary>
    private IVideoFrameSink? BuildVideoRingAndSink()
    {
        // 前のパイプラインで最後に出したフレームの表示時刻を、新しいクロックと比べさせない
        _videoLagMonitor.Reset();
        if (_videoDecoder == null)
        {
            _videoRing = null;
            _videoConverter = null;
            return null;
        }

        if (_videoDecoder.IsHardwareAccelerated && _gpuDevice?.VideoDevice != null && _gpuDevice?.VideoContext != null)
        {
            var gpuRing = new GpuVideoFrameRing(_gpuDevice);
            var converter = new GpuFrameConverter(_gpuDevice);
            _videoRing = gpuRing;
            _videoConverter = converter;
            DiagnosticLog.Write("gpuConvert", "映像リング=GPU ゼロコピー経路（HW デコード + VideoProcessor）");
            return new GpuFrameSink(_videoDecoder, gpuRing, converter);
        }

        var cpuRing = new VideoFrameRing();
        _videoRing = cpuRing;
        _videoConverter = null;
        DiagnosticLog.Write("gpuConvert",
            $"映像リング=CPU 経路（hwAccel={_videoDecoder.IsHardwareAccelerated} " +
            $"videoDevice={(_gpuDevice?.VideoDevice != null ? "有" : "無")}）");
        return new CpuFrameSink(_videoDecoder, cpuRing);
    }

    private static Thread StartBackgroundThread(ThreadStart action)
    {
        var thread = new Thread(action) { IsBackground = true };
        thread.Start();
        return thread;
    }

    // ── 映像出力（案Y: スワップチェーン + vout スレッド。GPU デコード経路のみ）──

    /// <summary>
    /// 映像出力先の子ウィンドウ（HWND）を接続する。HW デコード（GPU リング）経路のときのみ、次の再生開始で
    /// この HWND にスワップチェーンを張り、専用 vout スレッドが vsync（waitable object）で Present する。
    /// </summary>
    public void AttachVideoOutput(IntPtr hwnd) => _videoOutputHwnd = hwnd;

    /// <summary>映像出力先の HWND を切り離す。</summary>
    public void DetachVideoOutput() => _videoOutputHwnd = IntPtr.Zero;

    /// <summary>vout（スワップチェーン提示）が稼働中か。UI 側はこの間、CompositionTarget.Rendering での映像プルを行わない。</summary>
    public bool IsVideoOutputActive => _swapPresenter != null;

    /// <summary>GPU デコード経路かつ HWND 接続済みなら、映像サイズでスワップチェーンを張り vout スレッドを起動する。</summary>
    private void StartVideoOutputIfPossible()
    {
        if (_videoRing is not GpuVideoFrameRing gpuRing) return; // GPU 経路のみ（CPU 経路は従来の UI プル）
        if (_videoOutputHwnd == IntPtr.Zero || _gpuDevice == null) return;
        if (_currentMedia == null || _currentMedia.Width <= 0 || _currentMedia.Height <= 0) return;

        try
        {
            _swapPresenter = new SwapChainVideoPresenter(
                _gpuDevice, gpuRing, _videoOutputHwnd, _currentMedia.Width, _currentMedia.Height);
        }
        catch (Exception ex)
        {
            _swapPresenter = null;
            DiagnosticLog.Write("d3dPresenter", $"swapchain 生成失敗（vout 無効・UI プル経路へフォールバック）: {ex.Message}");
            return;
        }

        _voutRunning = true;
        _lastVoutPull = 0;
        int generation = _voutGeneration;
        _voutThreadHandle = StartBackgroundThread(() => VideoOutputLoop(generation));
        DiagnosticLog.Write("d3dPresenter", $"vout スレッド開始 generation={generation}");
    }

    /// <summary>
    /// vout スレッド本体。vsync（waitable object）ごとに起床し、再生中はクロックに対して due なフレームを
    /// リースしてバックバッファへコピー・Present する。UI 合成に依存しないためフレーム間引きが起きにくい。
    /// </summary>
    /// <param name="generation">
    /// このスレッドが担当する vout 世代。<c>_voutGeneration</c> と一致しなくなったら、自分は
    /// 停止待ちがタイムアウトした過去の世代だと判断してループを抜ける（旧スワップチェーンで
    /// Present を続けて新しい vout と同一 HWND を二重駆動しないため）。
    /// </param>
    private void VideoOutputLoop(int generation)
    {
        var presenter = _swapPresenter;
        if (presenter == null) return;
        if (_videoRing is not GpuVideoFrameRing ring)
        {
            // 通常は StartVideoOutputIfPossible が GPU リング以外で presenter を作らないため到達しないが、
            // presenter だけ生成された異常時もここで確実に解放して漏らさない。
            presenter.Dispose();
            return;
        }

        int currentSlot = -1;     // 現在 backbuffer に出しているスロット
        bool ownedByVout = false; // vout 自身がリース中で、返却責任が vout 側にあるスロットか
        var prevState = _state;  // 直前ループの状態（Paused→Playing 遷移の検出用）
        // 映像提示を畳んだ理由。null なら正常終了（停止要求・世代交代）。
        // 「デバイスが失われた」と断定してよいのは実際にそうだった場合だけで、
        // それ以外の失敗を同じ文面にすると、ユーザーと開発者の両方を誤った原因へ誘導する
        string? stopReason = null;

        try
        {
            while (_voutRunning && generation == _voutGeneration)
            {
                long iterStart = Stopwatch.GetTimestamp();
                var waitOutcome = presenter.WaitForFrame();
                if (waitOutcome == FrameWaitOutcome.TimedOut) continue;
                if (waitOutcome == FrameWaitOutcome.Failed)
                {
                    stopReason = VideoOutputFellBackMessage;
                    break;
                }
                long waitEnd = Stopwatch.GetTimestamp();
                // 世代もここで見る。_voutRunning だけを見ると、停止待ちがタイムアウトした旧スレッドが
                // 新セッションの立て直した true を素通りし、この下の共有統計フィールド
                //（_lastVoutPull / _droppedFrames / _displayedFrames / _lastVideoLagSec。
                //   いずれも非ロック。滞留検出の基準時刻は _videoStallDetector が Volatile で持つ）を
                //   新 vout と競合しながら書き換えてしまう
                if (!_voutRunning || generation != _voutGeneration) break;

                long pullNow = Stopwatch.GetTimestamp();
                double gapMs = _lastVoutPull == 0 ? 0.0 : (pullNow - _lastVoutPull) * 1000.0 / Stopwatch.Frequency;
                _lastVoutPull = pullNow;

                var state = _state;

                if (state == CorePlaybackState.Playing)
                {
                    if (prevState != CorePlaybackState.Playing)
                    {
                        // Paused/Stopped → Playingの遷移では、voutが持つ独立のリースを返して再選択する。
                        if (ownedByVout && currentSlot >= 0) ring.ReturnLease(currentSlot);
                        currentSlot = -1;
                        ownedByVout = false;
                    }

                    // 提示できたかに関わらず、このスレッドがリングへ問いかけたこと自体を記録する
                    // （CPU 経路の TryGetFrame と対称。滞留の観測可否の判断に使う）
                    Volatile.Write(ref _lastVideoPullTicks, Environment.TickCount64);
                    double clock = GetMasterClockSeconds();
                    if (ring.TryLeaseDue(clock, _videoFrameDuration, out var lease, out int dropped) && lease != null)
                    {
                        // ドロップの記録（同期のファイル書き込み）より前に置き、リースからここまでの間に
                        // シークのリセットが割り込む窓を狭める（塞ぎはしない。割り込まれるとシーク前の表示時刻が
                        // 残るが、次のフレームで上書きされる 1 周だけの偽のずれは VideoLagMonitor が開始の持続条件で落とす）
                        _videoLagMonitor.NotePresented(lease.Pts.TotalSeconds);
                        Interlocked.Add(ref _droppedFrames, dropped);
                        if (dropped > 0)
                            DiagnosticLog.Write("videoDrop",
                                $"dropped={dropped} gapMs={gapMs:F1} frameDurationMs={_videoFrameDuration * 1000.0:F1} clock={clock:F3} ring={ring.DescribeSlots()}");

                        if (ownedByVout && currentSlot >= 0) ring.ReturnLease(currentSlot);
                        currentSlot = lease.SlotIndex;
                        ownedByVout = true;
                        _displayedFrames++;
                        _videoStallDetector.NoteActivity(Environment.TickCount64);
                        _lastVideoLagSec = lease.Pts.TotalSeconds - clock;
                    }
                    // due 無し: currentSlot を維持し、下で前フレームを再提示する。
                }
                else
                {
                    // Paused/Stopped: Step/Seek で _heldLease が更新されていればそちらへ乗り換える。
                    // まだ _heldLease が無ければ（Pause 直後で Step/Seek 未実行）、Playing 中に vout が
                    // リースしていたスロットを返却せずそのまま保持・提示し続ける。ここで即返却して
                    // currentSlot を -1 にすると、次に Render すべきフレームが無いまま Present だけが
                    // 続き、FlipDiscard の2枚バックバッファが交互に出て映像が震えて見える不具合があった。
                    lock (_heldFrameLock)
                    {
                        // UIの保持を外す前にvout専用の追加リースを取る。GPU読み取り中の上書きを防ぐ。
                        if (_heldLease is { Kind: FrameKind.Gpu } held && currentSlot != held.SlotIndex
                            && ring.TryRetainLease(held.SlotIndex))
                        {
                            if (ownedByVout && currentSlot >= 0) ring.ReturnLease(currentSlot);
                            currentSlot = held.SlotIndex;
                            ownedByVout = true;
                        }
                    }
                    if (!ownedByVout)
                    {
                        currentSlot = -1;
                    }
                }

                prevState = state;

                // 停止要求後・世代交代後は Render/Present に入らず即脱出する
                //（破棄途中の swapchain や、新しい vout が使っている HWND を触らせない）。
                if (!_voutRunning || generation != _voutGeneration) break;

                long renderStart = Stopwatch.GetTimestamp();
                if (currentSlot >= 0)
                {
                    presenter.Render(ring, currentSlot,Volatile.Read(ref _videoViewport));
                }
                else
                {
                    // まだ 1 枚も表示すべきフレームが無い（ファイルを開いた直後・一時停止で保持フレーム無し）。
                    // Present は下で必ず呼ぶため、ここで塗らないと FlipDiscard の未初期化バックバッファが出る
                    presenter.ClearBackBuffer();
                }

                // frame latency waitable object は「待機と Present が 1:1」でないと枯渇してブロックする。
                // そのため due が無い vsync でも必ず Present する（前フレームを再提示する）。
                long presentStart = Stopwatch.GetTimestamp();
                PresentOutcome outcome = presenter.TryPresent();
                if (DiagnosticLog.Enabled)
                    LogSlowVoutIteration(iterStart, waitEnd, renderStart, presentStart, Stopwatch.GetTimestamp(), state);
                if (outcome != PresentOutcome.Presented)
                {
                    // TDR・ドライバ更新等でデバイスが失われた場合、このスレッドで復旧はできないので畳む
                    //（swapchain の破棄は下の finally が行う）
                    stopReason = outcome == PresentOutcome.DeviceLost
                        ? DeviceLostMessage
                        : VideoOutputFellBackMessage;
                    break;
                }
            }

            if (generation != _voutGeneration)
                DiagnosticLog.Write("d3dPresenter",
                    $"vout スレッド generation={generation} が新世代({_voutGeneration})へ道を譲って終了");
        }
        catch (Exception ex)
        {
            // D3D 提示中の想定外例外で、専用スレッドの未処理例外→プロセス fail-fast に巻き込まれないようにする。
            // Write は既定 no-op のため、映像が静かに止まる経路を無記録にしないよう WriteFatal で残す
            DiagnosticLog.WriteFatal("d3dPresenter", $"vout スレッド異常終了（映像提示を停止）: {ex}");
            // この catch は Render（GetBuffer / CopyResource）・ClearBackBuffer・リング操作・クロック取得の
            // すべてを覆っている。デバイス喪失と断定できるのは実際に失われている場合だけで、
            // リング側のレース等を「GPU デバイスの問題」に見せると調査を丸ごと誤らせる
            stopReason = presenter.IsDeviceLost ? DeviceLostMessage : VideoOutputFellBackMessage;
        }
        finally
        {
            // 正常終了だけでなくRender/Present例外でも、追加取得したリースを最後に返す。
            // GPU読み取りの順序を保証できない故障時だけ、そのスロットを再利用せず検疫する。
            if (ownedByVout && currentSlot >= 0)
            {
                if (presenter.TryFinishRead(ring, currentSlot)) ring.ReturnLease(currentSlot);
                else DiagnosticLog.WriteFatal("d3dPresenter", $"GPU読み取りの完了順序を保証できないためスロットを検疫 slot={currentSlot}");
            }
            // swapchain の破棄は所有する vout スレッド自身が行う。メイン側(StopVideoOutput)は Join するだけで
            // Dispose しないため、Present の vsync 待ちで Join がタイムアウトしても「破棄済み swapchain を
            // ゾンビ vout が触る」レースが原理的に発生しない。
            presenter.Dispose();
        }

        if (stopReason == null) return; // 停止要求・世代交代による正常終了

        // 記録は世代を問わず残す。世代が交代していても異常が起きた事実は変わらないので取りこぼさない。
        // 個別の原因は既に TryPresent / WaitForFrame / catch のいずれかが WriteFatal で残しているため、
        // ここは経緯を補う Write にとどめる（WriteFatal を重ねると vout スレッドを余計に数百ms 止める）
        DiagnosticLog.Write("d3dPresenter",
            $"映像提示を停止 generation={generation} 現在世代={_voutGeneration} 理由={stopReason}");

        // ユーザーへの通知と後始末は現行世代のときだけ行う。世代が交代しているのは
        // ユーザー自身が停止・ファイル切替を操作した直後なので、そこへエラーを出しても混乱させるだけ。
        // なお「この喪失は次の vout が検出する」わけではない（_voutGeneration が進むのは
        // StopVideoOutput だけで、次の vout は後続の Play で初めて生成される）。検出は
        // 次に映像出力を始めたときまで遅れる
        if (generation != _voutGeneration) return;

        _voutRunning = false;
        // この直後に滞留検出が「映像が更新されていません」を重ねても二重説明になるだけなので控える
        Volatile.Write(ref _lastVoutFailureTicks, Environment.TickCount64);
        // 破棄済みの presenter を指したままにすると IsVideoOutputActive が真を返し続け、
        // 「vout が動いていない＝_swapPresenter は null」という StopVideoOutput 側の不変条件が崩れる。
        // 世代一致を確認済みなので、他スレッドの後始末と競合しない
        _swapPresenter = null;
        PlaybackFailed?.Invoke(this, stopReason);
    }

    /// <summary>
    /// vout の 1 周がこれより長くかかったら、どこで時間を使ったかを診断ログへ残す。
    /// 通常の 1 周は vsync 1 回ぶん（60Hz で約 17ms）なので、その数倍を目安にしている。
    /// </summary>
    private const double SlowVoutIterationMs = 100.0;

    /// <summary>
    /// vout の 1 周が長引いたときに、vsync 待ち・フレームの選択・描画・Present の内訳を記録する。
    /// </summary>
    /// <remarks>
    /// 1 周の長さ（videoDrop の <c>gapMs</c>）だけでは、vsync 待ちが上限の 1 秒まで返らなかったのか、
    /// Present や描画そのものが詰まったのかを区別できない。直す場所が違うので内訳を分けて残す。
    /// ウィンドウが最小化・非表示の間は vsync 待ちが毎回 1 秒で切れるので、そのときは毎秒 1 行出る
    /// （state と併せて読めば区別できる）。一時停止中も vsync 待ちが伸びることがあるので抑えずに残す。
    /// <para>
    /// 「フレーム選択」はクロックの取得・リース・保持フレームの乗り換えに加えて、ドロップの記録
    /// （videoDrop の同期書き込み）を含む。ディスクが遅いとそこが伸びる。
    /// </para>
    /// <para>
    /// <b>GPU 経路（vout スレッド）専用。</b> CPU 経路の提示は UI の <c>CompositionTarget.Rendering</c> が
    /// 駆動するのでここを通らない。CPU 経路では videoDrop の <c>gapSincePrevPullMs</c> と videoLag で見る。
    /// </para>
    /// </remarks>
    private static void LogSlowVoutIteration(
        long iterStart, long waitEnd, long renderStart, long presentStart, long iterEnd, CorePlaybackState state)
    {
        double totalMs = TicksToMs(iterEnd - iterStart);
        if (totalMs < SlowVoutIterationMs) return;
        DiagnosticLog.Write("voutSlow",
            $"1周={totalMs:F1}ms vsync待ち={TicksToMs(waitEnd - iterStart):F1}ms " +
            $"フレーム選択={TicksToMs(renderStart - waitEnd):F1}ms 描画={TicksToMs(presentStart - renderStart):F1}ms " +
            $"Present={TicksToMs(iterEnd - presentStart):F1}ms state={state}");
    }

    private static double TicksToMs(long stopwatchTicks) => stopwatchTicks * 1000.0 / Stopwatch.Frequency;

    /// <summary>vout スレッドを停止する（リング破棄より先に呼ぶこと）。スワップチェーンの破棄は vout スレッド自身に委譲する。</summary>
    /// <returns>
    /// 時間内に停止した場合 true。false のとき、vout スレッドはまだ映像リングのスロットを
    /// リースしている可能性がある（リングを破棄してはならない）。
    /// </returns>
    private bool StopVideoOutput()
    {
        _voutRunning = false;
        // 世代を進める。Join がタイムアウトしても、旧スレッドは次にループ条件を評価した時点で
        // 自分が過去の世代だと気づいて抜ける（新セッションが _voutRunning を立て直しても誤認しない）
        _voutGeneration++;
        var handle = _voutThreadHandle;
        bool stopped = true;
        if (handle != null)
        {
            // swapchain の破棄は vout スレッドの finally が行う。Join できれば破棄も完了している。
            // Present の vsync 待ちで稀に時間がかかるため長めに待つ。タイムアウト時もメインからは Dispose せず
            // （ゾンビが握るオブジェクトを消さない）、スレッド復帰後の自己破棄に委ねる。
            if (!handle.Join(TimeSpan.FromSeconds(5)))
            {
                DiagnosticLog.WriteFatal("d3dPresenter", "vout スレッドの停止待ちがタイムアウト（swapchain 破棄はスレッド側に委譲）");
                stopped = false;
            }
        }
        _voutThreadHandle = null;
        // 参照だけ手放す。実体の破棄は vout スレッドの finally が担う。
        _swapPresenter = null;
        return stopped;
    }

    // demux スレッドがシーク実行直後（各キューへ Flush 番兵を入れる前）に呼ぶ。
    // epoch は DemuxThread.RequestSeek が採番した値で、この後に積まれる Flush 番兵と
    // リングのスロットに同じ値が刻まれる。予測は一切していない
    private void PublishSeekTarget(SeekEpoch epoch, double normalizedTargetSeconds)
    {
        // 短時間に複数回シークされて前の Flush 番兵が後続の Flush() の Clear() で消えても、
        // 生き残った番兵は必ず自分の世代に対応する正しい目標値を引けるようにするための紐付け
        _videoDecodeThread?.SetSeekTarget(epoch, normalizedTargetSeconds);
        _audioDecodeThread?.SetSeekTarget(epoch, normalizedTargetSeconds);
        // リングを demux スレッド側から即時 Flush する。これが無いと、リング満杯で
        // BeginWrite ブロック中の VideoDecodeThread が Flush 番兵を処理できず、
        // 後方シーク時（リング内フレームが全て「未来」になり誰も取り出さない）に
        // 音声だけ流れて映像が止まるデッドロックになる。
        // これがリングを Flush する唯一の経路（デコードスレッド側では呼ばない）
        var ring = _videoRing;
        bool ringFlushed = ring == null || ring.Flush(epoch);
        // シーク前に出していたフレームの表示時刻を、着地後のクロックと比べさせない。新しい世代の
        // フレームが出るまでの間（クロックの着地からその提示まで）を、映像のずれとして記録してしまう
        _videoLagMonitor.Reset();
        DiagnosticLog.Write("demux", $"seek 処理 target={normalizedTargetSeconds:F3} epoch={epoch}");
        // 無視されるのは呼び出し規約が破られたときだけ（採番は単調増加なので正当な世代は必ず適用される）。
        // 起きていた場合、シーク前の Ready フレームが残ったまま新世代の再生が始まる
        if (!ringFlushed && !_ringFlushViolationLogged)
        {
            _ringFlushViolationLogged = true;
            DiagnosticLog.WriteFatal("demux",
                $"リングのシーク世代が重複・巻き戻し（呼び出し規約違反。以降は記録しない） " +
                $"epoch={epoch} 現在={ring?.CurrentEpoch}");
        }
    }

    /// <returns>すべてのスレッドが時間内に停止した場合 true。false のときネイティブ資源は他スレッドが触っている可能性がある。</returns>
    private bool TeardownPipeline()
    {
        bool timerStopped = StopStatusTimer();

        // vout はリング・スワップチェーンを使うため、他の停止・破棄より先に止める。
        // vout スレッドはリングのスロットをリースし続けるため、停止の成否はリング破棄の可否に直結する
        bool voutStopped = StopVideoOutput();

        // 停止要求を先に立て、そのうえで I/O を中断する。順序が逆だと「停止要求は未設定・I/O は中断済み」
        // という隙間が生じ、demux スレッドが中断による負値の戻りをファイル終端と誤認して
        // EOF 番兵を積んでしまう（停止操作が再生完了として扱われる）
        _demuxThread?.RequestStop();
        _videoDecodeThread?.RequestStop();
        _audioDecodeThread?.RequestStop();

        _videoQueue?.Close();
        _audioQueue?.Close();
        _videoRing?.Close();
        _audioDecodeThread?.Wake();
        // I/O でブロック中の av_read_frame / avformat_seek_file を中断させる
        if (_ioGate != null) _ioGate.Abort = true;

        // 停止待ちがタイムアウトした場合、そのスレッドはまだ AVFormatContext やネイティブ資源を
        // 触っている可能性がある。破棄してよいかの判断にも、呼び出し元への戻り値にも使う。
        // 過去の停止で取り残したスレッドが居る間は、今回何も残らなかったとしても「触ってよい」とは
        // 言えない（そのスレッドが AVFormatContext を読み続けている可能性がある）
        bool allStopped = timerStopped && voutStopped && !_threadsAbandoned;
        allStopped &= JoinOrLog(_demuxThreadHandle, "demux");
        allStopped &= JoinOrLog(_videoDecodeThreadHandle, "映像デコード");
        allStopped &= JoinOrLog(_audioDecodeThreadHandle, "音声デコード");

        if (allStopped)
        {
            _videoQueue?.DrainAndDispose();
            _audioQueue?.DrainAndDispose();
            // リング（OutputView を保持）を先に破棄し、その後 enumerator/processor を持つ converter を破棄する。
            // どちらも GpuDeviceContext より先（GpuDeviceContext はエンジン破棄時に解放）。
            _videoRing?.Dispose();
            _videoConverter?.Dispose();
            // 誰も I/O 待ちで止まっていないので中断フラグを下ろす。下ろさないと
            // この後の RewindToStart（avformat_seek_file）まで中断されてしまう
            if (_ioGate != null) _ioGate.Abort = false;
        }
        else if (!_threadsAbandoned)
        {
            // 止まりきらなかったスレッドがキュー・リング・変換器をまだ触っている可能性がある。
            // 破棄すると解放済み領域への読み書きでネイティブヒープが壊れるため、破棄せず検疫する。
            // 既に検疫済みの場合は再構築を拒否しているので新たに検疫すべきものは無い
            // _ioGate は _fmtCtx と対の資源なので、検疫は DisposeDecoders 側に一本化する
            _threadsAbandoned = true;
            Quarantine(_videoQueue, _audioQueue, _videoRing, _videoConverter);
            DiagnosticLog.WriteFatal("engine",
                "パイプラインのスレッドが停止しなかったため、キュー・リング・変換器を解放せず検疫した" +
                $"（ファイルを開き直すまで再生を再開しない。検疫済みオブジェクト数={_quarantined.Count}）");
        }

        _demuxThread = null;
        _videoDecodeThread = null;
        _audioDecodeThread = null;
        _videoQueue = null;
        _audioQueue = null;
        _videoRing = null;
        _videoConverter = null;
        _demuxThreadHandle = null;
        _videoDecodeThreadHandle = null;
        _audioDecodeThreadHandle = null;
        return allStopped;
    }

    /// <summary>スレッドの停止を待ち、時間内に止まらなければ記録する。</summary>
    /// <returns>停止した場合 true。</returns>
    private static bool JoinOrLog(Thread? handle, string name)
    {
        if (handle == null || handle.Join(TimeSpan.FromSeconds(3))) return true;
        DiagnosticLog.WriteFatal("engine", $"{name} スレッドが時間内に停止しなかった");
        return false;
    }

    /// <summary>
    /// 状態タイマーを止め、走行中コールバックの完了を待つ。StatusTick はスレッドプールで走り
    /// _positionSource(WASAPI COM) / _videoRing(D3D) 等のネイティブ資源を触るため、以降の破棄より
    /// 先に完了させる必要がある（Change(Infinite) や引数なし Dispose は走行中コールバックを止めない。
    /// 連続ファイル切替で破棄済みネイティブ資源へアクセスしてプロセスが不正終了する原因になっていた）。
    /// </summary>
    /// <returns>時間内に停止した場合 true。false のとき、コールバックがまだネイティブ資源を触っている可能性がある。</returns>
    private bool StopStatusTimer()
    {
        if (_statusTimer == null) return true;

        var stopped = new ManualResetEvent(false);
        _statusTimer.Dispose(stopped);
        _statusTimer = null;
        if (stopped.WaitOne(TimeSpan.FromSeconds(2)))
        {
            stopped.Dispose();
            return true;
        }

        // まだ走行中。この後コールバックが完了すると Timer 側がこのハンドルを Set するため、
        // ここで Dispose すると破棄済みハンドルへの Set でスレッドプール側が落ちる。解放せず検疫する
        Quarantine(stopped);
        DiagnosticLog.WriteFatal("engine", "状態タイマーが時間内に停止しなかった（走行中のまま破棄へ進む）");
        return false;
    }

    /// <summary>ゾンビスレッドが触りうるため解放できないオブジェクトを、参照を保持して隔離する（意図的なリーク）。</summary>
    /// <summary>
    /// 音声出力を破棄する。失敗しても<b>呼び出し元へ投げない</b>。
    /// </summary>
    /// <remarks>
    /// <b>破棄の失敗で後始末を止めないため。</b> <see cref="DisposeDecoders"/> はこの後に
    /// <c>avformat_close_input</c> でネイティブの <c>AVFormatContext</c> を解放し、各フィールドを
    /// <c>null</c> へ戻す。ここで例外が抜けるとそれらが丸ごと飛び、<b>解放されないまま中途半端な
    /// 状態が残る</b>——次の <c>Close</c> が同じデコーダを二度破棄しうる
    /// （<c>ensemble-review.md</c> §3）。
    /// <para>
    /// 失敗そのものは常に残す側で記録する。<paramref name="caller"/> を載せるのは、
    /// 同じ文言が複数の経路から出るため（初期化の失敗直後か、通常の後始末か）。
    /// </para>
    /// </remarks>
    private void DisposeAudioOutputSafely(string caller)
    {
        try
        {
            _audioOutput?.Dispose();
        }
        catch (Exception ex)
        {
            DiagnosticLog.WriteFatal("audio", $"{caller}で音声出力の破棄に失敗した: {ex}");
        }
    }

    private void Quarantine(params object?[] items)
    {
        foreach (var item in items)
            if (item != null) _quarantined.Add(item);
    }

    /// <summary>
    /// 開いた AVFormatContext に I/O 中断コールバックを差し込む。<c>Open</c> の
    /// <c>avformat_open_input</c> 成功直後に呼ぶこと。
    /// </summary>
    private void InstallIoInterruptGate()
    {
        var gate = new IoInterruptGate();
        // ネイティブから関数ポインタで呼ばれる。デリゲートは gate 経由で生存させる（GC 回収でクラッシュする）
        gate.Callback = _ => gate.Abort ? 1 : 0;
        _fmtCtx->interrupt_callback = new AVIOInterruptCB { callback = gate.Callback, opaque = null };
        _ioGate = gate;
    }

    // ── ステータス通知（100ms 周期。映像フレーム配送は UI 側の CompositionTarget.Rendering がプルする）──

    private double _lastVideoLagSec;
    // 画面の映像がクロックからずれている間を診断ログへ残す。_lastVideoLagSec は新しいフレームを
    // 出したときにしか更新されず、映像が止まっている間の遅れを表せないため別に持つ（クラスの remarks）
    private readonly VideoLagMonitor _videoLagMonitor = new();
    /// <summary>
    /// 診断ログに滞留を書く周期。滞留が続く間これだけ間隔をあけて繰り返し記録する
    /// （リングの状態を時系列で見るための開発用。利用者への通知とは別物）。
    /// </summary>
    private const int VideoStallLogIntervalMs = 2000;
    private long _lastVideoStallLogTicks;
    /// <summary>
    /// 映像の滞留と判定する閾値。<see cref="AudioStallThresholdMs"/> と同じ 3 秒にしてある。
    /// 記録・通知はどちらもこの閾値で始まり、記録だけがその後
    /// <see cref="VideoStallLogIntervalMs"/> おきに繰り返される。
    /// <para>
    /// 3 秒にした理由: 遅いディスク・ネットワーク越しの読み込みで demux が詰まると 2 秒級の停止は
    /// 起こりうる。またファイル終端では音声のバッファ（充填ゲートの 1 秒ぶん）を吐き切るまで映像が
    /// 止まるので、そこを誤って掴まないための余裕でもある。
    /// </para>
    /// <para>
    /// <b>これは既定値。</b> 実際に使う値は <see cref="_timings"/> が持つ
    /// （差し替えるのはテストだけ。<see cref="DefaultStallTimings"/>）。
    /// </para>
    /// </summary>
    private const int VideoStallNotifyThresholdMs = 3000;
    private readonly StallDetector _videoStallDetector;
    /// <summary>
    /// 消費側が最後にフレームを要求した時刻。<b>「出せたか」ではなく「聞かれたか」</b>を別に持つ。
    /// </summary>
    /// <remarks>
    /// <b>この値で観測を止めるのは CPU 経路だけ</b>（<see cref="CanObserveVideoStall"/> 参照）。
    /// CPU 経路の提示は UI の <c>CompositionTarget.Rendering</c> 駆動で、ウィンドウが最小化されると
    /// 発火が止まりうる。そのとき提示が無いのは異常ではなく、こちらが問われていないだけ。
    /// <para>
    /// GPU 経路の vout スレッドは自前の vsync ループなので、最小化しても回り続ける
    /// （<c>SwapChainVideoPresenter.TryPresent</c> は負の HRESULT だけを失敗扱いにし、
    /// 最小化中に返る <c>DXGI_STATUS_OCCLUDED</c> は成功コードなので抜けない）。
    /// <b>あちらでプルが途絶えるのは vout が死んだか無言でハングしたときだけで、それは
    /// まさに通知したい異常</b>。同じガードを当てると、その異常を「聞かれていない」と誤って
    /// 解釈して永久に黙ることになる。記録のためにこのフィールドは両経路で更新する。
    /// </para>
    /// </remarks>
    private long _lastVideoPullTicks;
    /// <summary>
    /// この時間プルが来ていなければ CPU 経路の消費側が問いかけていないと判断する。
    /// <c>CompositionTarget.Rendering</c> は約 16ms 周期（60Hz）なので 1 秒は十分に余裕がある。
    /// </summary>
    private const int VideoPullAliveWindowMs = 1000;
    /// <summary>
    /// シーク後の待ちを「正常」として扱う猶予。これを超えて解けない待ちは
    /// 待ち合わせの取りこぼし（<c>ensemble-review.md</c> §1）の疑いがあるため、観測を再開して
    /// 記録・通知の対象に戻す。
    /// <b>プリロール待ち（映像の滞留検出）とシーク着地待ち（クロックの滞留検出）が共用する</b>——
    /// 詳細は <see cref="IsWithinSeekGrace"/>。
    /// <para>
    /// 猶予を設けずに保留中を一律で除外すると、<b>このプロジェクトで最も再発実績のある障害
    /// （プリロールが永久に解けない）だけが記録に残らない</b>ことになる。しかもその状態では
    /// ミキサーの <c>Read</c> は続くため <see cref="IsAudioStalled"/> も鳴らず、
    /// 音も映像も出ないまま痕跡がゼロになる。
    /// </para>
    /// <para>
    /// <b>これは既定値。</b> 実際に使う値は <see cref="_timings"/> が持つ
    /// （差し替えるのはテストだけ。<see cref="DefaultStallTimings"/>）。
    /// </para>
    /// </summary>
    private const int PrerollGraceMs = 5000;
    private long _prerollGraceUntilTicks;
    // 映像側より緩めてある。理由は 2 つ:
    // ・こちらは記録が WriteFatal（既定運用でも残る）で、利用者への通知も伴うため誤検出の代償が大きい
    // ・Play() は SetState(Playing) の後、最後の _audioOutput.Play() まで到達するのに時間がかかる経路を
    //   持つ（停止中シークの着地フレーム待ちで最大 500ms）。その間 Read は来ない
    // WASAPI 共有モード・レイテンシ 100ms なので Read の周期は 50ms 前後。3 秒はその 60 回分で、
    // 正常運用では起こりえない（バッファは 100ms しか無いので、この時点で音は完全に途切れている）
    // これは既定値。実際に使う値は _timings が持つ（差し替えるのはテストだけ）
    private const int AudioStallThresholdMs = 3000;
    private readonly StallDetector _audioStallDetector;

    /// <summary>
    /// 再生位置（audio-master クロック）が進んでいないと判定する閾値。音声・映像と同じ 3 秒。
    /// <para>
    /// <b>これは既定値。</b> 実際に使う値は <see cref="_timings"/> が持つ
    /// （差し替えるのはテストだけ。<see cref="DefaultStallTimings"/>）。
    /// </para>
    /// </summary>
    private const int ClockStallThresholdMs = 3000;
    private readonly StallDetector _clockStallDetector;
    /// <summary>
    /// 前回の <c>StatusTick</c> で観測した位置（秒）。値が変われば「進んだ」と見なす。
    /// <c>NaN</c> は「まだ観測していない」。
    /// </summary>
    /// <remarks>
    /// 書くのは 3 スレッド。状態タイマーは <see cref="NoteClockProgress"/> から<b>直接</b>
    /// （観測した位置をそのまま入れる）、UI スレッド（<see cref="Play"/> / <see cref="Seek"/>）と
    /// 音声レンダースレッド（錨の確定）は <see cref="PrimeClockStallDetector"/> 経由で
    /// <c>NaN</c> へ戻す。<b><c>StallDetector</c> と違って <c>Volatile</c> は使っていない</b>——あちらは
    /// 判定そのものを担うフィールドなので明示的にバリアを置いているが、こちらは
    /// 「値が変わったか」を見るだけの補助で、古い値を読んだ代償は「進んだ記録が 1 度余分に出る／
    /// 1 度落ちる」にとどまる。閾値 3 秒に対して 100ms 周期の観測が続くため、判定は次の tick で
    /// 正される。保証のレベルを意図的に下げてある。
    /// </remarks>
    private double _lastObservedPositionSeconds = double.NaN;
    // TryGetFrame の pull 間隔計測用（ドロップ調査ログ専用）。TickCount64 は既定タイマー分解能が粗く
    // 1フレーム予算（60fps で約16.7ms）を見るには不十分なため Stopwatch を使う
    private long _lastPullTimestamp;

    /// <summary>状態タイマーの周期（ms）。</summary>
    private const int StatusTickIntervalMs = 100;

    /// <summary>
    /// 重複起動が何回<b>連続</b>したら既定運用の記録へ回すか。
    /// 10 回＝1 周が 1 秒以上終わっていないので、単発の GC 一時停止とは区別できる。
    /// </summary>
    private const int StatusTickSustainedSkipThreshold = 10;

    /// <summary>
    /// 重複起動が<b>累計</b>で何回に達したら既定運用の記録へ回すか。
    /// 50 回＝断続的に 5 秒ぶん本体が間引かれている。連続の閾値だけだと、
    /// 手前で回復し続けるパターン（連続 9 回 → 1 回成功 → …）が一切記録に現れない。
    /// </summary>
    private const int StatusTickIntermittentSkipThreshold = 50;

    /// <summary>
    /// 状態タイマーのコールバック。<b>重複起動を弾いてから本体を呼ぶ。</b>
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>System.Threading.Timer</c> は<b>コールバックの完了を待たずに次回発火を予約する</b>ので、
    /// 1 周が周期（100ms）を超えると別のスレッドプールスレッドで重複起動される。
    /// <see cref="StatusTickCore"/> は単一呼び出しを前提に書かれており、重複すると
    /// <see cref="CheckPlaybackEnded"/> の <c>_playbackEndedFired</c> の check-then-act が通り抜けて
    /// 終了処理（音声出力の停止・状態遷移・最終位置の通知）が二重に走る。滞留検出の
    /// <c>StallDetector.Poll</c> も「1 周に 1 度だけ呼ぶ」規約があり、破ると記録が重複する。
    /// </para>
    /// <para>
    /// <b>飛ばした周は取り戻さない。</b> 次の発火（100ms 後）で改めて観測されるので、
    /// 失うのは 1 周ぶんの位置通知だけ。取り戻す仕組みを入れると、遅れた周が
    /// 溜まった分だけ連続実行されて同じ重複を別の形で作る。
    /// </para>
    /// <para>
    /// <b><see cref="StopStatusTimer"/> とは干渉しない。</b> 飛ばした周も「コールバックとして
    /// 起動し即座に完了した」ことに変わりはないので、<c>Timer.Dispose(WaitHandle)</c> は
    /// 走行中の長い周が終わった時点で正常に解ける。
    /// </para>
    /// <para>
    /// <b>これが守るのは <see cref="StatusTickCore"/> 自身の直列性だけ。</b> 位置ソース
    /// （<c>WasapiPositionSource</c>）は vout スレッド・UI スレッドからも叩かれるため、
    /// あちらの検査状態はあちら自身のロックで守っている。
    /// </para>
    /// </remarks>
    private void StatusTick(TickGate gate)
    {
        if (!gate.TryEnter())
        {
            // **飛ばし続ける状態は既定運用にも残す。** 1 周が周期を超えているなら何かが本当に遅く、
            // しかもその間は位置表示も 3 つの滞留検出も再生終了の判定も止まっている。
            // 委譲するので周期タイマーの経路から呼んでも待たされない
            var report = gate.NoteSkip(out int consecutive, out int total);
            switch (report)
            {
                case TickSkipReport.Sustained:
                    DiagnosticLog.WriteFatalDeferred("engine",
                        $"状態タイマーの周回が {consecutive} 回連続で重複起動された"
                        + $"（1 周が {StatusTickIntervalMs}ms を超えたまま終わっていない）。"
                        + $"その間は再生位置の通知・滞留検出・再生終了の判定が止まる");
                    break;
                case TickSkipReport.Intermittent:
                    // **「連続では閾値に届いていない」と書かないこと。** 回復を挟んだ後なら、
                    // 過去の詰まりで届いていることがある。事実だけを述べる
                    DiagnosticLog.WriteFatalDeferred("engine",
                        $"状態タイマーの周回が繰り返し重複起動されている"
                        + $"（このタイマーで累計 {total} 回、直近は連続 {consecutive} 回目）。"
                        + $"1 周が {StatusTickIntervalMs}ms を超えることが頻発している。"
                        + $"その分だけ再生位置の通知・滞留検出・再生終了の判定が間引かれている");
                    break;
                default:
                    // こちらも委譲する。閾値未満のスキップは詰まっている間ずっと毎周回発生するので、
                    // デバッグモード有効時に同期で書くと**このガードが検出したい詰まりを自分で悪化させる**
                    DiagnosticLog.WriteDeferred("engine",
                        $"StatusTick の重複起動を飛ばした（連続 {consecutive} 回 / 累計 {total} 回）");
                    break;
            }
            return;
        }
        try
        {
            StatusTickCore();
        }
        finally
        {
            // **必ず解放する。** 立てたまま抜けると、以降のすべての周が黙って飛ばされ、
            // 位置通知も 3 つの滞留検出も止まる
            gate.Exit();
        }
    }

    private void StatusTickCore()
    {
        // GetPositionFrames() は呼ぶたびに内部の単調性チェック状態を更新するため、
        // 1tick につき1回だけ呼び、PositionChanged 通知とデバッグログの両方で使い回す
        //（この「1 回だけ」は StatusTick の重複起動ガードが保証している）
        long hwFrames = _positionSource?.GetPositionFrames() ?? 0;
        double posSeconds = _positionSource == null ? 0.0 : _clock.PositionAt(hwFrames);
        var pos = TimeSpan.FromSeconds(posSeconds);
        NoteClockProgress(posSeconds);

        if (_state == CorePlaybackState.Playing || _state == CorePlaybackState.Paused)
        {
            // 終端に達した後もハードウェア位置は進み続けることがある（無音の再生・
            // デバイス側のバッファ処理）ので尺で抑える。ただしコンテナ申告の尺は実際の
            // 最終フレームより短いことがあるため（VFR・録画ファイル）、真に終端と判定できた
            // 後だけ抑える。再生中に抑えると「尺で止まったのに音だけ鳴り続ける」ように見える
            var duration = _currentMedia?.Duration ?? TimeSpan.Zero;
            bool clampToEnd = _playbackEndedFired && duration > TimeSpan.Zero && pos > duration;
            PositionChanged?.Invoke(this, clampToEnd ? duration : pos);
        }

        StatisticsUpdated?.Invoke(this, new PlaybackStatistics(_droppedFrames, _displayedFrames, _lastVideoLagSec));

        // 下の pos trace の書き込みより前に置くのは、書き込みが詰まるとクロックの値だけが古くなり、
        // 偽のずれとして記録してしまうため
        RecordVideoLag(posSeconds);

        // 短時間の連続シーク直後にクロックが古いセグメントを指し続ける不具合の切り分け用
        if (DiagnosticLog.Enabled && _state == CorePlaybackState.Playing)
            DiagnosticLog.Write("pos", $"trace hwFrames={hwFrames} writeCursor={_clock.WriteCursor} pos={posSeconds:F3}");

        DetectVideoStall();
        DetectAudioStall();
        DetectClockStall();
        CheckPlaybackEnded();
    }

    /// <summary>
    /// クロック滞留の基準を置き直す。再生開始・シークのように「位置が進み始めるのを待つ」時点で呼ぶ。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 前回観測した位置も忘れる。忘れないと、シークで位置が飛んだ瞬間を「進んだ」と数えてしまい、
    /// <b>凍ったまま飛んだ場合</b>（シーク目標を返し続ける状態）に誤って正常と見なす。
    /// </para>
    /// <para>
    /// <paramref name="reason"/> は、報告済みの滞留を打ち切った場合に記録へ残す理由。
    /// <see cref="RecordStallAbandoned"/> の remarks を参照。
    /// </para>
    /// <para>
    /// 呼ぶのは 3 箇所——<c>Play</c>・<c>Seek</c>・<b>錨の確定時</b>。最後のものが要点で、
    /// シーク要求時の基準のままにすると着地に閾値以上かかった場合に
    /// 「正常に再開した瞬間」を誤報告する。錨の確定は音声レンダースレッドから呼ばれるため、
    /// <see cref="_lastObservedPositionSeconds"/> は 3 スレッドから書かれることになる
    /// （代償はあのフィールドの remarks のとおり）。
    /// </para>
    /// </remarks>
    private void PrimeClockStallDetector(long nowTicks, string reason)
    {
        if (_clockStallDetector.Prime(nowTicks) is long stalledMs)
            RecordStallAbandoned("clock", "再生位置の進行", reason, stalledMs);
        _lastObservedPositionSeconds = double.NaN;
    }

    /// <summary>
    /// 位置が前回の観測から変わっていれば、クロックが進んだものとして記録する。
    /// </summary>
    /// <remarks>
    /// 見るのは<b>位置そのもの</b>で、代理値を使わない。ハードウェア位置（<c>hwFrames</c>）や
    /// 書込カーソルは<b>クロックが凍っていても伸びる</b>ので、あれらでは代用できない
    /// （実際にそういう不具合を出した。<c>ensemble-review.md</c> §7）。
    /// <para>
    /// 変化の判定に許容幅を置かないのは、凍結時の値が<b>完全に一定</b>になるため。
    /// レート 0 の区間では <c>PositionAtFrameLocked</c> が <c>SrcPtsSeconds</c> をそのまま返す。
    /// 最低速（0.1 倍）でも 100ms 周期あたり 10ms は動くので、進んでいれば必ず値が変わる。
    /// </para>
    /// </remarks>
    private void NoteClockProgress(double posSeconds)
    {
        if (!double.IsNaN(_lastObservedPositionSeconds) && posSeconds != _lastObservedPositionSeconds)
            _clockStallDetector.NoteActivity(Environment.TickCount64);
        _lastObservedPositionSeconds = posSeconds;
    }

    /// <summary>
    /// 既定運用に残る記録をスレッドプールへ委譲する。滞留・回復・打ち切りの全経路で共用する。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>委譲する仕組みと、その理由・代償は
    /// <see cref="DiagnosticLog.WriteFatalDeferred"/> の doc が単一の情報源。</b>
    /// ここには<b>このエンジンに固有のことだけ</b>を書く（同じ論旨を 2 箇所に置くと、
    /// 片方だけ直したときに食い違う）。
    /// </para>
    /// <para>
    /// <b>このエンジンで直接呼んだ場合に何が起きるか</b>: 呼び出し元は状態タイマーの
    /// コールバック（滞留の開始・回復）・音声レンダースレッド（錨の確定に伴う打ち切り）・
    /// UI スレッド（<see cref="Play"/> / <see cref="Seek"/> に伴う打ち切り）。
    /// このうち状態タイマーは <c>TeardownPipeline</c> の <see cref="StopStatusTimer"/> が
    /// 完了を同期的に待つため、直接呼ぶと<b>滞留に気づいた利用者が停止やファイル切替を押した
    /// 瞬間に UI スレッドがその待ちへ巻き込まれる</b>（音が止まって最も操作したくなる場面で
    /// 数百ms 固まる）。UI スレッドから呼ぶ経路は、そのまま操作の反応が遅れる。
    /// </para>
    /// <para>
    /// <b>窓が開いたときに失うものは経路で違う。</b> 滞留の開始を伝える 3 経路
    /// （<see cref="DetectAudioStall"/> / <see cref="DetectVideoStall"/> /
    /// <see cref="DetectClockStall"/>）は<b>利用者への案内を呼び出し側が同期に出す</b>ので、
    /// 失うのは診断ログだけ。<see cref="RecordStallRecovery"/> と
    /// <see cref="RecordStallAbandoned"/> は<b>記録しかしない</b>ので、窓が開けばその行はそのまま
    /// 失われる。診断の補助なのでそこは最善努力にとどめる（対になる滞留の行は既に残っている）。
    /// </para>
    /// <para>
    /// <b><c>catch</c> がある理由</b>: スレッドプールのワーカーで未処理例外が出るとプロセスが落ちる。
    /// <c>WriteFatal</c> は現状すべての経路を自分で受け止めているが、
    /// <b>診断ログの失敗が再生エンジンを巻き添えにする</b>のは代償が釣り合わないので、
    /// 呼び出し側でも止めておく。<b>ここで握り潰しても失うものが無い</b>のは、
    /// この経路が「記録すること自体」を仕事にしているため——記録できないなら他に打つ手が無い。
    /// </para>
    /// </remarks>
    private static void QueueFatalRecord(string category, string record)
        => DiagnosticLog.WriteFatalDeferred(category, record);

    /// <summary>
    /// 報告済みの滞留を回収できないまま打ち切ったことを記録する。
    /// </summary>
    /// <remarks>
    /// <b>この行が無いと「滞留の開始だけがある」の意味が定まらない。</b> 原因が
    /// ①まだ止まったまま ②利用者操作で追跡を打ち切った、の 2 通りあり、記録の見た目が同じになる。
    /// しかも<b>固まったときに利用者が最も取る操作</b>（一時停止→再生、シークし直す）がそのまま
    /// ②を踏むため、この機能が一番要る場面で記録が読めなくなる。
    /// <para>
    /// 「回復した」とは書かないこと。<c>Prime</c> は基準を置き直すだけで、
    /// <b>活動が戻ったことを何も意味しない</b>（<c>ensemble-review.md</c> §7 の代理値）。
    /// </para>
    /// <para>
    /// <b>ただし「回復しなかった」とも読めてはいけない。</b> この行が言えるのは
    /// <b>事実の不在</b>——復帰を追跡できなくなった——であって、止まったままだという否定ではない。
    /// 実際には既に直っていることの方が多い（利用者が操作したのは、たいてい直したくて操作した
    /// のだから）。<b>その配慮は文面そのものに入れること</b>——doc に書いても
    /// <c>fatal.log</c> を読む人には届かない。「未解決という意味ではない」を行に含めているのがそれ。
    /// </para>
    /// <para>
    /// <paramref name="sinceStallBeganMs"/> を載せるのは、<b>この行が「いつの滞留の後始末か」を
    /// 自力で示せるようにする</b>ため。検出器はエンジンと同じ寿命なので、打ち切りは滞留の何時間も
    /// 後・別のファイルを開いた後に現れうる。値が無いと、読み手は直前の操作が原因だと誤認する。
    /// </para>
    /// </remarks>
    private static void RecordStallAbandoned(string category, string what, string reason, long sinceStallBeganMs)
        => QueueFatalRecord(category,
            $"{what}の滞留を追跡できなくなった（{reason}のため）。"
            + $"滞留の開始から {sinceStallBeganMs}ms 経過。"
            + $"復帰したかは記録できていない（未解決という意味ではない）");

    /// <summary>
    /// 滞留から回復したことを記録する。3 つの検出器で共用する。
    /// </summary>
    /// <remarks>
    /// <b>記録だけで、利用者へは通知しない。</b> 利用者は目の前で直ったのを見ているので OSD は
    /// ノイズになる。事後の切り分けと閾値の調整には記録があれば足りる。
    /// <para>
    /// <b>滞留の行が <c>WriteFatal</c> なので回復もそちらへ書く。</b> 片方だけ既定運用に残ると、
    /// 「3012ms 活動が無い（自動復旧する場合あり）」の 1 行を読んだ人が、
    /// <b>3 秒で戻ったのか永久に止まったのか判断できない</b>。
    /// </para>
    /// <para>
    /// <b>取りこぼす場合がある。</b> 観測のガードで <c>Poll</c> に到達しないまま <c>Prime</c> で
    /// 基準が置き直されると、回復の行は残らない。ただし<b>その場合は
    /// <see cref="RecordStallAbandoned"/> が打ち切りの行を残す</b>ので、記録が黙って欠けることはない。
    /// 打ち切りの行がその場で出ないのは、<c>Prime</c> を通らずガードが閉じたままになる経路が
    /// 2 つあるため。<b>この 2 つは非対称で、記録から辿れるのは片方だけ。</b>
    /// </para>
    /// <list type="bullet">
    /// <item><b>音声出力が異常停止した場合</b>（<c>_audioOutputFailed</c> が
    /// <c>DetectAudioStall</c> の入口で止め、開き直しまでそのまま）。こちらは
    /// <c>OnAudioOutputStopped</c> が <c>WriteFatal</c> を残すので、記録から辿れる</item>
    /// <item><b>停止・ファイル切替でパイプラインを畳んだ場合</b>。こちらは<b>正常終了だと
    /// 既定運用の記録に何も残らない</b>——<c>Stop</c> が <c>WriteFatal</c> を呼ぶのは音声出力の
    /// 停止が失敗したときだけで、状態遷移の行は <c>Write</c> 側（デバッグモード限定）。
    /// 遡る手掛かりは、遅れて出る打ち切りの行に載る経過 ms しかない。
    /// <b>そのまま終了すればその行も出ない</b>（<c>Play</c> を通らないと打ち切りは申告されない）</item>
    /// </list>
    /// <para>
    /// <b>ただし「二度と出ない」ではない。</b> 検出器はエンジンと同じ寿命を持つので、報告済みの
    /// 滞留を抱えたまま上の経路へ入った場合、<b>次に <c>Play</c> が押された時点で遅れて
    /// 打ち切りの行が出る</b>——しかも理由は「再生の再開」になる。別のファイルを開いた後でも
    /// 同じ。前触れなく現れたように見えたら、対になる滞留の行を<b>時刻で遡って</b>探すこと。
    /// </para>
    /// <para>
    /// <b>滞留の行との前後関係はファイル上で保証されない。</b> どちらもスレッドプールへ委譲され、
    /// <c>WriteFatal</c> はプロセス間ミューテックスを待つため、閾値をわずかに超えて即座に回復した
    /// 場合は回復の行が先に並びうる。突き合わせは各行のタイムスタンプで行うこと
    /// （直列化はしない。既定運用の記録経路すべてが同じ性質で、ここだけ揃えても意味がない）。
    /// </para>
    /// </remarks>
    private static void RecordStallRecovery(string category, string what, long stalledForMs)
    {
        QueueFatalRecord(category, $"{what}が回復した（{stalledForMs}ms 途切れていた）");
    }

    /// <summary>
    /// 再生中なのに再生位置が進まなくなった状態を検知して記録する
    /// （<see cref="DetectAudioStall"/> / <see cref="DetectVideoStall"/> の 3 つ目）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>なぜ要るか。</b> 音声・映像の検出器はどちらもクロックを見ていない。あちらは
    /// 「ミキサーの <c>Read</c> が呼ばれているか」「フレームが提示されているか」で、
    /// <b>どちらも動き続けたままクロックだけが凍る</b>ことがある（v1.7.9 で直した 2 件がそれ。
    /// 無音区間からレートが戻らない／無音動画のシークで錨が要求されない）。
    /// しかも映像側は、クロックが凍ると Ready フレームが due にならないため
    /// <c>SlotSequencer.IsWaitingForFrameTime</c> が「時刻待ち＝健全」と答えて自ら抑制する。
    /// つまりこの検出器が無いと、この種の凍結は<b>診断ログを有効にしていない限り痕跡が残らない</b>。
    /// </para>
    /// <para>
    /// <b>通知は選別する（2 段）。</b> ひとつは他の検出器との重複——音声出力の死亡のように、
    /// 3 つの検出器が同時に鳴る事故がある
    /// （<c>Read</c> が止まる → フレームが出ない → 位置が進まない）。OSD は上書きなので、
    /// 1 つの事故に説明が 3 通出ると利用者を混乱させるだけ。<b>記録は常に残し、通知は
    /// 「音声も映像も正常に見えるのにクロックだけ凍っている」ときに限る</b>——それがこの検出器に
    /// しか見えない形であり、v1.7.9 で直した 2 件のうち 1 件目（アンダーラン後の凍結）の形でもある。
    /// もうひとつは<b>着地待ちのまま猶予を過ぎた場合</b>——遅い媒体と錨の要求漏れを区別できないので
    /// 記録だけにする。映像ありなら上の重複判定で吸収されるが、音声のみのファイルは何も
    /// マスクしないためこちらが要る。
    /// </para>
    /// <para>
    /// <b>除外している 4 つ</b>は、いずれも位置が進まないのが正常な状態。混ぜると健全な再生を
    /// 「壊れている」と呼ぶことになる（v1.7.8 の映像側で 3 つの誤検知を潰した経緯と同じ話）。
    /// </para>
    /// <list type="number">
    /// <item>再生中でない（一時停止・停止）。<c>Read</c> が止まるのが正常</item>
    /// <item>シークの着地待ち（<c>PlaybackClock.IsSeekPending</c>）。あの間 <c>PositionAt</c> は
    /// <b>意図的に</b>目標値を返し続ける。判定はクロック自身に持たせてある。<b>ただし猶予付き</b>
    /// （<see cref="IsWithinSeekGrace"/>）——理由は下の段落</item>
    /// <item>再生完了後（<c>_playbackEndedFired</c>）。終端で止まるのが正常</item>
    /// <item><c>PausedOverride</c> 設定中。固定値を返す仕様（現状どこからも設定していないが、
    /// 将来配線したときに漏れないよう先に置いてある。<b>配線するときは、解除時に
    /// <see cref="PrimeClockStallDetector"/> を呼ぶ必要があるかを判断すること</b>——
    /// 一時停止と同じく「止まっていて当然の期間」を挟むため、置き直さないと復帰直後に
    /// 誤検出する。置き直すなら打ち切りの記録も付いて回る）</item>
    /// </list>
    /// <para>
    /// <b>シーク着地待ちを無条件に除外してはいけない。</b> <c>_seekPending</c> を解除できるのは
    /// 錨（<c>AnchorAt</c>）だけで、その要求経路は v1.7.9 で<b>実際に 2 回壊れた</b>場所。
    /// 壊れると <c>_seekPending</c> が立ったまま戻らないが、そのとき
    /// <c>IsAudioStalled</c> は <c>Read</c> が続くので false、<c>IsVideoStalled</c> は
    /// クロックが凍って Ready フレームが due にならないため「時刻待ち＝健全」と判定されて false。
    /// <b>ここも無条件に除外すると 3 つの検出器が揃って沈黙し、この検出器を足した意味が無くなる。</b>
    /// 猶予（映像側と同じ締切を共有）を過ぎた着地待ちは、正常な待ちとは見なさない。
    /// </para>
    /// <para>
    /// <b>アンダーラン（無音）は除外しない。</b> 3 秒進まないなら、利用者から見れば
    /// 「音が途切れて何も動かない」実害。原因が正常な範囲かどうかは利用者には関係ない。
    /// </para>
    /// </remarks>
    private void DetectClockStall()
    {
        if (_state != CorePlaybackState.Playing) return;
        if (_playbackEndedFired) return;

        long now = Environment.TickCount64;
        if (_clock.IsSeekPending && IsWithinSeekGrace(now)) return;
        if (_clock.PausedOverride is not null) return;

        var poll = _clockStallDetector.Poll(now);
        if (poll.Phase == StallPhase.Recovered)
        {
            RecordStallRecovery("clock", "再生位置の進行", poll.StalledForMs);
            return;
        }
        if (poll.Phase != StallPhase.Started) return;

        // 文面はこのスレッドで組み立てる（DetectAudioStall と同じ理由。実行時点では
        // パイプラインが畳まれている可能性がある）
        string record = $"再生位置が {poll.StalledForMs}ms 進んでいない"
            + $"（閾値 {_timings.ClockThresholdMs}ms。位置={_lastObservedPositionSeconds:F3} "
            + $"writeCursor={_clock.WriteCursor}。音声・映像の出力は続いていることがある。"
            + $"自動復旧する場合あり）"
            // 着地待ちのまま猶予を過ぎた場合は原因の当たりが全く違う（錨の要求漏れの疑い）。
            // 切り分けに要るので状態を添える
            + $" seek着地待ち={_clock.IsSeekPending}";
        QueueFatalRecord("clock", record);

        // 音声・映像のどちらかが既に異常なら、そちらの検出器が原因に近い文面で通知している。
        // ここで重ねると 1 つの事故に説明が 3 通出るだけなので、記録だけにとどめる
        if (_audioOutputFailed || IsAudioStalled || IsVideoStalled) return;
        // 着地待ちのまま猶予を過ぎた場合も通知しない。ここまで来た時点では
        // 「遅い媒体で着地に時間がかかっているだけ」と「錨の要求が漏れている」を区別できず、
        // **正常な再生を壊れていると告げるのが最悪の失敗**だから記録側に任せる。
        // 映像ありのファイルでは IsVideoStalled が真になって上の行で吸収されるが、
        // 音声のみのファイルは何もマスクしないためここが要る（実際に踏んだ Ring05.wav が音声のみ）。
        // 記録には seek着地待ち= が入るので、事後の切り分けは落ちない
        if (_clock.IsSeekPending) return;
        PlaybackFailed?.Invoke(this, "再生位置が進んでいません");
    }

    /// <summary>
    /// 再生中なのに映像フレームが提示されなくなった状態を検知して記録・通知する
    /// （<see cref="DetectAudioStall"/> の映像版）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 原因を問わず<b>「フレームが出ていない」という事実だけ</b>を見る。デコードスレッドの異常終了・
    /// デコーダが前進しなくなる・GPU デバイスの喪失・リングの枯渇はどれも別の機構だが、
    /// 利用者から見た症状は同じ（映像が固まる）で、いずれもここ 1 箇所で拾える。
    /// そのため <c>VideoDecodeThread</c> 側に通知のコールバックは足していない。
    /// </para>
    /// <para>
    /// <b>リングが EOF でも抑制しない。</b> 抑制すると <c>AbandonVideoPipeline</c>
    /// （デコードスレッドの異常終了。あそこは <c>MarkEof</c> を呼ぶ）が黙ってしまう。
    /// ファイル終端の側は、音声のバッファを吐き切って再生完了に落ちるまでが閾値より短いので
    /// ここへは来ない。<b>ただし映像ストリームだけが音声より閾値以上早く終わるファイルでは
    /// 誤検知する</b>（実在は稀。尺の比較で判定しようとすると VFR・録画ファイルで外す）。
    /// この経路は <c>StallDetectionTests</c> が意図的に踏んで固定している
    /// ——抑制を入れる変更をするとあのテストが落ちるので、そのとき見直すのはテストではなく
    /// 上段に挙げた代償（<c>AbandonVideoPipeline</c> が黙ること）の方。
    /// </para>
    /// <para>
    /// <b><c>IsAudioOutputFailed</c> のような固定フラグは立てない。</b> 映像は復帰しうるので、
    /// 出るようになれば自動で解ける <see cref="IsVideoStalled"/> として公開する。
    /// </para>
    /// </remarks>
    private void DetectVideoStall()
    {
        // TryHoldNextFrame と同じくローカルへ捕捉してから使う。このメソッドは状態タイマー
        //（ThreadPool）から呼ばれる一方 _videoRing を null にするのは UI スレッドなので、
        // null チェックと実際の参照でフィールドを 2 度読むと、その間に null 化されうる
        //（通常は StopStatusTimer が実行中のコールバックの完了を待つが、その待ちが
        // タイムアウトした縮退経路では待たずに破棄が進む）
        var ring = _videoRing;
        long now = Environment.TickCount64;
        if (!CanObserveVideoStall(ring, now)) return;
        // 「時刻待ち（低フレームレート・VFR）で抑制中」は滞留でも回復でもないので Poll に触らせない。
        // 述語は IsVideoStalledNow に集約したまま使う（プロパティと同じ定義を保つ）ため、
        // 「閾値は超えているのに滞留ではない」という差から時刻待ちを導いている。
        // **意図は名前に持たせること。** 条件だけ見て「滞留していなければ抑制」と読み替えると、
        // 正常時（閾値未満）にも早期 return を足して回復の記録を殺す
        bool stalledNow = IsVideoStalledNow(ring, now);
        bool suppressedByFrameTimeWait = !stalledNow && _videoStallDetector.IsStalled(now);
        if (suppressedByFrameTimeWait) return;

        // 診断ログは滞留が続く間 2 秒おきに繰り返す（リングの状態を時系列で追うため）。
        // 周期の管理を専用フィールドで持つのが要点で、以前は判定に使う「最後にフレームを出した時刻」
        // 自体を書き換えて周期を作っていた。事実とログの都合を 1 つのフィールドで兼ねていたため、
        // ここに「一度だけ通知」を足すと経過時間が記録のたびに 0 へ戻り、状態が点滅する
        // Enabled を明示的に見るのは、文字列補間が Write の中の判定より先に評価されるため。
        // DescribeSlots() はリングのロックを取るので、診断ログ無効時に走らせる意味がない
        if (stalledNow && DiagnosticLog.Enabled && now - _lastVideoStallLogTicks >= VideoStallLogIntervalMs)
        {
            _lastVideoStallLogTicks = now;
            DiagnosticLog.Write("stall",
                $"映像 {_videoStallDetector.ElapsedSinceLastActivity(now)}ms 停止 "
                + $"clock={GetMasterClockSeconds():F3} ring={ring!.DescribeSlots()}");
        }

        var poll = _videoStallDetector.Poll(now);
        if (poll.Phase == StallPhase.Recovered)
        {
            RecordStallRecovery("video", "映像フレームの提示", poll.StalledForMs);
            return;
        }
        if (poll.Phase != StallPhase.Started) return;

        // 文面はこのスレッドで組み立てる。エンジンの状態を読む処理を後段へ持ち込むと、
        // 実行される時点でパイプラインが畳まれている可能性がある
        string record = $"映像フレームが {poll.StalledForMs}ms 提示されていない"
            + $"（閾値 {_timings.VideoThresholdMs}ms。音声と再生位置は進んでいることがある。"
            + $"自動復旧する場合あり） clock={GetMasterClockSeconds():F3}"
            // プリロール待ちのまま猶予を過ぎた場合は、原因の当たりが全く違う（待ち合わせの
            // 取りこぼしの疑い）。切り分けに要るので状態を添える
            + $" preroll待ち={_prerollGate.IsWaitingForPreroll} ring={ring!.DescribeSlots()}";
        QueueFatalRecord("video", record);
        // 通知の直前にもう一度確かめる。ここまでの間に音声側の恒久障害（開き直しが必要）が
        // 通知されていることがあり、そこへ映像の弱い文面を重ねると警報を格下げしてしまう
        //（OSD は上書きで順序の保証もない）。記録の方は止めない
        if (_audioOutputFailed || _threadsAbandoned) return;
        // vout の異常終了を案内した直後は、同じ事故の二重説明になるので通知しない（記録は済んでいる）
        if (now - Volatile.Read(ref _lastVoutFailureTicks) < VoutFailureQuietMs) return;
        PlaybackFailed?.Invoke(this, "映像が更新されていません");
    }

    /// <summary>
    /// 映像の滞留を観測してよい状態か。<see cref="IsVideoStalled"/> と <see cref="DetectVideoStall"/> が
    /// 同じ述語を使うよう、定義はここ 1 箇所に置く（言い換えた瞬間に両者の範囲がずれる）。
    /// </summary>
    /// <remarks>
    /// 再生中でない場合・リングが未構築の場合も対象外（そもそも提示が起きない）。そのうえで、
    /// <b>提示が止まっていても異常ではない</b>状態を 3 つ除外している。これを混ぜると健全な再生を
    /// 「壊れている」と呼ぶことになる。
    /// <list type="number">
    /// <item>映像を持たないファイル（<c>_videoDecoder</c> が null）。フレームは永遠に来ない</item>
    /// <item><b>CPU 経路で</b>消費側が問いかけていない（プルが途絶えた）。ウィンドウの最小化で
    /// <c>CompositionTarget.Rendering</c> が止まりうる。答えられなかったのではなく聞かれていない。
    /// GPU 経路に同じ判定を当てないのは <see cref="_lastVideoPullTicks"/> の remarks を参照
    /// （あちらでプルが途絶えるのは vout の死亡・ハングだけで、それは通知したい異常）</item>
    /// <item>シーク後のプリロール待ち。着地フレームが出るまで提示は止まるが、それは正常な待ち。
    /// ネットワーク越し・大容量・ロング GOP では閾値を超えることがある。<b>ただし猶予付き</b>
    /// （<see cref="PrerollGraceMs"/>）。永久に解けない保留を無条件に除外すると、
    /// 最も再発実績のある障害だけが記録に残らない</item>
    /// </list>
    /// </remarks>
    private bool CanObserveVideoStall(IVideoFrameRing? ring, long nowTicks)
    {
        if (_state != CorePlaybackState.Playing || _videoDecoder == null || ring == null) return false;
        if (IsCpuPresentationIdle(nowTicks)) return false;
        return !IsWithinPrerollGrace(nowTicks);
    }

    /// <summary>
    /// CPU 経路で、消費側（UI の <c>CompositionTarget.Rendering</c>）が問いかけてこなくなっているか。
    /// 映像の滞留検出（<see cref="CanObserveVideoStall"/>）と映像のずれの計測（<see cref="EvaluateVideoLag"/>）が
    /// 同じ定義を使う。GPU 経路は vout が回り続けるのが正常なので、常に false。
    /// </summary>
    private bool IsCpuPresentationIdle(long nowTicks) =>
        !IsVideoOutputActive
        && nowTicks - Volatile.Read(ref _lastVideoPullTicks) >= VideoPullAliveWindowMs;

    /// <summary>
    /// 映像のずれを評価して診断ログへ残す。<see cref="StatusTickCore"/> から 1 周に 1 回呼ぶ。
    /// </summary>
    /// <remarks>
    /// <b>診断ログが無効の間はリングにも他のロックにも触れない。</b> 既定の運用で状態通知の周回を重くしないため、
    /// 状態を捨てさせる軽い呼び出しだけを行う（有効にした直後の行が、無効だった期間を含まないように）。
    /// <b>評価の失敗は記録して握る。</b> この後ろに滞留検出と再生終了の判定が並んでおり、診断の失敗でそれらを
    /// 飛ばさない（タイマーのコールバックから例外が抜けるとプロセスも落ちる）。
    /// </remarks>
    private void RecordVideoLag(double clockSeconds)
    {
        if (!DiagnosticLog.Enabled)
        {
            _videoLagMonitor.Evaluate(Environment.TickCount64, clockSeconds, _videoFrameDuration,
                LagObservation.NotMeasurable, "診断ログ無効");
            return;
        }
        try
        {
            string? line = EvaluateVideoLag(clockSeconds);
            if (_videoLagEvalFailures > 0)
            {
                DiagnosticLog.Write("videoLag", $"映像のずれの評価が回復した（失敗 {_videoLagEvalFailures} 回）");
                _videoLagEvalFailures = 0;
            }
            if (line != null) DiagnosticLog.Write("videoLag", line);
        }
        catch (Exception ex)
        {
            // 初回だけスタックごと残し、続く間は数えるだけにする（状態通知は 100ms 周期で、毎回書くとログが埋まる）
            if (_videoLagEvalFailures++ == 0)
                DiagnosticLog.Write("videoLag", $"映像のずれの評価に失敗（回復するまで記録を止める）: {ex}");
            // 評価できなかった間を「ずれが続いていた」と数えないよう、ずれ中なら打ち切りにする。
            // 回復後は開始からやり直す（この呼び出しはリングに触れない）
            if (_videoLagMonitor.Evaluate(Environment.TickCount64, clockSeconds, _videoFrameDuration,
                    LagObservation.NotMeasurable, "評価に失敗") is { } abandoned)
                DiagnosticLog.Write("videoLag", abandoned);
        }
    }

    // 映像のずれの評価が続けて失敗している回数。状態通知のタイマー（重複起動しない）だけが触る
    private int _videoLagEvalFailures;

    /// <summary>
    /// 映像のずれを評価し、記録すべき行があれば返す。
    /// </summary>
    /// <remarks>
    /// 測らない状態は、映像の滞留検出が「提示が止まっていても異常ではない」とする状態に揃えてある
    /// （<see cref="CanObserveVideoStall"/> と <see cref="IsVideoStalledNow"/> の時刻待ち）。言い換えると範囲がずれる
    /// （<c>ensemble-review.md</c> §7）。ただしシーク後の待ちは猶予なしで除外する。待ちの間はクロックが
    /// 着地点で止まっていて、ずれとして測る値が無いため。待ちが解けない障害は滞留検出が猶予後に拾う。
    /// </remarks>
    private string? EvaluateVideoLag(double clockSeconds)
    {
        long now = Environment.TickCount64;
        var ring = _videoRing;
        string? reason =
            _state != CorePlaybackState.Playing ? "再生中でない"
            : ring == null || _videoDecoder == null ? "映像なし"
            : ring.IsEofDrained ? "映像の終端"
            : IsCpuPresentationIdle(now) ? "描画の問いかけが止まっている（映像出力が動いていない。最小化など）"
            : _prerollGate.IsWaitingForPreroll || _clock.IsSeekPending ? "シーク後の待ち"
            : null;
        LagObservation observation =
            reason != null ? LagObservation.NotMeasurable
            : ring!.IsWaitingForFrameTime(clockSeconds, _videoFrameDuration) ? LagObservation.NextFrameNotYetDue
            : LagObservation.Measurable;
        return _videoLagMonitor.Evaluate(now, clockSeconds, _videoFrameDuration, observation, reason);
    }

    /// <summary>
    /// シーク直後の「待っていて当然」の猶予の内側か。<see cref="PrerollGraceMs"/> の説明を参照。
    /// </summary>
    /// <remarks>
    /// 締切は 1 つだけ持ち、プリロール待ち（映像の滞留検出）とシーク着地待ち
    /// （クロックの滞留検出）の両方がこれを見る。**同じ「シーク後の猶予」を 2 つの値で持つと、
    /// 片方だけを直したときに範囲がずれる**（<c>ensemble-review.md</c> §7）。
    /// <para>
    /// <b>共有するなら、締切を置き直す条件も両方の待ちを見なければならない。</b>
    /// 片方だけで判断すると、もう片方が待っている隙間で置き直されて猶予が延び続ける
    /// （<c>Play</c> の該当箇所のコメント参照）。消費者を増やすときはそこも直すこと。
    /// </para>
    /// </remarks>
    private bool IsWithinSeekGrace(long nowTicks) =>
        nowTicks - Volatile.Read(ref _prerollGraceUntilTicks) < 0;

    /// <summary>
    /// シーク後のプリロールを待っている、かつその待ちが猶予の内側か。
    /// 猶予を過ぎた保留は正常な待ちとは見なさない（<see cref="PrerollGraceMs"/> の説明を参照）。
    /// </summary>
    private bool IsWithinPrerollGrace(long nowTicks) =>
        _prerollGate.IsWaitingForPreroll && IsWithinSeekGrace(nowTicks);

    /// <summary>
    /// いま映像が滞留しているか。<see cref="IsVideoStalled"/> と <see cref="DetectVideoStall"/> の
    /// 共通の判定。<paramref name="ring"/> は呼び出し側がローカルへ捕捉した参照を渡すこと。
    /// </summary>
    /// <remarks>
    /// 最後の条件が要点。<b>Ready なフレームがあって、どれもまだ due でないなら健全</b>——次のフレームの
    /// 時刻を待っているだけ。低フレームレート・VFR の動画ではフレーム間隔が数秒に達することがあり、
    /// これを見ないと健全な再生を滞留と呼ぶ（<c>ensemble-review.md</c> §7 の代理値）。
    /// </remarks>
    private bool IsVideoStalledNow(IVideoFrameRing? ring, long nowTicks) =>
        CanObserveVideoStall(ring, nowTicks)
        && _videoStallDetector.IsStalled(nowTicks)
        && !ring!.IsWaitingForFrameTime(GetMasterClockSeconds(), _videoFrameDuration);

    /// <summary>
    /// 再生中なのにミキサーの <c>Read</c> が呼ばれなくなった状態を検知して記録・通知する。
    /// 例外を伴う異常停止は <see cref="OnAudioOutputStopped"/> が拾うが、例外を出さずに
    /// <c>Read</c> が止まる経路（デバイスが応答しなくなる等）はここでしか気づけない。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>Read</c> が止まると音が消えるだけでなく audio-master クロックが進まないため、
    /// 位置表示と映像まで止まる。音声トラックを持たない動画も同じ（ミキサーは常に作られ、
    /// 無音を <c>OnAudioWritten</c> に計上してクロックを進めている）ので、トラック数で条件を絞らない。
    /// </para>
    /// <para>
    /// シーク中も <c>Read</c> は呼ばれ続ける（<c>HoldOutput</c> は出力と読み進めを止めるが、
    /// <c>Read</c> 自体は WASAPI が呼ぶ）ため、
    /// シークで基準を置き直す必要はない。置き直すのは一時停止から再生へ戻す経路だけ（<see cref="Play"/>）。
    /// </para>
    /// <para>
    /// <b><c>_audioOutputFailed</c> は立てない。</b> あのフィールドは「WASAPI が例外で失敗を申告した」
    /// という事実を指しており、立てるとファイルを開き直すまで再生・シーク・チャプター移動が UI 側の
    /// 案内で塞がれる。経過時間による判定はそれより弱い観測なので、同じフラグへ載せると誤検出
    /// （スリープ復帰・長時間の GC）で正常な再生の操作まで塞ぐことになる
    /// （<c>ensemble-review.md</c> §7「事実を代理値で置き換えるな」）。
    /// 代わりに <see cref="IsAudioStalled"/> を公開してある。あちらは出力が戻れば自動で解除されるため、
    /// 誤検出しても開き直しを強いない。この 1 度きりの通知を見逃した利用者へ、操作のたびに
    /// 案内を出すのは表示側の役目（<c>MainViewModel.CurrentDegradation</c>）。
    /// </para>
    /// </remarks>
    private void DetectAudioStall()
    {
        if (_state != CorePlaybackState.Playing) return;
        // 例外つきの異常停止は OnAudioOutputStopped が既に記録・通知している。重ねて出さない
        if (_audioOutputFailed) return;

        long now = Environment.TickCount64;

        var poll = _audioStallDetector.Poll(now);
        if (poll.Phase == StallPhase.Recovered)
        {
            RecordStallRecovery("audio", "音声出力の Read", poll.StalledForMs);
            return;
        }
        if (poll.Phase != StallPhase.Started) return;

        // 文面はこのスレッドで組み立てる。エンジンの状態を読む処理を後段へ持ち込むと、
        // 実行される時点でパイプラインが畳まれている可能性がある。
        // 「以降ずっと止まる」と書かないこと。この滞留は自然に復旧しうる。
        // 復旧した場合は RecordStallRecovery が対になる行を残すので、事後にどちらだったか判る
        string record = $"音声出力の Read が {poll.StalledForMs}ms 呼ばれていない"
            + $"（閾値 {_timings.AudioThresholdMs}ms。この時点で音声・再生位置・映像はいずれも進んでいない。"
            + $"自動復旧する場合あり）"
            + $" clock={GetMasterClockSeconds():F3}";
        // 記録をスレッドプールへ逃がす理由と代償は QueueFatalRecord の doc が単一の情報源
        //（二重に書くと、片方だけ直したときに食い違う）。
        // **この経路が「窓が開いても失われるのは診断ログだけ」と言える根拠がここ**——
        // 利用者への案内はこの下で同期に出す。滞留 1 回につき 1 度だけなので、
        // 繰り返し投げてスレッドプールを埋めることもない
        QueueFatalRecord("audio", record);
        // 記録を残した後、通知を出す直前にもう一度確かめる。冒頭の判定からここまでの間に
        // OnAudioOutputStopped が「開き直してください」を出していることがあり、そこへ
        // こちらの弱い文面を重ねると警報を格下げしてしまう（OSD は上書きで、順序の保証もない）。
        // **記録の方は止めない。** 例外が届く 3 秒前から Read が死んでいたという事実は、
        // 事後調査でこそ効く。
        // これは窓を狭めるだけで閉じてはいない（この判定の直後に発火されれば同じことが起きる）。
        // 完全に潰すには OSD へ優先度を持たせる必要があり、そこまではしない。上書きされた場合も
        // 次の操作で表示側が正しい文面（音声出力が停止しています…）を出すため、状態は自己修復する
        if (_audioOutputFailed) return;
        // 文面は OnAudioOutputStopped と別にする。あちらは WASAPI が失敗を申告した恒久障害なので
        // 「開き直してください」と言い切れるが、こちらは自然に回復しうる観測で、開き直しを促すと
        // 不要な操作をさせる（回復しても訂正の通知は出ない）。
        // ここでは復旧手段を書かず事実だけ伝える。手段の案内は、利用者が実際に操作して無反応だった
        // ときに表示側が出す（MainViewModel の DegradationCause.AudioStalled の文面）。
        // 「気づかせる」と「どうすればよいか伝える」を場面で分ける形にしてある
        PlaybackFailed?.Invoke(this, "音声出力が応答していません");
    }

    /// <summary>
    /// 直近のシークが demux・映像・音声のすべてへ浸透し終えたか。
    /// 再生終了の判定は「demux が終端に達した」「映像リングがドレインし切った」「各音声トラックが EOF」という、
    /// 別スレッドが独立に更新するフラグの組み合わせで決まる。世代が揃っていない途中の状態で判定すると、
    /// シーク直後に前の終端の残骸を見て誤って「再生終了」と判断してしまう
    /// （EOF から再生を押した直後に、始まった再生がすぐ止まる）。
    /// フラグを個別に突き合わせるのではなく、必ずこのメソッドを通して判断すること。
    /// </summary>
    private bool IsSettledAfterSeek()
    {
        // demux がシーク要求を抱えている／処理中
        if (_demuxThread?.HasPendingSeek == true) return false;
        // Flush 番兵は積まれたが、映像デコードスレッドがまだ消費していない
        if (_videoQueue != null && _videoDecodeThread != null
            && _videoQueue.Epoch != _videoDecodeThread.HandledEpoch) return false;
        // 同じく音声側が追いついていない
        if (_audioQueue != null && _audioDecodeThread != null
            && _audioQueue.Epoch != _audioDecodeThread.HandledEpoch) return false;
        return true;
    }

    private void CheckPlaybackEnded()
    {
        if (_playbackEndedFired) return;
        if (_state != CorePlaybackState.Playing && _state != CorePlaybackState.Paused) return;
        if (_demuxThread == null || !_demuxThread.EofReached) return;
        if (!IsSettledAfterSeek()) return;
        if (_videoDecoder != null && (_videoRing == null || !_videoRing.IsEofDrained)) return;
        foreach (var s in _audioStates)
            if (!s.IsEof || s.Buffer.BufferedBytes > 0) return;

        _playbackEndedFired = true;
        DiagnosticLog.Write("engine", "再生終了を検出");
        // 音声出力を止めないと WASAPI が無音を出し続け、クロックも位置表示も終端を越えて
        // 進み続ける（デコードは終わっているのに再生時間だけ伸びていく）。
        // パイプライン自体はここでは畳まない（状態タイマーのコールバックから Join するのは危険なため）
        try { _audioOutput?.Pause(); }
        catch (Exception ex) { DiagnosticLog.WriteFatal("engine", $"再生終了時の音声出力停止に失敗: {ex}"); }
        // 状態を進めないと、次に Play() を呼んでも冒頭の「既に Playing」ガードで弾かれ、
        // UI だけ「再生中」を表示したまま何も起きなくなる
        SetState(CorePlaybackState.Stopped);
        // 状態が Stopped になると StatusTick は位置を通知しなくなるため、ここで最終位置を 1 度だけ送る。
        // 送らないと、尺を超えた値のまま表示が固まる（1:05 / 1:00 のような表示になる）
        var endPosition = _currentMedia?.Duration ?? TimeSpan.Zero;
        if (endPosition > TimeSpan.Zero) PositionChanged?.Invoke(this, endPosition);
        PlaybackEnded?.Invoke(this, EventArgs.Empty);
    }

    private void DisposeDecoders()
    {
        // 検疫経路では音声出力を解放せず参照だけ手放すため、解除しないと検疫済みの出力が
        // 停止イベントを発火し、新しいファイルの再生中に誤った失敗通知が出る
        if (_audioOutput != null && _audioOutputStoppedHandler != null)
            _audioOutput.PlaybackStopped -= _audioOutputStoppedHandler;
        _audioOutputStoppedHandler = null;
        if (_threadsAbandoned)
        {
            // 止まりきらなかったスレッド（デコード系・vout・状態タイマーのコールバック）が、この
            // デコーダ・音声出力・AVFormatContext をまだ触っている可能性がある。解放すると解放済み領域や
            // 破棄済み COM を触らせることになるため、参照だけ手放して検疫する（意図的なリーク。
            // 次のファイルは新しい一式で動く）。特に _positionSource は _audioOutput 自身を包んでおり、
            // StatusTick が GetPosition() を呼び続けている可能性がある
            //（StopStatusTimer がタイムアウトした状況とはまさにそれ）
            Quarantine(_videoDecoder, _audioOutput, _mixer, _positionSource, _ioGate);
            foreach (var d in _audioDecoders) Quarantine(d);
            // これらのコレクションは、取り残されたデコード／demux スレッドがコンストラクタで受け取った
            // 同一インスタンスを保持している。Clear するとそのスレッドのインデックスアクセスと競合するため、
            // 空インスタンスへ差し替えて旧実体はそのまま残す
            _audioDecoders = new List<AudioDecoder>();
            _audioStates = new List<AudioTrackState>();
            _audioStreamToTrack = new Dictionary<int, int>();
            DiagnosticLog.WriteFatal("engine",
                "スレッドが停止しなかったため、デコーダ・音声出力・フォーマットコンテキストを解放せず検疫した" +
                $"（検疫済みオブジェクト数={_quarantined.Count}）");
        }
        else
        {
            _videoDecoder?.Dispose();
            foreach (var d in _audioDecoders) d.Dispose();
            _audioDecoders.Clear();
            _audioStates.Clear();
            _audioStreamToTrack.Clear();
            DisposeAudioOutputSafely("パイプラインの破棄");
            if (_fmtCtx != null) { fixed (AVFormatContext** p = &_fmtCtx) avformat_close_input(p); }
        }
        _videoDecoder = null;
        _audioOutput = null;
        _mixer = null;
        _positionSource = null;
        _fmtCtx = null;
        _ioGate = null;
        // 破棄後に CurrentMedia が残っていると、閉じたはずのメディアのパスを使う処理
        // （既定ミュートの保存など）が成立してしまう
        _currentMedia = null;
        // 「読み取り位置が不明」は今開いているファイルに閉じた話。次のファイルへ持ち越さない
        _rewindSkipped = false;
    }

    public void Dispose()
    {
        Close();
        if (_threadsAbandoned)
        {
            // 取り残したスレッドが検疫済みのリング・変換器・デコーダ経由で共有 D3D11 デバイスと
            // HW デバイスコンテキストを使い続けている可能性がある。ここで解放すると終了時に落ちるため、
            // 参照を保持したまま手放す（プロセス終了で OS が回収する）
            Quarantine(_gpuDevice);
            _gpuDevice = null;
            _sharedHwDeviceCtx = null;
            DiagnosticLog.WriteFatal("engine", "スレッドが停止しなかったため、共有 GPU デバイスを解放せず検疫した");
            return;
        }
        // 共有 HW デバイスコンテキストを解放する。内部で共有 D3D11 デバイスを Release するため、デバイス破棄より先に行う。
        if (_sharedHwDeviceCtx != null)
        {
            AVBufferRef* h = _sharedHwDeviceCtx;
            av_buffer_unref(&h);
            _sharedHwDeviceCtx = null;
        }
        // 共有 D3D11 デバイスはファイル切替で作り直さないため、エンジン破棄時に一度だけ解放する。
        _gpuDevice?.Dispose();
        _gpuDevice = null;
    }
}
