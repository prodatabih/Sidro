using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Windows;

namespace Sidro.Tray.Services;

public sealed record DroppedPayload(string FileName, byte[] Content, string SourceApp);

/// <summary>
/// Extracts dropped files from both standard FileDrop (New Outlook, Explorer, Thunderbird)
/// and Outlook Classic OLE virtual file streams (FileGroupDescriptorW + FileContents).
/// Supports dragging 1 or multiple emails simultaneously directly from memory.
/// </summary>
public static class OutlookOleDropHelper
{
    private const string FormatFileGroupDescriptorW = "FileGroupDescriptorW";
    private const string FormatFileGroupDescriptorA = "FileGroupDescriptor";
    private const string FormatFileContents = "FileContents";

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern UIntPtr GlobalSize(IntPtr hMem);

    [DllImport("ole32.dll")]
    private static extern void ReleaseStgMedium(ref STGMEDIUM pmedium);

    [DllImport("ole32.dll")]
    private static extern int CreateILockBytesOnHGlobal(IntPtr hGlobal, bool fDeleteOnRelease, out ILockBytes ppLkbyt);

    [DllImport("ole32.dll")]
    private static extern int StgCreateDocfileOnILockBytes(ILockBytes plkbyt, uint grfMode, uint reserved, out IStorage ppstgOpen);

    [DllImport("ole32.dll")]
    private static extern int GetHGlobalFromILockBytes(ILockBytes pLkbyt, out IntPtr phglobal);

    private const uint StgmCreate = 0x00001000;
    private const uint StgmReadWrite = 0x00000002;
    private const uint StgmShareExclusive = 0x00000010;

    public static bool CanAccept(System.Windows.IDataObject data)
    {
        return data.GetDataPresent(System.Windows.DataFormats.FileDrop) ||
               data.GetDataPresent(FormatFileGroupDescriptorW) ||
               data.GetDataPresent(FormatFileGroupDescriptorA);
    }

    public static List<DroppedPayload> ExtractPayloads(System.Windows.IDataObject wpfData)
    {
        var results = new List<DroppedPayload>();

        // 1. Standard OS file drop (Explorer, New Outlook, Thunderbird, saved .eml/.msg/.pdf)
        if (wpfData.GetDataPresent(System.Windows.DataFormats.FileDrop) &&
            wpfData.GetData(System.Windows.DataFormats.FileDrop) is string[] paths &&
            paths.Length > 0)
        {
            foreach (var path in paths)
            {
                if (!File.Exists(path)) continue;
                var bytes = File.ReadAllBytes(path);
                results.Add(new DroppedPayload(Path.GetFileName(path), bytes, "file"));
            }
            return results;
        }

        // 2. Outlook Classic OLE FileGroupDescriptorW + FileContents (in-memory .msg streams)
        var isUnicode = wpfData.GetDataPresent(FormatFileGroupDescriptorW);
        var descriptorFormat = isUnicode ? FormatFileGroupDescriptorW : FormatFileGroupDescriptorA;
        if (!wpfData.GetDataPresent(descriptorFormat))
            return results;

        var descriptorStream = wpfData.GetData(descriptorFormat) as MemoryStream;
        if (descriptorStream == null)
            return results;

        var fileNames = ReadFileGroupDescriptorNames(descriptorStream.ToArray(), isUnicode);
        if (fileNames.Count == 0)
            return results;

        // Access underlying COM IDataObject so we can index lindex = 0..N-1 for multiple dragged Outlook emails
        var comData = wpfData as System.Runtime.InteropServices.ComTypes.IDataObject;
        if (comData == null)
        {
            // Fallback single-item extraction through WPF IDataObject
            if (wpfData.GetData(FormatFileContents) is MemoryStream singleMs)
            {
                results.Add(new DroppedPayload(fileNames[0], singleMs.ToArray(), "outlook"));
            }
            return results;
        }

        var cfFileContents = (short)System.Windows.DataFormats.GetDataFormat(FormatFileContents).Id;

        for (var i = 0; i < fileNames.Count; i++)
        {
            var bytes = ExtractIndexedFileContents(comData, cfFileContents, i);
            if (bytes is { Length: > 0 })
            {
                results.Add(new DroppedPayload(fileNames[i], bytes, "outlook"));
            }
        }

        return results;
    }

    private static List<string> ReadFileGroupDescriptorNames(byte[] buffer, bool unicode)
    {
        var names = new List<string>();
        if (buffer.Length < 4) return names;

        var count = BitConverter.ToInt32(buffer, 0);
        // FILEDESCRIPTORW = 592 bytes (cFileName starts at offset 72, length 520 bytes = 260 UTF-16 chars)
        // FILEDESCRIPTORA = 332 bytes (cFileName starts at offset 72, length 260 bytes)
        var structSize = unicode ? 592 : 332;
        var nameOffset = 72;
        var nameByteLen = unicode ? 520 : 260;

        for (var i = 0; i < count; i++)
        {
            var baseOffset = 4 + i * structSize;
            if (baseOffset + structSize > buffer.Length) break;

            var rawName = unicode
                ? System.Text.Encoding.Unicode.GetString(buffer, baseOffset + nameOffset, nameByteLen)
                : System.Text.Encoding.Default.GetString(buffer, baseOffset + nameOffset, nameByteLen);

            var nullIdx = rawName.IndexOf('\0');
            var clean = (nullIdx >= 0 ? rawName[..nullIdx] : rawName).Trim();
            if (string.IsNullOrEmpty(clean)) clean = $"outlook_{i + 1}.msg";
            names.Add(clean);
        }

        return names;
    }

