using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using MultiTrackPlayer.Core.Enums;
using MultiTrackPlayer.Core.Models;
using MultiTrackPlayer.Engine.Diagnostics;
using MultiTrackPlayer.UI.Controls;
using MultiTrackPlayer.UI.Interop;
using MultiTrackPlayer.UI.Rendering;
using MultiTrackPlayer.UI.Settings;
using MultiTrackPlayer.UI.ViewModels;
using MultiTrackPlayer.UI.Windows;

namespace MultiTrackPlayer.UI;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm = new();
    private readonly KeyBindings _kb = new();
    private MixerWindow? _mixerWindow;
    private PlaylistWindow? _playlistWindow;
    private ChapterWindow? _chapterWindow;
    private ShortcutsWindow? _shortcutsWindow;
    private DebugWindow? _debugWindow;
    private WriteableBitmap? _bitmap;
    private D3DImagePresenter? _presenter;
    private AirspaceOverlayWindow? _overlay;
    private SeekBarChapterSync? _seekBarChapters;
    private TimeSpan _lastRenderedPts = TimeSpan.MinValue;
    // VideoHost（airspace の都合で常に最前面に来るネイティブ子ウィンドウ）の現在の表示状態。
    // vout 非稼働（CPU 経路）時に表示したままだと、下の VideoImage に描画される映像を覆い隠して
    // 黒画面に見えてしまうため、GPU/CPU 経路の切り替わりに追従して表示・非表示を同期する。
    // null で初期化し、初回の OnRendering で必ず実際の状態へ同期させる。
    private bool? _videoHostVisible;
    private WindowState _prevWindowState;
    private WindowStyle _prevWindowStyle;
    private VideoViewport _videoViewport = VideoViewport.Fit;
    private VideoViewport? _dragViewport;
    private Point _dragStart;
    private bool _gestureDragged;
    // OnRendering 1回の処理時間調査用（ドロップ調査ログ専用）。1フレーム予算(60fpsで約16.7ms)の
    // 半分を超えたときだけ記録し、TryGetFrame と WritePixels のどちらが重いか切り分ける
    private const double RenderCostLogThresholdMs = 8.0;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;
        _kb.Load();
        VideoHost.PointerInput += HandleVideoPointer;
        Deactivated += (_,_) => EndVideoDrag();

        // チャプターの変更をマーカーへ反映する配線（漏れの経緯は SeekBarChapterSync の doc を参照）
        _seekBarChapters = new SeekBarChapterSync(SeekBar);
        _seekBarChapters.Bind(_vm);

        // GPU が利用可能なら D3DImage による GPU ゼロコピー描画経路を使う。
        // RenderCapability.Tier の上位 16bit が 0 の場合はソフトウェアレンダリングのため従来の
        // WriteableBitmap 経路にフォールバックする。初期化に失敗した場合も同様にフォールバックする。
        if (RenderCapability.Tier >> 16 > 0)
        {
            try
            {
                _presenter = new D3DImagePresenter();
                VideoImage.Source = _presenter.D3DImage;
                // CPU 経路のデバイス喪失も GPU vout 経路と同じく OSD で伝える。
                // ディスパッチと破棄後ガードは ViewModel 側（PlaybackFailed と同じ流儀）に任せる
                _presenter.VideoFailed += _vm.ReportVideoFailure;
            }
            catch (Exception ex)
            {
                DiagnosticLog.Write("d3dPresenter", $"初期化失敗のため WriteableBitmap にフォールバック: {ex.Message}");
                _presenter = null;
            }
        }

        // 共有サーフェスのキャッシュはハンドルをキーに持つため、フレームリングが作り直されると
        // 全エントリが無効になる。ファイル切替だけでなく同じファイルの停止→再生でも作り直されるので、
        // CurrentMedia の変化ではなくリング再構築そのものを合図にする
        //（EnsurePipelineStarted は UI スレッドから呼ばれるためディスパッチ不要）
        _vm.Engine.VideoRingRebuilt += (_, _) => _presenter?.InvalidateSurfaces();

        // SpeedBox はプリセット項目の静的な ComboBox で PlaybackSpeed に双方向バインドしていないため、
        // キーボードショートカットやメニューからの速度変更を選択表示へ手動で反映する
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.PlaybackSpeed)) SyncSpeedBox();
            // ファイル切替で映像サイズ（アスペクト比）が変わるため、映像面のレターボックス矩形を再計算する（段階2-1）。
            // オーバーレイの追従先もこの矩形（VideoArea 基準）なので同時に再計算する。CPU 経路では VideoHost が
            // Collapsed になり SizeChanged が発火しないため、UpdateOverlayBounds はここで明示的に呼ぶ必要がある。
            else if (e.PropertyName == nameof(MainViewModel.CurrentMedia))
            {
                // 動画切替時は前フレームの残像を残さないよう、再描画判定用の直近 PTS をリセットする
                // （新動画の最初のフレームが前動画と同一 PTS でも確実に描き直させる）。
                _lastRenderedPts = TimeSpan.MinValue;
                // 別ファイルでの新たな描画異常も記録できるよう、抑止フラグを戻す
                _renderErrorLogged = false;
                EndVideoDrag();
                _videoViewport=VideoViewport.Fit;
                UpdateVideoHostLayout();
                UpdateOverlayBounds();
            }
        };

        SeekBar.Seeking += (_, ratio) =>
            _vm.SeekTo(TimeSpan.FromSeconds(ratio * _vm.Duration.TotalSeconds));
        // フルスクリーン時のシークバー・無操作タイマー・マウス移動検知は AirspaceOverlayWindow 側へ移設した（段階2-2b）。

        CompositionTarget.Rendering += OnRendering;

        // コマンドライン引数で渡された動画ファイルを起動時に開く。
        // 1件だけ渡された場合はその1件だけのプレイリストにする（フォルダの自動読み込みはしない）
        Loaded += (_, _) =>
        {
            // 案Y: 映像子ウィンドウの HWND をエンジンへ接続する。GPU デコード経路の再生開始時に
            // この HWND へスワップチェーンが張られ、vout スレッドが vsync で Present する。
            _vm.AttachVideoOutput(VideoHost.Hwnd);

            // 案Y: 映像子ウィンドウが airspace で最前面になり OSD が隠れるため、透過オーバーレイを
            // その上に重ねて追従表示する（段階2-2a）。VideoHost のサイズ・ウィンドウ位置・状態変化で再配置する。
            _overlay = new AirspaceOverlayWindow { Owner = this, DataContext = _vm };
            AttachOverlayVideoInput(_overlay);
            // フルスクリーン中は下部オーバーレイ（シークバー）がマウス入力を受けるため、その上へ
            // ファイルをドロップされても開けるよう、本ウィンドウと同じ処理へ委譲する
            _overlay.AllowDrop = true;
            _overlay.DragOver += Window_DragOver;
            _overlay.Drop += Window_Drop;
            LocationChanged += (_, _) => UpdateOverlayBounds();
            StateChanged += (_, _) => UpdateOverlayBounds();
            UpdateOverlayBounds();

            var files = App.StartupArgs.Where(System.IO.File.Exists).ToArray();
            if (files.Length > 0) FileOpenActivation.Activate(this);
            if (files.Length == 1)
            {
                _vm.OpenSingleFile(files[0]);
            }
            else if (files.Length > 1)
            {
                _vm.Playlist.AddFiles(files);
                _vm.OpenFile(files[0]);
            }
            // 起動後の設定復元通知は、ファイルを開く処理が終わってから操作OSDへ表示する。
            if (_vm.Settings.WasRestoredToDefaults)
                _vm.ShowOsd("設定を読み込めなかったため既定値で起動しました");
        };
    }

    // 映像フレームをエンジンからプルする。VideoFrameLease は byte[] を経由せずネイティブバッファを
    // 直接扱うため、毎フレームの確保が発生しない。描画先は GPU 経路（D3DImagePresenter）優先で、
    // GPU 非対応・初期化失敗時のみ WriteableBitmap にフォールバックする。
    private void OnRendering(object? sender, EventArgs e)
    {
        try
        {
            RenderNextFrame();
        }
        catch (Exception ex)
        {
            // 毎フレーム呼ばれる経路なので、ここで例外を漏らすと未処理例外としてアプリ全体が落ちる。
            // 同じ異常が毎フレーム続くとログが埋まるため、記録は初回だけにする
            if (!_renderErrorLogged)
            {
                _renderErrorLogged = true;
                DiagnosticLog.WriteFatal("render", $"映像フレームの取得・描画に失敗（以降この記録は出さない）: {ex}");
            }
        }
    }

    private bool _renderErrorLogged;

    private void RenderNextFrame()
    {
        bool videoOutputActive = _vm.Engine.IsVideoOutputActive;
        SyncVideoHostVisibility(videoOutputActive);

        // vout（スワップチェーン）稼働中は映像提示を専用スレッドが担うため、UI プルは行わない（案Y）。
        if (videoOutputActive) return;

        long t0 = Stopwatch.GetTimestamp();
        var lease = _vm.Engine.TryGetFrame(_vm.Engine.Position);
        long t1 = Stopwatch.GetTimestamp();
        if (lease == null) return;

        // リースは何があっても返す。返し損ねるとスロットが Leased のまま固着し、
        // 4 スロットが枯渇して映像が止まる（このプロジェクトが過去に複数回踏んだ症状）。
        // 特に WriteableBitmap 経路（_presenter が null のソフトウェアレンダリング環境）は
        // WritePixels が例外を投げうるため、正常系・異常系とも finally に一本化する。
        try
        {
            if (lease.Pts == _lastRenderedPts) return;

            if (_presenter != null)
            {
                // D3DImage 経路: Present が Kind に応じて GPU ゼロコピー / CPU アップロードへ振り分ける。
                _presenter.Present(lease);
            }
            else if (lease.Kind == FrameKind.Cpu)
            {
                // フォールバック経路: WriteableBitmap へ CPU コピーする。
                if (_bitmap is null || _bitmap.PixelWidth != lease.Width || _bitmap.PixelHeight != lease.Height)
                    _bitmap = new WriteableBitmap(lease.Width, lease.Height, 96, 96, PixelFormats.Bgra32, null);

                _bitmap.WritePixels(
                    new Int32Rect(0, 0, lease.Width, lease.Height),
                    lease.PixelBuffer, lease.Stride * lease.Height, lease.Stride);
                VideoImage.Source = _bitmap;
            }
            // else: presenter 無し（WPF ソフトウェアレンダリング）かつ GPU リースは D3D を持たず表示できないため、
            // この稀な組み合わせでは当該フレームをスキップする（クラッシュ回避）。
            long t2 = Stopwatch.GetTimestamp();
            _lastRenderedPts = lease.Pts;

            double tryGetFrameMs = (t1 - t0) * 1000.0 / Stopwatch.Frequency;
            // t1〜t2 の計測対象は、GPU 経路では Present 全体、フォールバックでは WritePixels。
            // ラベルは両経路を包含する意味で uploadMs とする（旧名 writePixels から意味変更）。
            double uploadMs = (t2 - t1) * 1000.0 / Stopwatch.Frequency;
            if (tryGetFrameMs + uploadMs > RenderCostLogThresholdMs)
            {
                DiagnosticLog.Write("renderCost",
                    $"total={tryGetFrameMs + uploadMs:F1}ms tryGetFrame={tryGetFrameMs:F1}ms uploadMs={uploadMs:F1}ms w={lease.Width} h={lease.Height}");
            }
        }
        finally
        {
            // finally 内で例外が出ると try 内の元例外が失われる。後始末の失敗は記録に留める
            try { _vm.Engine.ReturnFrame(lease); }
            catch (Exception returnEx) { DiagnosticLog.WriteFatal("render", $"フレームの返却に失敗: {returnEx}"); }
        }
    }

    private void VideoArea_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        EndVideoDrag();
        UpdateVideoHostLayout();
        UpdateOverlayBounds();
    }

    // VideoHost は airspace により WPF 要素（VideoImage）より必ず手前に来るネイティブ子ウィンドウのため、
    // vout（スワップチェーン提示）が稼働していないとき（CPU フォールバック経路や、GPU 経路でも swapchain
    // 生成に失敗した場合）に表示したままにすると、実際に映像が描画されている VideoImage を覆い隠して
    // 「デコードは進んでいるのに画面は黒いまま」に見えてしまう。vout の稼働状態と表示・非表示を同期する。
    private void SyncVideoHostVisibility(bool videoOutputActive)
    {
        if (_videoHostVisible == videoOutputActive) return;
        _videoHostVisible = videoOutputActive;
        // GPU 経路（vout 稼働）では VideoHost に映像を描画し VideoImage は使わない。CPU 経路では逆。
        // 両者を排他表示にして、使っていない側のレイヤーに残る旧映像が見えないようにする
        // （アスペクト比の異なる動画へ切り替えたとき、旧映像がはみ出して層状に重なって見える問題への対処）。
        VideoHost.Visibility = videoOutputActive ? Visibility.Visible : Visibility.Collapsed;
        VideoImage.Visibility = videoOutputActive ? Visibility.Collapsed : Visibility.Visible;
    }

    // 映像面（VideoHost 子ウィンドウ）を映像アスペクト比のレターボックス矩形に合わせて中央配置する（段階2-1）。
    // swapchain は映像サイズ + Scaling.Stretch のままで、子ウィンドウのアスペクトを映像に一致させることで歪みを防ぐ。
    // 周囲は親 Grid（VideoArea）の黒背景がそのまま黒帯になる。
    private void UpdateVideoHostLayout()
    {
        var media = _vm.CurrentMedia;
        if (media == null || media.Width <= 0 || media.Height <= 0)
        {
            // 未オープン（ドロップ待ち）時は映像面を出さない
            VideoHost.Width = 0;
            VideoHost.Height = 0;
            VideoViewportClip.Width=0;
            VideoViewportClip.Height=0;
            _vm.Engine.SetVideoViewport(VideoViewport.Fit);
            return;
        }

        double areaW = VideoArea.ActualWidth;
        double areaH = VideoArea.ActualHeight;
        if (areaW <= 0 || areaH <= 0) return;

        ComputeLetterbox(areaW, areaH, media.Width, media.Height, out double hostW, out double hostH);
        VideoHost.Width = hostW;
        VideoHost.Height = hostH;
        VideoViewportClip.Width=hostW;
        VideoViewportClip.Height=hostH;
        ApplyVideoViewport();
    }

    private void ApplyVideoViewport()
    {
        double zoom=_videoViewport.Zoom;
        double width=VideoViewportClip.Width, height=VideoViewportClip.Height;
        VideoImage.RenderTransform=double.IsFinite(width) && double.IsFinite(height)
            ? new MatrixTransform(zoom,0,0,zoom,-_videoViewport.Left*zoom*width,-_videoViewport.Top*zoom*height)
            : Transform.Identity;
        _vm.Engine.SetVideoViewport(_videoViewport);
    }

    private Rect VideoDisplayRect => new((VideoArea.ActualWidth-VideoViewportClip.Width)/2,
        (VideoArea.ActualHeight-VideoViewportClip.Height)/2,VideoViewportClip.Width,VideoViewportClip.Height);

    private bool HandleVideoPointer(VideoPointerKind kind,Point screenPoint,int delta)
    {
        if(_vm.CurrentMedia is not { Width: >0,Height: >0 }) return false;
        Point point=VideoArea.PointFromScreen(screenPoint);
        Rect rect=VideoDisplayRect;
        if(rect.Width<=0 || rect.Height<=0) return false;
        switch(kind)
        {
            case VideoPointerKind.DoubleClick:
                if(_gestureDragged) { _gestureDragged=false; return true; }
                if(!rect.Contains(point)) return false;
                EndVideoDrag();
                Dispatcher.BeginInvoke(DispatcherPriority.Input,new Action(ToggleFullscreen));
                return true;
            case VideoPointerKind.Wheel:
                if(!Keyboard.Modifiers.HasFlag(ModifierKeys.Control) || !rect.Contains(point)) return false;
                EndVideoDrag();
                _videoViewport=_videoViewport.Wheel(delta,(point.X-rect.X)/rect.Width,(point.Y-rect.Y)/rect.Height);
                ApplyVideoViewport();
                return true;
            case VideoPointerKind.Down:
                _gestureDragged=false;
                if(!rect.Contains(point) || _videoViewport.Zoom==1) return false;
                Focus();
                _dragStart=point;
                _dragViewport=_videoViewport;
                return true;
            case VideoPointerKind.Move:
                if(_dragViewport==null) return false;
                Vector offset=point-_dragStart;
                if(!_gestureDragged && Math.Abs(offset.X)<SystemParameters.MinimumHorizontalDragDistance
                    && Math.Abs(offset.Y)<SystemParameters.MinimumVerticalDragDistance) return true;
                _gestureDragged=true;
                _videoViewport=_dragViewport.Drag(offset.X/rect.Width,offset.Y/rect.Height);
                ApplyVideoViewport();
                return true;
            case VideoPointerKind.Up:
            case VideoPointerKind.Cancel:
                bool dragging=_dragViewport!=null;
                EndVideoDrag();
                return dragging;
            default: return false;
        }
    }

    private void EndVideoDrag()
    {
        _dragViewport=null;
        VideoHost.ReleasePointerCapture();
        if(Mouse.Captured==VideoArea || _overlay!=null && Mouse.Captured==_overlay) Mouse.Capture(null);
    }

    private void AttachOverlayVideoInput(AirspaceOverlayWindow overlay)
    {
        // 透過部分は下の映像へ届く。タイトル等の不透明部分だけを転送し、シークバーは除外する。
        overlay.PreviewMouseLeftButtonDown += (_,e) =>
        {
            Point point=e.GetPosition(overlay);
            if(overlay.IsTransportPoint(point)) return;
            var kind=e.ClickCount==2 ? VideoPointerKind.DoubleClick : VideoPointerKind.Down;
            if(HandleVideoPointer(kind,overlay.PointToScreen(point),0))
            {
                if(kind==VideoPointerKind.Down) overlay.CaptureMouse();
                e.Handled=true;
            }
        };
        overlay.PreviewMouseMove += (_,e) =>
        {
            if(Mouse.Captured==overlay)
                e.Handled=HandleVideoPointer(VideoPointerKind.Move,overlay.PointToScreen(e.GetPosition(overlay)),0);
        };
        overlay.PreviewMouseLeftButtonUp += (_,e) =>
        {
            if(Mouse.Captured==overlay)
                e.Handled=HandleVideoPointer(VideoPointerKind.Up,overlay.PointToScreen(e.GetPosition(overlay)),0);
        };
        overlay.PreviewMouseWheel += (_,e) =>
        {
            Point point=e.GetPosition(overlay);
            if(!overlay.IsTransportPoint(point)) e.Handled=HandleVideoPointer(VideoPointerKind.Wheel,overlay.PointToScreen(point),e.Delta);
        };
        overlay.LostMouseCapture += (_,_) => EndVideoDrag();
    }

    private void VideoArea_MouseDown(object sender,MouseButtonEventArgs e)
    {
        var kind=e.ClickCount==2 ? VideoPointerKind.DoubleClick : VideoPointerKind.Down;
        if(HandleVideoPointer(kind,VideoArea.PointToScreen(e.GetPosition(VideoArea)),0))
        {
            if(kind==VideoPointerKind.Down) VideoArea.CaptureMouse();
            e.Handled=true;
        }
    }
    private void VideoArea_MouseUp(object sender,MouseButtonEventArgs e)
        => e.Handled=HandleVideoPointer(VideoPointerKind.Up,VideoArea.PointToScreen(e.GetPosition(VideoArea)),0);
    private void VideoArea_MouseMove(object sender,MouseEventArgs e)
        => e.Handled=HandleVideoPointer(VideoPointerKind.Move,VideoArea.PointToScreen(e.GetPosition(VideoArea)),0);
    private void VideoArea_MouseWheel(object sender,MouseWheelEventArgs e)
        => e.Handled=HandleVideoPointer(VideoPointerKind.Wheel,VideoArea.PointToScreen(e.GetPosition(VideoArea)),e.Delta);
    private void VideoArea_LostMouseCapture(object sender,MouseEventArgs e) => EndVideoDrag();

    // 映像アスペクト比を維持したレターボックス矩形（VideoArea 内での表示サイズ）を求める。
    // GPU 経路の VideoHost（子ウィンドウ）をこの矩形に合わせることで映像の歪みを防ぐ
    // （WPF 経路も同じ矩形のクリップ領域に VideoImage を配置する）。
    private static void ComputeLetterbox(double areaW, double areaH, int videoW, int videoH,
        out double rectW, out double rectH)
    {
        double videoAspect = (double)videoW / videoH;
        double areaAspect = areaW / areaH;
        if (areaAspect > videoAspect)
        {
            // 領域が横長 → 高さ基準（左右に黒帯）
            rectH = areaH;
            rectW = areaH * videoAspect;
        }
        else
        {
            // 領域が縦長 → 幅基準（上下に黒帯）
            rectW = areaW;
            rectH = areaW / videoAspect;
        }
    }

    // 透過オーバーレイ（AirspaceOverlayWindow）を映像領域（VideoArea）のスクリーン座標・サイズへ追従させる（段階2-2a）。
    // 映像そのものの矩形（レターボックス）ではなく VideoArea 全域に合わせるのは、フルスクリーン時の下部シークバーを
    // 画面幅いっぱいに出すため（映像幅に合わせると、アスペクト比によっては通常時のシークバーより狭くなってしまう）。
    // 黒帯部分に重なるのは透明な領域だけなので、見た目には影響しない。
    // 基準を VideoHost にしないのは、CPU 経路では VideoHost が Collapsed で ActualWidth=0 になり、
    // オーバーレイが常に隠れてしまうため。
    private void UpdateOverlayBounds()
    {
        if (_overlay == null) return;
        var source = PresentationSource.FromVisual(VideoArea);
        if (source == null) return;

        double areaW = VideoArea.ActualWidth;
        double areaH = VideoArea.ActualHeight;
        if (_vm.CurrentMedia == null || areaW <= 0 || areaH <= 0)
        {
            if (_overlay.IsVisible) _overlay.Hide();
            return;
        }

        // PointToScreen はデバイスピクセル、Window.Left/Top はデバイス非依存単位のため DPI 変換する
        Point deviceTopLeft = VideoArea.PointToScreen(new Point(0, 0));
        Point dipTopLeft = source.CompositionTarget.TransformFromDevice.Transform(deviceTopLeft);
        _overlay.Left = dipTopLeft.X;
        _overlay.Top = dipTopLeft.Y;
        _overlay.Width = areaW;
        _overlay.Height = areaH;
        if (!_overlay.IsVisible) _overlay.Show();
    }

    private void SyncSpeedBox()
    {
        foreach (System.Windows.Controls.ComboBoxItem item in SpeedBox.Items)
        {
            if (item.Tag is string s && double.TryParse(s, out double v) &&
                Math.Abs(v - _vm.PlaybackSpeed) < 0.001)
            {
                SpeedBox.SelectedItem = item;
                return;
            }
        }
        SpeedBox.SelectedIndex = -1;
    }

    // ── Key handling ──
    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (HandleKeyInput(ResolveKey(e), e.IsRepeat)) e.Handled = true;
    }

    /// <summary>Alt 併用時は e.Key が Key.System になり、実際のキーは SystemKey に入る。</summary>
    private static Key ResolveKey(KeyEventArgs e) => e.Key == Key.System ? e.SystemKey : e.Key;

    /// <summary>
    /// キー入力 1 回分を処理する。**キー入力の入口はすべてここへ集約する。**
    /// </summary>
    /// <remarks>
    /// 呼び出し元は 3 つ。①このウィンドウの <c>KeyDown</c> ②サブウィンドウからの転送
    /// （<see cref="Windows.SubWindowKeyHandling"/>）③フルスクリーンのオーバーレイの
    /// <c>WM_KEYDOWN</c> フック（<see cref="Windows.AirspaceOverlayWindow"/>）。
    /// ③ が Win32 のメッセージを直接受けるため、<c>KeyEventArgs</c> ではなくキーと
    /// リピートかどうかだけを受ける形にしてある（偽のイベントオブジェクトを作らない）。
    /// </remarks>
    /// <param name="isRepeat">OS のキーリピートによる入力か。矢印キーを押しっぱなしにすると
    /// 前のシークの映像プリロールが終わる前に次の Skip が発行され続け、シークパイプラインが
    /// 常に再武装された状態になって映像が乱れるため、リピートは捨てる。</param>
    /// <returns>処理した（呼び出し元は入力を消費してよい）場合 true。</returns>
    public bool HandleKeyInput(Key key, bool isRepeat)
    {
        if (isRepeat) return true;

        if (key == Key.Escape && _vm.IsFullscreen)
        {
            ToggleFullscreen();
            return true;
        }
        if (_vm.IsFullscreen) _overlay?.PokeFullscreenBar();

        if (TryHandleTrackKey(key)) return true;

        string? cmd = _kb.GetCommand(BuildKeyStr(key));
        if (cmd == null) return false;
        ExecuteCommand(cmd);
        return true;
    }

    /// <summary>サブウィンドウのキー入力から転送されてくる経路。</summary>
    public void HandleShortcutKey(KeyEventArgs e)
    {
        if (HandleKeyInput(ResolveKey(e), e.IsRepeat)) e.Handled = true;
    }

    // 数字キー(1〜9、テンキー含む)を押しっぱなしにしながら M/↑/↓ を押すと、
    // その番号のトラックに対してミュート切替・音量±5%を行う。
    // 対象トラックが存在しない場合は通常のキーバインド処理にフォールスルーする。
    private bool TryHandleTrackKey(Key key)
    {
        if (!TryGetHeldTrackNumber(out int trackNumber)) return false;

        AudioTrackViewModel? track = null;
        foreach (var t in _vm.AudioTracks)
        {
            if (t.TrackNumber == trackNumber) { track = t; break; }
        }
        if (track == null) return false;

        switch (key)
        {
            case Key.M:
                track.IsMuted = !track.IsMuted;
                _vm.ShowOsd($"{track.Name} {(track.IsMuted ? "ミュート" : "ミュート解除")}");
                return true;
            case Key.S:
                track.IsSolo = !track.IsSolo;
                _vm.ShowOsd($"{track.Name} {(track.IsSolo ? "ソロ" : "ソロ解除")}");
                return true;
            case Key.Up:
                track.Volume = Math.Min(AudioVolume.MaximumPercent, track.Volume + 5);
                _vm.ShowOsd($"{track.Name} 音量 {track.Volume:0}%");
                return true;
            case Key.Down:
                track.Volume = Math.Max(0, track.Volume - 5);
                _vm.ShowOsd($"{track.Name} 音量 {track.Volume:0}%");
                return true;
            default:
                return false;
        }
    }

    private static bool TryGetHeldTrackNumber(out int trackNumber)
    {
        for (int i = 1; i <= 9; i++)
        {
            var digitKey = (Key)((int)Key.D0 + i);
            var numpadKey = (Key)((int)Key.NumPad0 + i);
            if (Keyboard.IsKeyDown(digitKey) || Keyboard.IsKeyDown(numpadKey))
            {
                trackNumber = i;
                return true;
            }
        }
        trackNumber = 0;
        return false;
    }

    // WPF の Key 列挙体は一部の値が別名（エイリアス）を持ち、ToString() が
    // キーバインド辞書とは異なる別名を返すことがある（例: PageDown と Next は同じ値で
    // ToString() は "Next" を返す）。辞書に登録している名前に正規化する。
    private static readonly Dictionary<Key, string> KeyAliasNormalization = new()
    {
        [Key.Next] = "PageDown",
        [Key.Prior] = "PageUp",
        [Key.Oem6] = "OemCloseBrackets",
        [Key.Oem4] = "OemOpenBrackets",
    };

    private static string BuildKeyStr(Key key)
    {
        string prefix = string.Empty;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) prefix += "Ctrl+";
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) prefix += "Shift+";
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) prefix += "Alt+";
        string keyName = KeyAliasNormalization.TryGetValue(key, out var normalized) ? normalized : key.ToString();
        return prefix + keyName;
    }

    private void ExecuteCommand(string cmd)
    {
        switch (cmd)
        {
            case "PlayPause":     _vm.PlayPauseCommand.Execute(null); break;
            case "Stop":          _vm.StopCommand.Execute(null); break;
            case "StepForward":   _vm.StepForwardCommand.Execute(null); break;
            case "StepBackward":  _vm.StepBackwardCommand.Execute(null); break;
            case "Skip+10":       _vm.Skip(10); break;
            case "Skip-10":       _vm.Skip(-10); break;
            case "Skip+3":        _vm.Skip(3); break;
            case "Skip-3":        _vm.Skip(-3); break;
            case "Skip+60":       _vm.Skip(60); break;
            case "Skip-60":       _vm.Skip(-60); break;
            case "JumpToStart":   if (_vm.SeekTo(TimeSpan.Zero)) _vm.ShowOsd("先頭へ"); break;
            case "JumpToEnd":     if (_vm.SeekTo(_vm.Duration)) _vm.ShowOsd("末尾へ"); break;
            case "VolumeUp":      _vm.MasterVolume = Math.Min(AudioVolume.MaximumPercent, _vm.MasterVolume + 5); break;
            case "VolumeDown":    _vm.MasterVolume = Math.Max(0, _vm.MasterVolume - 5); break;
            case "Mute":          _vm.ToggleMuteCommand.Execute(null); break;
            case "SpeedUp":       _vm.ChangeSpeed(0.25); break;
            case "SpeedDown":     _vm.ChangeSpeed(-0.25); break;
            case "NextChapter":   if (_vm.JumpToNextChapter()) _vm.ShowOsd("次のチャプター"); break;
            case "PrevChapter":   if (_vm.JumpToPreviousChapter()) _vm.ShowOsd("前のチャプター"); break;
            case "NextFile":      _vm.PlayNext(); break;
            case "PrevFile":      _vm.PlayPrevious(); break;
            case "ToggleChapter": _vm.ToggleChapterAtCurrentPosition(); break;
            case "Fullscreen":    ToggleFullscreen(); break;
            case "ResetVideoZoom": EndVideoDrag(); _videoViewport=VideoViewport.Fit; ApplyVideoViewport(); break;
            case "Open":          OpenFileDialog(); break;
            case "ShowShortcuts": GetShortcuts().Show(); break;
            case "ShowMixer":     GetMixer().Show(); break;
            case "ShowPlaylist":  GetPlaylist().Show(); break;
            case "ShowChapter":   GetChapter().Show(); break;
            case "ShowDebug":     GetDebug().Show(); break;
        }
    }

    private void OpenFileDialog()
    {
        var dlg = new OpenFileDialog { Filter = SupportedVideoExtensions.OpenFileDialogFilter };
        if (dlg.ShowDialog() == true)
        {
            _vm.OpenFileWithFolderPlaylist(dlg.FileName);
        }
    }

    private void ToggleFullscreen()
    {
        EndVideoDrag();
        if (WindowStyle != WindowStyle.None)
        {
            _prevWindowState = WindowState;
            _prevWindowStyle = WindowStyle;
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Maximized;
            // メニュー・トランスポートバーを消し、映像用 Grid が DockPanel の残り全域（＝画面全体）を占めるようにする
            AppMenu.Visibility = Visibility.Collapsed;
            TransportBar.Visibility = Visibility.Collapsed;
            _vm.IsFullscreen = true;
            _overlay?.EnterFullscreen(); // 切替直後は一旦見せて、無操作なら自動的に消える
            // オーバーレイが前面に来てもキーボード入力は本ウィンドウで受けるよう、アクティブ状態を取り戻す
            Activate();
            Focus();
            _vm.ShowOsd("フルスクリーン");
        }
        else
        {
            WindowStyle = _prevWindowStyle == WindowStyle.None ? WindowStyle.SingleBorderWindow : _prevWindowStyle;
            WindowState = _prevWindowState;
            AppMenu.Visibility = Visibility.Visible;
            TransportBar.Visibility = Visibility.Visible;
            _vm.IsFullscreen = false;
            // フォーカスの戻しは ExitFullscreen が「オーバーレイに残っているときだけ」行う。
            // ここで無条件に Activate()/Focus() すると、サブウィンドウで F / F11 を押して
            // 解除した場合にそちらの操作を奪ってしまう
            _overlay?.ExitFullscreen();
            _vm.ShowOsd("フルスクリーン解除");
        }
    }

    // ── Menu handlers ──
    private void MenuOpen_Click(object s, RoutedEventArgs e) => OpenFileDialog();
    private void MenuExit_Click(object s, RoutedEventArgs e) => Close();
    private void MenuMixer_Click(object s, RoutedEventArgs e) => GetMixer().Show();
    private void MenuPlaylist_Click(object s, RoutedEventArgs e) => GetPlaylist().Show();
    private void MenuChapter_Click(object s, RoutedEventArgs e) => GetChapter().Show();
    private void MenuDebug_Click(object s, RoutedEventArgs e) => GetDebug().Show();
    private void MenuFullscreen_Click(object s, RoutedEventArgs e) => ToggleFullscreen();
    private void MenuShortcuts_Click(object s, RoutedEventArgs e) => GetShortcuts().Show();
    private void MenuPlayPause_Click(object s, RoutedEventArgs e) => _vm.PlayPauseCommand.Execute(null);
    private void MenuStop_Click(object s, RoutedEventArgs e) => _vm.StopCommand.Execute(null);
    private void MenuStepFwd_Click(object s, RoutedEventArgs e) => _vm.StepForwardCommand.Execute(null);
    private void MenuStepBwd_Click(object s, RoutedEventArgs e) => _vm.StepBackwardCommand.Execute(null);
    private void MenuSaveDefaultMutes_Click(object s, RoutedEventArgs e) => _vm.SaveCurrentMutesAsDefault();

    // ── Transport ──
    private void PlayPause_Click(object s, RoutedEventArgs e) => _vm.PlayPauseCommand.Execute(null);
    private void Stop_Click(object s, RoutedEventArgs e) => _vm.StopCommand.Execute(null);
    private void SkipBack_Click(object s, RoutedEventArgs e) => _vm.Skip(-10);
    private void SkipFwd_Click(object s, RoutedEventArgs e) => _vm.Skip(10);
    private void PrevFile_Click(object s, RoutedEventArgs e) => _vm.PlayPrevious();
    private void NextFile_Click(object s, RoutedEventArgs e) => _vm.PlayNext();

    private void Speed_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string s && double.TryParse(s, out double v))
            _vm.SetSpeed(v);
    }

    private void SpeedBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (SpeedBox.SelectedItem is System.Windows.Controls.ComboBoxItem item &&
            item.Tag is string s && double.TryParse(s, out double v))
            _vm.SetSpeed(v);
    }

    // ── Drag & Drop ──
    private void Window_DragOver(object sender, DragEventArgs e)
        => e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] dropped || dropped.Length == 0) return;

        // 他の 2 経路（Loaded・HandleFilesFromAnotherInstance）と同じくファイルだけに絞る。
        // フォルダをドロップされると avformat_open_input が失敗するため、ここで除外しておく
        var files = dropped.Where(System.IO.File.Exists).ToArray();
        if (files.Length == 0)
        {
            // ここで無言で捨てると「ドロップしても反応しない」ようにしか見えない
            _vm.ShowOsd("開けるファイルがありません（フォルダは対象外です）");
            return;
        }

        FileOpenActivation.Activate(this);
        // OLEドラッグ操作の終了後にも入力先を本ウィンドウへ戻す。
        Dispatcher.BeginInvoke(() => FileOpenActivation.Activate(this), DispatcherPriority.Input);

        if (files.Length == 1)
        {
            _vm.OpenFileWithFolderPlaylist(files[0]);
        }
        else
        {
            _vm.Playlist.AddFiles(files);
            _vm.OpenFile(files[0]);
        }
    }

    /// <summary>
    /// 別プロセス（多重起動された2つ目以降のインスタンス）から Explorer 等で開かれたファイルを受け取る。
    /// 新規ウィンドウを開かせず、既存のプレイリスト末尾に追加したうえで先頭のファイルへ即座に切り替えて再生する。
    /// </summary>
    public void HandleFilesFromAnotherInstance(string[] files)
    {
        var existing = files.Where(System.IO.File.Exists).ToArray();
        if (existing.Length == 0) return;

        // 遅いファイルオープンより先に、送信側から渡された前面化許可を使う。
        FileOpenActivation.Activate(this);

        _vm.Playlist.AddFiles(existing);
        _vm.OpenFile(existing[0]);
    }

    // ── Sub-windows (lazy) ──
    private MixerWindow GetMixer()
        => _mixerWindow ??= new MixerWindow(_vm) { Owner = this };
    private PlaylistWindow GetPlaylist()
        => _playlistWindow ??= new PlaylistWindow(_vm) { Owner = this };
    private ChapterWindow GetChapter()
        => _chapterWindow ??= new ChapterWindow(_vm) { Owner = this };
    private DebugWindow GetDebug()
        => _debugWindow ??= new DebugWindow(_vm) { Owner = this };
    private ShortcutsWindow GetShortcuts()
        => _shortcutsWindow ??= new ShortcutsWindow(_kb) { Owner = this };

    protected override void OnClosed(EventArgs e)
    {
        EndVideoDrag();
        CompositionTarget.Rendering -= OnRendering;
        _overlay?.Close();
        _presenter?.Dispose();
        _vm.Dispose();
        base.OnClosed(e);
    }
}
