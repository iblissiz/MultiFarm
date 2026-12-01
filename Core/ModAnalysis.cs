namespace MultiFarm.Core;

public static class ModAnalysis
{
    /// <summary>Enabled mod folders of an instance (library links + local folders).</summary>
    public static List<ModFolder> EnabledFolders(Instance inst, IEnumerable<ModFolder> library)
    {
        var state = Store.GetInstanceMods(inst);
        var lib = library.ToDictionary(m => m.FolderName, StringComparer.OrdinalIgnoreCase);
        var result = new List<ModFolder>();
        foreach (var local in Store.ScanLocalMods(inst))
            if (state.TryGetValue(local.FolderName, out var on) && on) result.Add(local);
        foreach (var (name, on) in state)
            if (on && lib.TryGetValue(name, out var m) && !Store.IsLocalMod(inst, name)) result.Add(m);
        return result;
    }

    /// <summary>For each enabled folder, the required mod IDs that are not enabled.</summary>
    public static Dictionary<ModFolder, List<string>> MissingDependencies(IReadOnlyCollection<ModFolder> enabled)
    {
        var ids = enabled.SelectMany(f => f.Manifests).Select(m => m.UniqueId)
            .Where(id => id != "").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<ModFolder, List<string>>();
        foreach (var f in enabled)
        {
            var missing = new List<string>();
            foreach (var m in f.Manifests)
            {
                if (m.ContentPackFor != null && !ids.Contains(m.ContentPackFor)) missing.Add(m.ContentPackFor);
                missing.AddRange(m.Dependencies.Where(d => d.Required && !ids.Contains(d.UniqueId)).Select(d => d.UniqueId));
            }
            missing = missing.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (missing.Count > 0) result[f] = missing;
        }
        return result;
    }

    /// <summary>Finds the library folder that provides a given UniqueID.</summary>
    public static ModFolder? Provider(string uniqueId, IEnumerable<ModFolder> library) =>
        library.FirstOrDefault(f => f.Manifests.Any(m => m.UniqueId.Equals(uniqueId, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Duplicate UniqueIDs among enabled mods (SMAPI refuses to load these).</summary>
    public static HashSet<string> DuplicateIds(IEnumerable<ModFolder> enabled) =>
        enabled.SelectMany(f => f.Manifests).Where(m => m.UniqueId != "")
            .GroupBy(m => m.UniqueId, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1).Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Enables library mods that provide missing dependencies. Returns the IDs that could not be found.</summary>
    public static List<string> FixDependencies(Instance inst, List<ModFolder> library, List<string>? enabledNow = null)
    {
        var notFound = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int pass = 0; pass < 10; pass++)
        {
            var missing = MissingDependencies(EnabledFolders(inst, library)).Values.SelectMany(x => x)
                .Distinct(StringComparer.OrdinalIgnoreCase).Where(id => !notFound.Contains(id)).ToList();
            if (missing.Count == 0) break;
            bool changed = false;
            foreach (var id in missing)
            {
                var p = Provider(id, library);
                if (p == null) { notFound.Add(id); continue; }
                Store.SetModEnabled(inst, p.FolderName, true);
                enabledNow?.Add(p.FolderName);
                changed = true;
            }
            if (!changed) break;
        }
        return notFound.ToList();
    }
}
