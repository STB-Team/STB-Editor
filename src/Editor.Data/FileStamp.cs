using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace StbEditor.Data;

/// <summary>Lightweight identity and change stamp for the exact file opened by a workspace.</summary>
public readonly record struct FileStamp(FileIdentity Identity, long Length, long ChangeTime, long LastWriteTime)
{
    public static FileStamp Read(string path)
    {
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Read(handle);
    }

    public static FileStamp Read(SafeFileHandle handle)
    {
        var identity = FileIdentity.Read(handle);
        if (!GetFileInformationByHandleEx(handle, 0 /* FileBasicInfo */, out var basic, (uint)Marshal.SizeOf<BasicInfo>()))
            throw new IOException("Cannot read the file change stamp", new Win32Exception(Marshal.GetLastPInvokeError()));
        return new FileStamp(identity, RandomAccess.GetLength(handle), basic.Changed, basic.Written);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo
    {
        public long Created, Accessed, Written, Changed;
        public uint Attributes;
    }

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass, out BasicInfo information, uint length);
}

/// <summary>Windows volume serial and 128-bit file ID, shared by every hard link to a file.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct FileIdentity(ulong Volume, ulong Low, ulong High)
{
    public static FileIdentity Read(SafeFileHandle handle)
    {
        if (!OperatingSystem.IsWindows()) throw new IOException("Physical file identity requires Windows");
        if (!GetFileInformationByHandleEx(handle, 18 /* FileIdInfo */, out var id, (uint)Marshal.SizeOf<FileIdentity>()))
            throw new IOException("Cannot read the physical file identity", new Win32Exception(Marshal.GetLastPInvokeError()));
        if (id.Low == 0 && id.High == 0) throw new IOException("The filesystem did not return a physical file identity");
        return id;
    }

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass, out FileIdentity information, uint length);
}
