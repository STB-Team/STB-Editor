using System.Security.Cryptography;
using System.Text;
using StbEditor.Data;

namespace StbEditor.Cli;

/// <summary>Identity of the profile inputs and winning files, not a second index of game records.</summary>
internal sealed class HeadlessInputs(GameInstall game, IReadOnlyList<PluginLocation> locations,
    IReadOnlyDictionary<string, HeadlessInputs.InputFile?> files)
{
    public GameInstall Game { get; } = game;
    private IReadOnlyList<PluginLocation> Locations { get; } = locations;
    private IReadOnlyDictionary<string, InputFile?> Files { get; } = files;

    internal readonly record struct InputFile(long Length, DateTime WriteTime, DateTime CreationTime, FileStamp? Native, string? Digest)
    {
        public static InputFile? Read(string path, bool hashContents)
        {
            try
            {
                using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                FileStamp? native = null;
                if (OperatingSystem.IsWindows())
                    try { native = FileStamp.Read(handle); }
                    catch (IOException)
                    {
                        // Read-only snapshots also work on volumes without a usable native identity.
                        // This never participates in the write lease's ownership checks.
                    }
                using var stream = hashContents ? new FileStream(handle, FileAccess.Read) : null;
                var digest = stream is null ? null : Convert.ToHexString(SHA256.HashData(stream));
                if (native is { } stamp) return new InputFile(stamp.Length, default, default, stamp, digest);
                var info = new FileInfo(path);
                return new InputFile(info.Length, info.LastWriteTimeUtc, info.CreationTimeUtc, null, digest);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return null;
            }
        }
    }

    public static HeadlessInputs Capture(string gamePath, string? mo2Path, string? profile)
    {
        var game = GameInstall.Detect(gamePath, mo2Path, profile);
        var mo2 = game.Mo2;
        if (mo2 is not null && !Directory.Exists(mo2.ProfileFolder))
            throw new DirectoryNotFoundException($"MO2 profile does not exist: {mo2.ProfileFolder}");
        if (profile is not null && mo2 is null)
            throw new DirectoryNotFoundException("an MO2 instance is required to select a profile");

        var files = new Dictionary<string, InputFile?>(StringComparer.OrdinalIgnoreCase);
        void Stamp(string path, bool hashContents = false)
        {
            if (!files.ContainsKey(path)) files.Add(path, InputFile.Read(path, hashContents));
        }

        Stamp(game.ExePath);
        Stamp(game.SkyrimIni, true);
        Stamp(Path.Combine(game.IniFolder, "SkyrimPrefs.ini"), true);
        Stamp(Path.Combine(game.GameFolder, game.IsVr ? "SkyrimVR.ccc" : "Skyrim.ccc"), true);
        if (mo2 is not null)
        {
            if (profile is null) Stamp(Path.Combine(mo2.Folder, "ModOrganizer.ini"), true);
            Stamp(Path.Combine(mo2.ProfileFolder, "settings.ini"), true);
            Stamp(mo2.PluginsTxt, true);
            Stamp(mo2.LoadOrderTxt, true);
            Stamp(Path.Combine(mo2.ProfileFolder, "modlist.txt"), true);
            Stamp(mo2.ModlistTxt, true);
        }
        else Stamp(Path.Combine(game.AppDataFolder, "plugins.txt"), true);

        var locations = LoadOrderReader.Read(game);
        var pluginFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { game.DataFolder };
        var pluginNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var plugin in locations)
        {
            if (!plugin.Enabled || !plugin.Exists) continue;
            Stamp(plugin.Path);
            pluginFolders.Add(plugin.SourceFolder);
            pluginNames.Add(Path.GetFileNameWithoutExtension(plugin.Name));
        }

        // The record overlays may load localized names from loose Strings or neighboring BSAs.
        foreach (var folder in pluginFolders)
            if (Directory.Exists(folder))
                foreach (var archive in Directory.EnumerateFiles(folder, "*.bsa"))
                    Stamp(archive);

        var stringFolders = new HashSet<string>(pluginFolders, StringComparer.OrdinalIgnoreCase);
        if (mo2 is not null) stringFolders.UnionWith(mo2.EnabledModFolders());
        foreach (var folder in stringFolders)
        {
            var strings = Path.Combine(folder, "Strings");
            if (!Directory.Exists(strings)) continue;
            foreach (var file in Directory.EnumerateFiles(strings, "*.*strings"))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                var language = name.LastIndexOf('_');
                if (language > 0 && pluginNames.Contains(name[..language])) Stamp(file);
            }
        }
        return new HeadlessInputs(game, locations, files);
    }

    public void Verify(HeadlessInputs current, Workspace? opened = null)
    {
        if (Game.Release != current.Game.Release || Game.Language != current.Game.Language || Game.ExeVersion != current.Game.ExeVersion
            || Game.HasBees != current.Game.HasBees || Game.Mo2?.Folder != current.Game.Mo2?.Folder
            || Game.Mo2?.ProfileName != current.Game.Mo2?.ProfileName || Game.IniFolder != current.Game.IniFolder)
            throw new StaleInputsException("the game or resolved profile changed");
        if (!Locations.SequenceEqual(current.Locations))
            throw new StaleInputsException("the resolved plugin load order or winning paths changed");
        foreach (var (path, old) in Files)
            if (!current.Files.TryGetValue(path, out var actual) || actual != old)
                throw new StaleInputsException($"input changed: {path}");
        if (Files.Count != current.Files.Count)
            throw new StaleInputsException("the set of profile input files changed");

        if (opened is null) return;
        if (!Locations.SequenceEqual(opened.Plugins.Select(p => p.Location)))
            throw new StaleInputsException("the load order changed while opening the workspace");
        foreach (var plugin in opened.Active)
            if (plugin.LoadedStamp is { } stamp && Files[plugin.Location.Path]?.Native is { } before && stamp != before)
                throw new StaleInputsException($"plugin changed while opening the workspace: {plugin.Location.Path}");
    }

    public string CacheKey()
    {
        var identity = new StringBuilder().Append(Game.Release).Append('\n').Append(Game.Language).Append('\n');
        foreach (var (path, stamp) in Files.OrderBy(file => file.Key, StringComparer.OrdinalIgnoreCase))
            identity.Append(path).Append('|').Append(stamp?.Length).Append('|').Append(stamp?.WriteTime.Ticks).Append('|')
                .Append(stamp?.CreationTime.Ticks).Append('|').Append(stamp?.Native).Append('|').Append(stamp?.Digest).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity.ToString())));
    }
}
