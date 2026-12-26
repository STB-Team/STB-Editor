using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using StbEditor.Data;

namespace StbEditor.Core;

/// <summary>One cooperating editor owns both the destination and the underlying file until it closes.</summary>
public sealed class TargetLease : IDisposable
{
    private const string Prefix = @"Global\STBEditor.TargetLease.v1.";
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private readonly string _path;
    private readonly (string Path, FileIdentity Directory) _slot;
    private readonly Dictionary<string, EventWaitHandle> _locks = new(Paths);
    private Source? _source;
    private bool _disposed;
    private bool _invalid;

    private TargetLease(string path, (string Path, FileIdentity Directory) slot) => (_path, _slot) = (path, slot);

    /// <summary>Announce support before the GUI loads a project. Keep the handle until shutdown.</summary>
    public static IDisposable RegisterGui()
    {
        using var process = Process.GetCurrentProcess();
        return Take(GuiName(process));
    }

    public static TargetLease Acquire(string path) => AcquireCore(path, null);

    /// <summary>Also require the existence (or absence) observed by the caller when choosing the target.</summary>
    public static TargetLease Acquire(string path, bool expectedNew) => AcquireCore(path, expectedNew);

    private static TargetLease AcquireCore(string path, bool? expectedNew)
    {
        TargetLease? lease = null;
        try
        {
            CheckEditors();
            path = Path.GetFullPath(path);
            var slot = ResolveSlot(path);
            lease = new TargetLease(path, slot);
            lease.LockPath(path);
            lease.LockPath(slot.Path);
            lease._source = OpenSource(path);
            if (expectedNew is { } missing && (lease._source is null) != missing)
                throw new InvalidOperationException("the target's existence changed before it could be selected");
            if (lease._source is { } source)
            {
                lease.LockPath(source.ResolvedPath);
                lease.Lock(source.Identity);
            }
            lease.Verify();
            return lease;
        }
        catch (Exception ex) when (LeaseError(ex))
        {
            lease?.Dispose();
            throw new InvalidOperationException($"Cannot own {path}: {ex.Message}", ex);
        }
    }

    /// <summary>Refuse to use a changed or unverified target; never adopt external changes as a new baseline.</summary>
    public void Verify() => VerifyCore(keepOpen: false);

    /// <summary>Verify and exclude in-place writers until the owner completes its atomic installation.</summary>
    public IDisposable? GuardInstallation()
    {
        // Replacing a final-component symlink would replace the link itself, not the file whose
        // contents were edited. Directory aliases are safe: they resolve to the same slot.
        if (_source is { } source && !Paths.Equals(_slot.Path, source.ResolvedPath))
            throw new InvalidOperationException("save through the canonical destination path, not through a file symlink or short filename");
        return VerifyCore(keepOpen: true);
    }

    private FileStream? VerifyCore(bool keepOpen)
    {
        EnsureValid();
        Source? current = null;
        try
        {
            CheckEditors();
            CheckSlot();
            current = OpenSource(_path, denyWrite: true);
            if ((_source is null) != (current is null) || _source is not null &&
                (current!.Identity != _source.Identity || current.Hash != _source.Hash ||
                 !Paths.Equals(current.ResolvedPath, _source.ResolvedPath)))
                throw new InvalidOperationException("the source changed externally; reload before editing or saving it");
            if (keepOpen && current is not null)
            {
                var stream = current.Stream;
                current = null;
                return stream;
            }
            return null;
        }
        catch (Exception ex) when (LeaseError(ex))
        {
            _invalid = true;
            throw new InvalidOperationException($"Cannot verify ownership of {_path}: {ex.Message}", ex);
        }
        finally { current?.Stream.Dispose(); }
    }

    public void Rebind() => Rebind(null);

    /// <summary>Adopt the owner's replacement while retaining the path lock and verifying the installed bytes.</summary>
    public void Rebind(string? expectedHash)
    {
        EnsureValid();
        Source? next = null;
        Source? previous = null;
        try
        {
            CheckEditors();
            CheckSlot();
            next = OpenSource(_path) ?? throw new InvalidOperationException("the installed file is missing");
            if (expectedHash is not null && !Paths.Equals(next.Hash, expectedHash))
                throw new InvalidOperationException("the installed file does not match the saved bytes");
            LockPath(next.ResolvedPath);
            Lock(next.Identity);
            previous = _source;
            _source = next;
            next = null;
            Verify();
            if (previous is not null && previous.Identity != _source.Identity) Unlock(previous.Identity);
        }
        catch (Exception ex) when (LeaseError(ex))
        {
            _invalid = true;
            throw new InvalidOperationException($"Cannot rebind ownership of {_path}: {ex.Message}", ex);
        }
        finally
        {
            next?.Stream.Dispose();
            previous?.Stream.Dispose();
        }
    }

