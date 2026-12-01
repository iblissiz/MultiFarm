using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace MultiFarm.Core;

public static class GameLocator
{
    public static bool IsValid(string? path) =>
        !string.IsNullOrWhiteSpace(path) && File.Exists(Path.Combine(path, "Stardew Valley.dll"));

    public static bool HasSmapi(string path) => File.Exists(Path.Combine(path, "StardewModdingAPI.exe"));

    public static string? Find()
    {
        var candidates = new List<string>();
        try
        {
            var steam = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string;
            if (steam != null)
            {
                steam = steam.Replace('/', '\\');
                candidates.Add(Path.Combine(steam, @"steamapps\common\Stardew Valley"));
                var vdf = Path.Combine(steam, @"steamapps\libraryfolders.vdf");
                if (File.Exists(vdf))
                    foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
                        candidates.Add(Path.Combine(m.Groups[1].Value.Replace(@"\\", @"\"), @"steamapps\common\Stardew Valley"));
            }
        }
        catch { }
        candidates.AddRange(new[]
        {
            @"C:\Program Files (x86)\Steam\steamapps\common\Stardew Valley",
            @"C:\Program Files\Steam\steamapps\common\Stardew Valley",
            @"C:\GOG Games\Stardew Valley",
            @"C:\Program Files (x86)\GOG Galaxy\Games\Stardew Valley",
            @"C:\Program Files\ModifiableWindowsApps\Stardew Valley",
        });
        return candidates.FirstOrDefault(IsValid);
    }

    public static string Version(string path, string file)
    {
        try
        {
            var v = FileVersionInfo.GetVersionInfo(Path.Combine(path, file));
            var s = v.ProductVersion ?? v.FileVersion ?? "?";
            var cut = s.IndexOfAny(new[] { '+', ',', ' ' });
            return cut > 0 ? s[..cut] : s;
        }
        catch { return "?"; }
    }

    public static string GameVersion => Version(Store.Config.GamePath, "Stardew Valley.dll");
    public static string SmapiVersion => HasSmapi(Store.Config.GamePath) ? Version(Store.Config.GamePath, "StardewModdingAPI.dll") : "yok";

    public static string SmapiLogFile =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"StardewValley\ErrorLogs\SMAPI-latest.txt");

    public static string SavesDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"StardewValley\Saves");

    public static bool IsGameRunning() =>
        Process.GetProcessesByName("StardewModdingAPI").Length > 0 || Process.GetProcessesByName("Stardew Valley").Length > 0;

    public static Process Launch(Instance inst)
    {
        var game = Store.Config.GamePath;
        if (!IsValid(game)) throw new InvalidOperationException("Oyun klasörü bulunamadı. Ayarlar'dan Stardew Valley klasörünü seçin.");

        string exe;
        string args;
        if (inst.Data.UseSmapi)
        {
            if (!HasSmapi(game)) throw new InvalidOperationException("SMAPI kurulu değil (StardewModdingAPI.exe yok). SMAPI'yi kurun ya da instance ayarlarından SMAPI'yi kapatın.");
            exe = Path.Combine(game, "StardewModdingAPI.exe");
            args = $"--mods-path \"{inst.ModsDir}\" {inst.Data.ExtraArgs}".Trim();
        }
        else
        {
            exe = Path.Combine(game, "Stardew Valley.exe");
            args = inst.Data.ExtraArgs;
        }

        var p = Process.Start(new ProcessStartInfo(exe, args) { WorkingDirectory = game, UseShellExecute = false })
                ?? throw new InvalidOperationException("Oyun başlatılamadı.");
        return p;
    }

    /// <summary>Keeps a copy of SMAPI's log in the instance folder (like Prism's per-instance logs).</summary>
    public static void ArchiveLog(Instance inst)
    {
        try
        {
            if (!File.Exists(SmapiLogFile)) return;
            Directory.CreateDirectory(inst.LogsDir);
            File.Copy(SmapiLogFile, Path.Combine(inst.LogsDir, $"{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.txt"), true);
            foreach (var old in Directory.GetFiles(inst.LogsDir, "*.txt").OrderByDescending(f => f).Skip(20))
                File.Delete(old);
        }
        catch { }
    }
}

/// <summary>Uses SMAPI's public update-check API (same one SMAPI calls on startup).</summary>
public static class UpdateChecker
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    public record Update(string Version, string Url);