    private static byte[]? ExtractIndexedFileContents(
        System.Runtime.InteropServices.ComTypes.IDataObject comData,
        short cfFileContents,
        int index)
    {
        var formatEtc = new FORMATETC
        {
            cfFormat = cfFileContents,
            ptd = IntPtr.Zero,
            dwAspect = DVASPECT.DVASPECT_CONTENT,
            lindex = index,
            tymed = TYMED.TYMED_ISTREAM | TYMED.TYMED_ISTORAGE | TYMED.TYMED_HGLOBAL
        };

        comData.GetData(ref formatEtc, out var medium);
        try
        {
            if (medium.tymed == TYMED.TYMED_ISTREAM && medium.unionmember != IntPtr.Zero)
            {
                var stream = (IStream)Marshal.GetObjectForIUnknown(medium.unionmember);
                try
                {
                    return ReadComStream(stream);
                }
                finally
                {
                    Marshal.ReleaseComObject(stream);
                }
            }

            if (medium.tymed == TYMED.TYMED_ISTORAGE && medium.unionmember != IntPtr.Zero)
            {
                var sourceStorage = (IStorage)Marshal.GetObjectForIUnknown(medium.unionmember);
                try
                {
                    return CopyComStorageToBytes(sourceStorage);
                }
                finally
                {
                    Marshal.ReleaseComObject(sourceStorage);
                }
            }

            if (medium.tymed == TYMED.TYMED_HGLOBAL && medium.unionmember != IntPtr.Zero)
            {
                return ReadHGlobal(medium.unionmember);
            }
        }
        finally
        {
            ReleaseStgMedium(ref medium);
        }

        return null;
    }

    private static byte[] ReadComStream(IStream stream)
    {
        stream.Stat(out var stat, 1 /* STATFLAG_NONAME */);
        var total = stat.cbSize;
        using var ms = new MemoryStream(total > 0 && total < int.MaxValue ? (int)total : 65536);

        var buf = new byte[65536];
        var bytesReadPtr = Marshal.AllocCoTaskMem(sizeof(int));
        try
        {
            while (true)
            {
                stream.Read(buf, buf.Length, bytesReadPtr);
                var read = Marshal.ReadInt32(bytesReadPtr);
                if (read <= 0) break;
                ms.Write(buf, 0, read);
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(bytesReadPtr);
        }

        return ms.ToArray();
    }

    private static byte[]? CopyComStorageToBytes(IStorage source)
    {
        if (CreateILockBytesOnHGlobal(IntPtr.Zero, true, out var lockBytes) != 0)
            return null;

        try
        {
            if (StgCreateDocfileOnILockBytes(lockBytes, StgmCreate | StgmReadWrite | StgmShareExclusive, 0, out var destStorage) != 0)
                return null;

            try
            {
                source.CopyTo(0, IntPtr.Zero, IntPtr.Zero, destStorage);
                destStorage.Commit(0);
            }
            finally
            {
                Marshal.ReleaseComObject(destStorage);
            }

            lockBytes.Flush();
            if (GetHGlobalFromILockBytes(lockBytes, out var hGlobal) != 0 || hGlobal == IntPtr.Zero)
                return null;

            return ReadHGlobal(hGlobal);
        }
        finally
        {
            Marshal.ReleaseComObject(lockBytes);
        }
    }

    private static byte[]? ReadHGlobal(IntPtr hGlobal)
    {
        var size = (int)GlobalSize(hGlobal);
        if (size <= 0) return null;

        var ptr = GlobalLock(hGlobal);
        if (ptr == IntPtr.Zero) return null;

        try
        {
            var data = new byte[size];
            Marshal.Copy(ptr, data, 0, size);
            return data;
        }
        finally
        {
            GlobalUnlock(hGlobal);
        }
    }

    [ComImport]
    [Guid("0000000A-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ILockBytes
    {
        void ReadAt(long ulOffset, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] byte[] pv, int cb, out int pcbRead);
        void WriteAt(long ulOffset, [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] byte[] pv, int cb, out int pcbWritten);
        void Flush();
        void SetSize(long cb);
        void LockRegion(long libOffset, long cb, int dwLockType);
        void UnlockRegion(long libOffset, long cb, int dwLockType);
        void Stat(out STATSTG pstatstg, int grfStatFlag);
    }

    [ComImport]
    [Guid("0000000B-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IStorage
    {
        void CreateStream(string pwcsName, uint grfMode, uint reserved1, uint reserved2, out IStream ppstm);
        void OpenStream(string pwcsName, IntPtr reserved1, uint grfMode, uint reserved2, out IStream ppstm);
        void CreateStorage(string pwcsName, uint grfMode, uint reserved1, uint reserved2, out IStorage ppstg);
        void OpenStorage(string pwcsName, IStorage pstgPriority, uint grfMode, IntPtr snbExclude, uint reserved, out IStorage ppstg);
        void CopyTo(uint ciidExclude, IntPtr rgiidExclude, IntPtr snbExclude, IStorage pstgDest);
        void MoveElementTo(string pwcsName, IStorage pstgDest, string pwcsNewName, uint grfFlags);
        void Commit(uint grfCommitFlags);
        void Revert();
        void EnumElements(uint reserved1, IntPtr reserved2, uint reserved3, out IntPtr ppenum);
        void DestroyElement(string pwcsName);
        void RenameElement(string pwcsOldName, string pwcsNewName);
        void SetElementTimes(string pwcsName, ref System.Runtime.InteropServices.ComTypes.FILETIME pctime, ref System.Runtime.InteropServices.ComTypes.FILETIME patime, ref System.Runtime.InteropServices.ComTypes.FILETIME pmtime);
        void SetClass(ref Guid clsid);
        void SetStateBits(uint grfStateBits, uint grfMask);
        void Stat(out STATSTG pstatstg, uint grfStatFlag);
    }
}
