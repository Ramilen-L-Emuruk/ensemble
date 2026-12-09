using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows;
using MultiTrackPlayer.Engine.Diagnostics;

namespace MultiTrackPlayer.UI.Rendering;

internal enum VideoPointerKind { Down, Up, Move, DoubleClick, Wheel, Cancel }

/// <summary>
/// 映像専用の Win32 子ウィンドウを WPF に埋め込む <see cref="HwndHost"/>。この子 HWND に D3D11 スワップチェーンを
/// 直接 Present することで、D3DImage（DWM 合成）を経由せず提示レートを vsync に安定させる（案Y・段階1）。
///
/// airspace の制約により、この子ウィンドウ領域には WPF 要素を重ねられない（OSD・フルスクリーンオーバーレイは
/// 透過レイヤードウィンドウ <c>AirspaceOverlayWindow</c> で対応済み）。
///
/// スレッド契約: 生成・破棄は UI スレッドで行う。子ウィンドウのハンドル（<see cref="Hwnd"/>）に対する
/// スワップチェーン生成も UI スレッドで行い、Present だけを別スレッド（vout）から呼ぶ想定。
/// </summary>
public sealed class VideoHwndHost : HwndHost
{
    private const int WS_CHILD = 0x40000000;
    private const int WS_VISIBLE = 0x10000000;
    // 標準の矢印カーソル。クラスに設定しておけば DefWindowProc の WM_SETCURSOR 既定処理が使ってくれる
    private static readonly IntPtr IDC_ARROW = new(32512);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public IntPtr lpszMenuName;
        public IntPtr lpszClassName;
        public IntPtr hIconSm;
    }

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(int exStyle, string className, string windowName, int style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr hInstance, IntPtr param);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? moduleName);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr LoadCursor(IntPtr hInstance, IntPtr lpCursorName);

    private static readonly object ClassLock = new();
    private static bool _classRegistered;
    private const string ClassName = "MtpVideoHwndHostWindow";
    // WndProc デリゲートは GC に回収されると関数ポインタが無効になるため、プロセス寿命で静的保持する。
    private static WndProcDelegate? _wndProcHolder;

    private IntPtr _hwnd;
    private bool _pointerCaptured;
    internal event Func<VideoPointerKind,Point,int,bool>? PointerInput;

    /// <summary>子ウィンドウのハンドル。スワップチェーン生成に使う。生成前は <see cref="IntPtr.Zero"/>。</summary>
    public IntPtr Hwnd => _hwnd;

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        EnsureClassRegistered();
        _hwnd = CreateWindowEx(0, ClassName, string.Empty, WS_CHILD | WS_VISIBLE,
            0, 0, 1, 1, hwndParent.Handle, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
        if (_hwnd == IntPtr.Zero)
            throw new InvalidOperationException($"映像子ウィンドウの生成に失敗しました（Win32 error={Marshal.GetLastWin32Error()}）");
        return new HandleRef(this, _hwnd);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        ReleasePointerCapture();
        if (_hwnd != IntPtr.Zero)
        {
            DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }
    }

    private static void EnsureClassRegistered()
    {
        lock (ClassLock)
        {
            if (_classRegistered) return;
            // HwndHost が BuildWindowCore 後に子 HWND をサブクラス化して WndProc(オーバーライド) にメッセージを流すため、
            // クラスの WndProc 自体は既定処理（DefWindowProc）で足りる。
            _wndProcHolder = StaticWndProc;

            // 失敗しても致命的ではない（元の「カーソル形状が固着する」不具合に戻るだけ）が、
            // 無言で戻ると気づけないので記録する
            IntPtr arrowCursor = LoadCursor(IntPtr.Zero, IDC_ARROW);
            if (arrowCursor == IntPtr.Zero)
                DiagnosticLog.Write("videoHost",
                    $"標準カーソルの読み込みに失敗（カーソル未設定で続行） Win32 error={Marshal.GetLastWin32Error()}");

            // RegisterClassEx はクラス名の文字列を内部テーブルへコピーするため、登録後は解放してよい。
            IntPtr classNamePtr = Marshal.StringToHGlobalUni(ClassName);
            try
            {
                var wc = new WNDCLASSEX
                {
                    cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                    style = 0x0008, // CS_DBLCLKS
                    lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcHolder),
                    hInstance = GetModuleHandle(null),
                    lpszClassName = classNamePtr,
                    // カーソルを設定しないと（既定の IntPtr.Zero）、この子ウィンドウへ入ったときに
                    // カーソル形状が更新されず、直前に通過した要素（シークバーの Hand 等）の形が固着する。
                    // GPU 経路では映像面がこの子ウィンドウなので、映像上でカーソルが手のマークのままになる
                    hCursor = arrowCursor,
                    // 背景ブラシ無し: スワップチェーンが全面を塗るので WM_ERASEBKGND での塗り潰しを避けてちらつきを防ぐ。
                    hbrBackground = IntPtr.Zero,
                };
                if (RegisterClassEx(ref wc) == 0)
                    throw new InvalidOperationException($"映像ウィンドウクラスの登録に失敗しました（Win32 error={Marshal.GetLastWin32Error()}）");
                _classRegistered = true;
            }
            finally
            {
                Marshal.FreeHGlobal(classNamePtr);
            }
        }
    }

    private static IntPtr StaticWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        => DefWindowProc(hwnd, msg, wParam, lParam);

    internal void ReleasePointerCapture()
    {
        _pointerCaptured=false;
        if(_hwnd!=IntPtr.Zero && GetCapture()==_hwnd) ReleaseCapture();
    }

    protected override IntPtr WndProc(IntPtr hwnd,int msg,IntPtr wParam,IntPtr lParam,ref bool handled)
    {
        try
        {
            GetCursorPos(out var position);
            var point=new Point(position.X,position.Y);
            switch(msg)
            {
                case 0x0201: // WM_LBUTTONDOWN
                    if(PointerInput?.Invoke(VideoPointerKind.Down,point,0)==true)
                    { SetCapture(hwnd); _pointerCaptured=GetCapture()==hwnd; }
                    handled=true;
                    break;
                case 0x0202: // WM_LBUTTONUP
                    PointerInput?.Invoke(VideoPointerKind.Up,point,0);
                    if(_pointerCaptured && GetCapture()==hwnd) ReleaseCapture();
                    _pointerCaptured=false; handled=true;
                    break;
                case 0x0203: // WM_LBUTTONDBLCLK
                    PointerInput?.Invoke(VideoPointerKind.DoubleClick,point,0);
                    handled=true;
                    break;
                case 0x0200 when _pointerCaptured: // WM_MOUSEMOVE
                    PointerInput?.Invoke(VideoPointerKind.Move,point,0);
                    handled=true;
                    break;
                case 0x020A: // WM_MOUSEWHEEL
                    handled=PointerInput?.Invoke(VideoPointerKind.Wheel,point,(short)(wParam.ToInt64()>>16))==true;
                    break;
                case 0x0215: // WM_CAPTURECHANGED
                case 0x001F: // WM_CANCELMODE
                    ReleasePointerCapture();
                    PointerInput?.Invoke(VideoPointerKind.Cancel,point,0);
                    break;
            }
        }
        catch(Exception ex) { DiagnosticLog.WriteFatal("videoHost",$"映像のマウス操作に失敗: {ex}"); handled=true; }
        return handled ? IntPtr.Zero : base.WndProc(hwnd,msg,wParam,lParam,ref handled);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorPoint { public int X,Y; }
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out CursorPoint point);
    [DllImport("user32.dll")]
    private static extern IntPtr SetCapture(IntPtr hwnd);
    [DllImport("user32.dll")]
    private static extern IntPtr GetCapture();
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReleaseCapture();
}
