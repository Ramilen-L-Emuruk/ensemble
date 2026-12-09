using System.Runtime.InteropServices;
using MultiTrackPlayer.Engine.Diagnostics;
using MultiTrackPlayer.Engine.Video;
using MultiTrackPlayer.Core.Models;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace MultiTrackPlayer.Engine.Rendering;

/// <summary><see cref="SwapChainVideoPresenter.TryPresent"/> の結果。</summary>
public enum PresentOutcome
{
    /// <summary>提示できた（単発の失敗を継続扱いにした場合も含む）。</summary>
    Presented,
    /// <summary>デバイスが失われた。作り直さない限り以後の提示はできない。</summary>
    DeviceLost,
    /// <summary>デバイス喪失以外の失敗が続いた。提示を畳むべき。</summary>
    RepeatedFailure,
}

public enum FrameWaitOutcome { Ready, TimedOut, Recreate, Failed }

/// <summary>
/// 映像子ウィンドウ（HWND）に D3D11 スワップチェーンを張り、GPU リングのスロットテクスチャを
/// バックバッファへコピーしてvsync Presentする。WPFのCompositionTarget.Renderingから独立して動作する。
/// DWMやドライバの待ちは起こり得るため、待機と描画時間を診断ログへ記録する。
///
/// バックバッファは映像サイズで確保し、ウィンドウへの表示は <see cref="Scaling.Stretch"/> に委ねる。
/// アスペクト維持のレターボックスは swapchain 側では行わず、映像子ウィンドウ（<c>VideoHost</c>）自体を
/// 映像アスペクト比の矩形へリサイズ・中央配置する方式（<c>MainWindow.ComputeLetterbox</c>）で対応済み。
///
/// スレッド契約: 生成は所有スレッド（MediaEngine）から。<see cref="WaitForFrame"/>・<see cref="Render"/>・
/// <see cref="ClearBackBuffer"/>・<see cref="TryPresent"/> は vout スレッドから呼ぶ。
/// <see cref="Dispose"/> も <b>vout スレッド自身</b>が自分の finally で呼ぶ（停止待ちがタイムアウトしても
/// メインから破棄しないための設計。<c>MediaEngine.StopVideoOutput</c> 参照）。同じアダプタ上の表示専用
/// デバイスを持ち、デコード側とは共有テクスチャとGPUフェンスで受け渡す。
/// </summary>
public sealed class SwapChainVideoPresenter : IDisposable
{
    private const int BufferCount = 2;

    // DXGI のデバイスロスト HRESULT。Vortice の列挙名に依存せず、Microsoft のドキュメント記載値を直接持つ。
    private const int DxgiErrorDeviceRemoved = unchecked((int)0x887A0005);
    private const int DxgiErrorDeviceReset = unchecked((int)0x887A0007);

    // バックバッファ用 RenderTargetView のキャッシュ上限。FlipDiscard + BufferCount=2 なので
    // 実際に現れるバックバッファは 2 枚。DXGI が同じ COM オブジェクトを返す保証は契約上ないため、
    // 想定外に増えたら捨てて作り直す（キャッシュが無制限に育つのを防ぐ）
    private const int MaxCachedClearViews = 4;

    private const uint WaitFailed = 0xFFFFFFFF;

    private ID3D11Device _device = null!;
    private ID3D11DeviceContext _context = null!;
    private GpuPresentationDevice? _presentationDevice;
    private readonly FrameWaitPolicy _waitPolicy = new();
    private readonly IntPtr _hwnd;
    private readonly int _width;
    private readonly int _height;
    private GpuSharedFence? _readFence;
    private ID3D11Fence? _writeFence;
    private ID3D11DeviceContext4? _fenceContext;
    private readonly Dictionary<int, (long Version, ID3D11Texture2D Texture)> _sharedTextures = new();
    private long _lastWaitTimeoutLogTicks;
    private bool _readNeedsSignal;
    private GpuVideoViewportRenderer? _viewportRenderer;
    private bool _hdrOutput;
    private bool _displayHdr;
    private long _lastDisplayCheck;
    private bool _hdrRejected;
    private string? _outputName;
    private IDXGIFactory1? _outputFactory;
    private IDXGISwapChain2 _swapChain = null!;
    // FrameLatencyWaitableObject は呼び出し側が CloseHandle する責任を持つ（swapChain の Dispose では閉じない）
    private IntPtr _waitableHandle;
    // 連続失敗が始まった時刻（0 なら失敗していない）。Environment.TickCount64 基準
    private long _presentFailureSinceTicks;
    private bool _presentFailureLogged;
    private bool _waitFailureLogged;
    private bool _clearViewCacheOverflowLogged;
    // 黒塗り用の RenderTargetView。バックバッファのポインタをキーに使い回す（毎 vsync 生成しない）
    private readonly Dictionary<IntPtr, ID3D11RenderTargetView> _clearViews = new();

