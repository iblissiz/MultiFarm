using System.Text.Json;

namespace MultiFarm.Core;

public static class ModScanner
{
    private static readonly JsonDocumentOptions Opts = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    public static ModFolder ScanFolder(string path, string? folderName = null)
    {
        var list = new List<Manifest>();
        Collect(path, list, 0);
        return new ModFolder { FolderName = folderName ?? Path.GetFileName(path), FullPath = path, Manifests = list };
    }

    public static bool ContainsManifest(string dir, int depth = 0)
    {
        if (File.Exists(Path.Combine(dir, "manifest.json"))) return true;
        if (depth > 5) return false;
        try
        {
            return Directory.GetDirectories(dir).Any(d => !IsIgnored(d) && ContainsManifest(d, depth + 1));
        }
        catch { return false; }
    }

    public static bool IsIgnored(string dir)
    {
        var n = Path.GetFileName(dir);
        return n.StartsWith('.') || n.Equals("__MACOSX", StringComparison.OrdinalIgnoreCase);
    }

    private static void Collect(string dir, List<Manifest> list, int depth)
    {
        var file = Path.Combine(dir, "manifest.json");
        if (File.Exists(file))
        {
            var m = Parse(file);
            if (m != null) list.Add(m);
            return; // SMAPI stops at the first manifest
        }
        if (depth > 5) return;
        string[] subs;
        try { subs = Directory.GetDirectories(dir); } catch { return; }
        foreach (var d in subs.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            if (!IsIgnored(d)) Collect(d, list, depth + 1);
    }

    public static Manifest? Parse(string file)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file), Opts);
            var r = doc.RootElement;
            var deps = new List<Dependency>();
            if (Get(r, "Dependencies") is { ValueKind: JsonValueKind.Array } arr)
            {
                foreach (var d in arr.EnumerateArray())
                {
                    var id = Str(Get(d, "UniqueID"));
                    if (id == "") continue;
                    var req = Get(d, "IsRequired") is not { ValueKind: JsonValueKind.False };
                    deps.Add(new Dependency(id, req));
                }
            }
            string? cpFor = null;
            if (Get(r, "ContentPackFor") is { ValueKind: JsonValueKind.Object } cp)
                cpFor = Str(Get(cp, "UniqueID"));
            var keys = new List<string>();
            if (Get(r, "UpdateKeys") is { ValueKind: JsonValueKind.Array } uk)
                keys.AddRange(uk.EnumerateArray().Where(k => k.ValueKind == JsonValueKind.String).Select(k => k.GetString()!));

            return new Manifest
            {
                Dir = Path.GetDirectoryName(file)!,
                Name = Str(Get(r, "Name")) is var n && n != "" ? n : Path.GetFileName(Path.GetDirectoryName(file)!),
                Author = Str(Get(r, "Author")),
                Version = VersionStr(Get(r, "Version")),
                Description = Str(Get(r, "Description")),
                UniqueId = Str(Get(r, "UniqueID")),
                ContentPackFor = string.IsNullOrEmpty(cpFor) ? null : cpFor,
                Dependencies = deps,
                UpdateKeys = keys
            };
        }
        catch
        {
            return new Manifest
            {
                Dir = Path.GetDirectoryName(file)!,
                Name = Path.GetFileName(Path.GetDirectoryName(file)!) + " (bozuk manifest)",
                Version = "?"
            };
        }
    }

    private static JsonElement? Get(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        foreach (var p in el.EnumerateObject())
            if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return p.Value;
        return null;
    }

    private static string Str(JsonElement? el) =>
        el is { ValueKind: JsonValueKind.String } e ? e.GetString() ?? "" : "";

    private static string VersionStr(JsonElement? el)
    {
        if (el is not { } e) return "?";
        if (e.ValueKind == JsonValueKind.String) return e.GetString() ?? "?";
        if (e.ValueKind == JsonValueKind.Object)
        {
            int P(string n) => Get(e, n) is { ValueKind: JsonValueKind.Number } v ? v.GetInt32() : 0;
            return $"{P("MajorVersion")}.{P("MinorVersion")}.{P("PatchVersion")}";
        }
        return "?";
    }
}
