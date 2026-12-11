using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace MultiTrackPlayer.Engine.Utilities;

/// <summary>通常権限でUSN履歴を読み、保存時点から改名以外の変更がないことを確認する。</summary>
internal static class FileChangeJournal
{
    internal sealed record Checkpoint(ulong JournalId, long NextUsn);

    internal static Checkpoint? Capture(string path)
    {
        try
        {
            using var volume = OpenVolumeRoot(path);
            return Query(volume, out _);
        }
        catch { return null; }
    }

    internal static bool OnlyRenamed(string path, ulong fileLow, ulong fileHigh, Checkpoint saved)
    {
        try
        {
            using var volume = OpenVolumeRoot(path);
            var current = Query(volume, out long first);
            if (current == null || saved.JournalId != current.JournalId || saved.NextUsn < first ||
                saved.NextUsn > current.NextUsn) return false;
            long cursor = saved.NextUsn;
            var input = new byte[48]; // READ_USN_JOURNAL_DATA_V1, versions 2..3
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(8), uint.MaxValue);
            BinaryPrimitives.WriteUInt64LittleEndian(input.AsSpan(32), saved.JournalId);
            BinaryPrimitives.WriteUInt16LittleEndian(input.AsSpan(40), 2);
            BinaryPrimitives.WriteUInt16LittleEndian(input.AsSpan(42), 3);
            var output = new byte[64 * 1024];
            var timer = Stopwatch.StartNew();
            bool found = false;
            // キャッシュ照合のI/Oを制限する。履歴が多いときは全体ハッシュへ戻す。
            for (int batch = 0; cursor < current.NextUsn && batch < 128 && timer.ElapsedMilliseconds < 50; batch++)
            {
                BinaryPrimitives.WriteInt64LittleEndian(input, cursor);
                if (!DeviceIoControl(volume, 0x000903ab, input, input.Length, output, output.Length, out int count, IntPtr.Zero) || count < 8)
                    return false;
                long next = BinaryPrimitives.ReadInt64LittleEndian(output);
                if (next <= cursor) return false;
                for (int offset = 8; offset < count;)
                {
                    if (count - offset < 8) return false;
                    var record = output.AsSpan(offset, count - offset);
                    int size = BinaryPrimitives.ReadInt32LittleEndian(record);
                    ushort version = BinaryPrimitives.ReadUInt16LittleEndian(record[4..]);
                    int minSize = version == 2 ? 60 : version == 3 ? 76 : int.MaxValue;
                    if (size < minSize || size > record.Length) return false;
                    ulong low = BinaryPrimitives.ReadUInt64LittleEndian(record[8..]);
                    ulong high = version == 3 ? BinaryPrimitives.ReadUInt64LittleEndian(record[16..]) : 0;
                    int usnOffset = version == 2 ? 24 : 40;
                    long usn = BinaryPrimitives.ReadInt64LittleEndian(record[usnOffset..]);
                    if (usn >= cursor && usn < current.NextUsn && low == fileLow && high == fileHigh)
                    {
                        uint reason = BinaryPrimitives.ReadUInt32LittleEndian(record[(usnOffset + 16)..]);
                        // RENAME_OLD_NAME | RENAME_NEW_NAME | CLOSE のみ許可する。
                        if ((reason & ~0x80003000u) != 0) return false;
                        found |= (reason & 0x3000u) != 0;
                    }
                    offset += size;
                }
                cursor = next;
            }
            return cursor >= current.NextUsn && found;
        }
        catch { return false; }
    }

    private static Checkpoint? Query(SafeFileHandle volume, out long first)
    {
        first = 0;
        var output = new byte[80];
        if (volume.IsInvalid || !DeviceIoControl(volume, 0x000900f4, Array.Empty<byte>(), 0,
                output, output.Length, out int count, IntPtr.Zero) || count < 56) return null;
        first = Math.Max(BinaryPrimitives.ReadInt64LittleEndian(output.AsSpan(8)),
            BinaryPrimitives.ReadInt64LittleEndian(output.AsSpan(24)));
        return new(BinaryPrimitives.ReadUInt64LittleEndian(output), BinaryPrimitives.ReadInt64LittleEndian(output.AsSpan(16)));
    }

    private static SafeFileHandle OpenVolumeRoot(string path)
    {
        var root = new StringBuilder(1024);
        if (!OperatingSystem.IsWindows() || !GetVolumePathNameW(Path.GetFullPath(path), root, root.Capacity))
            throw new IOException("変更履歴のボリュームを取得できない");
        var volume = CreateFileW(root.ToString(), 0x80000000, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        try
        {
            // リパースポイント経由で別ボリュームへ開いた場合、別ドライブの履歴を信用しない。
            using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (volume.IsInvalid || !GetFileInformationByHandleEx(volume, 18, out var rootId, 24) ||
                !GetFileInformationByHandleEx(file, 18, out var fileId, 24) || rootId.Volume != fileId.Volume)
                throw new IOException("ファイルと変更履歴のボリュームが一致しない");
            return volume;
        }
        catch { volume.Dispose(); throw; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo { public ulong Volume, Low, High; }
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out FileIdInfo info, uint size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumePathNameW(string path, StringBuilder volumePath, int length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[] input, int inputSize,
        [Out] byte[] output, int outputSize, out int returned, IntPtr overlapped);
}