    /// <summary>Keep ownership, but disallow another edit or installation after a failed reload.</summary>
    public void Invalidate() => _invalid = true;

    private void EnsureValid()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_invalid) throw new InvalidOperationException("ownership could not be verified; reload before editing or saving this target");
    }

    private void CheckSlot()
    {
        var slot = ResolveSlot(_path);
        if (!Paths.Equals(_slot.Path, slot.Path) || _slot.Directory != slot.Directory)
            throw new InvalidOperationException("the destination directory changed");
    }

    private static void CheckEditors()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("target ownership requires Windows");
        var editors = Process.GetProcessesByName("STBEditor");
        try
        {
            foreach (var editor in editors)
            {
                if (editor.HasExited) continue;
                if (!EventWaitHandle.TryOpenExisting(Prefix + GuiName(editor), out var marker))
                    throw new InvalidOperationException($"STBEditor process {editor.Id} does not advertise target ownership; close the older editor or wait for startup to finish");
                marker.Dispose();
            }
        }
        finally { foreach (var editor in editors) editor.Dispose(); }
    }

    private static string GuiName(Process process) => $"gui.{process.Id}.{process.StartTime.ToUniversalTime().Ticks}";
    private void LockPath(string path) => Lock("path." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant()))));
    private void Lock(string name)
    {
        if (_locks.ContainsKey(name)) return;
        var handle = Take(name);
        _locks.Add(name, handle);
    }

    private static EventWaitHandle Take(string name)
    {
        // Exclusive by existence, not signal state or thread ownership. Windows releases the last
        // handle even after process termination, and separate state directories cannot bypass it.
        var handle = new EventWaitHandle(false, EventResetMode.ManualReset, Prefix + name, out var created);
        if (created) return handle;
        handle.Dispose();
        throw new InvalidOperationException("another editor owns this target or alias");
    }

    private void Unlock(string name)
    {
        if (_locks.Remove(name, out var handle)) handle.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _source?.Stream.Dispose();
        foreach (var handle in _locks.Values) handle.Dispose();
        _locks.Clear();
    }

    private sealed record Source(FileStream Stream, string ResolvedPath, string Identity, string Hash);

    private static Source? OpenSource(string path, bool denyWrite = false)
    {
        FileStream stream;
        try
        {
            var share = denyWrite ? FileShare.Read | FileShare.Delete : FileShare.ReadWrite | FileShare.Delete;
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, share);
        }
        catch (FileNotFoundException)
        {
            // File.Exists also hides permissions and dangling symlinks. Neither is a free slot.
            try { File.GetAttributes(path); }
            catch (FileNotFoundException) { return null; }
            throw;
        }

        try
        {
            var handle = stream.SafeFileHandle;
            var resolved = FinalPath(handle);
            var id = FileIdentity.Read(handle);
            var volume = resolved[11..resolved.IndexOf('}')].ToUpperInvariant();
            return new Source(stream, resolved, $"file.{volume}.{id.Volume:X16}.{id.High:X16}{id.Low:X16}", Convert.ToHexString(SHA256.HashData(stream)));
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private static (string Path, FileIdentity Directory) ResolveSlot(string path)
    {
        var directory = Path.GetDirectoryName(path) ?? throw new InvalidOperationException("the target needs a parent directory");
        using var handle = CreateFile(directory, 0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero,
            3 /* OPEN_EXISTING */, 0x02000000 /* FILE_FLAG_BACKUP_SEMANTICS */, IntPtr.Zero);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());
        return (Path.Combine(FinalPath(handle), Path.GetFileName(path)), FileIdentity.Read(handle));
    }

    private static string FinalPath(SafeFileHandle handle)
    {
        var buffer = new StringBuilder(512);
        var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 1 /* VOLUME_NAME_GUID */);
        if (length >= buffer.Capacity)
        {
            buffer.EnsureCapacity(checked((int)length + 1));
            length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 1);
        }
        if (length == 0 || length >= buffer.Capacity) throw new Win32Exception(Marshal.GetLastPInvokeError());
        var resolved = buffer.ToString();
        if (!resolved.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase) || !resolved.Contains('}'))
            throw new InvalidOperationException("the filesystem did not return a local volume path");
        return resolved;
    }

    private static bool LeaseError(Exception ex) => ex is IOException or UnauthorizedAccessException or InvalidOperationException
        or Win32Exception or ArgumentException or NotSupportedException;

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint length, uint flags);

}
