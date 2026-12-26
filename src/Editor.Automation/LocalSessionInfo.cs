using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

[assembly: InternalsVisibleTo("PipeTests")]

namespace StbEditor.Automation;

public sealed record SessionInfo(string InstanceId, int Pid);

internal sealed record LocalDescriptor(string InstanceId, int Pid, long StartTime)
{
    internal static string DirectoryPath => Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "STBEditor", "sessions");
    internal static string PipeName(string id) => "STBEditor.Live." + id;
    internal string FilePath(string directory) => Path.Combine(directory, InstanceId + ".json");

    internal void Publish(string directory)
    {
        Directory.CreateDirectory(directory);
        string path = FilePath(directory);
        string pending = path + ".tmp";
        var body = new JsonObject
        {
            ["instance_id"] = InstanceId, ["pid"] = Pid, ["start_time"] = StartTime,
            ["major"] = LocalWire.Major, ["minor"] = LocalWire.Minor, ["mode"] = LocalWire.Mode,
        };
        var file = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (file) file.Write(LocalWire.EncodeJson(body));
            File.Move(pending, path);
        }
        finally { File.Delete(pending); }
    }

    internal static List<LocalDescriptor> Find(string directory, string? instanceId, string executable)
    {
        var matches = new List<LocalDescriptor>();
        if (!Directory.Exists(directory)) return matches;
        foreach (string path in Directory.EnumerateFiles(directory, "*.json"))
        {
            string id = Path.GetFileNameWithoutExtension(path);
            if (!Guid.TryParseExact(id, "N", out Guid guid) || guid.ToString("N") != id
                || (instanceId is not null && instanceId != id)) continue;
            try
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                long size = file.Length;
                if (size is <= 0 or > 4096) continue;
                var bytes = new byte[(int)size];
                file.ReadExactly(bytes);
                if (file.ReadByte() != -1) continue;
                JsonObject body = LocalWire.DecodeJson(bytes);
                if (LocalWire.Field<string>(body, "instance_id") != id || !LocalWire.VersionMatches(body)
                    || LocalWire.Field<string>(body, "mode") != LocalWire.Mode
                    || body["pid"] is not JsonValue pidValue || !pidValue.TryGetValue(out int pid) || pid <= 0
                    || body["start_time"] is not JsonValue timeValue || !timeValue.TryGetValue(out long start) || start <= 0
                    || !LocalWindows.ProcessMatches(pid, start, executable)) continue;
                matches.Add(new(id, pid, start));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        matches.Sort(static (a, b) => string.CompareOrdinal(a.InstanceId, b.InstanceId));
        return matches;
    }
}

internal static partial class LocalWindows
{
    internal static SafePipeHandle CreatePipe(string name, bool first, int maxInstances)
    {
        using var identity = WindowsIdentity.GetCurrent();
        string sid = identity.User?.Value ?? throw new IOException("Cannot identify the Windows user for the local pipe.");
        if (!ConvertStringSecurityDescriptorToSecurityDescriptor($"O:{sid}D:P(A;;GA;;;{sid})", 1, out nint descriptor, 0))
            throw Error("create local pipe ACL");
        try
        {
            const uint duplex = 3, overlapped = 0x40000000, firstInstance = 0x00080000, rejectRemote = 8;
            var attributes = new SecurityAttributes { Size = Marshal.SizeOf<SecurityAttributes>(), Descriptor = descriptor };
            SafePipeHandle handle = CreateNamedPipe(@"\\.\pipe\" + name, duplex | overlapped | (first ? firstInstance : 0),
                rejectRemote, (uint)maxInstances, 65536, 65536, 0, ref attributes);
            if (!handle.IsInvalid) return handle;
            IOException error = Error("create local pipe");
            handle.Dispose();
            throw error;
        }
        finally { _ = LocalFree(descriptor); }
    }

    internal static int ServerPid(SafePipeHandle pipe) => GetNamedPipeServerProcessId(pipe, out int pid)
        ? pid : throw Error("identify local pipe server");

    internal static long CurrentStartTime()
    {
        using SafeProcessHandle process = OpenProcess(0x1000, false, Environment.ProcessId);
        return GetProcessTimes(process, out long start, out _, out _, out _) ? start : throw Error("read process start time");
    }

    internal static unsafe bool ProcessMatches(int pid, long start, string executable)
    {
        const uint queryLimitedInformation = 0x1000, synchronize = 0x100000, waitTimeout = 258;
        using SafeProcessHandle process = OpenProcess(queryLimitedInformation | synchronize, false, pid);
        if (process.IsInvalid || WaitForSingleObject(process, 0) != waitTimeout
            || !GetProcessTimes(process, out long actualStart, out _, out _, out _) || start != actualStart) return false;
        int length = 260;
        char* path = stackalloc char[length];
        string image;
        if (QueryFullProcessImageName(process, 0, path, ref length)) image = new string(path, 0, length);
        else
        {
            if (Marshal.GetLastPInvokeError() != 122) return false;
            var longPath = new char[32768];
            length = longPath.Length;
            fixed (char* buffer = longPath)
                if (!QueryFullProcessImageName(process, 0, buffer, ref length)) return false;
            image = new string(longPath, 0, length);
        }
        if (!string.Equals(image, executable, StringComparison.Ordinal))
        {
            // Resolve aliases and casing through the filesystem, then compare ordinally: Windows also
            // supports case-sensitive directories in which case-folded names can designate different files.
            if (!string.Equals(FinalPath(image), FinalPath(executable), StringComparison.Ordinal)) return false;
        }
        return WaitForSingleObject(process, 0) == waitTimeout;
    }

    private static unsafe string FinalPath(string path)
    {
        using SafeFileHandle file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        char* normal = stackalloc char[260];
        uint length = GetFinalPathNameByHandle(file, normal, 260, 0);
        if (length == 0) throw Error("resolve executable path");
        if (length < 260) return new string(normal, 0, (int)length);
        var longPath = new char[length];
        fixed (char* buffer = longPath)
        {
            uint actual = GetFinalPathNameByHandle(file, buffer, length, 0);
            if (actual == 0 || actual >= length) throw Error("resolve executable path");
            return new string(buffer, 0, (int)actual);
        }
    }

    private static IOException Error(string action)
    {
        var cause = new Win32Exception(Marshal.GetLastPInvokeError());
        return new IOException($"Cannot {action}: {cause.Message}", cause);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        internal int Size;
        internal nint Descriptor;
        internal int Inherit;
    }

    [LibraryImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW", SetLastError = true,
        StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ConvertStringSecurityDescriptorToSecurityDescriptor(string sddl, uint revision,
        out nint descriptor, nint size);

    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(nint memory);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateNamedPipeW", SetLastError = true,
        StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafePipeHandle CreateNamedPipe(string name, uint access, uint mode, uint instances,
        uint outputBuffer, uint inputBuffer, uint timeout, ref SecurityAttributes attributes);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out int pid);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit,
        out long kernel, out long user);

    [LibraryImport("kernel32.dll")]
    private static partial uint WaitForSingleObject(SafeProcessHandle handle, uint timeout);

    [LibraryImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, char* path,
        ref int length);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    private static unsafe partial uint GetFinalPathNameByHandle(SafeFileHandle file, char* path, uint length, uint flags);
}
