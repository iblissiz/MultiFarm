using System.IO.Compression;
using System.Text.Json;

namespace MultiFarm.Core;

/// <summary>Config, mod library and instances on disk.</summary>
public static class Store
{
    public static readonly string DataRoot =
        Environment.GetEnvironmentVariable("MULTIFARM_HOME") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MultiFarm");

    public static string InstancesDir => Path.Combine(DataRoot, "instances");
    public static string ConfigFile => Path.Combine(DataRoot, "config.json");
    public static string LibraryDir => Config.LibraryPath;

    public static AppConfig Config { get; private set; } = new();

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    // SMAPI's bundled mods, enabled by default in new instances.
    private static readonly string[] DefaultMods = { "ConsoleCommands", "SaveBackup" };

    // ───────────────────────── config ─────────────────────────

    public static void Load()
    {
        MigrateFromOldName();
        Directory.CreateDirectory(DataRoot);
        try
        {
            if (File.Exists(ConfigFile))
                Config = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(ConfigFile)) ?? new();
        }
        catch { Config = new(); }

        if (string.IsNullOrWhiteSpace(Config.LibraryPath))
            Config.LibraryPath = Path.Combine(DataRoot, "library");
        if (!GameLocator.IsValid(Config.GamePath))
            Config.GamePath = GameLocator.Find() ?? Config.GamePath;