    public SwapChainVideoPresenter(GpuDeviceContext gpu, GpuVideoFrameRing ring, IntPtr hwnd, int videoWidth, int videoHeight)
    {
        ArgumentNullException.ThrowIfNull(gpu);
        _hwnd = hwnd;
        _width = videoWidth;
        _height = videoHeight;
        try
        {
            // 同じアダプタの別デバイス。DXGI操作とデコードで即時コンテキストを共有しない。
            _presentationDevice = new GpuPresentationDevice(gpu);
            _device = _presentationDevice.Device;
            _context = _presentationDevice.Context;
            _readFence = new GpuSharedFence(_device, _context);
            _fenceContext = _context.QueryInterface<ID3D11DeviceContext4>();
            _writeFence = ring.ConnectPresentationDevice(_device, _readFence);
            CreateSwapChain();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void CreateSwapChain()
    {
        using var dxgiDevice = _device.QueryInterface<IDXGIDevice>();
        using var adapter = dxgiDevice.GetAdapter();
        using var factory = adapter.GetParent<IDXGIFactory2>();
        var desc = new SwapChainDescription1
        {
            Width = (uint)_width, Height = (uint)_height,
            Format = _hdrOutput ? Format.R10G10B10A2_UNorm : Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            BufferUsage = Usage.RenderTargetOutput, BufferCount = BufferCount,
            Scaling = Scaling.Stretch, SwapEffect = SwapEffect.FlipDiscard,
            AlphaMode = AlphaMode.Ignore, Flags = SwapChainFlags.FrameLatencyWaitableObject,
        };
        using var swapChain1 = factory.CreateSwapChainForHwnd(_device, _hwnd, desc);
        _swapChain = swapChain1.QueryInterface<IDXGISwapChain2>();
        if (_hdrOutput)
        {
            using var swap3 = _swapChain.QueryInterface<IDXGISwapChain3>();
            var support=swap3.CheckColorSpaceSupport(ColorSpaceType.RgbFullG2084NoneP2020);
            if ((support & SwapChainColorSpaceSupportFlags.Present) == 0)
                throw new InvalidOperationException("HDR10出力に対応していない");
            swap3.SetColorSpace1(ColorSpaceType.RgbFullG2084NoneP2020);
        }
        _swapChain.MaximumFrameLatency = 1;
        _waitableHandle = _swapChain.FrameLatencyWaitableObject;
        factory.MakeWindowAssociation(_hwnd, WindowAssociationFlags.IgnoreAltEnter);
        DiagnosticLog.Write("d3dPresenter", $"swapchain 生成 {_width}x{_height}（表示専用D3D11デバイス）");
    }

    private void RecreateSwapChain()
    {
        long started = Environment.TickCount64;
        DiagnosticLog.Write("d3dPresenter", "待機信号が戻らないため専用表示のスワップチェーンを再生成する");
        DisposeClearViews();
        // 同じHWNDに作り直す前に、旧バックバッファへの参照と遅延解放を処理する。
        _context.ClearState();
        _swapChain?.Dispose();
        _swapChain = null!;
        _context.Flush();
        CloseWaitHandle();
        CreateSwapChain();
        DiagnosticLog.Write("d3dPresenter", $"専用表示の再生成完了 所要={Environment.TickCount64 - started}ms");
    }

    /// <summary>
    /// 次の提示可能タイミング（vsync）まで待つ。UI 合成に依存しない安定した提示ペースを得るための待機点。
    /// </summary>
    /// <returns>
    /// 信号・タイムアウト・失敗を区別する。タイムアウトでは描画せず再待機し、停止要求も再評価する。
    /// </returns>
    public FrameWaitOutcome WaitForFrame()
    {
        if (_waitableHandle == IntPtr.Zero) return FrameWaitOutcome.Ready;

        uint waitResult = WaitForSingleObjectEx(_waitableHandle, 50, false);
        if (waitResult == 0) return _waitPolicy.Observe(true, true, Environment.TickCount64);
        if (waitResult == 258) // WAIT_TIMEOUT: 描画せず再待機。停止要求も50msごとに評価できる。
        {
            long now = Environment.TickCount64;
            if (now - _lastWaitTimeoutLogTicks >= 1000)
            {
                _lastWaitTimeoutLogTicks = now;
                DiagnosticLog.Write("d3dPresenter", "表示待機が50msでタイムアウト（描画を保留して再待機）");
            }
            var outcome = _waitPolicy.Observe(false,
                IsWindowVisible(_hwnd) && !IsIconic(GetAncestor(_hwnd, 2)), now);
            if (outcome == FrameWaitOutcome.Recreate)
            {
                RecreateSwapChain();
                // 新しい待機オブジェクトの信号を受けてから描画する。デバイス・フェンス・リースは維持。
                return FrameWaitOutcome.TimedOut;
            }
            return outcome;
        }

        // WAIT_FAILED を素通りさせると待機なしでループが回り、CPU を 1 コア占有しながら
        // 誰にも気づかれない状態になる（記録も残らない）
        if (!_waitFailureLogged)
        {
            _waitFailureLogged = true;
            DiagnosticLog.WriteFatal("d3dPresenter",
                $"vsync 待機に失敗（映像提示を停止） Win32 error={Marshal.GetLastWin32Error()}");
        }
        return FrameWaitOutcome.Failed;
    }

    /// <summary>共有映像（SDR BGRA / HDR10 RGB10）を提示する。拡大時は指定範囲をGPUで切り出す。</summary>
    public void Render(GpuVideoFrameRing ring, int slotIndex, VideoViewport? viewport = null)
    {
        long now=Environment.TickCount64;
        if (now-_lastDisplayCheck>=1000)
        {
            _lastDisplayCheck=now;
            try
            {
                var description=GetCurrentOutputDescription();
                bool detected=description.ColorSpace == ColorSpaceType.RgbFullG2084NoneP2020;
                if(_displayHdr!=detected || _outputName!=description.DeviceName) _hdrRejected=false;
                _displayHdr=detected;
                _outputName=description.DeviceName;
            }
            catch { _displayHdr=false; }
        }
        bool hdr=_displayHdr && !_hdrRejected && ring.IsHdr(slotIndex);
        if (_hdrOutput != hdr)
        {
            _hdrOutput=hdr;
            foreach(var item in _sharedTextures.Values) item.Texture.Dispose();
            _sharedTextures.Clear();
            try { RecreateSwapChain(); }
            catch (Exception ex) when (hdr)
            {
                DiagnosticLog.Write("d3dPresenter",$"HDR出力の生成に失敗したためSDRへ切替: {ex.Message}");
                _hdrOutput=false; _hdrRejected=true;
                RecreateSwapChain();
            }
            DiagnosticLog.Write("d3dPresenter",_hdrOutput ? "HDR10/PQ出力" : "SDR/sRGB出力");
        }
        var (handle, version) = ring.GetSharedTexture(slotIndex,_hdrOutput);
        if (!_sharedTextures.TryGetValue(slotIndex, out var cached) || cached.Version != version)
        {
            var opened = _device.OpenSharedResource<ID3D11Texture2D>(handle);
            cached.Texture?.Dispose();
            cached = (version, opened);
            _sharedTextures[slotIndex] = cached;
        }

        // FLIP モデルでは Present ごとにバックバッファが入れ替わるため、コピー直前に index 0 を取得する。
        using ID3D11Texture2D backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
        _fenceContext!.Wait(_writeFence!, ring.GetWriteValue(slotIndex));
        _readNeedsSignal = true;
        if(viewport == null || viewport.Zoom == 1) _context.CopyResource(backBuffer, cached.Texture);
        else
        {
            _viewportRenderer ??= new GpuVideoViewportRenderer(_device,_context);
            _viewportRenderer.Render(cached.Texture,GetOrCreateClearView(backBuffer),(uint)_width,(uint)_height,viewport);
        }
        // GPUが読み終わる前にリースを返して、デコード側の上書きを許さない。
        ring.SetReadValue(slotIndex, _readFence!.Signal());
        _readNeedsSignal = false;
    }

    private OutputDescription1 GetCurrentOutputDescription()
    {
        // 出力の色特性はfactoryのスナップショット。HDR設定変更後は新しいfactoryから再列挙する。
        if(_outputFactory == null || !_outputFactory.IsCurrent)
        {
            var replacement=DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            _outputFactory?.Dispose();
            _outputFactory=replacement;
        }
        IntPtr monitor=MonitorFromWindow(_hwnd,2); // MONITOR_DEFAULTTONEAREST
        for(uint adapterIndex=0;_outputFactory.EnumAdapters1(adapterIndex,out var adapter).Success;adapterIndex++)
        {
            using(adapter)
            {
                for(uint outputIndex=0;adapter.EnumOutputs(outputIndex,out var output).Success;outputIndex++)
                {
                    using(output)
                    {
                        if(output.Description.Monitor!=monitor) continue;
                        using var output6=output.QueryInterface<IDXGIOutput6>();
                        return output6.Description1;
                    }
                }
            }
        }
        throw new InvalidOperationException("ウィンドウの現在の出力先が見つからない");
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd,uint flags);

    /// <summary>例外でも発行済み読み取りの後ろへフェンスを置き、リースを安全に返せるようにする。</summary>
    internal bool TryFinishRead(GpuVideoFrameRing ring, int slotIndex)
    {
        if (!_readNeedsSignal) return true;
        try
        {
            ring.SetReadValue(slotIndex, _readFence!.Signal());
            _readNeedsSignal = false;
            return true;
        }
        catch (Exception ex)
        {
            DiagnosticLog.WriteFatal("d3dPresenter", $"読み取り完了のフェンスを発行できなかった: {ex.Message}");
            return IsDeviceLost;
        }
    }

    /// <summary>
    /// バックバッファを黒で塗る。まだ 1 枚も映像フレームが来ていない間に使う。
    ///
    /// <para>
    /// frame latency waitable object は「待機と Present が 1:1」でないと枯渇してブロックするため、
    /// 表示すべきフレームが無い vsync でも <see cref="TryPresent"/> は呼ばなければならない。
    /// その間 <see cref="Render"/> を省くと、FlipDiscard の未初期化バックバッファ（前回 Present で
    /// 内容が破棄された領域）をそのまま提示してしまう。ファイルを開いた直後の
    /// 最初の due フレームまで必ずこの状態を通るため、黒で塗り潰して隠す。
    /// </para>
    /// </summary>
    public void ClearBackBuffer()
    {
        using ID3D11Texture2D backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
        _context.ClearRenderTargetView(
            GetOrCreateClearView(backBuffer), new Color4(0.0f, 0.0f, 0.0f, 1.0f));
    }

    /// <summary>
    /// バックバッファ用の RenderTargetView を取得する（初回のみ生成してキャッシュ）。
    /// 表示すべきフレームが無い状態は「ファイルを開いた直後」だけでなく、再生直後に即一時停止した場合や
    /// 一時停止中シークが時間内に着地できなかった場合にも持続する。その間ずっと黒塗りが必要になるため、
    /// 毎 vsync の生成・破棄を避けて使い回す。
    /// RenderTargetView 自身がテクスチャへの参照を持つので、引数の <paramref name="backBuffer"/> を
    /// 呼び出し側が解放してもキャッシュしたビューは有効なまま。
    /// </summary>
    private ID3D11RenderTargetView GetOrCreateClearView(ID3D11Texture2D backBuffer)
    {
        IntPtr key = backBuffer.NativePointer;
        if (_clearViews.TryGetValue(key, out ID3D11RenderTargetView? cached)) return cached;

        // 想定より増えた（DXGI がバックバッファごとに別の COM オブジェクトを返し続ける環境）場合は
        // 溜め込まずに捨てる。使い回せなくなるだけで、動作は毎回生成していた頃と同じ。
        // ただし黙って捨てると「キャッシュが効かず毎 vsync 生成している」ことに気づけないので記録する
        if (_clearViews.Count >= MaxCachedClearViews)
        {
            DisposeClearViews();
            if (!_clearViewCacheOverflowLogged)
            {
                _clearViewCacheOverflowLogged = true;
                DiagnosticLog.Write("d3dPresenter",
                    $"黒塗り用ビューのキャッシュが上限（{MaxCachedClearViews}）に達したため破棄" +
                    "（以降は毎回生成する。この行は記録しない）");
            }
        }

        ID3D11RenderTargetView view = _device.CreateRenderTargetView(backBuffer);
        _clearViews[key] = view;
        return view;
    }

    private void DisposeClearViews()
    {
        foreach (ID3D11RenderTargetView view in _clearViews.Values) view.Dispose();
        _clearViews.Clear();
    }

    /// <summary>
    /// vsync 同期で提示する。戻り値を検査しないと、TDR（GPU タイムアウト検出・復旧）やドライバ更新の後に
    /// Present が延々とエラーを返し続け、音声だけが流れて映像が二度と出ない状態になる。
    /// </summary>
    public PresentOutcome TryPresent()
    {
        // 成功でも DXGI_STATUS_OCCLUDED（ウィンドウが隠れている）のような情報コードが返るため、
        // 失敗（負値）だけを見る
        var result = _swapChain.Present(1, PresentFlags.None);
        if (result.Success)
        {
            _presentFailureSinceTicks = 0;
            return PresentOutcome.Presented;
        }

        if (result.Code == DxgiErrorDeviceRemoved || result.Code == DxgiErrorDeviceReset)
        {
            // 既定でも記録する。この経路を無記録にすると「音は出るのに映像だけ消えた」原因不明の不具合になる
            DiagnosticLog.WriteFatal("d3dPresenter",
                $"映像デバイスが失われた（Present HRESULT=0x{result.Code:X8} reason={DescribeDeviceRemovedReason()}）");
            return PresentOutcome.DeviceLost;
        }

        // デバイス喪失以外の失敗。単発なら次の vsync で回復しうるので継続するが、
        // 猶予時間を超えて続くなら畳んでユーザーへ伝える（黙って 1fps へ劣化させない）
        long now = Environment.TickCount64;
        if (_presentFailureSinceTicks == 0) _presentFailureSinceTicks = now;
        long elapsedMs = now - _presentFailureSinceTicks;

        if (elapsedMs < VideoOutputPolicy.FailureGraceMs)
        {
            // 記録は 1 回だけ。WriteFatal はプロセス間ミューテックス待ちで vout スレッドを
            // 数百ms 止めるため、毎 vsync 呼ぶと停止の応答性まで悪化する
            if (!_presentFailureLogged)
            {
                _presentFailureLogged = true;
                DiagnosticLog.Write("d3dPresenter",
                    $"Present が失敗 HRESULT=0x{result.Code:X8}" +
                    $"（{VideoOutputPolicy.FailureGraceMs}ms 継続したら停止する）");
            }
            return PresentOutcome.Presented;
        }

        DiagnosticLog.WriteFatal("d3dPresenter",
            $"Present の失敗が {elapsedMs}ms 続いたため映像提示を停止 HRESULT=0x{result.Code:X8}");
        return PresentOutcome.RepeatedFailure;
    }

    /// <summary>
    /// 表示用 D3D11 デバイスが失われているか。<see cref="Render"/> や <see cref="ClearBackBuffer"/> が
    /// 例外を投げた場合に、その原因がデバイス喪失なのか別の不具合なのかを切り分けるために使う
    /// （切り分けずにデバイス喪失と断定すると、ユーザーと開発者の両方を誤った原因へ誘導する）。
    /// </summary>
    public bool IsDeviceLost
    {
        get
        {
            try
            {
                return _device.DeviceRemovedReason.Failure;
            }
            catch (Exception ex)
            {
                // この getter が呼ばれるのは「提示中に例外が飛んだ直後」＝デバイスの参照が
                // 不安定になっていて当然の場面。ここを無言で false にすると、実際は
                // デバイス喪失なのに「想定外のエラー」という誤った案内が出て、
                // ユーザーがドライバ更新・再起動という正しい対処へ辿り着けない
                DiagnosticLog.WriteFatal("d3dPresenter",
                    $"デバイス喪失の判定に失敗（喪失していないものとして扱う）: {ex.Message}");
                return false;
            }
        }
    }

    /// <summary>デバイス喪失の理由コードを診断用に文字列化する（取得自体が失敗しても記録を止めない）。</summary>
    private string DescribeDeviceRemovedReason()
    {
        try
        {
            return $"0x{_device.DeviceRemovedReason.Code:X8}";
        }
        catch (Exception ex)
        {
            return $"取得不能（{ex.GetType().Name}）";
        }
    }

    public void Dispose()
    {
        _viewportRenderer?.Dispose(); _viewportRenderer=null;
        _outputFactory?.Dispose(); _outputFactory=null;
        DisposeClearViews();
        foreach (var entry in _sharedTextures.Values) entry.Texture.Dispose();
        _sharedTextures.Clear();
        _readFence?.Dispose();
        _readFence = null;
        _writeFence?.Dispose();
        _writeFence = null;
        _fenceContext?.Dispose();
        _fenceContext = null;
        _swapChain?.Dispose();
        _swapChain = null!;
        CloseWaitHandle();
        _presentationDevice?.Dispose();
        _presentationDevice = null;
        _context = null!;
        _device = null!;
    }

    private void CloseWaitHandle()
    {
        // 待機ハンドルは再生成時にも旧オブジェクトの分を閉じる。
        if (_waitableHandle != IntPtr.Zero)
        {
            if (!CloseHandle(_waitableHandle))
                DiagnosticLog.Write("d3dPresenter",
                    $"vsync 待機ハンドルの解放に失敗 Win32 error={Marshal.GetLastWin32Error()}");
            _waitableHandle = IntPtr.Zero;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObjectEx(IntPtr hHandle, uint dwMilliseconds, bool bAlertable);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
