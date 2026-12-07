using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using MultiTrackPlayer.Engine.Diagnostics;

namespace MultiTrackPlayer.UI.Interop;

/// <summary>利用者による外部ファイル起動で、復元・前面化・キー入力先をそろえる。</summary>
internal static class FileOpenActivation
{
    public static void Activate(Window window)
    {
        if (!window.IsLoaded) return;
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        // SW_RESTOREなら、最大化から最小化していた場合も最大化へ復元される。
        if (window.WindowState == WindowState.Minimized) ShowWindow(handle, 9);
        if (!SetForegroundWindow(handle) && GetForegroundWindow() != handle)
        {
            DiagnosticLog.Write("focus", "ファイル起動時の前面化がWindowsに拒否された");
            return;
        }
        window.Focus();
        Keyboard.Focus(window);
        SetFocus(handle);
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr handle);
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr handle);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr handle, int command);
}