        Directory.CreateDirectory(LibraryDir);
        Directory.CreateDirectory(InstancesDir);
        SaveConfig();
    }

    public static void SaveConfig() =>
        File.WriteAllText(ConfigFile, JsonSerializer.Serialize(Config, Json));

    /// <summary>
    /// The app used to be called "Stardew Launcher" and kept its data in %APPDATA%\StardewLauncher.
    /// Move that folder once and repoint every mod link (junctions store absolute paths).
    /// </summary>
    private static void MigrateFromOldName()
    {
        if (Environment.GetEnvironmentVariable("MULTIFARM_HOME") is { Length: > 0 }) return;
        var old = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "StardewLauncher");
        if (!Directory.Exists(old) || Directory.Exists(DataRoot)) return;
        try
        {
            Directory.Move(old, DataRoot);

            var cfgFile = Path.Combine(DataRoot, "config.json");
            if (File.Exists(cfgFile))
            {
                var cfg = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(cfgFile)) ?? new();
                if (cfg.LibraryPath.StartsWith(old, StringComparison.OrdinalIgnoreCase))
                    cfg.LibraryPath = DataRoot + cfg.LibraryPath[old.Length..];
                File.WriteAllText(cfgFile, JsonSerializer.Serialize(cfg, Json));
            }

            var instances = Path.Combine(DataRoot, "instances");
            if (!Directory.Exists(instances)) return;
            foreach (var mods in Directory.GetDirectories(instances).Select(i => Path.Combine(i, "Mods")).Where(Directory.Exists))
                foreach (var link in Directory.GetDirectories(mods).Where(Junction.IsLink))
                {
                    var target = Junction.GetTarget(link);
                    if (target == null || !target.StartsWith(old, StringComparison.OrdinalIgnoreCase)) continue;
                    var newTarget = DataRoot + target[old.Length..];
                    Junction.Remove(link);
                    if (Directory.Exists(newTarget)) Junction.Create(link, newTarget);
                }
        }
        catch (Exception ex)
        {
            try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "MultiFarm-migration.log"), ex + "\n"); } catch { }
        }
    }

    // ───────────────────────── library ─────────────────────────

    public static List<ModFolder> ScanLibrary()
    {
        Directory.CreateDirectory(LibraryDir);
        return Directory.GetDirectories(LibraryDir)
            .Where(d => !ModScanner.IsIgnored(d))
            .Select(d => ModScanner.ScanFolder(d))
            .OrderBy(m => m.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public record ImportResult(List<string> Imported, List<string> Errors);

    /// <summary>Imports .zip files or folders into the library. Returns library folder names.</summary>
    public static ImportResult ImportMods(IEnumerable<string> paths)
    {
        var imported = new List<string>();
        var errors = new List<string>();
        foreach (var path in paths)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    if (!ModScanner.ContainsManifest(path)) { errors.Add($"{Path.GetFileName(path)}: manifest.json bulunamadı"); continue; }
                    imported.Add(CopyIntoLibrary(path, Path.GetFileName(path)));
                }
                else if (IsArchive(path))
                {
                    var tmp = Path.Combine(Path.GetTempPath(), "MultiFarm_" + Guid.NewGuid().ToString("N"));
                    try
                    {
                        ExtractArchive(path, tmp);
                        var found = ImportExtracted(tmp, Path.GetFileNameWithoutExtension(path));
                        if (found.Count == 0) errors.Add($"{Path.GetFileName(path)}: içinde SMAPI modu (manifest.json) yok");
                        imported.AddRange(found);
                    }
                    finally { try { FileUtil.SafeDelete(tmp); } catch { } }
                }
                else
                {
                    errors.Add($"{Path.GetFileName(path)}: desteklenmeyen dosya (.zip, .7z, .rar veya klasör kullanın)");
                }
            }
            catch (Exception ex) { errors.Add($"{Path.GetFileName(path)}: {ex.Message}"); App.LogError(ex); }
        }
        foreach (var e in errors) App.LogError(new Exception("İçe aktarma: " + e));
        return new ImportResult(imported.Distinct().ToList(), errors);
    }

    public static readonly string[] ArchiveExtensions = { ".zip", ".7z", ".rar" };

    /// <summary>Recognises archives by extension or by file signature (some downloads have odd names).</summary>
    public static bool IsArchive(string path)
    {
        if (ArchiveExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)) return true;
        try
        {
            var head = new byte[6];
            using var fs = File.OpenRead(path);
            if (fs.Read(head, 0, 6) < 4) return false;
            return (head[0] == 'P' && head[1] == 'K') ||                                           // zip
                   (head[0] == 'R' && head[1] == 'a' && head[2] == 'r' && head[3] == '!') ||          // rar
                   (head[0] == '7' && head[1] == 'z' && head[2] == 0xBC && head[3] == 0xAF);          // 7z
        }
        catch { return false; }
    }

    /// <summary>
    /// Extracts zip/7z/rar. Tries the built-in extractor first, then 7-Zip (if installed), then Windows' tar (libarchive).
    /// </summary>
    private static void ExtractArchive(string archive, string dest)
    {
        var attempts = new List<string>();
        try { ExtractManaged(archive, dest); return; }
        catch (Exception ex) { attempts.Add("dahili: " + ex.Message); App.LogError(ex); }

        foreach (var (tool, args) in ExternalExtractors(archive, dest))
        {
            try
            {
                if (Directory.Exists(dest)) FileUtil.SafeDelete(dest);
                Directory.CreateDirectory(dest);
                var psi = new System.Diagnostics.ProcessStartInfo(tool, args)
                {
                    CreateNoWindow = true, UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true
                };
                using var p = System.Diagnostics.Process.Start(psi)!;
                p.StandardOutput.ReadToEndAsync();
                var err = p.StandardError.ReadToEnd();
                p.WaitForExit(600_000);
                if (p.ExitCode == 0 && Directory.EnumerateFileSystemEntries(dest).Any()) return;
                attempts.Add($"{Path.GetFileName(tool)}: {err.Trim()} (kod {p.ExitCode})");
            }
            catch (Exception ex) { attempts.Add($"{Path.GetFileName(tool)}: {ex.Message}"); }
        }
        throw new IOException("Arşiv açılamadı.\n" + string.Join("\n", attempts));
    }

    private static IEnumerable<(string Tool, string Args)> ExternalExtractors(string archive, string dest)
    {
        foreach (var pf in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
        {
            var sevenZip = Path.Combine(pf, "7-Zip", "7z.exe");
            if (File.Exists(sevenZip)) { yield return (sevenZip, $"x -y -o\"{dest}\" \"{archive}\""); break; }
        }
        var tar = Path.Combine(Environment.SystemDirectory, "tar.exe");
        if (File.Exists(tar)) yield return (tar, $"-xf \"{archive}\" -C \"{dest}\"");
    }

    private static void ExtractManaged(string archive, string dest)
    {
        Directory.CreateDirectory(dest);
        var root = Path.GetFullPath(dest) + Path.DirectorySeparatorChar;
        using var a = SharpCompress.Archives.ArchiveFactory.Open(archive);
        using var reader = a.ExtractAllEntries();
        while (reader.MoveToNextEntry())
        {
            var e = reader.Entry;
            if (e.IsDirectory || string.IsNullOrEmpty(e.Key)) continue;
            var target = Path.GetFullPath(Path.Combine(dest, e.Key.Replace('/', Path.DirectorySeparatorChar)));
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue; // zip-slip guard
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var fs = File.Create(target);
            reader.WriteEntryTo(fs);
        }
    }

    private static List<string> ImportExtracted(string root, string fallbackName)
    {
        if (File.Exists(Path.Combine(root, "manifest.json")))
        {
            var m = ModScanner.Parse(Path.Combine(root, "manifest.json"));
            var name = m != null && m.Name != "" ? FileUtil.SafeName(m.Name) : fallbackName;
            return new() { CopyIntoLibrary(root, name) };
        }
        var result = new List<string>();
        foreach (var sub in Directory.GetDirectories(root))
            if (!ModScanner.IsIgnored(sub) && ModScanner.ContainsManifest(sub))
                result.Add(CopyIntoLibrary(sub, Path.GetFileName(sub)));
        return result;
    }

    /// <summary>Copies a mod into the library. When updating, the user's config.json files are kept.</summary>
    private static string CopyIntoLibrary(string src, string name)
    {
        // If a library folder already holds the same mod (same UniqueID), update it in place.
        var incoming = ModScanner.ScanFolder(src).Manifests.Select(m => m.UniqueId).Where(id => id != "")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (incoming.Count > 0 && !Directory.Exists(Path.Combine(LibraryDir, name)))
        {
            var existing = ScanLibrary().FirstOrDefault(f => f.Manifests.Any(m => incoming.Contains(m.UniqueId)));
            if (existing != null) name = existing.FolderName;
        }
        var dest = Path.Combine(LibraryDir, name);
        var keep = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(dest))
        {
            foreach (var cfg in Directory.GetFiles(dest, "config.json", SearchOption.AllDirectories))
                keep[Path.GetRelativePath(dest, cfg)] = File.ReadAllBytes(cfg);
            FileUtil.SafeDelete(dest);
        }
        FileUtil.CopyDir(src, dest);
        foreach (var (rel, bytes) in keep)
        {
            var target = Path.Combine(dest, rel);
            if (Directory.Exists(Path.GetDirectoryName(target))) File.WriteAllBytes(target, bytes);
        }
        return name;
    }

    public static void DeleteLibraryMod(string folderName)
    {
        FileUtil.SafeDelete(Path.Combine(LibraryDir, folderName));
        foreach (var inst in LoadInstances())
        {
            var link = Path.Combine(inst.ModsDir, folderName);
            if (Junction.IsLink(link)) Junction.Remove(link);
        }
    }

    /// <summary>Moves the library and repoints all instance links.</summary>
    public static void MoveLibrary(string newPath)
    {
        newPath = Path.GetFullPath(newPath);
        var old = LibraryDir;
        if (string.Equals(old.TrimEnd('\\'), newPath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return;
        Directory.CreateDirectory(newPath);
        foreach (var d in Directory.GetDirectories(old))
        {
            var dest = Path.Combine(newPath, Path.GetFileName(d));
            if (Directory.Exists(dest)) continue;
            if (Path.GetPathRoot(d) == Path.GetPathRoot(dest)) Directory.Move(d, dest);
            else { FileUtil.CopyDir(d, dest); FileUtil.SafeDelete(d); }
        }
        Config.LibraryPath = newPath;
        SaveConfig();
        foreach (var inst in LoadInstances())
        {
            if (!Directory.Exists(inst.ModsDir)) continue;
            foreach (var link in Directory.GetDirectories(inst.ModsDir).Where(Junction.IsLink))
            {
                var name = Path.GetFileName(link);
                Junction.Remove(link);
                var target = Path.Combine(newPath, name);
                if (Directory.Exists(target)) Junction.Create(link, target);
            }
        }
    }

    // ───────────────────────── instances ─────────────────────────

    public static List<Instance> LoadInstances()
    {
        var list = new List<Instance>();
        foreach (var dir in Directory.GetDirectories(InstancesDir))
        {
            var file = Path.Combine(dir, "instance.json");
            if (!File.Exists(file)) continue;
            try
            {
                var data = JsonSerializer.Deserialize<InstanceData>(File.ReadAllText(file)) ?? new();
                var inst = new Instance(Path.GetFileName(dir), dir, data);
                inst.ModCount = GetInstanceMods(inst).Count(kv => kv.Value);
                list.Add(inst);
            }
            catch { /* skip broken instance */ }
        }
        return list.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static void SaveInstance(Instance inst) =>
        File.WriteAllText(inst.DataFile, JsonSerializer.Serialize(inst.Data, Json));

    public static Instance CreateInstance(string name, string? color = null, bool addDefaults = true)
    {
        var baseId = FileUtil.SafeName(name);
        var id = baseId;
        for (int i = 2; Directory.Exists(Path.Combine(InstancesDir, id)); i++) id = $"{baseId} ({i})";
        var dir = Path.Combine(InstancesDir, id);
        Directory.CreateDirectory(Path.Combine(dir, "Mods"));
        var inst = new Instance(id, dir, new InstanceData { Name = name, Color = color ?? RandomColor() });
        SaveInstance(inst);
        if (addDefaults)
            foreach (var m in DefaultMods)
                if (Directory.Exists(Path.Combine(LibraryDir, m))) SetModEnabled(inst, m, true);
        inst.ModCount = GetInstanceMods(inst).Count(kv => kv.Value);
        return inst;
    }

    public static Instance CopyInstance(Instance src, string newName)
    {
        var inst = CreateInstance(newName, src.ColorHex, addDefaults: false);
        inst.Data.Group = src.Data.Group;
        inst.Data.Notes = src.Data.Notes;
        inst.Data.UseSmapi = src.Data.UseSmapi;
        inst.Data.ExtraArgs = src.Data.ExtraArgs;
        SaveInstance(inst);
        if (Directory.Exists(src.ModsDir))
        {
            foreach (var d in Directory.GetDirectories(src.ModsDir))
            {
                var dest = Path.Combine(inst.ModsDir, Path.GetFileName(d));
                if (Junction.IsLink(d))
                {
                    var target = Junction.GetTarget(d);
                    if (target != null && Directory.Exists(target)) Junction.Create(dest, target);
                }
                else FileUtil.CopyDir(d, dest);
            }
        }
        inst.ModCount = src.ModCount;
        return inst;
    }

    public static void DeleteInstance(Instance inst) => FileUtil.SafeDelete(inst.Dir);

    /// <summary>
    /// Mods present in an instance. Key = folder name (without leading '.'), Value = enabled.
    /// Library mods are junctions; local mods are real folders (disabled by a '.' prefix, which SMAPI ignores).
    /// Broken links are cleaned up.
    /// </summary>
    public static Dictionary<string, bool> GetInstanceMods(Instance inst)
    {
        var result = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(inst.ModsDir)) { Directory.CreateDirectory(inst.ModsDir); return result; }
        foreach (var d in Directory.GetDirectories(inst.ModsDir))
        {
            var name = Path.GetFileName(d);
            if (Junction.IsLink(d))
            {
                var target = Junction.GetTarget(d);
                if (target == null || !Directory.Exists(target)) { try { Junction.Remove(d); } catch { } continue; }
                result[name] = true;
            }
            else if (name.StartsWith('.')) result[name[1..]] = false;
            else result[name] = true;
        }
        return result;
    }

    public static bool IsLocalMod(Instance inst, string name)
    {
        var p = Path.Combine(inst.ModsDir, name);
        var hidden = Path.Combine(inst.ModsDir, "." + name);
        return (Directory.Exists(p) && !Junction.IsLink(p)) || Directory.Exists(hidden);
    }

    public static void SetModEnabled(Instance inst, string name, bool enabled)
    {
        Directory.CreateDirectory(inst.ModsDir);
        var link = Path.Combine(inst.ModsDir, name);
        var hidden = Path.Combine(inst.ModsDir, "." + name);

        if (IsLocalMod(inst, name))
        {
            if (enabled && Directory.Exists(hidden) && !Directory.Exists(link)) Directory.Move(hidden, link);
            else if (!enabled && Directory.Exists(link) && !Directory.Exists(hidden)) Directory.Move(link, hidden);
            return;
        }

        if (enabled)
        {
            if (Directory.Exists(link)) return;
            Junction.Create(link, Path.Combine(LibraryDir, name));
        }
        else if (Junction.IsLink(link))
        {
            Junction.Remove(link);
        }
    }

    public static List<ModFolder> ScanLocalMods(Instance inst)
    {
        if (!Directory.Exists(inst.ModsDir)) return new();
        return Directory.GetDirectories(inst.ModsDir)
            .Where(d => !Junction.IsLink(d))
            .Select(d => ModScanner.ScanFolder(d, Path.GetFileName(d).TrimStart('.')))
            .ToList();
    }

    private static readonly string[] Palette =
    {
        "#5DAE48", "#3D8BD9", "#D9822B", "#C0504D", "#8E6CC9", "#2BA59B", "#D4AC0D", "#E0699A", "#6B7A8F", "#A0522D"
    };
    public static IReadOnlyList<string> Colors => Palette;
    private static string RandomColor() => Palette[Random.Shared.Next(Palette.Length)];
}
