using System.Runtime.InteropServices;
using System.Text;

namespace MultiTrackPlayer.Engine.Rendering;

internal static unsafe class GpuShaderCompiler
{
    public static byte[] Compile(string shader, string entry, string target)
    {
        byte[] source = Encoding.UTF8.GetBytes(shader);
        int hr = D3DCompile(source, (nuint)source.Length, null, IntPtr.Zero, IntPtr.Zero, entry, target,
            0x8000, 0, out var code, out var errors);
        try
        {
            if (hr < 0) throw new InvalidOperationException("映像シェーダーのコンパイル失敗: " +
                (errors == IntPtr.Zero ? hr.ToString("X") : Marshal.PtrToStringAnsi(GetPointer(errors))));
            byte[] bytes = new byte[checked((int)GetSize(code))];
            Marshal.Copy(GetPointer(code), bytes, 0, bytes.Length);
            return bytes;
        }
        finally { if (code != IntPtr.Zero) Marshal.Release(code); if (errors != IntPtr.Zero) Marshal.Release(errors); }
    }

    private static IntPtr GetPointer(IntPtr blob) => ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr>)(*(IntPtr**)blob)[3])(blob);
    private static nuint GetSize(IntPtr blob) => ((delegate* unmanaged[Stdcall]<IntPtr, nuint>)(*(IntPtr**)blob)[4])(blob);
    [DllImport("d3dcompiler_47.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
    private static extern int D3DCompile(byte[] source, nuint length, string? name, IntPtr defines, IntPtr include,
        string entry, string target, uint flags, uint effectFlags, out IntPtr code, out IntPtr errors);
}