    public static async Task<Dictionary<string, Update>> CheckAsync(IEnumerable<Manifest> manifests)
    {
        var mods = manifests
            .Where(m => m.UniqueId != "" && m.UpdateKeys.Count > 0)
            .GroupBy(m => m.UniqueId, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .Select(m => new { id = m.UniqueId, updateKeys = m.UpdateKeys, installedVersion = m.Version })
            .ToList();
        var result = new Dictionary<string, Update>(StringComparer.OrdinalIgnoreCase);
        if (mods.Count == 0) return result;

        var body = JsonSerializer.Serialize(new
        {
            mods,
            apiVersion = GameLocator.SmapiVersion == "yok" ? "4.0.0" : GameLocator.SmapiVersion,
            gameVersion = GameLocator.GameVersion,
            platform = "Windows",
            includeExtendedMetadata = false
        });
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://smapi.io/api/v3.0/mods")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        req.Headers.UserAgent.ParseAdd("MultiFarm/1.0");
        using var res = await Http.SendAsync(req);
        res.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        foreach (var e in doc.RootElement.EnumerateArray())
        {
            if (!e.TryGetProperty("id", out var id)) continue;
            if (e.TryGetProperty("suggestedUpdate", out var s) && s.ValueKind == JsonValueKind.Object)
            {
                var ver = s.TryGetProperty("version", out var v) ? v.GetString() ?? "" : "";
                var url = s.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "";
                result[id.GetString()!] = new Update(ver, url);
            }
        }
        return result;
    }
}

/// <summary>Imports mods and presets from RWE Labs' Stardew Valley Mod Manager.</summary>
public static class LegacyImporter
{
    public record Source(string ActiveMods, string InactiveMods, string Presets);

    public static Source? Detect()
    {
        var game = Store.Config.GamePath;
        string active = Path.Combine(game, "Mods"), inactive = Path.Combine(game, "inactive-mods"), presets = Path.Combine(game, "mod-presets");
        try
        {
            var ini = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"RWE Labs\SDV Mod Manager\settings.ini");
            if (File.Exists(ini))
            {
                foreach (var line in File.ReadAllLines(ini))
                {
                    var i = line.IndexOf('=');
                    if (i < 0) continue;
                    var key = line[..i].Trim().TrimStart('$');
                    var val = Path.GetFullPath(line[(i + 1)..].Trim());
                    if (key == "ModsDir") active = val;
                    else if (key == "InactiveModsDir") inactive = val;
                    else if (key == "PresetsDir") presets = val;
                }
            }
        }
        catch { }
        if (!GameLocator.IsValid(game) && !Directory.Exists(inactive)) return null;
        if (!Directory.Exists(inactive) && !Directory.Exists(presets) && !Directory.Exists(active)) return null;
        return new Source(active, inactive, presets);
    }

    public static string Run(Source src, Action<string> progress)
    {
        int copied = 0;
        foreach (var dir in new[] { src.ActiveMods, src.InactiveMods }.Where(Directory.Exists))
        {
            foreach (var mod in Directory.GetDirectories(dir))
            {
                var name = Path.GetFileName(mod).TrimStart('.');
                var dest = Path.Combine(Store.LibraryDir, name);
                if (Directory.Exists(dest) || Junction.IsLink(mod)) continue;
                progress($"Kopyalanıyor: {name}");
                FileUtil.CopyDir(mod, dest);
                copied++;
            }
        }

        var existing = Store.LoadInstances().Select(i => i.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var created = new List<string>();
        var missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Make(string name, IEnumerable<string> mods)
        {
            if (existing.Contains(name)) return;
            progress($"Instance oluşturuluyor: {name}");
            var inst = Store.CreateInstance(name, addDefaults: false);
            inst.Data.Group = "İçe aktarılan";
            Store.SaveInstance(inst);
            foreach (var m in mods.Select(x => x.Trim()).Where(x => x != "").Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (Directory.Exists(Path.Combine(Store.LibraryDir, m))) Store.SetModEnabled(inst, m, true);
                else missing.Add(m);
            }
            created.Add(name);
        }

        if (Directory.Exists(src.ActiveMods))
            Make("Mevcut Modlar", Directory.GetDirectories(src.ActiveMods).Select(Path.GetFileName).Where(n => !n!.StartsWith('.'))!);
        if (Directory.Exists(src.Presets))
            foreach (var f in Directory.GetFiles(src.Presets, "*.txt"))
                Make(Path.GetFileNameWithoutExtension(f), File.ReadAllLines(f));

        var msg = $"{copied} mod kütüphaneye kopyalandı.\n{created.Count} instance oluşturuldu: {string.Join(", ", created)}";
        if (missing.Count > 0) msg += $"\n\nBulunamayan modlar (atlandı): {string.Join(", ", missing)}";
        msg += "\n\nEski klasörlere dokunulmadı; eski yönetici çalışmaya devam eder.";
        return msg;
    }
}
