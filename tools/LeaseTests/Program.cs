using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using StbEditor.Core;
using StbEditor.Data;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args is ["--legacy"]) return Hold();
        if (args is ["--gui", var target]) return Own(target, gui: true);
        if (args is ["--owner", var path]) return Own(path, gui: false);
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("lease tests require Windows");

        var scratch = args.Length == 0 ? Directory.CreateTempSubdirectory("stb-lease-tests-").FullName
            : Directory.CreateDirectory(Path.Combine(args[0], $"lease-{Guid.NewGuid():N}")).FullName;
        try
        {
            var testHost = Path.Combine(AppContext.BaseDirectory, "LeaseTests.exe");
            // Run a real process with the original GUI image name, independent of any installed editor.
            var guiFolder = Directory.CreateDirectory(Path.Combine(scratch, "gui")).FullName;
            foreach (var file in Directory.EnumerateFiles(AppContext.BaseDirectory))
            {
                var name = Path.GetFileName(file);
                File.Copy(file, Path.Combine(guiFolder, name == "LeaseTests.exe" ? "STBEditor.exe" : name));
            }
            var guiHost = Path.Combine(guiFolder, "STBEditor.exe");
            var original = Path.Combine(scratch, "target.esp");
            var alias = Path.Combine(scratch, "alias.esp");
            File.WriteAllText(original, "original");
            Link(alias, original);

            using (var headless = TargetLease.Acquire(original, expectedNew: false))
            {
                Reject(() => TargetLease.Acquire(alias), "owns this target");
                using var gui = Start(guiHost, "--gui", alias);
                try
                {
                    Check(ReadLine(gui).Contains("owns this target", StringComparison.Ordinal), "a GUI alias must not acquire a headless target");
                    Finish(gui, expectedCode: 2);
                }
                finally { Stop(gui); }
                headless.Verify();
            }

            using (var gui = Start(guiHost, "--gui", alias))
            {
                try
                {
                    Check(ReadLine(gui) == "ready", "GUI did not acquire the target alias");
                    Reject(() => TargetLease.Acquire(original), "owns this target");
                }
                finally { Stop(gui); }
            }

            using (var owner = Start(testHost, "--owner", original))
            {
                try
                {
                    Check(ReadLine(owner) == "ready", "child did not acquire its lease");
                    Reject(() => TargetLease.Acquire(alias), "owns this target");
                }
                finally { Stop(owner); } // no managed disposal: kernel handles must be released on termination
            }
            using (var reclaimed = TargetLease.Acquire(alias)) reclaimed.Verify();

            using (var legacy = Start(guiHost, "--legacy"))
            {
                try
                {
                    Check(ReadLine(legacy) == "ready", "legacy GUI did not start");
                    Reject(() => TargetLease.Acquire(original), "does not advertise target ownership");
                }
                finally { Stop(legacy); }
            }
            using (var lease = TargetLease.Acquire(original))
            using (var legacy = Start(guiHost, "--legacy"))
            {
                try
                {
                    Check(ReadLine(legacy) == "ready", "legacy GUI did not start after acquisition");
                    Reject(lease.Verify, "does not advertise target ownership");
                }
                finally { Stop(legacy); }
            }

            var replacement = Path.Combine(scratch, "replacement.esp");
            var newAlias = Path.Combine(scratch, "new-alias.esp");
            File.WriteAllText(replacement, "owner's prepared save");
            using (var owner = TargetLease.Acquire(original))
            {
                using (owner.GuardInstallation()) File.Replace(replacement, original, null);
                Reject(() => TargetLease.Acquire(original), "owns this target");
                owner.Rebind(Hash(original));
                Link(newAlias, original);
                Reject(() => TargetLease.Acquire(newAlias), "owns this target");
                using (TargetLease.Acquire(alias)) { } // the old physical identity is no longer claimed
                owner.Verify();
            }
            Check(File.ReadAllText(alias) == "original" && File.ReadAllText(original) == "owner's prepared save",
                "replacement incorrectly changed which file the old hard link names");

            var written = File.GetLastWriteTimeUtc(original);
            using (var owner = TargetLease.Acquire(original))
            {
                var loaded = FileStamp.Read(original);
                File.WriteAllText(newAlias, "other's prepared save");
                File.SetLastWriteTimeUtc(original, written);
                Check(FileStamp.Read(original) != loaded, "same-size write with restored timestamp went unnoticed by the load stamp");
                Reject(owner.Verify, "changed externally");
                Reject(() => owner.Rebind(), "could not be verified");
            }
            // Same content is not enough: a foreign rename must not be accepted as our file.
            using (var owner = TargetLease.Acquire(original))
            {
                File.Copy(original, replacement);
                File.Replace(replacement, original, null);
                Reject(owner.Verify, "changed externally");
            }

            var directory = Directory.CreateDirectory(Path.Combine(scratch, "real directory")).FullName;
            var junction = Path.Combine(scratch, "alternate directory");
            using (var cmd = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{junction}\" \"{directory}\"")
                { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true })!)
            {
                Finish(cmd, expectedCode: 0);
            }
            try
            {
                var missing = Path.Combine(directory, "new.esp");
                var sameSlot = Path.Combine(junction, "new.esp");
                using (var owner = TargetLease.Acquire(missing, expectedNew: true))
                {
                    Reject(() => TargetLease.Acquire(sameSlot, expectedNew: true), "owns this target");
                    owner.Verify();
                    File.WriteAllText(missing, "new file");
                    owner.Rebind(Hash(missing));
                    Reject(() => TargetLease.Acquire(sameSlot, expectedNew: false), "owns this target");
                    owner.Verify();
                }
                Reject(() => TargetLease.Acquire(missing, expectedNew: true), "existence changed");

                var externallyCreated = Path.Combine(directory, "external.esp");
                using var pending = TargetLease.Acquire(externallyCreated, expectedNew: true);
                File.WriteAllText(externallyCreated, "not our file");
                Reject(pending.Verify, "changed externally");
            }
            finally { Directory.Delete(junction); }

            Console.WriteLine("Target ownership: aliases, replacement, crash, legacy GUI and external changes passed.");
            return 0;
        }
        finally { Directory.Delete(scratch, recursive: true); }
    }

    private static int Own(string path, bool gui)
    {
        using var marker = gui ? TargetLease.RegisterGui() : null;
        try
        {
            using var lease = TargetLease.Acquire(path);
            return Hold();
        }
        catch (InvalidOperationException ex)
        {
            Console.WriteLine(ex.Message);
            return 2;
        }
    }

    private static int Hold()
    {
        Console.WriteLine("ready");
        Console.ReadLine();
        return 0;
    }

    private static Process Start(string host, params string[] args)
    {
        var start = new ProcessStartInfo(host)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardInput = true, CreateNoWindow = true,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        return Process.Start(start) ?? throw new InvalidOperationException("failed to start lease test child");
    }

    private static string ReadLine(Process process) =>
        process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(8)).GetAwaiter().GetResult()
        ?? throw new InvalidOperationException("lease test child exited without a result");

    private static void Finish(Process process, int expectedCode)
    {
        if (!process.WaitForExit(8000))
        {
            Stop(process);
            throw new InvalidOperationException("lease test child timed out");
        }
        Check(process.ExitCode == expectedCode, $"lease test child exited with {process.ExitCode}, expected {expectedCode}");
    }

    private static void Stop(Process process)
    {
        if (!process.HasExited) process.Kill();
        Check(process.WaitForExit(8000), "lease test child could not be terminated");
    }

    private static void Reject(Func<TargetLease> acquire, string expected) => Reject(() => { using var unexpected = acquire(); }, expected);

    private static void Reject(Action action, string expected)
    {
        try { action(); }
        catch (InvalidOperationException ex) when (ex.Message.Contains(expected, StringComparison.Ordinal)) { return; }
        throw new InvalidOperationException("expected rejection: " + expected);
    }

    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException(message);
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static void Link(string path, string existing)
    {
        if (!CreateHardLink(path, existing, IntPtr.Zero)) throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string path, string existing, IntPtr reserved);
}
